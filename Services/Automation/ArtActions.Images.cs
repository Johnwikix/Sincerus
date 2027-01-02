using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Hashing;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AnimatedWin2dControls.Impressionist;
using Windows.Graphics.Imaging;
using WinUIMusicPlayer.Helper;
using WinUIMusicPlayer.Services.WebDav;

namespace WinUIMusicPlayer.Services.Automation;

internal static partial class ArtActions
{
    private sealed record Asset(string Status, string Source, string? Path = null, string? Expected = null);
    private sealed record Decoded(int Width, int Height, string Format, byte[]? Thumbnail);
    private sealed record CheckedImage(ArtImage Image, string? Stamp = null, string? Digest = null, byte[]? Thumbnail = null);

    private static string CacheRoot(AutomationContext context) =>
        AutomationAudioCache.ResolveCacheRoot(context.Local, context.Grant.Policy);

    private static bool FileAt(string local, string path)
    {
        if (path.Length < 3 || !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] != '\\' ||
            path.AsSpan(2).Contains(':') || !Path.GetFullPath(path).Equals(path, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("unsupported_location");
        return LibraryLocation.IsLocalFile(path, local);
    }

    private static bool Unreadable(Exception ex) => ex is IOException or InvalidDataException or UnauthorizedAccessException
        or ArgumentException or NotSupportedException;

    private static Asset Cached(string local, string path, string source, string? expected = null) =>
        new(FileAt(local, path) ? "cached" : "not_cached", source, path, expected);

    // Derive a managed path from a validated key. Never use arbitrary paths copied out of Music as image inputs.
    private static Asset SongAsset(string local, string root, string databaseDirectory, int id, string? cover, string? hash,
        bool checkedMissing = false)
    {
        try
        {
            if (!string.IsNullOrEmpty(cover))
            {
                if (cover.EndsWith(".manual", StringComparison.OrdinalIgnoreCase))
                {
                    string key = Path.GetFileNameWithoutExtension(cover);
                    if (!WebDavCachePaths.IsVersionCoverKey(key) || !key.StartsWith($"{id}-", StringComparison.Ordinal) ||
                        !cover.Equals(ManualCoverStore.SongPath(root, key), StringComparison.OrdinalIgnoreCase))
                        return new("unchecked", "manual");
                    return Cached(local, cover, "manual", key[^64..]);
                }
                if (hash == null || !WebDavCachePaths.IsVersionCoverKey(hash) ||
                    !cover.Equals(VersionPath(databaseDirectory, hash), StringComparison.OrdinalIgnoreCase))
                    return new("unchecked", "version");
            }
            if (string.IsNullOrEmpty(hash)) return new(checkedMissing ? "missing" : "unchecked", "default");
            if (!WebDavCachePaths.IsCoverKey(hash)) return new("unchecked", "default");
            if (WebDavCachePaths.IsVersionCoverKey(hash))
                return Cached(local, VersionPath(databaseDirectory, hash), "version", hash[^64..]);
            if (hash.Length == 16 && hash.AsSpan().IndexOfAnyExcept("0123456789ABCDEF") < 0)
                return Cached(local, WebDavCachePaths.LocalCover(root, hash), "local_cache", hash);
            string original = WebDavCachePaths.Cover(root, hash);
            if (FileAt(local, original) && new FileInfo(original).Length > 0) return new("cached", "remote_cache", original);
            string match = WebDavCachePaths.MatchedCover(root, hash);
            if (FileAt(local, match)) return new("cached", "matched_cache", match);
            return new(FileAt(local, WebDavCachePaths.MissingCover(root, hash))
                ? "missing" : "not_cached", "remote_cache");
        }
        catch (Exception ex) when (Unreadable(ex)) { return new("unchecked", "default"); }
    }

    private static string VersionPath(string databaseDirectory, string hash) =>
        Path.Combine(databaseDirectory, "VersionCovers", hash + ".bin");

    internal static (string Status, string? Source) SongStatus(string local, string root, string databaseDirectory, int id,
        string path, string? coverOverridePath, string? imageHash)
    {
        var asset = SongAsset(local, root, databaseDirectory, id, coverOverridePath, imageHash);
        return (asset.Status, asset.Source);
    }

    internal static (string Status, string? Source) ArtistStatus(string local, string root, string name, bool autoEnabled, bool canCustomize)
    {
        var asset = ArtistAsset(local, root, name, autoEnabled, canCustomize, false);
        return (asset.Status, asset.Source);
    }

    private static Asset ArtistAsset(string local, string root, string name, bool enabled, bool customizable, bool ignoreManual)
    {
        if (!customizable) return new("not_customizable", "default");
        try
        {
            string manual = ManualCoverStore.ArtistPath(root, name);
            if (!ignoreManual && FileAt(local, manual)) return new("cached", "manual", manual);
            if (!enabled) return new("disabled", "default");
            string folder = Path.Combine(root, "Cache", "Artists");
            string metadata = Path.Combine(folder, Path.GetFileNameWithoutExtension(manual) + ".json");
            if (!FileAt(local, metadata)) return new("missing", "default");
            using var file = Open(local, metadata);
            if (file.Length is 0 or > 8192) return new("failed", "auto");
            using var json = JsonDocument.Parse(file);
            var record = json.RootElement;
            if (record.ValueKind != JsonValueKind.Object ||
                !record.TryGetProperty("Name", out var artist) ||
                !name.Equals(artist.GetString(), StringComparison.OrdinalIgnoreCase)) return new("failed", "auto");
            if (!record.TryGetProperty("Hash", out var key) || key.GetString() is not { } hash)
                return new(record.TryGetProperty("RetryUtc", out var time) && time.TryGetDateTime(out var retry) &&
                    retry.ToUniversalTime() > DateTime.UtcNow ? "deferred" : "missing", "auto");
            // Match the two historical provider placeholders excluded by ArtistPhoto.IsPlaceholder.
            if (hash is "6C7EED40EFF38B308104FCEFB29349C01C1C563D28F1DACDA2CD6A95D9EDF608" or
                "D37CCEE78EEBBBE0ADCD031A3A2D7244BC21FCCE86B821A9E4ED994935DA052C")
                return new("missing", "default");
            if (hash.Length != 64 || hash.AsSpan().IndexOfAnyExcept("0123456789ABCDEF") >= 0)
                return new("failed", "auto");
            return Cached(local, Path.Combine(folder, hash + ".bin"), "auto", hash);
        }
        catch (Exception ex) when (Unreadable(ex) || ex is InvalidOperationException or JsonException)
        {
            return new("failed", "auto");
        }
    }

    private static FileStream Open(string local, string path)
    {
        if (!FileAt(local, path)) throw new InvalidDataException("not_found");
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.Asynchronous);
        try
        {
            _ = AutomationIdentity.Key(stream.SafeFileHandle, path);
            return stream;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    private static async Task<byte[]> ReadBytesAsync(FileStream file, CancellationToken token)
    {
        if (!CoverImageLimits.IsEncodedSizeSupported(file.Length))
            throw new InvalidDataException(file.Length == 0 ? "invalid_arguments" : "too_large");
        byte[] bytes = GC.AllocateUninitializedArray<byte>((int)file.Length);
        await file.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
        return bytes;
    }

    // Decode from the verified bytes only. Re-encode bounded pixels so no original EXIF, path or trailer is exported.
    private static async Task<Decoded> DecodeAsync(byte[] bytes, bool export, string? input, CancellationToken token)
    {
        try
        {
            using var memory = new MemoryStream(bytes, writable: false);
            using var stream = memory.AsRandomAccessStream();
            var decoder = await BitmapDecoder.CreateAsync(stream).AsTask(token).ConfigureAwait(false);
            if (!CoverImageLimits.IsSourceSizeSupported(decoder.PixelWidth, decoder.PixelHeight))
                throw new InvalidDataException("too_large");
            var codec = decoder.DecoderInformation.CodecId;
            string format = codec == BitmapDecoder.JpegDecoderId ? "jpeg" : codec == BitmapDecoder.PngDecoderId ? "png" :
                codec == BitmapDecoder.BmpDecoderId ? "bmp" : codec == BitmapDecoder.GifDecoderId ? "gif" :
                codec == BitmapDecoder.TiffDecoderId ? "tiff" : "other";
            if (input != null && format != (Path.GetExtension(input).Equals(".png", StringComparison.OrdinalIgnoreCase) ? "png" : "jpeg"))
                throw new InvalidDataException("invalid_arguments");
            uint edge = export ? 256u : 1u;
            var (width, height) = CoverImageLimits.LimitSize(decoder.PixelWidth, decoder.PixelHeight, edge, edge);
            using var bitmap = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
                new BitmapTransform { ScaledWidth = width, ScaledHeight = height }, ExifOrientationMode.IgnoreExifOrientation,
                ColorManagementMode.DoNotColorManage).AsTask(token).ConfigureAwait(false);
            byte[]? png = null;
            if (export)
            {
                using var output = new MemoryStream();
                using var writer = output.AsRandomAccessStream();
                var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, writer).AsTask(token).ConfigureAwait(false);
                encoder.SetSoftwareBitmap(bitmap);
                await encoder.FlushAsync().AsTask(token).ConfigureAwait(false);
                if (output.Length is 0 or > 524288) throw new InvalidDataException("too_large");
                png = output.ToArray();
            }
            return new((int)decoder.PixelWidth, (int)decoder.PixelHeight, format, png);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException ||
            ((uint)ex.HResult & 0xffffff00u) == 0x88982f00u)
        {
            throw new InvalidDataException("invalid_arguments", ex);
        }
    }

