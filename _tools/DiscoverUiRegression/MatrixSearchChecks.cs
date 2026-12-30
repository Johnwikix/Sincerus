using System.Security.Cryptography;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage.Streams;
using WinUIMusicPlayer.View.Controls;

internal sealed partial class TestApp
{
    private async Task CheckSearchOnlyAsync()
    {
        await EnterMatrixSourceAsync();
        var box = Visible(Page).OfType<AutoSuggestBox>().Single();
        await ShotAsync("matrix-search-only", 397, false);
        double y = box.TransformToVisual(Page).TransformPoint(default).Y;
        Check(Model.IsLayoutActive && Model.ShowSearchStart && Model.BrowseSections.Count == 0 &&
            y > 100 && y + box.ActualHeight < Page.ActualHeight - 100,
            $"D05 standalone search home with centered editor at y={y:F1}");
        await CheckMatrixResultsAsync();
        Model.SearchQuery = "";
        await CheckEntryMotionAsync("DiscoverWorkspace");
        await Model.SearchCommand.ExecuteAsync(null);
        await UntilAsync(() => Model.IsLayoutActive && Model.ShowSearchStart && !Model.IsLoading,
            "D05 return to standalone search");
        await DrainAsync();
        Check(!Calls.Snapshot().Any(c => c.StartsWith("browse|")) &&
            ReferenceEquals(Visible(Page).OfType<AutoSuggestBox>().Single(), box),
            "D05 same search editor after return and no browse on search-only source");
        Invoke(_host, "Shutdown");
        Model.Stop();
        await DrainAsync();
        Check(Subscribers() == 0 && Owners() == 0, "D05 standalone layout released its subscriptions");
    }

    // The fixture repeats eight covers in a fixed order. Read decoded pixels from the
    // production controls rather than comparing keys that can agree while a stale image remains.
    private async Task<string[]> ReadRowCoversAsync(ItemsRepeater rows, int start)
    {
        var hashes = new string[8];
        for (int index = 0; index < hashes.Length; index++)
        {
            int position = start + index;
            var row = rows.TryGetElement(position) ?? throw new InvalidOperationException($"Missing row {position}");
            var cover = Visible(row).OfType<MusicCoverControl>().Single();
            var image = (Image)cover.FindName("CoverImage");
            var song = GroupA.Items[position].PreviewMusic;
            try
            {
                await UntilAsync(() => ReferenceEquals(cover.Music, song) && image.Source is WriteableBitmap,
                    $"D05 realized cover for row {position}");
            }
            catch (TimeoutException)
            {
                Log($"D05 cover {position} loaded={cover.IsLoaded} width={cover.ActualWidth} " +
                    $"currentRow={ReferenceEquals(row, rows.TryGetElement(position))} " +
                    $"currentSong={ReferenceEquals(cover.Music, song)} image={image.Source?.GetType().Name}");
                throw;
            }
            var bitmap = (WriteableBitmap)image.Source;
            using var reader = DataReader.FromBuffer(bitmap.PixelBuffer);
            var pixels = new byte[reader.UnconsumedBufferLength];
            reader.ReadBytes(pixels);
            hashes[index] = Convert.ToHexString(SHA256.HashData(pixels));
        }
        return hashes;
    }
}
