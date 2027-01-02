using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WinUIMusicPlayer.View.Controls;
using Microsoft.UI.Xaml.Media;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Services.Online;
using WinUIMusicPlayer.Services.RemoteSources;
using WinUIMusicPlayer.View.SubView;
using WinUIMusicPlayer.ViewModel.Pages;

internal sealed partial class TestApp
{
    private async Task CheckDownloadDialogAsync(DiscoverItemViewModel row)
    {
        var type = typeof(MusicDownloadService);
        var backendType = type.Assembly.GetType("WinUIMusicPlayer.Services.MusicDownloadBackend", true)!;
        var library = (WebDavLibraryService)Host.GetService(typeof(WebDavLibraryService))!;
        typeof(WebDavLibraryService).GetProperty("GetPreferredOnlineQuality", InstanceMembers)!
            .SetValue(library, (Func<string?>)(() => State.Preferences.OnlinePlaybackQuality));
        var backend = backendType.GetConstructors().Single().Invoke([Database, library, Host.GetService(typeof(DownloadLinkService))]);
        var shutdown = new ShutdownCoordinator(State.Lifecycle, NullLogger<ShutdownCoordinator>.Instance);
        Host.Add((MusicDownloadService)type.GetConstructors(InstanceMembers).Single().Invoke([backend, State.Lifecycle, shutdown]));
        int before = Calls.Total;
        string folder = Directory.CreateDirectory(Path.Combine(LibraryRoot, "已选路径 1")).FullName;
        var (dialog, operation) = await OpenDownloadDialogAsync(row);
        try
        {
            var quality = Visible(dialog).OfType<ComboBox>().Single();
            Check(quality.Items.Count == 3 && quality.SelectedIndex == 0 && !dialog.IsPrimaryButtonEnabled,
                "download defaults to the highest permitted tier and requires a folder");
            quality.SelectedIndex = 1;
            await DrainAsync();
            Check(dialog.ViewModel.SelectedIndex == 1 && dialog.ViewModel.FallbackHint.Length > 0,
                "download selected tier binds with a fallback hint");
            quality.SelectedIndex = 2;
            await DrainAsync();
            Check(dialog.ViewModel.FallbackHint.Length == 0, "lowest download quality has no fallback");
            await ChooseAsync(folder);
            Check(dialog.IsPrimaryButtonEnabled && dialog.ViewModel.Folder == folder, "folder selection enables download");
        }
        finally { dialog.Hide(); }
        await operation.WaitAsync(TimeSpan.FromSeconds(5));
        Model.SelectedQuality = Model.QualityOptions.Single(q => q.Value == "320k");
        await DrainAsync();
        Check(State.Preferences.OnlinePlaybackQuality == "320k", "discover quality selection updates shared online preference");
        (dialog, operation) = await OpenDownloadDialogAsync(GroupA.Items[1]);
        try
        {
            Check(dialog.ViewModel.SelectedIndex == 1 && dialog.IsPrimaryButtonEnabled && dialog.ViewModel.Folder == folder &&
                Visible(dialog).OfType<TextBlock>().Any(t => t.Text == folder),
                "another track defaults download quality to online playback quality and restores plugin folder");
            await ChooseAsync(null);
            Check(dialog.IsPrimaryButtonEnabled && dialog.ViewModel.Folder == folder,
                "cancelling folder picker keeps previous choice");
            await ChooseAsync(Directory.CreateDirectory(Path.Combine(LibraryRoot, "removed")).FullName);
        }
        finally { dialog.Hide(); }
        await operation.WaitAsync(TimeSpan.FromSeconds(5));
        Model.SelectedQuality = Model.QualityOptions.Single(q => q.Value == "flac24bit");
        await DrainAsync();
        Directory.Delete(Path.Combine(LibraryRoot, "removed"));
        (dialog, operation) = await OpenDownloadDialogAsync(row);
        try
        {
            Check(dialog.ViewModel.SelectedIndex == 0 && !dialog.IsPrimaryButtonEnabled && dialog.ViewModel.Folder.Length == 0,
                "higher online quality falls back to best available download tier and missing folder requires a new choice");
        }
        finally { dialog.Hide(); }
        await operation.WaitAsync(TimeSpan.FromSeconds(5));
        Model.SelectedQuality = Model.QualityOptions.Single(q => q.Value == "auto");
        await DrainAsync();
        await CheckDownloadBadgesAsync(folder, row);
        Check(Calls.Total == before, "closing the picker never resolves or downloads audio");

        async Task ChooseAsync(string? path)
        {
            Func<CancellationToken, Task<string?>> pick = _ => Task.FromResult(path);
            Invoke(dialog.ViewModel, "PickFolder", pick);
            await UntilAsync(() => dialog.ViewModel.CanEdit, "folder picker finished");
            await DrainAsync();
        }
    }

