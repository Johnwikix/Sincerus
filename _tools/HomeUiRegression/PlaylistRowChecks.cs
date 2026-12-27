using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.View.Controls;

internal sealed partial class RegressionApplication
{
    private async Task CheckPlaylistRowAsync(Window window)
    {
        var music = new Music { Id = 31, Title = "Playlist binding fixture" };
        var first = new PlayListMusicItem { EntryId = 101, Music = music };
        var duplicate = new PlayListMusicItem { EntryId = 102, Music = music, RequestedMusicId = music.Id };
        var row = new MusicListRowControl { Width = 1000, Music = music };
        window.Content = row;
        PolishNative.ShowWithoutActivation(window);
        var button = (Button)row.FindName("CoverThumbnail");
        await Wait(() => row.IsLoaded && ReferenceEquals(button.CommandParameter, music));
        Check(ReferenceEquals(button.Command, music.PlayCommand), "ordinary row uses the existing Music command and parameter");

        // Match PlaylistDetailControl's generated Update_: Music, command, then entry.
        row.RowPlayCommand = first.PlayCommand;
        row.RowPlayParameter = first;
        await Wait(() => ReferenceEquals(button.CommandParameter, first));
        Check(ReferenceEquals(button.Command, first.PlayCommand), "playlist initialization never queries a typed command with a Music parameter");
        Invoke(button);
        await Wait(() => ReferenceEquals(MusicCommands.LastPlaylistEntry, first));
        Check(true, "cover button invokes the existing playlist entry command");

        row.RowPlayParameter = duplicate;
        Invoke(button);
        await Wait(() => ReferenceEquals(MusicCommands.LastPlaylistEntry, duplicate));
        Check(MusicCommands.LastPlaylistEntry is { EntryId: 102 } played && played.RequestedMusicId == music.Id,
            "recycled duplicate song keeps the selected relation identity and fixed version");

        row.RowPlayCommand = null;
        Check(ReferenceEquals(button.Command, music.PlayCommand) && ReferenceEquals(button.CommandParameter, music),
            "clearing the custom command restores a matching Music pair before its old entry parameter is cleared");
        row.RowPlayParameter = null;
        Invoke(button);
        await Wait(() => ReferenceEquals(MusicCommands.LastRowMusic, music));

        row.RowPlayParameter = first;
        Check(ReferenceEquals(button.CommandParameter, music), "entry-first initialization keeps the ordinary command paired with Music");
        row.RowPlayCommand = first.PlayCommand;
        Check(ReferenceEquals(button.CommandParameter, first), "entry-first initialization installs the playlist pair");
        row.RowPlayParameter = null;
        Check(button.Command is null, "incomplete playlist input detaches its typed command");
        row.RowPlayCommand = null;
        row.Music = null;
        Check(button.Command is null && button.CommandParameter is null, "empty recycled row clears both command and parameter");

        var blocked = new RelayCommand<PlayListMusicItem>(_ => throw new Exception("disabled command ran"), _ => false);
        row.RowPlayCommand = blocked;
        row.RowPlayParameter = first;
        Check(!button.IsEnabled, "the existing command still controls button availability");

        row.RowPlayCommand = first.PlayCommand;
        row.Music = music;
        window.Content = new Grid();
        await Wait(() => !row.IsLoaded);
        window.Content = row;
        await Wait(() => row.IsLoaded);
        Invoke(button);
        await Wait(() => ReferenceEquals(MusicCommands.LastPlaylistEntry, first));
        Check(button.IsEnabled, "unload and reload preserve the playlist command without extra subscriptions");
        await CheckRowActionsAsync(row);
    }

