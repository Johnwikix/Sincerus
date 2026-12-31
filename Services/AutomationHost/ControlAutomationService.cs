using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using BassPlayerIpc.Shared;
using CommunityToolkit.WinUI;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.ViewModel;

namespace WinUIMusicPlayer.Services.Automation;

public sealed partial class ControlAutomationService(AppViewModel app, IpcService ipc, MusicDatabaseService database,
    OutputDeviceService output, EditorSessions editors, ApplicationTasks tasks, LicenseService license)
{
    private bool _quitAccepted;

    internal Task<Reply> ExecuteAsync(Query query, Registration grant, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var window = App.MainWindow ?? throw new InvalidDataException("not_ready");
        var control = query.Control!;
        return window.DispatcherQueue.EnqueueAsync(async () =>
        {
            var audio = control.Command is "dsp presets" or "dsp preset-apply"
                ? await AudioPluginCatalog.GetAsync().WaitAsync(token)
                : AudioPluginCatalog.BuiltIns;
            token.ThrowIfCancellationRequested();
            if (!app.IsInitialized || _quitAccepted) throw new InvalidDataException("not_ready");
            bool engine = app.IsPlaybackEngineReady && ipc.IsConnected;
            switch (control.Command)
            {
                case "app status":
                    return new Reply("ok", App: new("ready", true, engine));
                case "app quit":
                    if (control.ExpectedStart == null || control.ExpectedStart != Program.Session?.Start)
                        throw new InvalidDataException("state_conflict");
                    if (LibraryOperationGate.IsBusy || tasks.HasPendingCommit) throw new InvalidDataException("state_conflict");
                    CheckWrite(grant, token);
                    _quitAccepted = true;
                    Program.Session?.Stopping();
                    return new Reply("ok", App: new("stopping", Accepted: true));
                case "dsp presets":
                    return new Reply("ok", Dsp: new("live", ControlActions.Presets(audio, AppSettings.Dsp,
                        AppSettings.SceneEqualizer, PresetRestricted), UserBypass: !AppSettings.Dsp.IsEnabled,
                        ActualBypass: engine && ipc.CurrentDspState is { } dsp ? Bypassed(dsp.State) : null));
                case "dsp correction-list":
                    var global = AppSettings.Dsp;
                    var bindings = AppSettings.DeviceCorrections;
                    var active = engine ? ipc.CurrentDspState?.State.OutputDeviceId : null;
                    return await Task.Run(() => ControlActions.CorrectionList(control, AutomationIdentity.Local,
                        global, bindings, active, live: true), token);
            }
            if (!engine) throw new InvalidDataException("not_ready");
            if (control.Command == "output devices") return await DevicesAsync(control, token);
            var evidence = await ReadEvidenceAsync(token);
            return control.Command switch
            {
                "output current" or "output diagnostics" => new Reply("ok", Output: Present(evidence, control.Command == "output diagnostics")),
                "output select" => await SelectAsync(control, grant, evidence, token),
                "dsp preset-apply" or "dsp bypass" or "dsp correction-apply" => await ApplyDspAsync(control, grant, evidence, audio, token),
                _ => throw new InvalidDataException("invalid_arguments")
            };
        });
    }

    // Called after the pipe has flushed and the client has disconnected. Do not join the serving task here.
    internal void QuitAccepted() => App.MainWindow?.DispatcherQueue.TryEnqueue(() => _ = App.Current_Exit());

    private void CheckWrite(Registration grant, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!app.IsInitialized || _quitAccepted) throw new InvalidDataException("not_ready");
        if (editors.IsEditing || AppSettings.IsCustomCorrectionDraft) throw new InvalidDataException("editor_busy");
        LibraryCompact.RequireWriteGrant(grant);
    }

    private async Task<OutputEvidence> ReadEvidenceAsync(CancellationToken token)
    {
        byte[] bytes = new byte[OutputEvidence.Size];
        var result = await ipc.SendWithResponseAsync(CommandId.GetDspState, new byte[] { OutputEvidence.Request },
            bytes, timeoutMs: 2500, token: token);
        token.ThrowIfCancellationRequested();
        if (!app.IsPlaybackEngineReady || !ipc.IsConnected || result.Type != MessageTypeId.DspState ||
            result.ResponseLen != bytes.Length) throw new InvalidDataException("not_ready");
        return OutputEvidence.Read(bytes);
    }
}
