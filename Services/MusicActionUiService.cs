#nullable enable
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Utils;

namespace WinUIMusicPlayer.Services;

internal interface IPlaylistPicker
{
    Action? CaptureReturnFocus();
    Task<PlaylistDestination?> PickAsync(IReadOnlyList<MusicIdentity> selection, CancellationToken token);
}

/// <summary>UI commands share one edit coordinator. Checking receipts never retries a write.</summary>
public sealed class MusicActionUiService : ObservableObject
{
    private readonly MusicActionService _actions;
    private readonly IPlaylistPicker _picker;
    private readonly AppLifecycle _lifecycle;
    private Func<Task>? _retry;
    private long _presentation;
    private bool _choosing;

    public MusicActionProjection Projection { get; }
    public bool IsOpen
    {
        get;
        set
        {
            if (SetProperty(ref field, value) && !value) Retry = null;
        }
    }
    public bool CanRetry => _retry is not null;
    public string Message { get; private set => SetProperty(ref field, value); } = "";
    public IAsyncRelayCommand RetryCommand { get; }
    public IAsyncRelayCommand RecoverCommand { get; }
    public bool HasRecovery => RecoveryLabel.Length != 0;
    public string RecoveryLabel
    {
        get;
        private set
        {
            if (!SetProperty(ref field, value)) return;
            OnPropertyChanged(nameof(HasRecovery));
            RecoverCommand.NotifyCanExecuteChanged();
        }
    } = "";
    private Func<Task>? Retry
    {
        set
        {
            _retry = value;
            OnPropertyChanged(nameof(CanRetry));
            RetryCommand.NotifyCanExecuteChanged();
        }
    }

    internal MusicActionUiService(MusicActionService actions, MusicActionProjection projection,
        IPlaylistPicker picker, AppLifecycle lifecycle)
    {
        _actions = actions;
        _picker = picker;
        _lifecycle = lifecycle;
        Projection = projection;
        RetryCommand = new AsyncRelayCommand(RetryAsync, () => CanRetry);
        RecoverCommand = new AsyncRelayCommand(RecoverAsync, () => HasRecovery);
    }

    internal bool WritesEnabled => _actions.WritesEnabled;

    public bool CanEdit(Music? music) => WritesEnabled && _lifecycle.IsReady && music is not null && !(music.IsMissing && music.Id <= 0) &&
        (music.Id > 0 || music.OnlineTrack is { SourceId: > 0, RequiresMetadataResolution: false } online &&
         online.SourceId == music.SourceId && !string.IsNullOrWhiteSpace(online.ExternalId) && !string.IsNullOrWhiteSpace(online.ProviderId));
    public bool CanAddToPlaylist(Music? music) => CanEdit(music) && !music!.IsLiveStream;

    public Task ToggleAsync(Music music, CancellationToken token = default) =>
        GuardAsync(async () =>
        {
            if (!CanEdit(music)) { Show("MusicActionUnavailable"); return; }
            if (Projection.NeedsRead(music))
            {
                long before = _presentation;
                bool known = await Projection.ReadAgainAsync(music, token);
                if (!_lifecycle.IsReady || before != _presentation) return;
                if (!known) Show("MusicActionStateRetry");
                else if (IsOpen && Message == ToolUtils.GetString("MusicActionStateRetry")) IsOpen = false;
                return;
            }
            var targets = await Projection.CaptureAsync(new[] { music }, false, token);
            if (!Projection.TryGet(targets[0], out var current))
                current = (await Projection.ResolveAsync(targets, token))[0];
            token.ThrowIfCancellationRequested();
            if (current is null || !MusicRelationWrite.IsCandidate(current))
            {
                Show("MusicActionUnavailable");
                return;
            }
            await SaveAsync(targets, null, !(music.IsLiveStream ? current.Pinned : current.Favorite), current);
        });

    public Task SetPinnedAsync(Music music, bool desired, CancellationToken token = default) =>
        GuardAsync(async () =>
        {
            var targets = await Projection.CaptureAsync(new[] { music }, false, token);
            token.ThrowIfCancellationRequested();
            await SaveAsync(targets, null, desired);
        });

    public Task SetFavoritesAsync(IReadOnlyList<Music> selection, bool desired = true, CancellationToken token = default)
        => SubmitSelectionAsync(selection, false, false, desired, token);

    public Task AddToPlaylistAsync(IReadOnlyList<Music> selection, bool pinCue = false, CancellationToken token = default)
        => SubmitSelectionAsync(selection, true, pinCue, false, token);