    private async Task CheckRowActionsAsync(MusicListRowControl row)
    {
        var first = new Music
        {
            Id = 37,
            Title = "A long playlist row · 标题与缩放测试",
            Album = "A fixture album",
            Author = "An artist"
        };
        row.RowPlayCommand = null;
        row.RowPlayParameter = null;
        row.Music = first;
        row.ColumnTier = TrackListColumnTier.Full;
        await Wait(() => row.IsLoaded && Descendants<Button>(row).Any(b => b.Name == "AlbumButton" && b.IsLoaded));

        Button ButtonNamed(string name) => Descendants<Button>(row).Single(b => b.Name == name);
        string[] names = ["isFavouriteIconButton", "MusicTitleButton", "AuthorButton", "AlbumButton", "AddToQueueButton", "OpenSourceButton"];
        var buttons = names.Select(ButtonNamed).ToArray();
        var visuals = buttons.Select(button => ElementCompositionPreview.GetElementVisual((UIElement)VisualTreeHelper.GetChild(button, 0))).ToArray();

        void GoTo(string state)
        {
            foreach (var button in buttons)
                if (!VisualStateManager.GoToState(button, state, true))
                    throw new InvalidOperationException($"{button.Name} has no {state} state");
        }
        // Wait for the reattached buttons to finish layout before exercising their composition targets.
        await Wait(() => buttons.All(button => button.IsLoaded && button.ActualWidth > 0));
        GoTo("Normal");
        GoTo("PointerOver");
        await Wait(() => visuals.All(visual =>
        {
            visual.Properties.TryGetVector3("Translation", out var translation);
            return Math.Abs(translation.Y + 1) < .01;
        }));
        GoTo("Pressed");
        await Wait(() => visuals.All(visual => Math.Abs(visual.Scale.X - .85) < .01));
        GoTo("Normal");
        await Wait(() => visuals.All(visual =>
        {
            visual.Properties.TryGetVector3("Translation", out var translation);
            return Math.Abs(visual.Scale.X - 1) < .01 && Math.Abs(translation.Y) < .01;
        }));
        Check(true, "six row actions lift, press and release their full button visuals");

        foreach (var button in buttons)
        {
            Check(button.IsEnabled && button.IsTabStop && button.Focus(FocusState.Keyboard) && button.FocusState == FocusState.Keyboard,
                $"{button.Name} accepts keyboard focus");
            var root = (Grid)VisualTreeHelper.GetChild(button, 0);
            Check(root.CornerRadius == default && root.Children[0] is Border { Child: null } background
                && root.Children[1] is ContentPresenter && background.CornerRadius == new CornerRadius(5)
                && button.UseSystemFocusVisuals, $"{button.Name} keeps a rounded background without clipping its content");
        }

        int songs = 0, authors = 0, albums = 0;
        row.SongInvoked += (_, item) => { if (item == row.Music) songs++; };
        row.ArtistInvoked += (_, item) => { if (item == row.Music) authors++; };
        row.AlbumInvoked += (_, item) => { if (item == row.Music) albums++; };
        Invoke(ButtonNamed("MusicTitleButton"));
        Invoke(ButtonNamed("AuthorButton"));
        Invoke(ButtonNamed("AlbumButton"));
        Invoke(ButtonNamed("isFavouriteIconButton"));
        Invoke(ButtonNamed("OpenSourceButton"));
        await Wait(() => songs == 1 && authors == 1 && albums == 1 && first.IsFavorite && MusicCommands.LastOpenedSource == first);
        Check(ReferenceEquals(ButtonNamed("AddToQueueButton").CommandParameter, first),
            "title, artist, album and command buttons use the current row");

        row.ColumnTier = TrackListColumnTier.Narrow;
        row.Width = 390;
        await Wait(() => !Descendants<Button>(row).Any(b => b.Name == "OpenSourceButton"));
        row.Music = new Music { Id = 38, SourceId = 2, Title = "A replacement" };
        row.Width = 1000;
        row.ColumnTier = TrackListColumnTier.Full;
        await Wait(() => Descendants<Button>(row).Any(b => b.Name == "OpenSourceButton" && b.IsLoaded));
        Check(!ButtonNamed("OpenSourceButton").IsEnabled && ButtonNamed("AddToQueueButton").CommandParameter == row.Music,
            "resized and recycled actions follow availability and the replacement song");
        Invoke(ButtonNamed("MusicTitleButton"));
        await Wait(() => songs == 2);
    }

    private static void Invoke(Button button)
        => ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)).Invoke();
}
