using System.Reflection;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Services.Online;
using WinUIMusicPlayer.Services.RemoteSources;
using WinUIMusicPlayer.Services.WebDav;

internal sealed partial class TestApp
{
    private static Music GalleryMusic(WebDavSource source, int index) =>
        OnlineTrackProjection.ToEphemeralMusic(source,
            new OnDemandItem($"track{index}", "track", "Studio", "", $"image{index}", true));

    private static async Task SeedCoverCacheAsync()
    {
        // Deterministic PNG test patterns with disjoint colors. No network or user media.
        for (int index = 0; index < 16; index++)
        {
            Music row = GalleryMusic(index >= 8 ? SourceB : SourceA, index % 8);
            if (row.ImageHash?.StartsWith("od2_", StringComparison.Ordinal) != true)
                throw new InvalidOperationException("D03 no scoped cover key");
            const int size = 192;
            var pixels = new byte[size * size * 4];
            for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++)
            {
                int p = 4 * (y * size + x);
                double t = 0.67 * Math.Sin((x + y) / 63d + index * 4)
                    + 0.55 * Math.Cos((x - y) / 78d + index) + index * 2.4;
                for (int c = 0; c < 3; c++)
                    pixels[p + c] = (byte)(112 + 80 * Math.Cos(t + 1.9 * c) + 43 * Math.Sin(y / 80d) + x / 12d);
                pixels[p + 3] = 255;
            }
            using var stream = new InMemoryRandomAccessStream();
            var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
            encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, size, size, 96, 96, pixels);
            await encoder.FlushAsync();
            string path = WebDavCachePaths.Cover(AppSettings.MusicCoverCache, row.ImageHash);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            stream.Seek(0);
            using var file = File.Create(path);
            await stream.AsStreamForRead().CopyToAsync(file);
        }
    }

    private static async Task<byte[]> ReadGalleryCoverAsync(Music music)
    {
        // The public convenience overload may be trimmed. Enter at the same request boundary as CoverLoadQueue.
        Type library = typeof(WebDavLibraryService);
        var requestType = library.Assembly.GetType("WinUIMusicPlayer.Utils.CoverRequest", true)!;
        object request = requestType.GetMethod("Capture", BindingFlags.Static | BindingFlags.NonPublic)!
            .Invoke(null, [music])!;
        var read = library.GetMethod("ReadCoverResultAsync", BindingFlags.Instance | BindingFlags.NonPublic,
            null, [requestType, typeof(CancellationToken)], null)!;
        var result = await (Task<(byte[] Bytes, bool CanMatch)>)read.Invoke(Host.GetService(library), [request, CancellationToken.None])!;
        return result.Bytes;
    }

    private static async Task<string?> ValidateGalleryKeyAsync(Music music)
    {
        Type library = typeof(WebDavLibraryService);
        var requestType = library.Assembly.GetType("WinUIMusicPlayer.Utils.CoverRequest", true)!;
        object request = requestType.GetMethod("Capture", BindingFlags.Static | BindingFlags.NonPublic)!
            .Invoke(null, [music])!;
        var validate = library.GetMethod("ValidateOnlineCoverKeyAsync", BindingFlags.Instance | BindingFlags.NonPublic,
            null, [requestType, typeof(CancellationToken)], null)!;
        return await (Task<string?>)validate.Invoke(Host.GetService(library), [request, CancellationToken.None])!;
    }

    private static async Task CheckGalleryCoversAsync()
    {
        Music a = GalleryMusic(SourceA, 0), b = GalleryMusic(SourceB, 0);
        byte[] first = await ReadGalleryCoverAsync(a);
        byte[] second = await ReadGalleryCoverAsync(b);
        Check(a.ImageHash != b.ImageHash && first.Length > 0 && second.Length > 0 && !first.SequenceEqual(second),
            "D03 identical cover IDs on two accounts read distinct cached PNGs");
        Check(await ValidateGalleryKeyAsync(a) == a.ImageHash && await ValidateGalleryKeyAsync(b) == b.ImageHash,
            "D03 authorized online keys validate for both accounts");
        int misses = Calls.Count("miss");
        await Store.ExecuteAsync("UPDATE WebDavSource SET ApprovedPermissionsHash='' WHERE Id=?", SourceB.Id);
        Check((await ReadGalleryCoverAsync(b)).Length == 0 && await ValidateGalleryKeyAsync(b) == "",
            "D03 unapproved v3 rejects warm raw bytes and cached online thumbnails");
        await Store.ExecuteAsync("UPDATE WebDavSource SET ApprovedPermissionsHash=?, UserName='changed' WHERE Id=?",
            SourceB.ApprovedPermissionsHash, SourceB.Id);
        Check((await ReadGalleryCoverAsync(b)).Length == 0 && await ValidateGalleryKeyAsync(b) == "",
            "D03 changed account rejects prior image even at same revision");
        await Store.ExecuteAsync("UPDATE WebDavSource SET UserName=?, ConfigurationRevision=ConfigurationRevision+1 WHERE Id=?",
            SourceB.UserName, SourceB.Id);
        Check((await ReadGalleryCoverAsync(b)).Length == 0 && await ValidateGalleryKeyAsync(b) == "" && Calls.Count("miss") == misses &&
            (await ReadGalleryCoverAsync(a)).SequenceEqual(first) && await ValidateGalleryKeyAsync(a) == a.ImageHash,
            "D03 changed revision rejects stale image before JS, sibling stays readable");

        // Corrupt cached raw bytes must be evicted and fall through to provider instead of permanently blocking recovery.
        Music corrupt = GalleryMusic(SourceA, 7);
        string corruptPath = WebDavCachePaths.Cover(AppSettings.MusicCoverCache, corrupt.ImageHash);
        byte[] originalBytes = await File.ReadAllBytesAsync(corruptPath);
        try
        {
            await File.WriteAllBytesAsync(corruptPath, "not-an-image"u8.ToArray());
            int missesBeforeCorrupt = Calls.Count("miss");
            byte[] recovered = await ReadGalleryCoverAsync(corrupt);
            Check(recovered.Length == 0 && !File.Exists(corruptPath) && Calls.Count("miss") == missesBeforeCorrupt + 1,
                "D03 corrupt cached online raw image is evicted and retries provider");
        }
        finally
        {
            await File.WriteAllBytesAsync(corruptPath, originalBytes);
        }
    }
}