    private Task SubmitSelectionAsync(IReadOnlyList<Music> selection, bool choose, bool pinCue, bool desired, CancellationToken token)
    {
        if (selection.Count > MusicActionService.MaxSelection)
        {
            Show("MusicActionLimit", null, MusicActionService.MaxSelection);
            return Task.CompletedTask;
        }
        if (selection.Count == 0)
        {
            Show("MusicActionUnavailable");
            return Task.CompletedTask;
        }
        var snapshot = selection.ToArray();
        return GuardAsync(async () =>
        {
            if (choose && _choosing) { Show("MusicActionBusy"); return; }
            if (choose) _choosing = true;
            PlaylistDestination? destination = null;
            MusicActionTarget[] targets;
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, _lifecycle.StoppingToken);
            try
            {
                // AsyncRelayCommand disables its button as soon as the first await yields.
                // Capture the original element now, before focus can move to the shell.
                var restoreFocus = choose ? _picker.CaptureReturnFocus() : null;
                targets = await Projection.CaptureAsync(snapshot, pinCue, linked.Token);
                if (choose)
                {
                    var rows = await Projection.ResolveAsync(targets, linked.Token);
                    if (!HasPlaylistTargets(rows)) return;
                    destination = await _picker.PickAsync(rows, linked.Token);
                    if (destination is null)
                    {
                        if (!linked.IsCancellationRequested && _lifecycle.IsReady) restoreFocus?.Invoke();
                        return;
                    }
                }
                linked.Token.ThrowIfCancellationRequested();
            }
            finally { if (choose) _choosing = false; }
            // After confirmation a closed flyout/page no longer owns this edit.
            await SaveAsync(targets, destination, desired);
        });
    }

    private async Task SaveAsync(MusicActionTarget[] targets, PlaylistDestination? destination, bool desired,
        MusicIdentity? toggle = null)
    {
        long ticket = Show("MusicActionSaving");
        MusicActionResult result;
        if (destination is not null)
            result = await _actions.AddToPlaylistAsync(targets, destination);
        else if (toggle is not null)
            result = await _actions.ToggleAsync(toggle);
        else if (targets.Length == 1 && targets[0].Online?.Kind == "radio")
            result = await _actions.SetPinnedAsync(targets[0], desired);
        else if (desired)
            result = await _actions.SetFavoritesAsync(targets);
        else if (targets.Length == 1)
            result = await _actions.SetFavoriteAsync(targets[0], false);
        else result = await RemoveFavoritesAsync(targets);
        Finish(ticket, result);
    }

    private async Task<MusicActionResult> RemoveFavoritesAsync(MusicActionTarget[] targets)
    {
        // Unlove uses an explicit single-song owner. Never discard the tail when a
        // previous song needs reconciliation or the admission limit was reached.
        var edits = new MusicIdentity[targets.Length];
        for (int i = 0; i < targets.Length; ++i)
        {
            var result = await _actions.SetFavoriteAsync(targets[i], false);
            if (result.Items.Count == 0)
            {
                for (; i < targets.Length; ++i)
                    edits[i] = new(targets[i], targets[i].MusicId, 0, false, false,
                        MusicActionStatus.Canceled, Reason: result.Rejection);
                break;
            }
            edits[i] = result.Items[0];
            if (result.RefreshPending)
                edits[i] = edits[i] with { Reason = "RefreshPending" };
        }
        return new(edits, Desired: false);
    }

    private static bool Unconfirmed(MusicIdentity row) =>
        row.Reason is "CommitUnknown" or "MaterializeCommitUnknown" or "ReconciliationRequired";

    private Task RecoverAsync() => GuardAsync(async () =>
    {
        var (_, id) = _actions.PendingRecovery();
        if (id == Guid.Empty) { UpdateRecovery(); return; }
        long ticket = Show("MusicActionChecking");
        Finish(ticket, await _actions.RecoverAsync(id));
    });

    private void UpdateRecovery()
    {
        int count = _actions.PendingRecovery().Count;
        RecoveryLabel = count == 0 ? "" : string.Format(ToolUtils.GetString("MusicActionCheck"), count);
    }

    private void Finish(long ticket, MusicActionResult result)
    {
        if (!_lifecycle.IsReady) return;
        UpdateRecovery();
        if (ticket != _presentation) return;
        if (result.RefreshPending)
        {
            Show("MusicActionRefresh");
            return;
        }
        if (result.Items.Count == 0) { Show(result.Rejection == "Busy" ? "MusicActionBusy" : "MusicActionUnavailable"); return; }
        var destination = result.Destination;
        if (result.Items.Count == 1 && Unconfirmed(result.Items[0]))
        {
            Show("MusicActionUnknown");
            return;
        }
        if (destination is not null)
        {
            // Both destination preflight and the final write can reject a changed target.
            var reason = result.Items[0];
            if (result.Rejection == "ReadOnly" || reason is { Reason: "Destination", Status: MusicActionStatus.Denied })
            {
                Show("PlaylistPickerReadOnly");
                return;
            }
            if (result.Rejection == "PlaylistDeleted" || reason is { Reason: "Destination", Status: MusicActionStatus.Stale })
            {
                Show("PlaylistPickerDeleted");
                return;
            }
            if (result.Rejection == "DuplicateName" || destination.NewName is not null &&
                reason is { Reason: "Destination", Status: MusicActionStatus.Unsupported })
            {
                Show("PlaylistPickerDuplicate");
                return;
            }
        }
        int saved = result.Items.Count(static item => item.Status == MusicActionStatus.Applied);
        int same = result.Items.Count(static item => item.Status == MusicActionStatus.Unchanged);
        int failed = result.Items.Count - saved - same;
        var retry = result.Items.Where(static item => item.Status == MusicActionStatus.Failed && !Unconfirmed(item))
            .Select(static item => item.Target).ToArray();
        if (result.Rejection == "ReselectPlaylist")
        {
            Show("MusicActionReselect", () => PickAgainAsync(retry));
            return;
        }
        if (result.PlaylistId > 0) destination = new(result.PlaylistId);
        Func<Task>? action = retry.Length > 0 ? () => SaveAsync(retry, destination, result.Desired == true) : null;
        if (failed == 1 && result.Items.Count == 1 && action is not null && !result.Items[0].Materialized)
            Show("MusicActionFailed", action);
        else if (destination is not null || result.Items.Count > 1 || failed != 0)
            Present(Describe(result.Items, saved, same, failed), action);
        else IsOpen = false;
    }

    private async Task PickAgainAsync(MusicActionTarget[] targets)
    {
        if (_choosing) { Show("MusicActionBusy"); return; }
        _choosing = true;
        var token = _lifecycle.StoppingToken;
        PlaylistDestination? choice;
        try
        {
            var restore = _picker.CaptureReturnFocus();
            var rows = await Projection.ResolveAsync(targets, token);
            if (!HasPlaylistTargets(rows)) return;
            choice = await _picker.PickAsync(rows, token);
            if (choice is null && !token.IsCancellationRequested) restore?.Invoke();
        }
        finally { _choosing = false; }
        if (choice is not null && !token.IsCancellationRequested) await SaveAsync(targets, choice, false);
    }

    private bool HasPlaylistTargets(IReadOnlyList<MusicIdentity> rows)
    {
        if (rows.Any(row => MusicRelationWrite.IsCandidate(row) && row.Reason != "VersionUnavailable" &&
            _actions.GetCapabilities(row.Target).CanAddToPlaylist)) return true;
        var skipped = rows.Select(static row => !MusicRelationWrite.IsCandidate(row) ? row : row with
        {
            Status = row.Reason == "VersionUnavailable" ? MusicActionStatus.Stale : MusicActionStatus.Unsupported
        }).ToArray();
        Present(Describe(skipped, 0, 0, skipped.Length), null);
        return false;
    }

    private static string Describe(IReadOnlyList<MusicIdentity> items, int saved, int same, int failed)
    {
        int unconfirmed = items.Count(Unconfirmed);
        var summary = string.Format(ToolUtils.GetString("MusicActionSummary"), saved, same, failed - unconfirmed);
        if (failed == 0 && !items.Any(static item => item.Reason == "RefreshPending")) return summary;
        var details = new List<string> { summary };
        int versions = items.Count(static item => item.Materialized && !MusicRelationWrite.IsCandidate(item));
        if (versions > 0) details.Add(string.Format(ToolUtils.GetString("MusicActionVersionSaved"), versions));
        foreach (var group in items.GroupBy(static row => row switch
        {
            _ when Unconfirmed(row) => "MusicActionUnconfirmed",
            { Reason: "RefreshPending" } => "MusicActionAwaitRefresh",
            { Status: MusicActionStatus.Denied } => "MusicActionDenied",
            { Status: MusicActionStatus.Stale } => "MusicActionExpired",
            { Status: MusicActionStatus.Unsupported } => "MusicActionSkipped",
            { Status: MusicActionStatus.Canceled } => "MusicActionNotSent",
            { Status: MusicActionStatus.Failed } => "MusicActionFailures",
            _ => ""
        }))
            if (group.Key.Length != 0)
                details.Add(string.Format(ToolUtils.GetString(group.Key), group.Count()));
        return string.Join(" · ", details);
    }

    private async Task RetryAsync()
    {
        var retry = _retry;
        Retry = null;
        if (retry is not null) await GuardAsync(retry);
    }

    private async Task GuardAsync(Func<Task> command)
    {
        if (!_lifecycle.IsReady) return;
        if (!WritesEnabled)
        {
            Show("MusicActionUnavailable");
            return;
        }
        try { await command(); }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceWarning("Music action failed ({0}).", ex.GetType().Name);
            Show("MusicActionFailed");
        }
    }

    private long Show(string key, Func<Task>? retry = null, params object[] args)
    {
        if (!_lifecycle.IsReady) return _presentation;
        var text = ToolUtils.GetString(key);
        return Present(args.Length == 0 ? text : string.Format(text, args), retry);
    }

    private long Present(string message, Func<Task>? retry)
    {
        Message = message;
        Retry = retry;
        IsOpen = true;
        return ++_presentation;
    }
}
