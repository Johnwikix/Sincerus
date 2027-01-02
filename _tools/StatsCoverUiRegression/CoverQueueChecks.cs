using CommunityToolkit.WinUI;
using AnimatedWin2dControls.Impressionist;
using Microsoft.Extensions.DependencyInjection;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.Xaml.Interactivity;
using Windows.Graphics.Imaging;
using WinUIMusicPlayer.Behaviors;
using WinUIMusicPlayer.Helper;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Utils;

namespace WinUIMusicPlayer;

public sealed partial class App
{
    private static Music QueuedCover(int id, string hash = "") =>
        new() { Id = id, SourceId = 1, Path = $"fixture-{id}", ImageHash = hash };

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static async Task<bool> Canceled(Task task)
    {
        try { await task.WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (OperationCanceledException) { return true; }
        return false;
    }

    private static async Task<byte[]> MakeArtwork(int width, int height, byte green)
    {
        using var stream = new MemoryStream();
        using var randomAccess = stream.AsRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, randomAccess);
        var pixels = new byte[width * height * 4];
        for (int i = 0; i < pixels.Length; i += 4)
        {
            pixels[i + 1] = green;
            pixels[i + 3] = 255;
        }
        pixels[7] = 0;
        pixels[5] = 0;
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, (uint)width, (uint)height, 96, 96, pixels);
        await encoder.FlushAsync();
        return stream.ToArray();
    }

    private async Task CheckQueueLifecycleAsync(ContentControl frame)
    {
        var png = await MakeArtwork(150, 150, 128);
        var otherPng = await MakeArtwork(150, 150, 64);
        string oldRoot = AppSettings.MusicCoverCache;
        AppSettings.MusicCoverCache = Path.Combine(oldRoot, Guid.NewGuid().ToString("N"));
        try
        {
            await CheckQueueCancellationAndVersionAsync(png, otherPng);
            await CheckQueueDimensionsAsync();
            await CheckArtistPortraitAsync(png);
            await CheckArtistScrollAsync(frame, otherPng);
            await CheckArtistReuseAsync(png, otherPng);
            await CheckPixelReuseAsync();
            await CheckQueueFullAsync(png);
            await CheckQueueCacheDuringStalledReadsAsync(png);
            await CheckWatchedThumbnailsAsync(png);
            await CheckQueueForegroundAsync(png);
            await CheckLegacyThumbnailAsync();
            await CheckArbitraryLegacyThumbnailAsync();
            await CheckOversizedLegacyThumbnailAsync();
            await CheckTransientQueueFailureAsync(png);
            await CheckVisibleCoversAsync(frame, new ListView(), png, otherPng);
            await CheckVisibleCoversAsync(frame, new GridView(), png, otherPng);
            await CheckNestedScrollViewItemsRepeaterAsync(frame, png);
            await CheckFixedArtworkAsync(frame, png);
            await CheckWindowResizeRetryAfterFailureAsync(frame, png);
            await CheckOnlineCoverRetryAsync(frame, png);
            await CheckOnlineThumbnailCacheAsync(png, otherPng);
            await CheckViewportTargetedHostNotifyAsync(frame);
            await CheckDiscoverBitmapPoolAsync();
            await CheckQueueAllocationAsync(png);
            await CheckQueueShutdownAsync(png);
        }
        finally
        {
            ToolUtils.TestRead = null;
            AppSettings.MusicCoverCache = oldRoot;
        }
    }

    private async Task CheckWatchedThumbnailsAsync(byte[] png)
    {
        string root = Directory.CreateDirectory(Path.Combine(AppSettings.MusicCoverCache, "album")).FullName;
        var music = new Music { Id = 9150, Path = Path.Combine(root, "track.mp3"), ImageHash = "watch-fixture" };
        File.WriteAllText(music.Path, "track");
        File.SetLastWriteTimeUtc(music.Path, DateTime.UtcNow.AddMinutes(1));
        int reads = 0;
        ToolUtils.TestRead = (request, _) =>
        {
            Interlocked.Increment(ref reads);
            return Task.FromResult<CoverData?>(new CoverData(png, request));
        };
        LocalCoverSource.BeginWatch(root, trustExisting: true);
        try
        {
            Check(await CoverLoadQueue.EnqueueAsync(music, default) is WriteableBitmap && reads == 1,
                "initial local read produced a thumbnail");
            // This legacy row has no audio stamp. A source probe would reject the older BMP.
            CoverLoadQueue.ClearMemoryCache();
            Check(await CoverLoadQueue.EnqueueAsync(music, default) is WriteableBitmap && reads == 1,
                "a watched disk thumbnail skipped the audio timestamp probe");
            File.Delete(CoverLoadQueue.GetThumbCachePath(music.ImageHash, 150));
            Check(await CoverLoadQueue.EnqueueAsync(music, default) is WriteableBitmap && reads == 1,
                "a watched memory hit required neither the thumbnail file nor the source");
            LocalCoverSource.InvalidatePath(music.Path);
            Check(await CoverLoadQueue.EnqueueAsync(music, default) is WriteableBitmap && reads == 2,
                "an audio notification stopped reuse of stale pixels");
        }
        finally { LocalCoverSource.EndWatch(root); }
    }

    private sealed class ScrollPortraits(ArtistImage cached) : IArtistImageSource
    {
        internal readonly TaskCompletionSource<ArtistImage?> Late = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal CancellationToken Pending;
        internal int Lookups;
        public event Action<string?, string?>? Changed;
        public bool CanLoad(string name) => true;
        internal bool HasSubscribers => Changed is not null;
        public ValueTask<ArtistImage?> LookupAsync(string name, CancellationToken token)
        {
            Lookups++;
            return ValueTask.FromResult(name == "second" ? cached : null);
        }
        public Task<ArtistImage?> RefreshAsync(string name, string title, string album, ArtistImage? previous, CancellationToken token)
        {
            Pending = token;
            return Late.Task;
        }
    }

    private async Task CheckArtistScrollAsync(ContentControl frame, byte[] png)
    {
        string hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(png));
        string path = Path.Combine(AppSettings.MusicCoverCache, "Cache", "Artists", hash + ".bin");
        await PlaybackCoverCache.StoreAsync(path, png, default);
        var cached = new ArtistImage(path, hash, DateTime.UtcNow.AddDays(1));
        var portraits = new ScrollPortraits(cached);
        var duet = QueuedCover(2053);
        VisibleCoverLoader.ArtistImages = portraits;
        try
        {
            var stack = new StackPanel { Spacing = 1024 };
            var first = Add("first");
            var second = Add("second");
            var viewer = new ScrollViewer { Height = 180, Content = stack };
            frame.Content = viewer;
            await Until(() => portraits.Pending.CanBeCanceled && viewer.ScrollableHeight > 1000, "visible artist request");
            Check(portraits.Lookups == 1 && second.Source is null, "offscreen duet partner never queried");
            viewer.ChangeView(null, viewer.ScrollableHeight, null, true);
            await Until(() => portraits.Pending.IsCancellationRequested && second.Source is WriteableBitmap bitmap &&
                ReadGreen(bitmap) == 64, "artist scroll cancellation and second portrait");
            portraits.Late.SetResult(cached);
            await Task.Delay(100);
            Check(first.Source is null && duet.ImageHash.Length == 0, "late offscreen portrait cannot change the duet or reattach");
            var bitmapRef = CaptureSource(second);
            frame.Content = null;
            await Until(() => second.Source is null && !portraits.HasSubscribers, "artist unsubscribe on detach");
            await AssertCollectedAsync(bitmapRef, "artist portrait detach");

            Image Add(string name)
            {
                var image = new Image();
                Interaction.GetBehaviors(image).Add(new AlbumCoverBehavior { Music = duet, ArtistName = name });
                stack.Children.Add(new Border { Child = image, Width = 100, Height = 100 });
                return image;
            }
        }
        finally
        {
            portraits.Late.TrySetResult(null);
            VisibleCoverLoader.ArtistImages = null;
            frame.Content = null;
        }
    }

    private async Task CheckPixelReuseAsync()
    {
        const int size = 240;
        var pixels = new byte[size * size * 4];
        var requests = new CoverRequest[52];
        for (int i = 0; i < requests.Length; i++)
        {
            var hash = $"buffer-fixture-{i}";
            requests[i] = CoverRequest.Capture(QueuedCover(2100 + i, hash));
            for (int j = 0; j < pixels.Length; j += 4)
            {
                pixels[j + 1] = (byte)(i + 1);
                pixels[j + 3] = 255;
            }
            await CoverThumbnail.WriteAsync(CoverLoadQueue.GetThumbCachePath(hash, size),
                new(size, size, pixels), static (src, dst) => File.Move(src, dst, true), default);
        }
        var path = CoverLoadQueue.GetThumbCachePath(requests[0].ImageHash, size);
        var reused = await CoverThumbnail.TryReadAsync(path, size, default, _ => pixels);
        Check(ReferenceEquals(reused?.Bytes, pixels) && pixels[1] == 1 && pixels[^3] == 1,
            "disk reader fills the exact-size buffer through the final pixel");
        var wrong = await CoverThumbnail.TryReadAsync(path, size, default, _ => new byte[1]);
        Check(wrong?.Bytes.Length == pixels.Length, "disk reader rejects wrong-sized buffers");

        async Task<WriteableBitmap> ReadAsync(CoverRequest request)
        {
            var result = await CoverLoadQueue.EnqueueVisibleAsync(request, MainWindow.DispatcherQueue,
                default, size, false, false, thumbnailOnly: true);
            return (WriteableBitmap)result.Source!;
        }

        // Exceed the 8 MiB budget, then mix coalesced reads with evictions.
        var first = await ReadAsync(requests[0]);
        for (int i = 1; i < requests.Length; i++)
            Check(ReadGreen(await ReadAsync(requests[i])) == i + 1, "recycled thumbnail has its own pixels");
        var copies = await Task.WhenAll(Enumerable.Range(0, requests.Length * 2)
            .Select(i => ReadAsync(requests[i / 2])));
        Check(ReadGreen(first) == 1 && copies.Select((copy, i) => ReadGreen(copy) == i / 2 + 1).All(ok => ok),
            "eviction does not overwrite a visible or coalesced thumbnail");
    }

    private async Task CheckArtistReuseAsync(byte[] png, byte[] other)
    {
        var page = new Page();
        LibraryCoverScope.SetActive(page, true);
        var scope = LibraryCoverScope.Find(page)!;
        try
        {
            async Task<WriteableBitmap> Load(byte[] bytes)
            {
                var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
                var path = Path.Combine(AppSettings.MusicCoverCache, "Cache", "Artists", hash + ".bin");
                await PlaybackCoverCache.StoreAsync(path, bytes, default);
                var version = CoverRequest.Capture(QueuedCover(2054)).ForArtist(path, hash);
                var result = await CoverLoadQueue.EnqueueVisibleAsync(version, MainWindow.DispatcherQueue, default,
                    150, false, false, foreground: true, bitmapPool: scope);
                return (WriteableBitmap)result.Source!;
            }

            var first = await Load(png);
            var visible = await Load(png);
            scope.ReturnBitmap(first);
            var second = await Load(other);
            Check(ReferenceEquals(first, second) && ReadGreen(second) == 64 && ReadGreen(visible) == 128,
                "only detached buffers can be reused and all pixels must be replaced");
            scope.ReturnBitmap(second);
            Check(scope.TakeBitmap(160, 160) is null, "wrong bitmap dimensions");
            var otherSize = new WriteableBitmap(152, 111);
            scope.ReturnBitmap(otherSize);
            Check(ReferenceEquals(scope.TakeBitmap(second.PixelWidth, second.PixelHeight), second) &&
                ReferenceEquals(scope.TakeBitmap(152, 111), otherSize),
                "a miss or a differently sized reuse must not discard other detached bitmaps");
            scope.ReturnBitmap(visible);
            LibraryCoverScope.SetActive(page, false);
            LibraryCoverScope.SetActive(page, true);
            Check(scope.TakeBitmap(150, 150) is null, "spare bitmap survived navigation");
            scope.ReturnBitmap(new WriteableBitmap(257, 257));
            Check(scope.TakeBitmap(257, 257) is null, "oversize bitmap retained");
        }
        finally { LibraryCoverScope.SetActive(page, false); }
    }

    private async Task CheckArtistPortraitAsync(byte[] png)
    {
        string hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(png));
        string path = Path.Combine(AppSettings.MusicCoverCache, "Cache", "Artists", hash + ".bin");
        var music = QueuedCover(2052, "duet-album");
        var version = CoverRequest.Capture(music);
        var portrait = version.ForArtist(path, hash);
        var queue = MainWindow.DispatcherQueue;
        int reads = 0;
        ToolUtils.TestRead = (request, _) =>
        {
            Interlocked.Increment(ref reads);
            return Task.FromResult<CoverData?>(null);
        };
        var placeholder = await CoverLoadQueue.EnqueueVisibleAsync(version, queue, default, 150, false, false, thumbnailOnly: true);
        Check(placeholder.Source is null && reads == 0, "portrait preview does not trigger a WebDAV album lookup");
        await PlaybackCoverCache.StoreAsync(path, png, default);
        var initial = await CoverLoadQueue.EnqueueVisibleAsync(portrait, queue, default, 150, false, false);
        File.Delete(path);
        var hot = await CoverLoadQueue.EnqueueVisibleAsync(portrait, queue, default, 150, false, false);
        CoverLoadQueue.ClearMemoryCache();
        var offline = await CoverLoadQueue.EnqueueVisibleAsync(portrait, queue, default, 150, false, false);
        Check(initial.Source is WriteableBitmap && hot.Source is WriteableBitmap && offline.Source is WriteableBitmap &&
            !ReferenceEquals(hot.Source, initial.Source) && music.ImageHash == "duet-album" && reads == 0,
            "artist WIC decode, warm pixels and offline thumbnail reuse never read or update the representative song");
    }

    private async Task CheckQueueDimensionsAsync()
    {
        var tiny = await MakeArtwork(2, 1, 128);
        var portrait = await MakeArtwork(120, 600, 128);
        ToolUtils.TestRead = (request, _) => Task.FromResult<CoverData?>(
            new CoverData(request.Id == 2050 ? tiny : portrait, request));
        var small = await CoverLoadQueue.EnqueueArtworkAsync(QueuedCover(2050), default, CoverLoadQueue.CoverSize);
        var tall = await CoverLoadQueue.EnqueueArtworkAsync(QueuedCover(2051), default, CoverLoadQueue.CoverSize);
        Check(small is { Source: WriteableBitmap, PixelWidth: 2, PixelHeight: 1 } &&
            tall is { Source: WriteableBitmap, PixelWidth: 30, PixelHeight: 150 },
            "WIC preserves small originals and bounds portraits by their longest edge");
        Check(CoverLoadQueue.GetPhysicalSize(158, 158, 2, 150) == 320 &&
            CoverLoadQueue.GetPhysicalSize(52, 52, 1.25, 24) == 80 &&
            CoverLoadQueue.GetPhysicalSize(52, 52, 1.5, 24) == 80 &&
            CoverLoadQueue.GetPhysicalSize(52, 52, 1, 200) == 200 &&
            CoverLoadQueue.GetPhysicalSize(52, 52, 1, 0) == 1280,
            "physical pixel selection accounts for DPI, configured quality and the original-size budget");
    }

    private async Task CheckQueueCancellationAndVersionAsync(byte[] png, byte[] otherPng)
    {
        var music = QueuedCover(2000);
        var started = Signal();
        var release = Signal();
        var canceledWork = Signal();
        int reads = 0;
        ToolUtils.TestRead = async (request, token) =>
        {
            if (Interlocked.Increment(ref reads) == 1)
            {
                using var registration = token.Register(() => canceledWork.TrySetResult());
                started.TrySetResult();
                await release.Task;
            }
            return new CoverData(png, request);
        };
        using var firstCancellation = new CancellationTokenSource();
        using var secondCancellation = new CancellationTokenSource();
        var first = CoverLoadQueue.EnqueueAsync(music, firstCancellation.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var second = CoverLoadQueue.EnqueueAsync(music, secondCancellation.Token);
        firstCancellation.Cancel();
        Check(await Canceled(first) && !canceledWork.Task.IsCompleted && reads == 1,
            "canceling one shared waiter leaves the other waiting on the same read");
        secondCancellation.Cancel();
        Check(await Canceled(second), "the last waiter can leave independently");
        await canceledWork.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var rejoined = CoverLoadQueue.EnqueueAsync(music, default);
        release.SetResult();
        Check(await rejoined.WaitAsync(TimeSpan.FromSeconds(5)) is WriteableBitmap && reads == 2,
            "a waiter can rejoin while the retired request is still unwinding");

        music.ImageHash = "stale-fixture";
        started = Signal();
        release = Signal();
        ToolUtils.TestRead = async (request, _) =>
        {
            if (request.ImageHash != "stale-fixture") return new CoverData(otherPng, request);
            started.TrySetResult();
            await release.Task;
            return new CoverData(png, request);
        };
        var obsolete = CoverLoadQueue.EnqueueAsync(music, default);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        music.ImageHash = "current-fixture";
        release.SetResult();
        Check(await obsolete is null && !File.Exists(CoverLoadQueue.GetThumbCachePath("stale-fixture", 150)) &&
            !File.Exists(CoverLoadQueue.GetThumbCachePath("current-fixture", 150)),
            "bytes from an obsolete cover cannot publish an image or a thumbnail");
        var changed = (WriteableBitmap?)await CoverLoadQueue.EnqueueAsync(music, default);
        Check(changed is not null && ReadGreen(changed) == 64, "the replacement hash publishes its own pixels");

        var unidentified = QueuedCover(2001);
        ToolUtils.TestRead = async (request, _) =>
        {
            var accepted = await MainWindow.DispatcherQueue.EnqueueAsync(() =>
            {
                unidentified.ImageHash = "discovered-fixture";
                return CoverRequest.Capture(unidentified);
            });
            return new CoverData(png, accepted);
        };
        var discovered = (WriteableBitmap?)await CoverLoadQueue.EnqueueAsync(unidentified, default);
        Check(discovered is not null && ReadGreen(discovered) == 128 &&
            File.Exists(CoverLoadQueue.GetThumbCachePath("discovered-fixture", 150)),
            "the reader can explicitly resolve an empty hash to the current first version");
    }

    private async Task CheckQueueFullAsync(byte[] png)
    {
        var started = Signal();
        var release = Signal();
        var order = new ConcurrentQueue<int>();
        ToolUtils.TestRead = async (request, token) =>
        {
            order.Enqueue(request.Id);
            if (request.Id == 3000)
            {
                started.TrySetResult();
                await release.Task.WaitAsync(token);
            }
            return new CoverData(png, request);
        };
        var blocker = CoverLoadQueue.EnqueueAsync(QueuedCover(3000), default);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var background = Enumerable.Range(3100, 90).Select(id => CoverLoadQueue.EnqueueAsync(QueuedCover(id), default)).ToArray();
        var visible = Enumerable.Range(3300, 14).Select(id => CoverLoadQueue.EnqueueAsync(QueuedCover(id), default, true)).ToArray();
        release.SetResult();
        var results = await Task.WhenAll(background.Concat(visible).Append(blocker)).WaitAsync(TimeSpan.FromSeconds(15));
        int[] startedOrder = order.ToArray();
        Check(startedOrder.Skip(1).Take(4).All(id => id >= 3300) && startedOrder[5] < 3300,
            "a full lane admits newly visible covers and services background work after a foreground burst");
        Check(results.All(result => result is WriteableBitmap) && order.Count == results.Length,
            "full-queue backpressure eventually serves every visible and background request exactly once");
    }

    private async Task CheckVisibleCoversAsync(ContentControl frame, ListViewBase list, byte[] png, byte[] replacement)
    {
        var tracks = Enumerable.Range(list is GridView ? 5000 : 4000, 250).Select(id => QueuedCover(id)).ToArray();
        var first = tracks[0];
        if (list is ListView) first.SourceId = 0;
        var reads = new ConcurrentDictionary<int, int>();
        ToolUtils.TestRead = async (request, _) =>
        {
            reads.AddOrUpdate(request.Id, 1, (_, count) => count + 1);
            if (request.ImageHash.StartsWith("return-", StringComparison.Ordinal))
                return new CoverData(replacement, request);
            if (request.Music != first || request.IsRemote || request.ImageHash.Length != 0)
                return new CoverData(png, request);
            var accepted = await MainWindow.DispatcherQueue.EnqueueAsync(() =>
            {
                first.CoverAudioWriteTicks = 42;
                first.CoverSourceStamp = "first-revision";
                first.ImageHash = "first-origin";
                return CoverRequest.Capture(first);
            });
            return new CoverData(png, accepted);
        };
        list.Height = 250;
        list.ItemTemplate = (DataTemplate)XamlReader.Load("""
            <DataTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                          xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
              <Grid Width="100" Height="72">
                <Image x:Name="Artwork" HorizontalAlignment="Center" VerticalAlignment="Center" />
              </Grid>
            </DataTemplate>
            """);
        list.ContainerContentChanging += PopulateArtwork;
        list.ItemsSource = tracks;
        frame.Content = list;
        var last = tracks[^1];
        await Until(() => reads.ContainsKey(first.Id), $"{list.GetType().Name} first visible cover");
        await Until(() => ArtworkFor(list, first)?.Source is WriteableBitmap,
            $"{list.GetType().Name} published first visible cover");
        var oldImage = ArtworkFor(list, first)!;
        var oldBitmapRef = CaptureSource(oldImage);
        Check(!reads.ContainsKey(last.Id), $"{list.GetType().Name} ignores rows before they enter the viewport");
        Check(reads[first.Id] == 1, $"{list.GetType().Name} displays the initial resolved version without another wait");
        list.ScrollIntoView(last, ScrollIntoViewAlignment.Leading);
        await Until(() => reads.ContainsKey(last.Id), $"{list.GetType().Name} scrolled cover");
        await Until(() => !IsStillShowing(oldImage, oldBitmapRef), $"{list.GetType().Name} releases scrolled-away artwork");
        await AssertCollectedAsync(oldBitmapRef, $"{list.GetType().Name} scroll-out");
        int oldReads = reads[first.Id];
        await Task.Run(() =>
        {
            first.ImageHash = $"return-{first.Id}";
            first.CoverSourceStamp = "updated";
        });
        await Task.Delay(75);
        Check(reads[first.Id] == oldReads && reads.Count < tracks.Length / 2,
            $"{list.GetType().Name} stops watching cover changes outside its viewport");
        list.ScrollIntoView(first, ScrollIntoViewAlignment.Leading);
        await Until(() => reads[first.Id] > oldReads &&
            ArtworkFor(list, first)?.Source is WriteableBitmap current && ReadGreen(current) == 64,
            $"{list.GetType().Name} reclaimed cover shows replacement pixels");
        var reclaimedSourceRef = CaptureSource(ArtworkFor(list, first)!);
        int previous = reads[first.Id];
        await Task.Run(() =>
        {
            first.ImageHash = $"edited-{first.Id}";
            first.CoverSourceStamp = "edited again";
        });
        await Until(() => reads[first.Id] > previous &&
            ArtworkFor(list, first)?.Source is WriteableBitmap current &&
            ReadGreen(current) == 128 &&
            !ReferenceEquals(current, reclaimedSourceRef.Target),
            $"{list.GetType().Name} in-place cover update shows current pixels");
        await AssertCollectedAsync(reclaimedSourceRef, $"{list.GetType().Name} in-place replacement");
        await Task.Delay(75);
        Check(reads[first.Id] == previous + 1, $"{list.GetType().Name} coalesces in-place updates in a reused container");

        var beforeCollapseRef = CaptureSource(ArtworkFor(list, first)!);
        await Task.Delay(600);
        list.Visibility = Visibility.Collapsed;
        await Until(() => ArtworkFor(list, first)?.Source is null,
            $"{list.GetType().Name} clears visible artwork when collapsed");
        await AssertCollectedAsync(beforeCollapseRef, $"{list.GetType().Name} collapse");
        list.Visibility = Visibility.Visible;
        await Until(() => ArtworkFor(list, first)?.Source is WriteableBitmap current && ReadGreen(current) == 128,
            $"{list.GetType().Name} reloads artwork when restored without scrolling");

        var beforeDetachRef = CaptureSource(ArtworkFor(list, first)!);
        frame.Content = null;
        await Until(() => !list.IsLoaded, $"{list.GetType().Name} unloaded");
        await AssertCollectedAsync(beforeDetachRef, $"{list.GetType().Name} detach");
        list.ContainerContentChanging -= PopulateArtwork;
    }

    private async Task CheckNestedScrollViewItemsRepeaterAsync(ContentControl frame, byte[] png)
    {
        var tracks = Enumerable.Range(5500, 12).Select(id => QueuedCover(id)).ToArray();
        ToolUtils.TestRead = (request, _) => Task.FromResult<CoverData?>(new CoverData(png, request));
        var repeater = new ItemsRepeater
        {
            ItemsSource = tracks,
            Layout = new StackLayout { Orientation = Orientation.Horizontal },
            ItemTemplate = (DataTemplate)XamlReader.Load("""
                <DataTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                              xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
                  <Grid Width="100" Height="72">
                    <Image x:Name="Artwork" HorizontalAlignment="Center" VerticalAlignment="Center" />
                  </Grid>
                </DataTemplate>
                """)
        };
        Windows.Foundation.TypedEventHandler<ItemsRepeater, ItemsRepeaterElementPreparedEventArgs> onPrepared = (_, args) =>
        {
            if (args.Element is FrameworkElement root && root.FindName("Artwork") is Image image)
            {
                var behaviors = Interaction.GetBehaviors(image);
                if (behaviors.Count == 0) behaviors.Add(new AlbumCoverBehavior());
                ((AlbumCoverBehavior)behaviors[0]).Music = tracks[args.Index];
            }
        };
        Windows.Foundation.TypedEventHandler<ItemsRepeater, ItemsRepeaterElementClearingEventArgs> onClearing = (_, args) =>
        {
            if (args.Element is FrameworkElement root && root.FindName("Artwork") is Image image &&
                Interaction.GetBehaviors(image).OfType<AlbumCoverBehavior>().FirstOrDefault() is { } behavior)
            {
                behavior.Music = null;
            }
        };
        repeater.ElementPrepared += onPrepared;
        repeater.ElementClearing += onClearing;
        try
        {
            var innerScroll = new ScrollView { Width = 240, Height = 90, Content = repeater };
            var outerScroll = new ScrollViewer { Width = 300, Height = 160, Content = innerScroll };
            frame.Content = outerScroll;
            await Until(() => repeater.TryGetElement(0) is FrameworkElement item &&
                item.FindName("Artwork") is Image { Source: WriteableBitmap bitmap } && ReadGreen(bitmap) == 128,
                "nested ScrollView/ItemsRepeater loads visible artwork");
            var firstImage = (Image)((FrameworkElement)repeater.TryGetElement(0)!).FindName("Artwork");
            var loadedSourceRef = CaptureSource(firstImage);
            await Task.Delay(600);
            outerScroll.Visibility = Visibility.Collapsed;
            await Until(() => firstImage.Source is null, "nested ScrollView/ItemsRepeater clears artwork on ancestor collapse");
            await AssertCollectedAsync(loadedSourceRef, "nested ScrollView/ItemsRepeater collapse");
            outerScroll.Visibility = Visibility.Visible;
            await Until(() => firstImage.Source is WriteableBitmap bitmap && ReadGreen(bitmap) == 128,
                "nested ScrollView/ItemsRepeater restores artwork without scrolling");
            var restoredSourceRef = CaptureSource(firstImage);
            frame.Content = null;
            await Until(() => !outerScroll.IsLoaded, "nested ScrollView/ItemsRepeater detached");
            await AssertCollectedAsync(restoredSourceRef, "nested ScrollView/ItemsRepeater detach");
            Check(true, "nested ScrollView/ItemsRepeater clears, releases, and restores artwork across ancestor visibility changes");
        }
        finally
        {
            repeater.ElementPrepared -= onPrepared;
            repeater.ElementClearing -= onClearing;
        }
    }

    private static WeakReference CaptureSource(Image image) => new(image.Source!);

    private static bool IsStillShowing(Image image, WeakReference previous) =>
        previous.Target is { } target && ReferenceEquals(image.Source, target);

    private async Task AssertCollectedAsync(WeakReference reference, string label)
    {
        for (int attempt = 0; attempt < 20 && reference.IsAlive; attempt++)
        {
            await Task.Delay(50);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }
        Check(!reference.IsAlive, $"{label} retired WriteableBitmap was collected");
    }

    private static Image? ArtworkFor(ListViewBase list, Music music) =>
        list.ContainerFromItem(music) is SelectorItem { ContentTemplateRoot: FrameworkElement root }
            ? root.FindName("Artwork") as Image
            : null;

    private static void PopulateArtwork(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.ItemContainer.ContentTemplateRoot is FrameworkElement root && root.FindName("Artwork") is Image image)
        {
            var behaviors = Interaction.GetBehaviors(image);
            if (behaviors.Count == 0) behaviors.Add(new AlbumCoverBehavior());
            ((AlbumCoverBehavior)behaviors[0]).Music = args.InRecycleQueue ? null : args.Item as Music;
        }
        else if (!args.InRecycleQueue && args.Phase < 3) args.RegisterUpdateCallback(PopulateArtwork);
    }

    private async Task CheckFixedArtworkAsync(ContentControl frame, byte[] png)
    {
        var host = new Grid();
        frame.Content = host;
        await Until(() => host.IsLoaded, "fixed cover host loaded");
        var artwork = new Grid
        {
            Width = 96,
            Height = 96,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top
        };
        var image = new Image
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        artwork.Children.Add(image);
        var behavior = new AlbumCoverBehavior { Music = QueuedCover(6200), Prioritize = true };
        Interaction.GetBehaviors(image).Add(behavior);
        ToolUtils.TestRead = (request, _) => Task.FromResult<CoverData?>(new CoverData(png, request));
        host.Children.Add(artwork);
        await Until(() => image.Source is WriteableBitmap bitmap && ReadGreen(bitmap) == 128,
            "visible fixed cover without a scroll presenter");
        await Task.Delay(600);
        host.Visibility = Visibility.Collapsed;
        await Until(() => image.Source is null, "fixed cover clears when ancestor collapses");
        host.Visibility = Visibility.Visible;
        await Until(() => image.Source is WriteableBitmap, "fixed cover restores when ancestor becomes visible");
        host.Children.Remove(artwork);
        await Until(() => !artwork.IsLoaded && image.Source is null, "fixed cover releases the source after unload");
        Check(true, "a displayed fixed priority cover starts and releases artwork outside a scrolling template");

        var scrollContent = new Grid { Height = 480 };
        var scroll = new ScrollViewer
        {
            Width = 140,
            Height = 100,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Content = scrollContent
        };
        int reads = 0;
        ToolUtils.TestRead = (request, _) =>
        {
            Interlocked.Increment(ref reads);
            return Task.FromResult<CoverData?>(new CoverData(png, request));
        };
        artwork.Margin = new Thickness(0, 160, 0, 0);
        behavior.Music = QueuedCover(6201);
        scrollContent.Children.Add(artwork);
        host.Children.Add(scroll);
        await Until(() => artwork.IsLoaded && scroll.ExtentHeight > 400, "reparented cover entered the scrolling layout");
        await Task.Delay(250);
        Check(image.Source is null && Volatile.Read(ref reads) == 0,
            "a previously fixed cover stays inactive outside its new scrolling viewport");
        scroll.ChangeView(null, 160, null, true);
        await Until(() => image.Source is WriteableBitmap && Volatile.Read(ref reads) == 1,
            "reparented cover loads when scrolled into view");
        scroll.ChangeView(null, 0, null, true);
        await Until(() => image.Source is null, "reparented cover releases artwork after scrolling out");
        scrollContent.Children.Remove(artwork);
        await Until(() => !artwork.IsLoaded, "scrolling cover detached before returning to the fixed host");
        artwork.Margin = default;
        host.Children.Add(artwork);
        await Until(() => image.Source is WriteableBitmap, "same cover loads after returning to the fixed host");
        Check(true, "reparenting switches between the fixed and scrolling visibility rules");
        frame.Content = null;
    }

    private async Task CheckWindowResizeRetryAfterFailureAsync(ContentControl frame, byte[] png)
    {
        var originalSize = MainWindow.AppWindow.ClientSize;
        var host = new Grid
        {
            Width = 96,
            Height = 96,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top
        };
        var image = new Image
        {
            Width = 96,
            Height = 96,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        var behavior = new AlbumCoverBehavior();
        Interaction.GetBehaviors(image).Add(behavior);
        host.Children.Add(image);

        int reads = 0;
        ToolUtils.TestRead = (request, _) =>
        {
            if (Interlocked.Increment(ref reads) == 1)
                throw new IOException("transient initial cover failure");
            return Task.FromResult<CoverData?>(new CoverData(png, request));
        };

        try
        {
            frame.Content = host;
            await Until(() => host.IsLoaded && host.ActualWidth > 0, "resize retry host loaded");
            behavior.Music = QueuedCover(6250);
            await Until(() => Volatile.Read(ref reads) == 1, "initial cover read attempted");
            await Task.Delay(550);
            Check(Volatile.Read(ref reads) == 1 && image.Source is null,
                "failed initial cover stays blank past the 400 ms settle window");

            MainWindow.AppWindow.ResizeClient(new(originalSize.Width + 60, originalSize.Height + 40));
            await Until(() => Volatile.Read(ref reads) == 2 && image.Source is WriteableBitmap bitmap && ReadGreen(bitmap) == 128,
                "visible cover retries a transient initial failure when the window resizes");

            MainWindow.AppWindow.ResizeClient(originalSize);
            await Task.Delay(150);
            Check(Volatile.Read(ref reads) == 2,
                "already loaded visible cover does not reread on a subsequent window resize");

            int permanentReads = 0;
            ToolUtils.TestRead = (_, _) =>
            {
                Interlocked.Increment(ref permanentReads);
                throw new IOException("persistent cover failure");
            };
            behavior.Music = QueuedCover(6251);
            await Until(() => Volatile.Read(ref permanentReads) == 1, "persistent failure initial attempt");
            await Task.Delay(550);
            Check(Volatile.Read(ref permanentReads) == 1,
                "persistent failure does not auto-retry during internal settle ticks");

            MainWindow.AppWindow.ResizeClient(new(originalSize.Width + 60, originalSize.Height + 40));
            await Until(() => Volatile.Read(ref permanentReads) >= 2,
                "persistent failure retries once when the window resizes");
            await Task.Delay(100);
            int afterResize = Volatile.Read(ref permanentReads);
            await Task.Delay(550);
            Check(Volatile.Read(ref permanentReads) == afterResize,
                "post-resize internal settle ticks do not trigger extra retries on a persistent failure");
        }
        finally
        {
            MainWindow.AppWindow.ResizeClient(originalSize);
            frame.Content = null;
            await Until(() => !host.IsLoaded, "resize retry host detached");
        }
    }

    private async Task CheckOnlineCoverRetryAsync(ContentControl frame, byte[] png)
    {
        var image = new Image { Width = 96, Height = 96 };
        var behavior = new AlbumCoverBehavior();
        Interaction.GetBehaviors(image).Add(behavior);
        int reads = 0;
        ToolUtils.TestRead = (request, _) =>
        {
            int index = Interlocked.Increment(ref reads);
            return Task.FromResult<CoverData?>(new CoverData(index == 2 ? png : [], request));
        };
        try
        {
            frame.Content = image;
            behavior.Music = QueuedCover(0, "online-transient");
            await Until(() => image.Source is WriteableBitmap bitmap && ReadGreen(bitmap) == 128,
                "visible online cover recovers after a transient empty read");
            Check(Volatile.Read(ref reads) == 2, "one delayed retry restores the online image");

            behavior.Music = QueuedCover(0, "online-missing");
            await Until(() => Volatile.Read(ref reads) == 4, "second attempt on persistent online miss");
            await Task.Delay(500);
            Check(Volatile.Read(ref reads) == 4 && image.Source is null, "persistent online miss stops after one retry");

            behavior.Music = QueuedCover(0, "online-recycled");
            await Until(() => Volatile.Read(ref reads) == 5, "first online read before recycling");
            frame.Content = null;
            await Until(() => !image.IsLoaded, "recycled online cover detached");
            await Task.Delay(500);
            Check(Volatile.Read(ref reads) == 5, "recycling cancels a pending online retry");
        }
        finally { frame.Content = null; }
    }

    private async Task CheckOnlineThumbnailCacheAsync(byte[] png, byte[] otherPng)
    {
        var webDav = Services.GetRequiredService<WinUIMusicPlayer.Services.WebDavLibraryService>();
        var local = QueuedCover(7050, "local-kept");
        string keyA = "od2_" + new string('a', 64);
        string keyB = "od2_" + new string('b', 64);
        string keyC = "od2_" + new string('c', 64);
        string keyD = "od2_" + new string('d', 64);
        var online = QueuedCover(0, keyA);
        var allowed = new ConcurrentDictionary<string, string>(StringComparer.Ordinal)
        {
            [keyA] = keyA,
            [keyB] = keyB,
            [keyC] = keyC,
            [keyD] = keyD
        };
        int onlineReads = 0;
        int validations = 0;
        int localReads = 0;
        TaskCompletionSource? readStarted = null;
        TaskCompletionSource? readRelease = null;
        long lastReadRevision = -1;
        ToolUtils.TestRead = (request, _) =>
        {
            Interlocked.Increment(ref localReads);
            return Task.FromResult<CoverData?>(new CoverData(otherPng, request));
        };
        webDav.TestValidateOnlineKey = (request, _) =>
        {
            Interlocked.Increment(ref validations);
            return Task.FromResult<string?>(allowed.TryGetValue(request.ImageHash, out var key) ? key : null);
        };
        webDav.TestOnlineRead = async (request, decodeSize, cacheRoot, cacheRevision, token) =>
        {
            Interlocked.Increment(ref onlineReads);
            Volatile.Write(ref lastReadRevision, cacheRevision);
            readStarted?.TrySetResult();
            if (readRelease is { } gate) await gate.Task.WaitAsync(token);
            if (request.ImageHash == keyD) return new CoverData([], request);
            var decoded = await CoverEncodedData.DecodeAsync(png, decodeSize, token);
            string? resolved = allowed.TryGetValue(request.ImageHash, out var key) ? key : null;
            return new CoverData(png, request) { DecodedPixels = decoded, OnlineCoverKey = resolved };
        };
        try
        {
            Check(await CoverLoadQueue.EnqueueAsync(local, default) is WriteableBitmap localBmp && ReadGreen(localBmp) == 64 && localReads == 1,
                "local cover warmed before online thumbnail checks");

            var first = (WriteableBitmap?)await CoverLoadQueue.EnqueueAsync(online, default);
            string isolatedThumb = WinUIMusicPlayer.Services.WebDav.WebDavCachePaths.OnlineThumbnail(AppSettings.MusicCoverCache, online.ImageHash, 150);
            string localThumb = CoverLoadQueue.GetThumbCachePath(online.ImageHash, 150);
            Check(first is { PixelWidth: 150, PixelHeight: 150 } && ReadGreen(first) == 128 &&
                onlineReads == 1 && File.Exists(isolatedThumb) && !File.Exists(localThumb),
                "online cover publishes an isolated thumbnail under WebDav\\OnlineThumbnails");

            var memHit = (WriteableBitmap?)await CoverLoadQueue.EnqueueAsync(online, default);
            Check(memHit is not null && !ReferenceEquals(memHit, first) && ReadGreen(memHit) == 128 &&
                onlineReads == 1 && validations >= 2,
                "authorized online cover reuses in-memory pixels after re-validating");

            CoverLoadQueue.ClearOnlineMemoryCache();
            File.Delete(CoverLoadQueue.GetThumbCachePath(local.ImageHash, 150));
            Check(await CoverLoadQueue.EnqueueAsync(local, default) is WriteableBitmap && localReads == 1,
                "ClearOnlineMemoryCache preserves local library entries in PixelCache");

            var diskHit = (WriteableBitmap?)await CoverLoadQueue.EnqueueAsync(online, default);
            Check(diskHit is not null && ReadGreen(diskHit) == 128 && onlineReads == 1,
                "after memory clear, authorized online cover loads from isolated disk thumbnail without origin read");

            // In-flight online cover invalidated mid-decode must not be delivered to UI.
            var revoking = QueuedCover(0, keyB);
            readStarted = Signal();
            readRelease = Signal();
            var staleTask = CoverLoadQueue.EnqueueAsync(revoking, default);
            await readStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            allowed[keyB] = "";
            CoverLoadQueue.ClearOnlineMemoryCache();
            readRelease.SetResult();
            Check(await staleTask is null,
                "mid-flight ClearOnlineMemoryCache prevents delivering stale online artwork");
            readStarted = null;
            readRelease = null;

            // Concurrent album detail rows sharing the same online key must reuse warm pixels/thumbnail.
            allowed[keyB] = keyB;
            CoverLoadQueue.ClearOnlineMemoryCache();
            int beforeAlbumReads = Volatile.Read(ref onlineReads);
            readStarted = Signal();
            readRelease = Signal();
            var albumRows = Enumerable.Range(0, 4).Select(i =>
                new Music { Id = 0, SourceId = 1, Path = $"album-track-{i}", ImageHash = keyB }).ToArray();
            var firstAlbumTask = CoverLoadQueue.EnqueueAsync(albumRows[0], default);
            await readStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var siblingAlbumTasks = albumRows.Skip(1).Select(row => CoverLoadQueue.EnqueueAsync(row, default)).ToArray();
            await Task.Delay(40);
            readRelease.SetResult();
            var albumBitmaps = await Task.WhenAll(siblingAlbumTasks.Prepend(firstAlbumTask)).WaitAsync(TimeSpan.FromSeconds(10));
            Check(albumBitmaps.All(bmp => bmp is WriteableBitmap wb && ReadGreen(wb) == 128) &&
                Volatile.Read(ref onlineReads) == beforeAlbumReads + 1,
                $"concurrent rows sharing an online key reused warm pixels/thumbnail (reads={Volatile.Read(ref onlineReads) - beforeAlbumReads})");
            readStarted = null;
            readRelease = null;

            // Cache relocation A -> B -> A must invalidate in-flight publication via CacheRevision.
            string rootA = AppSettings.MusicCoverCache;
            string rootB = Path.Combine(rootA, "reloc-b");
            var relocating = new Music { Id = 0, SourceId = 1, Path = "reloc-track", ImageHash = keyC };
            string relocThumb = WinUIMusicPlayer.Services.WebDav.WebDavCachePaths.OnlineThumbnail(rootA, keyC, 150);
            readStarted = Signal();
            readRelease = Signal();
            var relocTask = CoverLoadQueue.EnqueueAsync(relocating, default);
            await readStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            long startedRev = Volatile.Read(ref lastReadRevision);
            AppSettings.MusicCoverCache = rootB;
            AppSettings.MusicCoverCache = rootA;
            Check(AppSettings.CacheRevision > startedRev, "A -> B -> A relocation increments CacheRevision");
            readRelease.SetResult();
            var relocBitmap = await relocTask;
            Check(relocBitmap is WriteableBitmap && !File.Exists(relocThumb),
                "stale in-flight online read after A -> B -> A relocation does not publish into root A");
            readStarted = null;
            readRelease = null;
            Check(await CoverLoadQueue.EnqueueAsync(relocating, default) is WriteableBitmap && File.Exists(relocThumb),
                "fresh online read after A -> B -> A relocation publishes into root A");

            // Oversized (> 8 MiB) raw online cache file must be rejected by TryReadThumbnailAsync.
            string oversizedRaw = WinUIMusicPlayer.Services.WebDav.WebDavCachePaths.Cover(rootA, keyD);
            Directory.CreateDirectory(Path.GetDirectoryName(oversizedRaw)!);
            using (var stream = File.Create(oversizedRaw))
                stream.SetLength(CoverEncodedData.OnlineCatalogCoverLimit + 1024);
            int beforeOversized = Volatile.Read(ref onlineReads);
            var oversizedResult = await CoverLoadQueue.EnqueueAsync(new Music { Id = 0, SourceId = 1, Path = "oversized", ImageHash = keyD }, default);
            Check(oversizedResult is null && Volatile.Read(ref onlineReads) == beforeOversized + 1,
                "online thumbnail reader skips cached raw files exceeding OnlineCatalogCoverLimit");

            allowed[keyA] = "";
            int readsBeforeRevoke = Volatile.Read(ref onlineReads);
            Check(await CoverLoadQueue.EnqueueAsync(online, default) is null && Volatile.Read(ref onlineReads) == readsBeforeRevoke,
                "revoked online cover rejects both memory and disk thumbnail caches without touching origin");
        }
        finally
        {
            readRelease?.TrySetResult();
            webDav.TestValidateOnlineKey = null;
            webDav.TestOnlineRead = null;
            ToolUtils.TestRead = null;
        }
    }

    private async Task CheckViewportTargetedHostNotifyAsync(ContentControl frame)
    {
        var content = new StackPanel { Height = 600 };
        var scroll = new ScrollViewer { Width = 240, Height = 160, Content = content };
        frame.Content = scroll;
        try
        {
            await Until(() => scroll.IsLoaded && scroll.ActualHeight > 0, "viewport host scroll loaded");
            ScrollContentPresenter? presenter = null;
            var queue = new Queue<DependencyObject>();
            queue.Enqueue(scroll);
            while (queue.Count > 0 && presenter is null)
            {
                var node = queue.Dequeue();
                if (node is ScrollContentPresenter found) { presenter = found; break; }
                for (int i = 0; i < Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(node); i++)
                    queue.Enqueue(Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(node, i));
            }
            Check(presenter is not null, "found ScrollContentPresenter for host notification test");
            var viewport = CoverScrollViewport.Get(presenter!, scroll);
            int firstCalls = 0, secondCalls = 0;
            Action first = () => Interlocked.Increment(ref firstCalls);
            Action second = () => Interlocked.Increment(ref secondCalls);
            try
            {
                viewport.ObserveHost(first, scroll.XamlRoot?.Content);
                content.Children.Add(new Border { Height = 40 });
                await Until(() => Volatile.Read(ref firstCalls) >= 1, "first host listener notified once");
                await Task.Delay(50);
                int settledFirst = Volatile.Read(ref firstCalls);

                viewport.ObserveHost(second, scroll.XamlRoot?.Content);
                content.Children.Add(new Border { Height = 40 });
                await Until(() => Volatile.Read(ref secondCalls) >= 1, "second host listener notified once");
                await Task.Delay(50);
                Check(Volatile.Read(ref firstCalls) == settledFirst && Volatile.Read(ref secondCalls) == 1,
                    $"attaching a sibling cover notifies only the new listener (first={Volatile.Read(ref firstCalls)} vs {settledFirst}, second={Volatile.Read(ref secondCalls)})");

                viewport.Invalidate(includeHostListeners: true);
                await Until(() => Volatile.Read(ref firstCalls) > settledFirst && Volatile.Read(ref secondCalls) >= 2,
                    "explicit host invalidation still broadcasts to every listener");

                int[] batchCalls = new int[64];
                var batchListeners = new Action[batchCalls.Length];
                for (int i = 0; i < batchCalls.Length; i++)
                {
                    int index = i;
                    batchListeners[i] = () => Interlocked.Increment(ref batchCalls[index]);
                }
                int extraCalls = 0;
                Action extra = () => Interlocked.Increment(ref extraCalls);
                try
                {
                    for (int i = 0; i < batchListeners.Length; i++)
                        viewport.ObserveHost(batchListeners[i], scroll.XamlRoot?.Content);
                    content.Children.Add(new Border { Height = 20 });
                    await Until(() => batchCalls.All(c => Volatile.Read(ref c) >= 1), "batch host listeners notified");
                    await Task.Delay(50);
                    int[] settledBatch = batchCalls.ToArray();

                    viewport.ObserveHost(extra, scroll.XamlRoot?.Content);
                    content.Children.Add(new Border { Height = 20 });
                    await Until(() => Volatile.Read(ref extraCalls) == 1, "single post-batch listener notified");
                    await Task.Delay(50);
                    Check(batchCalls.Select((c, i) => c == settledBatch[i]).All(ok => ok) && Volatile.Read(ref extraCalls) == 1,
                        "attaching after a large batch notifies only the new listener");
                }
                finally
                {
                    viewport.ForgetHost(extra);
                    foreach (var listener in batchListeners) viewport.ForgetHost(listener);
                }
            }
            finally
            {
                viewport.ForgetHost(first);
                viewport.ForgetHost(second);
            }
        }
        finally
        {
            frame.Content = null;
        }
    }

    private Task CheckDiscoverBitmapPoolAsync()
    {
        var page = new Page();
        LibraryCoverScope.SetDiscoverActive(page, true);
        var scope = LibraryCoverScope.Find(page)!;
        try
        {
            Check(scope.IsDiscover && scope.IsActive, "SetDiscoverActive marks the page scope as Discover");
            var card = new WriteableBitmap(320, 320);
            var oversize = new WriteableBitmap(513, 513);
            scope.ReturnBitmap(card);
            scope.ReturnBitmap(oversize);
            Check(ReferenceEquals(scope.TakeBitmap(320, 320), card) && scope.TakeBitmap(513, 513) is null,
                "Discover bitmap pool reuses 320px card bitmaps and rejects oversize ones");
            scope.ReturnBitmap(card);
            LibraryCoverScope.SetDiscoverActive(page, false);
            LibraryCoverScope.SetDiscoverActive(page, true);
            Check(scope.TakeBitmap(320, 320) is null, "leaving Discover clears pooled bitmaps");
        }
        finally { LibraryCoverScope.SetDiscoverActive(page, false); }
        return Task.CompletedTask;
    }

    private async Task CheckQueueAllocationAsync(byte[] artwork)
    {
        var music = QueuedCover(7000, "warm-fixture");
        int reads = 0;
        ToolUtils.TestRead = (request, _) =>
        {
            Interlocked.Increment(ref reads);
            return Task.FromResult<CoverData?>(new CoverData(artwork, request));
        };
        var first = (WriteableBitmap?)await CoverLoadQueue.EnqueueAsync(music, default);
        var second = (WriteableBitmap?)await CoverLoadQueue.EnqueueAsync(music, default);
        Check(first is { PixelWidth: 150, PixelHeight: 150 } && second is not null && !ReferenceEquals(first, second) &&
            ReadGreen(second) == 128 && ReadAlpha(second, 1) == 0 && reads == 1,
            "warm requests preserve alpha and own separate WriteableBitmap storage with one encoded read");
        const int samples = 32;
        async Task<long> MeasureAsync(bool evict)
        {
            long before = GC.GetTotalAllocatedBytes(precise: true);
            for (int i = 0; i < samples; i++)
            {
                if (evict) CoverLoadQueue.ClearMemoryCache();
                await CoverLoadQueue.EnqueueAsync(music, default);
            }
            return GC.GetTotalAllocatedBytes(precise: true) - before;
        }
        long warm = await MeasureAsync(false);
        long disk = await MeasureAsync(true);
        Check(disk - warm >= samples * 75_000L && reads == 1,
            $"{samples} requests allocated {warm:N0} B warm and {disk:N0} B from the disk thumbnail");
        using (PlaybackCoverCache.BeginClear())
        {
            CoverLoadQueue.ClearMemoryCache();
            string path = CoverLoadQueue.GetThumbCachePath(music.ImageHash, 150);
            File.Delete(path);
            Check(await CoverLoadQueue.EnqueueAsync(music, default) is WriteableBitmap && !File.Exists(path),
                "a visible cover can display during cache clear without republishing a thumbnail");
        }
        CoverLoadQueue.ClearMemoryCache();
        string oldRoot = AppSettings.MusicCoverCache;
        try
        {
            AppSettings.MusicCoverCache = Path.Combine(oldRoot, "relocated");
            Check(await CoverLoadQueue.EnqueueAsync(music, default) is WriteableBitmap && reads == 3 &&
                File.Exists(CoverLoadQueue.GetThumbCachePath(music.ImageHash, 150)),
                "cache root changes invalidate reusable pixels and publish into the new root");
        }
        finally { AppSettings.MusicCoverCache = oldRoot; }
    }

    private async Task CheckQueueShutdownAsync(byte[] png)
    {
        var webDav = Services.GetRequiredService<WinUIMusicPlayer.Services.WebDavLibraryService>();
        var release = Signal();
        var validationStarted = Signal();
        var validationCanceled = Signal();
        int reads = 0;
        int validationCalls = 0;
        ToolUtils.TestRead = async (request, _) =>
        {
            Interlocked.Increment(ref reads);
            await release.Task;
            return new CoverData(png, request);
        };
        webDav.TestValidateOnlineKey = async (_, token) =>
        {
            Interlocked.Increment(ref validationCalls);
            validationStarted.TrySetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, token);
                return null;
            }
            catch (OperationCanceledException)
            {
                validationCanceled.TrySetResult();
                throw;
            }
        };
        var running = Enumerable.Range(8000, 4).Select(id =>
            CoverLoadQueue.EnqueueAsync(new Music { Id = id, Path = id.ToString() }, default)).ToArray();
        var onlinePending = CoverLoadQueue.EnqueueAsync(
            new Music { Id = 0, SourceId = 1, Path = "shutdown-online", ImageHash = "od2_" + new string('e', 64) }, default);
        try
        {
            await Until(() => Volatile.Read(ref reads) == 4, "all local cover workers in flight");
            await validationStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var queued = CoverLoadQueue.EnqueueAsync(new Music { Id = 8500, Path = "shutdown-pending" }, default);
            var elapsed = Stopwatch.StartNew();
            var shutdown = CoverLoadQueue.ShutdownAsync();
            await Task.Delay(25);
            int validationsBeforePostStop = Volatile.Read(ref validationCalls);
            Check(!shutdown.IsCompleted && await Canceled(queued) &&
                await CoverLoadQueue.EnqueueAsync(QueuedCover(8600), default) is null &&
                await CoverLoadQueue.EnqueueAsync(
                    new Music { Id = 0, SourceId = 1, Path = "after-stop-online", ImageHash = "od2_" + new string('f', 64) }, default) is null &&
                Volatile.Read(ref validationCalls) == validationsBeforePostStop,
                "shutdown keeps the UI responsive, cancels queued work and prevents local or online restart");
            await validationCanceled.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await shutdown.WaitAsync(TimeSpan.FromSeconds(5));
            Check(elapsed.Elapsed < TimeSpan.FromSeconds(5) && reads == 4,
                $"shutdown waited once for four stalled workers and drained online validation ({elapsed.Elapsed.TotalMilliseconds:N0} ms)");
        }
        finally
        {
            release.TrySetResult();
            webDav.TestValidateOnlineKey = null;
        }
        await CoverLoadQueue.ShutdownAsync();
        Check((await Task.WhenAll(running.Select(Canceled))).All(value => value) && await Canceled(onlinePending),
            "shutdown cancels every active local and online waiter");
    }

    private static byte ReadGreen(WriteableBitmap bitmap)
    {
        using var stream = bitmap.PixelBuffer.AsStream();
        stream.Position = 1;
        return (byte)stream.ReadByte();
    }

    private static byte ReadAlpha(WriteableBitmap bitmap, int pixel)
    {
        using var stream = bitmap.PixelBuffer.AsStream();
        stream.Position = pixel * 4 + 3;
        return (byte)stream.ReadByte();
    }
}
