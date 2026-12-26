using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace WinUIMusicPlayer.Services.Automation;

internal static class AutomationPipe
{
    private static readonly int Session = GetSession();
    internal static readonly byte[] Greeting = "Sincerus.Library/1"u8.ToArray();
    internal static string Name => $"Sincerus.Library.1.{AutomationIdentity.Family}.{Session}";

    private static int GetSession()
    {
        using var current = Process.GetCurrentProcess();
        return current.SessionId;
    }

    internal static void VerifyPeer(PipeStream pipe, bool server, uint? expected = null)
    {
        bool ok = server ? GetNamedPipeClientProcessId(pipe.SafePipeHandle, out int pid) :
            GetNamedPipeServerProcessId(pipe.SafePipeHandle, out pid);
        if (!ok || expected.HasValue && pid != expected.Value) throw new UnauthorizedAccessException();
        VerifyProcess(pid);
    }

    internal static void VerifyProcess(int pid)
    {
        if (!ProcessIdToSessionId(pid, out int session) || session != Session)
            throw new UnauthorizedAccessException();
        using var handle = OpenProcess(0x1000, false, pid);
        uint length = 128;
        byte[] buffer = new byte[length * 2];
        if (handle.IsInvalid || GetPackageFamilyName(handle, ref length, buffer) != 0 || length <= 1 ||
            Encoding.Unicode.GetString(buffer, 0, (int)(length - 1) * 2) != AutomationIdentity.Family)
            throw new UnauthorizedAccessException();
    }

    internal static async Task<byte[]> ReceiveAsync(Stream pipe, CancellationToken token)
    {
        var header = new byte[4];
        await pipe.ReadExactlyAsync(header, token).ConfigureAwait(false);
        int count = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (count is <= 0 or > Wire.MaxBytes) throw new InvalidDataException("too_large");
        var bytes = new byte[count];
        await pipe.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
        return bytes;
    }

    internal static async Task SendAsync(Stream pipe, byte[] bytes, CancellationToken token)
    {
        if (bytes.Length > Wire.MaxBytes) throw new InvalidDataException("too_large");
        int total = 4 + bytes.Length;
        byte[] frame = ArrayPool<byte>.Shared.Rent(total);
        try
        {
            BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(0, 4), bytes.Length);
            Buffer.BlockCopy(bytes, 0, frame, 4, bytes.Length);
            await pipe.WriteAsync(frame.AsMemory(0, total), token).ConfigureAwait(false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(frame);
        }
    }

    internal static byte[] Serialize(Reply reply)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(reply, AutomationJson.Default.Reply);
        return bytes.Length > Wire.MaxBytes - 128 ?
            JsonSerializer.SerializeToUtf8Bytes(new Reply("too_large"), AutomationJson.Default.Reply) : bytes;
    }

    [DllImport("kernel32.dll")]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out int id);
    [DllImport("kernel32.dll")]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out int id);
    [DllImport("kernel32.dll")]
    private static extern bool ProcessIdToSessionId(int processId, out int sessionId);
    [DllImport("kernel32.dll")]
    private static extern SafeProcessHandle OpenProcess(int access, bool inherit, int pid);
    [DllImport("kernel32.dll")]
    private static extern int GetPackageFamilyName(SafeProcessHandle process, ref uint length, [Out] byte[] family);
}
