#nullable enable
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Input;
using SQLite;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services.Online;
using WinUIMusicPlayer.View.SubView;

namespace WinUIMusicPlayer.Services;

/// <summary>Obtains a destination only. Materialization and writes start after an explicit confirmation.</summary>
public sealed class PlaylistPicker(MusicDatabaseService database, OnlineDiscoveryService? online = null) : IPlaylistPicker
{
    Action? IPlaylistPicker.CaptureReturnFocus()
    {
        var root = App.MainWindow.Content.XamlRoot;
        if (FocusManager.GetFocusedElement(root) is not ButtonBase { Command: IAsyncRelayCommand command } button)
            return null;

        var parameter = button.CommandParameter;
        void ScheduleReturn()
        {
            // The command temporarily disables its button. Let its CanExecute notification run first.
            button.DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
            {
                if (button.IsEnabled && ReferenceEquals(button.Command, command) &&
                    ReferenceEquals(button.CommandParameter, parameter) && CanRestore(button, root))
                    button.Focus(FocusState.Keyboard);
            });
        }

        return () =>
        {
            if (command.ExecutionTask is { IsCompleted: false } executing)
                executing.GetAwaiter().OnCompleted(ScheduleReturn);
            else ScheduleReturn();
        };
    }

    private static bool CanRestore(FrameworkElement origin, XamlRoot root)
    {
        if (!origin.IsLoaded || origin.XamlRoot != root) return false;
        // When the owner was disabled, WinUI falls back to the shell's root content control.
        var current = FocusManager.GetFocusedElement(root);
        if (current is not null && App.MainWindow?.IsShellContainer(current) != true)
            return false;
        return !VisualTreeHelper.GetOpenPopupsForXamlRoot(root).Any(popup => popup.IsOpen);
    }

    Task<PlaylistDestination?> IPlaylistPicker.PickAsync(IReadOnlyList<MusicIdentity> selection, CancellationToken token)
        => PickAsync(selection, App.MainWindow.Content.XamlRoot, token);

    public async Task<PlaylistDestination?> PickAsync(IReadOnlyList<MusicIdentity> selection, XamlRoot root, CancellationToken token)
    {
        if (selection.Count == 0) return null;
        var focus = FocusManager.GetFocusedElement(root) as FrameworkElement;
        var writer = new PlaylistService(database);
        await database.WhenInitialized.WaitAsync(token);
        string? error = null;
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                PlaylistChoices? choices = null;
                await database.GetDbConnection().RunInTransactionAsync(tx =>
                {
                    token.ThrowIfCancellationRequested();
                    choices = ReadChoices(tx, selection);
                });
                token.ThrowIfCancellationRequested();
                var remote = choices!.Remote;
                string? provider = online is not null && remote is { } candidate
                    ? await online.GetPlaylistPickerLabelAsync(candidate.Key, candidate.Stamp, token) : null;
                token.ThrowIfCancellationRequested();
                var dialog = new AddPlayListDialog();
                var destination = await dialog.PickAsync(root, choices, error, token, provider);
                if (dialog.OpenOnlineRequested && provider is not null && online is not null && remote is { } target)
                {
                    // The source owns its separate confirmation. Never submit a local destination here.
                    token.ThrowIfCancellationRequested();
                    try
                    {
                        using var picker = await online.CreateNativePlaylistPickerAsync(target.Key, target.Stamp, token);
                        if (picker is null)
                            await online.OpenPlaylistPickerAsync(target.Key, target.Stamp, token);
                        else
                            await new NativePlaylistDialog(picker, provider, choices.Title).PickAsync(root, token);
                        return null;
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                    catch (Exception)
                    {
                        error = "PlaylistPickerOnlineFailed";
                        continue;
                    }
                }
                if (destination is null) return null;

                // A concurrent edit may have removed the target or taken the name.
                // The writer repeats this check inside its transaction after the picker closes.
                var status = await writer.ValidateDestinationAsync(destination, token);
                if (status == MusicActionStatus.Unchanged) return destination;
                error = status switch
                {
                    MusicActionStatus.Denied => "PlaylistPickerReadOnly",
                    MusicActionStatus.Stale => "PlaylistPickerDeleted",
                    _ => "PlaylistPickerDuplicate"
                };
            }
        }
        finally
        {
            if (!token.IsCancellationRequested && focus is not null && focus is not ButtonBase { Command: IAsyncRelayCommand } && CanRestore(focus, root))
                focus.Focus(FocusState.Keyboard);
        }
    }

    private static (OnlineKey Key, SourceStamp Stamp)? RemoteTrackForPicker(SQLiteConnection tx, MusicIdentity row)
    {
        if (row.Target is { Online: { Kind: "track" } key, Stamp: { } stamp }) return (key, stamp);
        // A saved version has only a database ID. Use its exact source mapping, never song metadata.
        if (row.Target.MusicId <= 0 || row.Target.MusicId != row.MusicId) return null;
        var track = tx.FindWithQuery<RemoteTrack>("""
            SELECT r.SourceId, r.Href, r.ResourcePath FROM RemoteTrack r JOIN Music m ON m.Id=r.MusicId AND m.SourceId=r.SourceId
            WHERE r.MusicId=? AND r.SeenRun='ondemand' AND r.Missing=0 AND m.IsMissing=0 AND m.IsDetached=0
            """, row.MusicId);
        if (track is null || string.IsNullOrWhiteSpace(track.Href)) return null;
        var source = tx.Find<WebDavSource>(track.SourceId);
        if (source is not { Enabled: true, Kind: RemoteSourceKind.Plugin }) return null;
        if (track.ResourcePath != $"online:{source.Id}:{source.EffectiveProviderId}:{track.Href}") return null;
        return (new OnlineKey(source.Id, source.EffectiveProviderId, "track", track.Href),
            MusicIdentityResolver.CaptureStamp(source));
    }

    private static PlaylistChoices ReadChoices(SQLiteConnection tx, IReadOnlyList<MusicIdentity> selection)
    {
        var selected = selection.Where(row => MusicRelationWrite.IsCandidate(row)
            && row.Target.Online?.Kind != "radio" && row.Reason != "VersionUnavailable"
            && MusicIdentityResolver.Validate(row.Target) == MusicActionStatus.Unchanged).ToArray();
        var first = selected.FirstOrDefault() ?? selection[0];
        string title = first.Target.Track?.Title ?? (first.MusicId > 0
            ? tx.ExecuteScalar<string>("SELECT Title FROM Music WHERE Id=?", first.MusicId) : "") ?? "";
        bool readOnly = tx.ExecuteScalar<int>("PRAGMA query_only") != 0;
        var choices = new PlaylistChoices(title, selection.Count, selected.Length, readOnly);
        if (selection.Count == 1 && selected.Length == 1)
            choices.Remote = RemoteTrackForPicker(tx, selected[0]);
        if (readOnly || selected.Length == 0) return choices;

        choices.Lists.AddRange(tx.Query<PlayList>("""
            SELECT p.Id, p.Name, p.CreationOrigin, p.OriginProviderId, COUNT(m.Id) AS SongCount
            FROM PlayList p LEFT JOIN PlayListMusic m ON m.PlayListId=p.Id
            WHERE p.Id>0 GROUP BY p.Id ORDER BY p.SortOrder,p.Id
            """));
        if (choices.Lists.Count == 0) return choices;

        // Only positive integer IDs from resolved rows enter SQL. Match the writer's legacy version fallback.
        var songs = selected.Where(x => !x.Target.PinCue && x.SongId > 0).Select(x => x.SongId).ToHashSet();
        var pins = selected.Where(x => x.Target.PinCue && x.MusicId > 0).Select(x => x.MusicId).ToHashSet();
        // Multiple occurrences of the same selection correspond to one prospective
        // relation. Unmaterialized keys count in the denominator but cannot match a row.
        int online = selected.Where(x => x.SongId == 0 && x.Target.Online is not null)
            .Select(x => MusicIdentityResolver.Normalize(x.Target.Online!)).Distinct().Count();
        choices.DistinctTargets = songs.Count + pins.Count + online;
        if (songs.Count == 0 && pins.Count == 0) return choices;
        string ids = songs.Count > 0 ? string.Join(',', songs) : "NULL";
        string versions = pins.Count > 0 ? string.Join(',', pins) : "NULL";
        foreach (var row in tx.Query<PlayListMusic>($"""
            SELECT DISTINCT p.PlayListId, COALESCE(NULLIF(p.SongId,0),m.SongId,0) AS SongId,p.RequestedMusicId
            FROM PlayListMusic p LEFT JOIN Music m ON COALESCE(p.SongId,0)=0
                AND m.Id=COALESCE(NULLIF(p.RequestedMusicId,0),p.MusicId)
            WHERE p.SongId IN ({ids}) OR m.SongId IN ({ids}) OR p.RequestedMusicId IN ({versions})
            """))
        {
            if (songs.Contains(row.SongId)) choices.Match(row.PlayListId, row.SongId, cue: false);
            if (row.RequestedMusicId is int id && pins.Contains(id)) choices.Match(row.PlayListId, id, cue: true);
        }
        return choices;
    }
}

internal sealed record PlaylistChoices(string Title, int Total, int Available, bool ReadOnly)
{
    internal (OnlineKey Key, SourceStamp Stamp)? Remote { get; set; }
    internal List<PlayList> Lists { get; } = [];
    private readonly Dictionary<int, HashSet<(int Id, bool Cue)>> _matches = [];
    internal int DistinctTargets { get; set; }
    internal int Count(int playlistId) => _matches.GetValueOrDefault(playlistId)?.Count ?? 0;

    internal void Match(int playlistId, int id, bool cue)
    {
        if (!_matches.TryGetValue(playlistId, out var matched)) _matches.Add(playlistId, matched = []);
        matched.Add((id, cue));
    }
}