    private static bool Matches(string? expected, string digest, byte[] bytes)
    {
        if (expected is not { Length: 16 }) return expected == null || expected == digest;
        return LocalDigest(bytes) == expected;
    }

    private static string LocalDigest(byte[] bytes)
    {
        Span<byte> key = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(key, XxHash64.HashToUInt64(bytes));
        return Convert.ToHexString(key);
    }

    private sealed class Inspector(string local, CancellationToken token)
    {
        private readonly Dictionary<string, Decoded?> _decoded = new(StringComparer.Ordinal);
        private readonly Dictionary<Asset, CheckedImage> _files = [];
        internal long ReadBytes { get; private set; }

        internal async Task<CheckedImage> InspectAsync(Asset asset, bool export = false)
        {
            token.ThrowIfCancellationRequested();
            if (_files.TryGetValue(asset, out var cached)) return cached;
            var image = new ArtImage(asset.Status, asset.Source, asset.Source == "manual", true);
            if (asset.Status != "cached" || asset.Path == null) return new(image);
            string? stamp = null, digest = null;
            try
            {
                using var file = Open(local, asset.Path);
                stamp = AutomationIdentity.Stamp(file, asset.Path);
                byte[] bytes = await ReadBytesAsync(file, token).ConfigureAwait(false);
                ReadBytes += bytes.Length;
                digest = Convert.ToHexString(SHA256.HashData(bytes));
                if (!Matches(asset.Expected, digest, bytes)) return Failed();
                if (!_decoded.TryGetValue(digest, out var decoded))
                {
                    _decoded.Add(digest, null);
                    decoded = await DecodeAsync(bytes, export, null, token).ConfigureAwait(false);
                    _decoded[digest] = decoded;
                }
                if (decoded == null) return Failed();
                return _files[asset] = new(image with { Status = "available", Fallback = false,
                    Width = decoded.Width, Height = decoded.Height, Format = decoded.Format, Revision = digest },
                    stamp, digest, decoded.Thumbnail);
            }
            catch (Exception ex) when (Unreadable(ex)) { return Failed(); }

            CheckedImage Failed() => _files[asset] = new(image with { Status = "decode_failed" }, stamp, digest);
        }
    }
}
