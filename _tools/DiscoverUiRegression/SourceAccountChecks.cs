using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System.Runtime.CompilerServices;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Services.Online;
using WinUIMusicPlayer.Services.WebDav;
using WinUIMusicPlayer.View.SubView;
using WinUIMusicPlayer.ViewModel;

internal sealed partial class TestApp
{
    private static async Task CheckQueueAuthorityAsync(Music song, string phase)
    {
        var catalog = (WebDavLibraryService)Host.GetService(typeof(WebDavLibraryService))!;
        // Only OpenEphemeralAsync is invoked. Do not start an audio client or open media.
        var remote = (RemotePlaybackService)RuntimeHelpers.GetUninitializedObject(typeof(RemotePlaybackService));
        var playback = new OnlinePlaybackResolver(Database, catalog, remote, NullLogger<OnlinePlaybackResolver>.Instance);
        async Task ProbeAsync(Music item, bool valid)
        {
            int before = Calls.Total;
            try
            {
                await (Task)Invoke(playback, "OpenEphemeralAsync", item, true, CancellationToken.None)!;
                throw new InvalidOperationException("The isolated resolver cannot supply media.");
            }
            catch (WebDavException error) when (error.Code == (valid ? "ResourceMissing" : "SourceUnavailable")) { }
            await catalog.ReadLyricsDocumentAsync(item, RemoteSourceKind.Plugin, "", false, CancellationToken.None);
            var traces = Calls.Snapshot().Skip(before);
            Check(valid ? traces.SequenceEqual(new[] { "media", "lyric" }) : !traces.Any(),
                $"M09 {phase} {(valid ? "same owner invokes local stream and lyric exports" : "stale owner invokes neither export")}");
        }

        Check(song.OnlineTrack is { SourceIdentity.Length: > 0 } && song.SourceId == SourceA.Id,
            "M09 queue carries the original source stamp " + phase);
        await ProbeAsync(song, true);
        var saved = (SavePlayState)Invoke(CheckpointStore(), "Read", (object?)null)!;
        foreach (var item in saved.QueueOnlineItems!) item.SourceIdentity = null;
        var legacy = await (Task<List<Music>>)Invoke(Database, "LoadPlayList", MainModel.SongsSource, saved)!;
        Check(legacy.Count == 6 && legacy[1].OnlineTrack!.ExternalId == song.OnlineTrack!.ExternalId &&
            legacy[2].OnlineTrack!.SourceIdentity is null && saved.QueueEntryIds![2] == saved.CurrentQueueEntryId,
            "M09 legacy queue keeps unknown-owner duplicate occurrences " + phase);
        await ProbeAsync(legacy[2], false);
        var unboundRadio = new Music
        {
            SourceId = SourceA.Id, Title = "Unbound station",
            OnlineTrack = new(SourceA.Id, SourceA.ProviderId, "orphan", IsLiveStream: true)
        };
        await ProbeAsync(unboundRadio, false);
        var orphan = await (Task<MusicActionTarget[]>)Invoke(Actions.Projection, "CaptureAsync",
            new[] { unboundRadio }, false, CancellationToken.None)!;
        Check(orphan[0].Stamp is null, "M10 removed live station cannot acquire an account by ID alone " + phase);

        await Store.ExecuteAsync("UPDATE WebDavSource SET UserName='replacement',ConfigurationRevision=ConfigurationRevision+1 WHERE Id=?", SourceA.Id);
        try
        {
            await ProbeAsync(song, false);
            var stale = new[] { song, legacy[2] };
            var drafts = await (Task<MusicActionTarget[]>)Invoke(Actions.Projection, "CaptureAsync", stale, false, CancellationToken.None)!;
            var identities = await new MusicIdentityResolver(Database).ResolveManyAsync(drafts, default);
            Check(identities.All(i => i.Status == MusicActionStatus.Stale), "M10 old targets cannot adopt replacement account " + phase);
            await Actions.SetFavoritesAsync(stale, false);
            Check(await Store.ExecuteScalarAsync<int>("""
                SELECT COUNT(*) FROM RemoteTrack r JOIN Music m ON m.Id=r.MusicId
                JOIN Song s ON s.Id=m.SongId WHERE r.SourceId=? AND r.Href='same' AND s.IsFavorite=1
                """, SourceA.Id) == 1, "M10 replacement could not rewrite original favorite " + phase);
        }
        finally
        {
            await Store.ExecuteAsync("UPDATE WebDavSource SET UserName=?,ConfigurationRevision=? WHERE Id=?",
                SourceA.UserName, SourceA.ConfigurationRevision, SourceA.Id);
            Actions.IsOpen = false;
        }
        await ProbeAsync(song, true);
    }

