using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace PlaybackHdrProbe
{
    public sealed partial class PlaybackBrowseSurface : UserControl
    {
        public PlaybackBrowseSurface() => InitializeComponent();

        internal Grid Cover => Thumbnail;
        internal Image Pixels => AlbumCoverPixels;
        internal Visibility BarVisibility => Footer.Visibility;
        internal void SetNavigation(Visibility visibility) => Navigation.Visibility = visibility;
    }
}

namespace WinUIMusicPlayer.Services
{
    internal static class UiLayoutDiagnostics
    {
        public static void Track(FrameworkElement element) { }
        public static void Measure(FrameworkElement element, Windows.Foundation.Size size) { }
        public static void Arrange(FrameworkElement element, Windows.Foundation.Size size) { }
    }
}