    private async Task CheckDownloadBadgesAsync(string folder, DiscoverItemViewModel row)
    {
        static IEnumerable<DownloadBadge> Badges(DependencyObject root)
        {
            if (root is DownloadBadge badge) yield return badge;
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
                foreach (var child in Badges(VisualTreeHelper.GetChild(root, i))) yield return child;
        }

        var all = Badges(Page).Where(b => b.IsLoaded).ToArray();
        var matches = all.Where(b => b.Music?.OnlineTrack is { } online &&
            online.SourceId == SourceA.Id && online.ExternalId == row.Item.Id).ToArray();
        Check(matches.Length == 2 && all.All(b => b.Visibility == Visibility.Collapsed),
            "download badges start hidden on both occurrences");
        var field = typeof(DownloadBadge).GetField("_store", InstanceMembers)!;
        await UntilAsync(() => matches.All(b => field.GetValue(b) != null), "badges read plugin records");
        var store = field.GetValue(matches[0])!;
        var library = Host.GetService(typeof(WebDavLibraryService))!;
        var id = store.GetType().GetProperty("ResourceId", InstanceMembers)!.GetValue(store)!;
        string file = Path.Combine(folder, "isolated-test.wav");
        await File.WriteAllBytesAsync(file, "RIFF1234WAVEtest"u8.ToArray());
        Invoke(store, "Remember", file);
        Invoke(library, "NotifyDownloadSaved", id);
        await UntilAsync(() => matches.All(b => b.Visibility == Visibility.Visible && b.ActualWidth > 0),
            "download badges appear after saving");
        Check(matches.All(b => b.Content is FontIcon { Glyph: "\uE930" } &&
                ToolTipService.GetToolTip(b) is string text && text.Length > 0 && text != "MusicDownloaded") &&
            all.Except(matches).All(b => b.Visibility == Visibility.Collapsed),
            "downloaded icons identify only the saved song across duplicate rows");
        var probe = new DownloadBadge { Music = row.PreviewMusic };
        Root.Children.Add(probe);
        try
        {
            await UntilAsync(() => probe.Visibility == Visibility.Visible, "fresh badge reads the saved file");
            probe.Music = GroupA.Items[1].PreviewMusic;
            Check(probe.Visibility == Visibility.Collapsed, "recycling hides the previous download immediately");
            probe.Music = row.PreviewMusic;
            await UntilAsync(() => probe.Visibility == Visibility.Visible, "rebound badge reads the original song");
            File.Delete(file);
            Invoke(library, "NotifyDownloadSaved", id);
            await UntilAsync(() => matches.Append(probe).All(b => b.Visibility == Visibility.Collapsed),
                "missing download clears badges");
            Check(true, "missing file removes downloaded icons on all occurrences");
            if (Scenario == "matrix-active")
            {
                var local = MainModel.SongsSource.Single(m => m.Path == Path.Combine(folder, "9001.wav"));
                var copy = MainModel.SongsSource.Single(m => m.Path == Path.Combine(folder, "9002.wav"));
                copy.Duration = TimeSpan.FromMinutes(3);
                copy.SampleRate = 48000;
                copy.BitDepth = 24;
                await File.WriteAllBytesAsync(copy.Path, "RIFF1234WAVEtest"u8.ToArray());
                await Store.ExecuteAsync("UPDATE Music SET Duration=? WHERE Id=?", copy.Duration, copy.Id);
                await Database.Versions.ApplyAutomaticLinksAsync(Database.Lyrics);
                var preview = OnlineTrackProjection.ToEphemeralMusic(SourceA,
                    new OnDemandItem("unmapped-copy", "track", copy.Title, "", "", true,
                        Artist: copy.Author, Album: copy.Album, DurationMs: 180000));
                Actions.Projection.Remember(preview, SourceA);
                try
                {
                    probe.Music = preview;
                    await Actions.Projection.AttachAsync(probe, new[] { preview });
                    var recordings = (ILocalRecordingResolver)Host.GetService(typeof(ILocalRecordingResolver))!;
                    var candidates = await recordings.FindAsync(preview, true, CancellationToken.None);
                    Check(candidates is [var first] && ReferenceEquals(first, copy) && MusicDownloadService.IsCandidate(preview),
                        "published lookup selects the library file without disabling explicit download");
                    await UntilAsync(() => probe.Visibility == Visibility.Visible, "library copy badge");
                    Check(ToolTipService.GetToolTip(probe) is string detail && detail.Contains("WAV") &&
                        detail.Contains("24 bit") && !detail.Contains("MusicLocalLibraryCopy"),
                        "local availability badge identifies library format and quality");
                    File.Delete(copy.Path);
                    Invoke(probe, "BindTrack");
                    await UntilAsync(() => field.GetValue(probe) != null, "rebound original source");
                    await Task.Delay(100);
                    Check(probe.Visibility == Visibility.Collapsed, "deleted library copy no longer shows as downloaded");
                    Check(preview.Id == 0 && preview.IsFavorite && !preview.IsFavoriteUnknown &&
                        await Store.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM RemoteTrack WHERE Href='unmapped-copy'") == 0,
                        "an unrelated local library copy lights the online heart without any download receipt or inserted version");
                }
                finally { Actions.Projection.Detach(probe); }

                var online = OnlineTrackProjection.ToEphemeralMusic(SourceA,
                    new OnDemandItem("download-match", "track", "Online download", "", "", true));
                Actions.Projection.Remember(online, SourceA);
                try
                {
                    await Actions.Projection.AttachAsync(probe, new[] { online });
                    Check(local.IsFavorite && !online.IsFavorite, "local favorite starts without an online mapping");
                    probe.Music = online;
                    await UntilAsync(() => field.GetValue(probe) != null, "separate downloaded track store");
                    var origin = field.GetValue(probe)!;
                    await File.WriteAllBytesAsync(local.Path, "RIFF1234WAVEtest"u8.ToArray());
                    Invoke(origin, "Remember", local.Path);
                    Invoke(library, "NotifyDownloadSaved", origin.GetType().GetProperty("ResourceId", InstanceMembers)!.GetValue(origin)!);
                    await UntilAsync(() => probe.Visibility == Visibility.Visible && online.IsFavorite &&
                        MainModel.SongsSource.Any(m => m.SourceId == SourceA.Id && m.SongId == local.SongId),
                        "a visible online heart follows the verified local download");
                    Check(MainModel.FavoriteSongs.Count == 10_000 && local.IsFavorite,
                        "download link refresh keeps one favorite in the published UI");
                }
                finally { Actions.Projection.Detach(probe); }
            }
        }
        finally { Root.Children.Remove(probe); }
    }

    private async Task<(MusicDownloadDialog Dialog, Task Operation)> OpenDownloadDialogAsync(DiscoverItemViewModel row)
    {
        var operation = Model.DownloadCommand.ExecuteAsync(row);
        MusicDownloadDialog? dialog = null;
        await UntilAsync(() =>
        {
            dialog = VisualTreeHelper.GetOpenPopupsForXamlRoot(Root.XamlRoot)
                .Where(p => p.Child is not null).SelectMany(p => Visible(p.Child)).OfType<MusicDownloadDialog>()
                .FirstOrDefault(d => d.IsLoaded && d.ActualHeight > 0);
            return dialog is { ViewModel.CanEdit: true } || operation.IsCompleted;
        }, "download quality dialog");
        if (dialog is null) throw new InvalidOperationException("Missing download dialog.");
        await DrainAsync();
        return (dialog, operation);
    }
}