    private async Task CheckAccountEditorAsync()
    {
        var catalog = (WebDavLibraryService)Host.GetService(typeof(WebDavLibraryService))!;
        var source = (await Database.GetRemoteSourceAsync(SourceA.Id))!;
        bool linked = await (Task<bool>)Invoke(Database, "HasOnlineItemsAsync", SourceA.Id)!;
        Check(linked, "M10 durable links present at the time the editor opens");
        using var form = (WebDavConnectionViewModel)typeof(WebDavConnectionViewModel).GetConstructors(InstanceMembers)
            .Single(c => c.GetParameters().Length == 7).Invoke([null, catalog, source, source.Kind, source.ProviderId, null, linked]);
        var dialog = (WebDavConnectionDialog)typeof(WebDavConnectionDialog).GetConstructors(InstanceMembers)
            .Single(c => c.GetParameters().Length == 3).Invoke([form, null, null]);
        dialog.XamlRoot = Root.XamlRoot;
        var showing = dialog.ShowAsync();
        try
        {
            var checkbox = (CheckBox)dialog.FindName("ConfirmOnlineAccount");
            await UntilAsync(() => dialog.IsLoaded, "M10 account editor shown");
            form.PluginFields.Single(field => field.Key == "language").TextValue = "fr";
            Check(checkbox.Visibility == Visibility.Collapsed, "M10 editing language does not ask about credentials");
            var field = form.PluginFields.Single(field => field.Key == "access");
            field.TextValue = "local-only";
            await UntilAsync(() => checkbox.Visibility == Visibility.Visible && checkbox.ActualWidth > 0, "M10 account confirmation");
            int probes = Calls.Snapshot().Count(c => c == "account.probe");
            await form.ConnectCommand.ExecuteAsync(null);
            Check(Calls.Snapshot().Count(c => c == "account.probe") == probes + 1,
                "M10 local Jint probe runs on same account with synthetic replacement credential");
            object?[] args = [null, null];
            Check(!(bool)Invoke(form, "TryPreparePluginSave", args)! && !form.ConfirmSameAccount,
                "M10 an existing secret cannot be replaced without confirmation");
            checkbox.IsChecked = true;
            await UntilAsync(() => form.ConfirmSameAccount, "M10 checkbox binding");
            Check((bool)Invoke(form, "TryPreparePluginSave", args)! && args[0] is WebDavSource draft && draft.Id == SourceA.Id,
                "M10 credential refresh confirmed on the same account without writing the vault");
            field.TextValue = "local-edit";
            Check(!form.ConfirmSameAccount, "M10 editing again clears previous confirmation");
            field.TextValue = "";
            form.PluginFields.Single(f => f.Key == "accountId").TextValue = "different";
            await form.ConnectCommand.ExecuteAsync(null);
            Check(!(bool)Invoke(form, "TryPreparePluginSave", args)! &&
                Calls.Snapshot().Count(c => c == "account.probe") == probes + 1,
                "M10 changed identity requires a new instance before draft probe");
        }
        finally { dialog.Hide(); await showing; }

        source.ProviderConfigJson = """{"accountId":"different"}""";
        try
        {
            var save = typeof(WebDavLibraryService).GetMethods(InstanceMembers)
                .Single(m => m.Name == "SaveAndScanSourceAsync" && m.GetParameters()[1].ParameterType != typeof(string));
            await (Task)save.Invoke(catalog, [source, new Dictionary<string, string>()])!;
            throw new InvalidOperationException("A replacement account was committed.");
        }
        catch (WebDavException ex) when (ex.Code == "OnlineAccountChanged") { }
        var after = (await Database.GetRemoteSourceAsync(source.Id))!;
        Check(after.ProviderConfigJson == SourceA.ProviderConfigJson && after.ConfigurationRevision == SourceA.ConfigurationRevision,
            "M10 account change rejected transactionally with no metadata/credential update");
    }
}
