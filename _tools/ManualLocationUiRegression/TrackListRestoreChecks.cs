#if LIBRARY_COVER_CHECK
using System.Reflection;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WinUIMusicPlayer.View.Controls;
using Tier = WinUIMusicPlayer.View.Controls.TrackListColumnTier;

internal sealed partial class TestWindow
{
    private async Task CheckTrackListRestore(ListView list)
    {
        var root = _root.XamlRoot;
        var presenter = (OverlappedPresenter)AppWindow.Presenter;
        bool presented = true;
        bool minimized = false;

        void OnPresentationChanged(AppWindow window, AppWindowChangedEventArgs args)
        {
            // Match MainWindow. Restore(false) can send only a size change.
            bool nowMinimized = presenter.State == OverlappedPresenterState.Minimized;
            if (!args.DidVisibilityChange && !args.DidPresenterChange &&
                !(nowMinimized != minimized && (args.DidPositionChange || args.DidSizeChange))) return;
            minimized = nowMinimized;
            presented = window.IsVisible && !minimized;
            TrackListAdaptiveColumns.OnWindowPresentationChanged(root, presented);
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
