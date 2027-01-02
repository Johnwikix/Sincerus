using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

internal sealed partial class TestApp
{
    private async Task ShotAsync(string key, int width, bool dark, int height = 640)
    {
        if (_matrixPane == null)
        {
            Root.Width = width;
            Root.Height = height;
        }
        else
        {
            Root.Width = width;
            Root.Height = height;
            Page.HorizontalAlignment = HorizontalAlignment.Left;
            Page.VerticalAlignment = VerticalAlignment.Top;
            Page.Width = width;
            Page.Height = height;
        }
        Root.RequestedTheme = dark ? ElementTheme.Dark : ElementTheme.Light;
        byte gray = dark ? (byte)32 : (byte)249;
        Root.Background = new SolidColorBrush(Windows.UI.Color.FromArgb(255, gray, gray, gray));
        if (_matrixPane != null) Page.Background = Root.Background;
        Root.UpdateLayout();
        await Task.Delay(300);
        Check(Page.ActualWidth == width && Page.ActualHeight == height, $"{key} {width}x{height} scale={Root.XamlRoot.RasterizationScale}");
        foreach (var element in Visible(Page).Where(e => e.ActualWidth > 0 && e.Name.StartsWith("Discover", StringComparison.Ordinal)))
        {
            var p = element.TransformToVisual(Page).TransformPoint(new Point(0, 0));
            Log($"Bounds {element.Name} x={p.X:F1} y={p.Y:F1} w={element.ActualWidth:F1} h={element.ActualHeight:F1}");
        }

        await CaptureElementAsync(Root, key);
    }

    private static async Task CaptureElementAsync(UIElement element, string key)
    {
        var bitmap = new RenderTargetBitmap();
        await bitmap.RenderAsync(element);
        var buffer = await bitmap.GetPixelsAsync();
        var pixels = new byte[buffer.Length];
        using (var reader = DataReader.FromBuffer(buffer))
        {
            reader.ReadBytes(pixels);
        }
        using var stream = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
            (uint)bitmap.PixelWidth, (uint)bitmap.PixelHeight, 96, 96, pixels);
        await encoder.FlushAsync();
        stream.Seek(0);
        using var output = new FileStream(Path.Combine(Program.Evidence, key + ".png"), FileMode.CreateNew);
        await stream.AsStreamForRead().CopyToAsync(output);
    }

    private bool FirstRowIsVisible(string expected)
    {
        foreach (var item in Visible(Page))
        {
            if (item is not TextBlock title || title.Text != expected || title.ActualHeight <= 0) continue;
            var p = title.TransformToVisual(Page).TransformPoint(new Point(0, 0));
            if (p.Y >= 0 && p.Y + title.ActualHeight <= Page.ActualHeight && p.X >= 0 && p.X < Page.ActualWidth)
                return true;
        }
        return false;
    }
}
