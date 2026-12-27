using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Utils;
using WinUIMusicPlayer.View;

namespace WinUIMusicPlayer;

public sealed partial class App
{
    private async Task CheckCoverReuseAsync(PlayListPage page, PlayList left, PlayList right)
    {
        string directory = Path.Combine(AppContext.BaseDirectory, "cover-fixture");
        var green = new Music { Id = 701, Path = await CreateCoverAsync(directory, "green", 11, 20, 210, 30) };
        var blue = new Music { Id = 702, Path = await CreateCoverAsync(directory, "blue", 11, 220, 40, 30) };
        var previousLeft = left.CoverMusic;
        var previousRight = right.CoverMusic;
        foreach (bool list in new[] { false, true })
        {
            ListViewBase view = list ? page.TestList : page.TestGrid;
            left.CoverMusic = green;
            right.CoverMusic = blue;
            await UntilGridCoverColorAsync(() => CoverImage(view, left), 20, 210, 30, "left playlist starts green");
            await UntilGridCoverColorAsync(() => CoverImage(view, right), 220, 40, 30, "right playlist starts blue");
            var first = CoverImage(view, left)!;
            var second = CoverImage(view, right)!;
            var detached = first.Source;
            var visible = second.Source;
            Check(!ReferenceEquals(detached, visible), "visible covers must not share a writable buffer");

            left.CoverMusic = null;
            await Until(() => first.Source is null, "empty playlist releases the previous cover");
            left.CoverMusic = blue;
            await UntilGridCoverColorAsync(() => first, 220, 40, 30, "same-size replacement repaints the detached buffer");
            Check(ReferenceEquals(first.Source, detached) && ReferenceEquals(second.Source, visible),
                "only the detached bitmap can be borrowed, even when both playlists show the same song");

            right.CoverMusic = green;
            await UntilGridCoverColorAsync(() => second, 20, 210, 30, "second cover repainted green");
            await UntilGridCoverColorAsync(() => first, 220, 40, 30, "first cover remains blue");
            page.ViewModel.SetListView(!list);
            await Until(() => first.Source is null && second.Source is null, "retired templates return their covers");
        }
        left.CoverMusic = previousLeft;
        right.CoverMusic = previousRight;
        await Until(() => HasCover(CoverImage(page.TestGrid, right), 3), "original cover restored after layout changes");
        var gridRoot = Template(page.TestGrid, right)!;
        var rowRoot = Template(page.TestList, right)!;
        var name = right.Name;
        for (int turn = 0; turn < 6; turn++)
        {
            bool list = turn % 2 == 0;
            var hidden = list ? gridRoot : rowRoot;
            var visible = list ? rowRoot : gridRoot;
            ListViewBase view = list ? page.TestList : page.TestGrid;
            page.ViewModel.SetListView(list);
            await Until(() => ReferenceEquals(Template(view, right), visible) && HasCover(CoverImage(view, right), 3),
                "same-source switching reuses the realized template and restores the cover");
            var oldTitle = (TextBlock)hidden.FindName("TitleText");
            string before = oldTitle.Text;
            right.Name = turn == 5 ? name : $"Rebind {turn}";
            await Until(() => ((TextBlock)visible.FindName("TitleText")).Text == right.Name,
                "reactivated row receives the current name");
            Check(oldTitle.Text == before && FindImage(hidden)?.Source is null,
                "collapsed template ignores model updates and holds no cover");
        }
        File.AppendAllText(_resultPath, "PASS: exclusive same-size covers and six switches reusing inactive templates.\n");
    }

    private static void CheckCoverPoolLimits()
    {
        var page = new Page();
        LibraryCoverScope.SetPlaylistActive(page, true);
        var pool = LibraryCoverScope.Find(page)!;
        var other = new Page();
        LibraryCoverScope.SetPlaylistActive(other, true);
        var spare = new WriteableBitmap(13, 17);
        pool.ReturnBitmap(spare);
        Check(LibraryCoverScope.Find(other)!.TakeBitmap(13, 17) is null &&
            ReferenceEquals(pool.TakeBitmap(13, 17), spare), "another page cannot borrow an idle buffer");
        LibraryCoverScope.SetPlaylistActive(other, false);

        void CheckCapacity(int side, int expected)
        {
            for (int i = 0; i < 52; i++)
                pool.ReturnBitmap(new WriteableBitmap(side, side));
            Check(pool.TakeBitmap(side, side + 1) is null, "pool rejects mismatched dimensions");
            for (int i = 0; i < expected; i++)
                Check(pool.TakeBitmap(side, side) is not null, "available bitmap was dropped before the limit");
            Check(pool.TakeBitmap(side, side) is null, "playlist bitmap pool exceeds its limit");
        }

        CheckCapacity(240, (8 * 1024 * 1024) / (240 * 240 * 4));
        CheckCapacity(64, 48);
        pool.ReturnBitmap(new WriteableBitmap(513, 1));
        Check(pool.TakeBitmap(513, 1) is null, "oversize covers bypass the pool");
        LibraryCoverScope.SetPlaylistActive(page, false);
    }
}
