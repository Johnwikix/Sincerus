using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Composition;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using WinUIMusicPlayer;
using WinUIMusicPlayer.Behaviors;
using WinUIMusicPlayer.View;
using WinUIMusicPlayer.View.Controls;

internal sealed partial class RegressionApp
{
    [DynamicDependency(DynamicallyAccessedMemberTypes.NonPublicFields, typeof(FolderTreeAnimations))]
    private async Task CheckStartupMotionAsync(BrowseHost frame)
    {
        App.MainWindow = _window;
        var window = _window.AppWindow;
        window.TitleBar.ExtendsContentIntoTitleBar = true;
        ((OverlappedPresenter)window.Presenter).SetBorderAndTitleBar(true, false);
        var input = InputNonClientPointerSource.GetForWindowId(window.Id);
        var shell = new MainPage();
        frame.Content = shell;
        await Wait(() => shell.IsLoaded && shell.HomeLoaded && shell.HasCaption(input));
        Check(shell.Attempts is ["Folders", "Home"] && shell.IsMenuVisible,
            "Failed default page falls back to Home with visible navigation and a native caption rectangle");

        shell.ShowPlayback(true);
        await Wait(() => shell.HasCaption(input) && shell.ButtonsHitTest());
        shell.SetFullScreenLayout(true);
        await Wait(() => shell.HasCaption(input) && shell.ButtonsHitTest());
        shell.SetFullScreenLayout(false);
        await Wait(() => shell.HasCaption(input) && shell.ButtonsHitTest());
        Check(shell.ButtonsHitTest(), "Playback back and four window buttons stay outside the native caption, including full screen");

        int width = shell.CaptionWidth;
        window.Resize(new(window.Size.Width - 120, window.Size.Height));
        await Wait(() => shell.CaptionWidth < width && shell.HasCaption(input));
        Check(shell.HasCaption(input), "Native caption rectangle follows the resized title bar after navigation failure");
        shell.ShowPlayback(false);
        await Wait(() => shell.HasCaption(input) && shell.ButtonsHitTest());
        frame.Content = new Grid();
        await Wait(() => !shell.IsLoaded);
        frame.Content = shell;
        await Wait(() => shell.IsLoaded && shell.HasCaption(input));
        Check(shell.Attempts.Count == 2, "Reload reconnects the title bar without repeating startup navigation");

        var failingShell = new MainPage { FailHome = true };
        frame.Content = failingShell;
        await Wait(() => failingShell.Attempts.Count == 2 && failingShell.HasCaption(input));
        Check(failingShell.IsMenuVisible, "Navigation and caption remain available even when Home also fails");

        var compositor = ElementCompositionPreview.GetElementVisual(failingShell).Compositor;
        using var animations = new FolderTreeAnimations(compositor);
        var entrance = ReadField<CompositionAnimationGroup>(animations, "_show");
        Check(HasRowTiming(entrance, 167, 30) && HasRowTiming(animations.Exit, 50, 0),
            "Native opacity and scale keyframes use fixed entrance and exit timing");
        Check(animations.Enter(failingShell) == TimeSpan.FromMilliseconds(197)
            && FolderTreeAnimations.ExitDuration == TimeSpan.FromMilliseconds(50),
            "Row cleanup uses the same timing as the running animation group");
    }
}

namespace WinUIMusicPlayer.View
{
    // 这里替换导航目的地和播放器；窗口、拖动区域、布局事件及启动回退使用生产实现。
    public sealed partial class MainPage : Page
    {
        private readonly Grid AppTitleBar = new() { Height = 40, VerticalAlignment = VerticalAlignment.Top };
        private readonly StackPanel TitleBarNavButtons = new()
            { HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top, Orientation = Orientation.Horizontal };
        private readonly Button CancelPlayingDetailButton = new()
            { Width = 44, Height = 36, HorizontalAlignment = HorizontalAlignment.Left, Visibility = Visibility.Collapsed };
        private readonly StackPanel TopRightButtons = new()
            { HorizontalAlignment = HorizontalAlignment.Right, Orientation = Orientation.Horizontal };
        private readonly NavigationView NavigationViewControl = new() { Visibility = Visibility.Collapsed };
        private readonly ListViewCentering _queueCentering = new(new ListView());
        private readonly BrowseHost _frame = new() { CreatePage = type => type == typeof(FolderBrowsePage) ? new FolderBrowsePage() : new Page() };
        private ShellState ViewModel { get; } = new();

