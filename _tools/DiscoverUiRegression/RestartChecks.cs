using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.UI.Xaml.Controls;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services.Online;

internal sealed partial class TestApp
{
    private static bool IsRestart => Scenario?.StartsWith("matrix-restore-", StringComparison.Ordinal) == true;
    private static bool Reopening => IsRestart && Scenario != "matrix-restore-setup";
    private static readonly Dictionary<string, object> Preferences = [];
    private static string SettingsPath => Path.Combine(LibraryRoot, "layout-settings.json");

    private static string FixtureId()
    {
        if (!IsRestart) return Guid.NewGuid().ToString("N");
        // Only share the generated fixture underneath this app directory. Never accept a path.
        return Guid.ParseExact(Environment.GetEnvironmentVariable("DISCOVER_UI_CHAIN")!, "N").ToString("N");
    }

    private static DiscoverLayoutSettings OpenTestSettings()
    {
        if (!IsRestart) return new();
        if (Reopening)
        {
            using var parsed = JsonDocument.Parse(File.ReadAllText(SettingsPath));
            foreach (var property in parsed.RootElement.EnumerateObject())
            {
                var value = property.Value;
                Preferences[property.Name] = value.ValueKind == JsonValueKind.Number ? value.GetInt32() : value.GetBoolean();
            }
        }
        // Exercise the production IDictionary constructor. Serialize only this fixture's isolated
        // values between processes instead of changing the packaged user's LocalSettings.
        return (DiscoverLayoutSettings)Activator.CreateInstance(typeof(DiscoverLayoutSettings),
            BindingFlags.NonPublic | BindingFlags.Instance, null, [Preferences], null)!;
    }

    private async Task CheckRestartAsync()
    {
        var settings = (DiscoverLayoutSettings)Host.GetService(typeof(DiscoverLayoutSettings))!;
        bool missing = Scenario == "matrix-restore-removed";
        if (missing)
        {
            await UntilAsync(() => !Model.IsLoading && Model.IsEmptyNoSources, "R02 removed catalog");
            Check(!Model.IsLayoutActive && Calls.Total == 0, "R02 missing bundle falls back without provider calls");
        }
        else await UntilAsync(() => !Model.IsLoading && Model.SourceOptions.Count == 3, "R02 restored catalog");
        if (!Reopening)
        {
            Check(!settings.Enabled, "R02 opt-in default is disabled");
            await PopulateLibraryAsync();
            await EnterMatrixSourceAsync();
            await SubmitMatrixAsync("声景");
            var rows = GroupA.Items;
            await CheckActionsAsync(rows, OnlineTrackProjection.ToEphemeralMusic(SourceB, rows[0].Item));
            Check(settings.IsEnabled(SourceA) && !settings.IsEnabled(SourceB), "R02 only one active installation");
            File.WriteAllText(Path.Combine(LibraryRoot, "queue.sha256"), QueueFingerprint());
        }
        else
        {
            Set(Database, "_librarySnapshotRequired", true);
            await (Task)Invoke(Database, "PublishLibraryChangesCoreAsync", CancellationToken.None, true, true, null)!;
            bool blocked = Scenario == "matrix-restore-blocked";
            Check(settings.Enabled == blocked, "R02 layout rollback epoch persisted across launch");
            if (!missing)
            {
                await SelectMatrixSourceAsync(SourceA.Id);
                await SubmitMatrixAsync("声景");
                var row = GroupA.Items[0];
                Check(Model.IsLayoutActive == blocked && !settings.IsEnabled(SourceB), "R02 renderer matches restored preference");
                if (blocked)
                {
                    Check(!Model.AddToPlaylistCommand.CanExecute(row) && !Model.ToggleFavoriteOrPinCommand.CanExecute(row) &&
                        !Actions.CanEdit(row.PreviewMusic), "R02 write-disabled controls");
                    int before = await Store.ExecuteScalarAsync<int>("SELECT total_changes()");
                    await Model.ToggleFavoriteOrPinCommand.ExecuteAsync(row);
                    await Model.AddToPlaylistCommand.ExecuteAsync(row).WaitAsync(TimeSpan.FromSeconds(5));
                    Check(before == await Store.ExecuteScalarAsync<int>("SELECT total_changes()"),
                        "R02 direct attempts on disabled controls write nothing");
                    await VerifyQueueCommandAsync();
                    Model.DisableLayoutsCommand.Execute(null);
                    await UntilAsync(() => !Model.IsLayoutActive && !settings.Enabled, "R02 rollback while blocked");
                    EnsureNoCustomTree();
                }
                else
                {
                    Check(Model.ToggleFavoriteOrPinCommand.CanExecute(row) && Model.AddToPlaylistCommand.CanExecute(row) &&
                        Actions.CanEdit(row.PreviewMusic), "R02 writes restored separately from layout preferences");
                    if (Scenario == "matrix-restore-no-ui")
                        Check(!Model.CanUseLayout && !Model.ShowLayoutWarning, "R02 source remains usable after removing its layout");
                }
            }
            var saved = (SavePlayState)Invoke(CheckpointStore(), "Read", (object?)null)!;
            var tracks = await (Task<List<Music>>)Invoke(Database, "LoadPlayList", MainModel.SongsSource, saved)!;
            Check(tracks.Count == 6 && tracks[1].SourceId == SourceA.Id && tracks[2].SourceId == SourceA.Id &&
                tracks[4].SourceId == SourceB.Id && tracks[5].IsCueTrack &&
                saved.QueueRequestedVersionIds![5] == tracks[5].Id && saved.QueueEntryIds![2] == saved.CurrentQueueEntryId &&
                QueueFingerprint() == File.ReadAllText(Path.Combine(LibraryRoot, "queue.sha256")),
                "R02 original checkpoint and selected duplicate survive " + Scenario);
            if (Scenario == "matrix-restore-recovery") await CheckQueueAuthorityAsync(tracks[2], "new process");
        }
        int personal = await Store.ExecuteScalarAsync<int>("""
            SELECT COUNT(*) FROM RemoteTrack r JOIN Music m ON m.Id=r.MusicId
            JOIN Song s ON s.Id=m.SongId JOIN PlayListMusic p ON m.Id=p.MusicId
            WHERE r.SourceId=? AND r.Href='same' AND s.IsFavorite=1
            """, SourceA.Id);
        Check(personal == 1 && await Store.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM PlayListMusic") == 1,
            "R02 saved favorite and unique membership unchanged");
        File.WriteAllText(SettingsPath, JsonSerializer.Serialize(Preferences));
        Invoke(_host, "Shutdown");
        Model.Stop();
        await DrainAsync();
        Check(Subscribers() == 0, "R02 shutdown detaches visible rows");
    }

    private static string QueueFingerprint() => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(QueueFile)));

    private async Task VerifyQueueCommandAsync()
    {
        var first = GroupA.Items[0];
        Model.PlayNextItemCommand.Execute(first);
        await UntilAsync(() => State.Queue.Playing.Count != 0, "R02 enabled queue command");
        Check(State.Queue.Playing.Contains(first.PreviewMusic), "R02 queue next remains enabled during write rollback");
    }
}
