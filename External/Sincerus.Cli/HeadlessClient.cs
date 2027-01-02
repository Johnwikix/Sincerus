using Microsoft.Win32.SafeHandles;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text.Json;
using WinUIMusicPlayer.Services.Automation;

namespace Sincerus.Cli;

internal static class HeadlessClient
{
    internal static bool Accepts(Query query) => query.Playlist?.Action == "import-m3u8" ||
        query.Playlist?.Action.StartsWith("remote-", StringComparison.Ordinal) == true ||
        query.Maintenance?.Action is "scan-trigger" or "scan-status" or "sync-status" or "sync-issues" or "sync-resolve" ||
        query.Discovery?.Command == "analysis retry";

    [DllImport("kernel32.dll")]
    private static extern uint GetProcessId(SafeProcessHandle process);

    internal static async Task<Reply> ForwardControlAsync(Query query, CancellationToken token)
    {
        using var pipe = new NamedPipeClientStream(".", AutomationPipe.Name + ".scan", PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try
        {
            await pipe.ConnectAsync(150, token);
            AutomationPipe.VerifyPeer(pipe, false);
        }
        catch (Exception ex) when (ex is IOException or TimeoutException) { return new("owner_busy"); }

        try
        {
            await AutomationPipe.SendAsync(pipe, JsonSerializer.SerializeToUtf8Bytes(query, AutomationJson.Default.Query), token);
            var payload = await AutomationPipe.ReceiveAsync(pipe, token);
            return JsonSerializer.Deserialize(payload, AutomationJson.Default.Reply) ?? new Reply("protocol_mismatch");
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException)
        {
            return new(query.Jobs?.Command == "jobs cancel" ? "outcome_unknown" : "owner_busy");
        }
    }

    internal static async Task<Reply> ExecuteAsync(Query query, CommandDescription description, Registration grant, CancellationToken token)
    {
        string nonce = Guid.NewGuid().ToString("N");
        using var pipe = new NamedPipeServerStream(AutomationPipe.Name + ".task." + nonce, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly | PipeOptions.FirstPipeInstance);
        using var child = AutomationProcess.StartTask(nonce, worker: false) ?? throw new InvalidDataException("not_ready");
        using (var startup = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            startup.CancelAfter(TimeSpan.FromSeconds(12));
            await pipe.WaitForConnectionAsync(startup.Token);
        }
        AutomationPipe.VerifyPeer(pipe, true, GetProcessId(child));
        if (grant != AutomationIdentity.Load(AutomationIdentity.Local)) throw new UnauthorizedAccessException();
        var payload = JsonSerializer.SerializeToUtf8Bytes(query, AutomationJson.Default.Query);
        try
        {
            await AutomationPipe.SendAsync(pipe, payload, token);
            var bytes = await AutomationPipe.ReceiveAsync(pipe, token);
            return JsonSerializer.Deserialize(bytes, AutomationJson.Default.Reply) ?? throw new InvalidDataException("protocol_mismatch");
        }
        catch (Exception error) when (description.Mutates && error is IOException or OperationCanceledException or JsonException)
        {
            return new("outcome_unknown");
        }
    }
}
