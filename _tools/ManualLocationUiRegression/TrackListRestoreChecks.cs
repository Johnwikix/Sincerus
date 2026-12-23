#if LIBRARY_COVER_CHECK
using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WinUIMusicPlayer.Helper;
using WinUIMusicPlayer.State;
using WinUIMusicPlayer.View.Controls;
using Tier = WinUIMusicPlayer.View.Controls.TrackListColumnTier;

internal sealed partial class TestWindow
{
    [StructLayout(LayoutKind.Sequential)]
    private struct WindowPlacement
    {
        public int Length, Flags, ShowCommand;
        public Windows.Graphics.PointInt32 MinPosition, MaxPosition;
        public Windows.Graphics.RectInt32 NormalBounds;
    }

    [DllImport("user32.dll")]
    private static extern bool GetWindowPlacement(nint hwnd, ref WindowPlacement placement);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPlacement(nint hwnd, ref WindowPlacement placement);

    private async Task CheckTrackListRestore(ListView list)
    {
        var root = _root.XamlRoot;
        var presenter = (OverlappedPresenter)AppWindow.Presenter;
        bool presented = true;
        var lyrics = new DesktopLyricsState();
        var transitions = new List<bool>();
        lyrics.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(DesktopLyricsState.IsMainWindowMinimized))
                transitions.Add(lyrics.IsMainWindowMinimized);
        };

        void OnPresentationChanged(AppWindow window, AppWindowChangedEventArgs args)
        {
            MainWindowPresentation.Update(window, args, _root, lyrics);
            presented = window.IsVisible && !lyrics.IsMainWindowMinimized;
        }

        // Enumerate materialized children. FindName on x:Load elements can itself load the columns.
        MusicListRowControl? Row(int index) =>
            (list.ContainerFromIndex(index) as ListViewItem)?.ContentTemplateRoot as MusicListRowControl;

        bool Matches(Tier tier)
        {
            if (list.ItemsPanelRoot is not ItemsStackPanel panel || panel.FirstVisibleIndex < 0 ||
                panel.LastVisibleIndex < panel.FirstVisibleIndex) return false;
            for (int i = panel.FirstVisibleIndex; i <= panel.LastVisibleIndex; i++)
            {
                if (Row(i) is not { IsLoaded: true } row || row.ColumnTier != tier ||
                    row.Content is not MusicRowPanel columns || columns.ColumnTier != tier) return false;
                bool Visible(string name) => columns.Children.OfType<Button>().Any(button =>
                    button.Name == name && button.IsLoaded && button.Visibility == Visibility.Visible && button.ActualWidth > 0);
                if (Visible("AuthorButton") != (tier != Tier.Narrow) || Visible("AlbumButton") != (tier == Tier.Full))
                    return false;
            }
            return true;
        }

        async Task Expect(double width, Tier tier, string stage)
        {
            bool Settled() => Math.Abs(list.ActualWidth - width) < 1 && Matches(tier);
            try { await Wait(Settled); }
            catch (TimeoutException error)
            {
                throw new InvalidOperationException($"{stage}: expected {tier} at {width} DIP, got {Row(0)?.ColumnTier} at {list.ActualWidth:F1}", error);
            }
            Check(true, stage);
        }

        AppWindow.Changed += OnPresentationChanged;
        try
        {
            double scale = root.RasterizationScale;
            AppWindow.ResizeClient(new((int)Math.Round(720 * scale), (int)Math.Round(760 * scale)));
            list.Width = 550;
            await Expect(550, Tier.Narrow, "initial narrow song rows");

            // Reproduce a stale tracker without performing a real resize that would repair it.
            AppWindow.Hide();
            await Wait(() => !presented);
            var trackerProperty = (DependencyProperty)typeof(TrackListAdaptiveColumns)
                .GetField("TrackerProperty", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
            var tracker = list.GetValue(trackerProperty);
            tracker.GetType().GetMethod("UpdateTier", BindingFlags.NonPublic | BindingFlags.Instance)!
                .Invoke(tracker, [1050d, false]);
            await Expect(550, Tier.Full, "injected stale width shows both columns");
            AppWindow.Show(false);
            await Wait(() => presented);
            await Expect(550, Tier.Narrow, "show corrects stale width without resizing");

            presenter.Minimize(false);
            await Wait(() => !presented);
            Row(0)!.ColumnTier = Tier.Full;
            Check(Row(0)?.ColumnTier == Tier.Full && Row(1)?.ColumnTier == Tier.Narrow, "only the first row is stale");
            presenter.Restore(false);
            await Wait(() => presented);
            await Expect(550, Tier.Narrow, "restore repairs a single stale row despite unchanged tracker tier");

            Check(transitions.SequenceEqual((bool[])[true, false]), "normal restore publishes one minimize and one resume to lyrics");

            // Maximize() activates the fixture. Request the same restore target while it is minimized.
            presenter.Minimize(false);
            await Wait(() => lyrics.IsMainWindowMinimized);
            var placement = new WindowPlacement { Length = Marshal.SizeOf<WindowPlacement>() };
            Check(GetWindowPlacement(_hwnd, ref placement), "read minimized window placement");
            placement.ShowCommand = 7; // SW_SHOWMINNOACTIVE
            placement.Flags |= 2; // WPF_RESTORETOMAXIMIZED
            Check(SetWindowPlacement(_hwnd, ref placement), "request maximized restore without activating");
            presenter.Restore(false);
            await Wait(() => presented && presenter.State == OverlappedPresenterState.Maximized);
            Check(transitions.SequenceEqual((bool[])[true, false, true, false]), "maximized restore also resumes lyrics exactly once");
            presenter.Restore(false);
            await Wait(() => presenter.State == OverlappedPresenterState.Restored);
            await Expect(550, Tier.Narrow, "restoring normal bounds after maximize keeps the narrow tier");

            list.Width = 570;
            await Expect(570, Tier.Narrow, "widening into the hysteresis band keeps narrow rows");
            AppWindow.Hide();
            await Wait(() => !presented);
            list.Width = 582;
            await Expect(582, Tier.Compact, "temporary background width crosses the upper threshold");
            list.Width = 570;
            await Expect(570, Tier.Compact, "returning to the original width before show retains the temporary tier");
            AppWindow.Show(false);
            await Wait(() => presented);
            await Expect(570, Tier.Narrow, "same restored width retains the original narrow tier");

            list.Width = 582;
            await Expect(582, Tier.Compact, "foreground resize still crosses the threshold");
            list.Width = 570;
            await Expect(570, Tier.Compact, "shrinking into the hysteresis band keeps compact rows");
            // Simulate focus notifications without activating the offscreen test window.
            TrackListAdaptiveColumns.OnWindowActivationChanged(root, false);
            Row(0)!.ColumnTier = Tier.Narrow;
            TrackListAdaptiveColumns.OnWindowActivationChanged(root, true);
            TrackListAdaptiveColumns.OnWindowActivationChanged(root, true);
            await Expect(570, Tier.Compact, "activation repairs the row and preserves the legitimate compact tier");
        }
        finally
        {
            AppWindow.Changed -= OnPresentationChanged;
            TrackListAdaptiveColumns.OnWindowClosed(root);
        }
    }
}
#endif