        internal List<string> Attempts { get; } = [];
        internal bool FailHome { get; init; }
        internal bool HomeLoaded => _frame.Content is Page { IsLoaded: true };
        internal bool IsMenuVisible => NavigationViewControl.Visibility == Visibility.Visible;
        internal int CaptionWidth => (int)(AppTitleBar.ActualWidth * XamlRoot.RasterizationScale);

        public MainPage()
        {
            for (int i = 0; i < 4; i++) TopRightButtons.Children.Add(new Button { Width = 42, Height = 36 });
            for (int i = 0; i < 2; i++) TitleBarNavButtons.Children.Add(new Button { Width = 40, Height = 36 });
            AppTitleBar.Children.Add(TitleBarNavButtons);
            AppTitleBar.Children.Add(CancelPlayingDetailButton);
            AppTitleBar.Children.Add(TopRightButtons);
            Content = new Grid { Children = { NavigationViewControl, _frame, AppTitleBar } };
            Loaded += MainPage_Loaded;
            Unloaded += MainPage_Unloaded;
        }

        internal void ShowPlayback(bool visible)
        {
            CancelPlayingDetailButton.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            TitleBarNavButtons.Visibility = visible ? Visibility.Collapsed : Visibility.Visible;
        }

        internal void SetFullScreenLayout(bool fullScreen)
        {
            for (int i = 1; i <= 2; i++)
                TopRightButtons.Children[i].Visibility = fullScreen ? Visibility.Collapsed : Visibility.Visible;
        }

        [DllImport("user32.dll")] private static extern bool ClientToScreen(nint hwnd, ref Windows.Graphics.PointInt32 point);
        [DllImport("user32.dll", EntryPoint = "SendMessageW")]
        private static extern nint SendHitTest(nint hwnd, uint msg, nint wParam, nint lParam);

        internal bool ButtonsHitTest()
        {
            var navButtons = TitleBarNavButtons.Visibility == Visibility.Visible
                ? TitleBarNavButtons.Children.OfType<Button>()
                : [];
            foreach (var button in TopRightButtons.Children.OfType<Button>().Concat(navButtons).Append(CancelPlayingDetailButton))
            {
                if (button.Visibility != Visibility.Visible) continue;
                var center = button.TransformToVisual(null).TransformPoint(new(20, 18));
                if (!Microsoft.UI.Xaml.Media.VisualTreeHelper.FindElementsInHostCoordinates(center, AppTitleBar)
                    .Contains(button)) return false;
                var hwnd = Utils.AppData.HWnd;
                double scale = XamlRoot.RasterizationScale;
                var point = new Windows.Graphics.PointInt32((int)(center.X * scale), (int)(center.Y * scale));
                if (!ClientToScreen(hwnd, ref point)) throw new InvalidOperationException("Cannot locate title button.");
                nint hit = SendHitTest(hwnd, 0x84, 0, (ushort)point.X | (point.Y << 16)); // WM_NCHITTEST
                if (hit != 1) throw new InvalidOperationException($"Expected client input at {center}, received {hit}.");
            }
            return true;
        }

        internal bool HasCaption(InputNonClientPointerSource input)
        {
            if (XamlRoot is null || CaptionWidth <= 0) return false;
            double scale = XamlRoot.RasterizationScale;
            double back = CancelPlayingDetailButton.Visibility == Visibility.Visible ? 44
                : TitleBarNavButtons.Visibility == Visibility.Visible ? 80 : 0;
            double buttons = TopRightButtons.Children[1].Visibility == Visibility.Visible ? 168 : 84;
            var rects = input.GetRegionRects(NonClientRegionKind.Caption);
            return rects.Length == 1 && rects[0].X == (int)Math.Ceiling(back * scale) && rects[0].Y == 0
                && rects[0].X + rects[0].Width == (int)Math.Floor((AppTitleBar.ActualWidth - buttons) * scale)
                && rects[0].Height == (int)(AppTitleBar.ActualHeight * scale);
        }

        private void NavigateToStartupEntry(string entry)
        {
            Attempts.Add(entry);
            if (entry == "Home" && !FailHome)
            {
                _frame.Navigate(typeof(Page));
                return;
            }

            // 缺少 FolderViewModel 时，真实目录页构造失败，同步抛出异常。
            var services = App.Services;
            using var empty = new ServiceCollection().BuildServiceProvider();
            try
            {
                App.Services = empty;
                if (!_frame.Navigate(typeof(FolderBrowsePage)))
                    throw new InvalidOperationException("Folder navigation failed");
            }
            finally { App.Services = services; }
        }

        private sealed class ShellState
        {
            public ShellState AppViewModel => this;
            public string DefaultEntryComboBoxTag => "Folders";
            public void UpdateMaximizeState() { }
            public void SyncFullScreenStateFromWindow() { }
        }
    }
}
