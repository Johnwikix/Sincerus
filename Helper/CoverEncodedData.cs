using AnimatedWin2dControls.Impressionist;
using System;
using System.Buffers;
using System.IO;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using Windows.Graphics.Imaging;

namespace WinUIMusicPlayer.Helper;

internal static class CoverEncodedData
{
    internal const int OnlineCatalogCoverLimit = 8 * 1024 * 1024;

    internal static async Task<byte[]?> ReadFileAsync(string path, CancellationToken token, bool allowEmpty = false, int maxBytes = 0)
    {
        if (string.IsNullOrEmpty(path)) return null;
        try
        {
            await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
                1, FileOptions.Asynchronous);
            long size = file.Length;
            if (size == 0 && allowEmpty) return [];
            if (!CoverImageLimits.IsEncodedSizeSupported(size) || (maxBytes > 0 && size > maxBytes)) return null;
            var bytes = GC.AllocateUninitializedArray<byte>((int)size);
            await file.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
            return bytes;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    internal static async Task<byte[]> ReadStreamAsync(Stream input, long? length, int limit, CancellationToken token)
    {
        if (length is < 0 || length > limit) throw new InvalidDataException("Invalid cover response length.");
        // HTTP bodies can be chunked or differ from the length reported by the catalog.
        using var output = new MemoryStream(length is > 0 ? (int)length.Value : 0);
        var buffer = ArrayPool<byte>.Shared.Rent(16 * 1024);
        try
        {
            while (true)
            {
                int remaining = limit - (int)output.Length;
                int read = await input.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, remaining + 1)), token)
                    .ConfigureAwait(false);
                if (read == 0) return output.ToArray();
                if (read > remaining) throw new InvalidDataException("Cover response exceeds the encoded size limit.");
                output.Write(buffer, 0, read);
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    internal static async Task<bool> IsDecodableAsync(byte[] bytes, CancellationToken token)
    {
        if (!CoverImageLimits.IsEncodedSizeSupported(bytes.Length)) return false;
        try
        {
            using var memory = new MemoryStream(bytes, writable: false);
            using var input = memory.AsRandomAccessStream();
            var decoder = await BitmapDecoder.CreateAsync(input).AsTask().ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (!CoverImageLimits.IsSourceSizeSupported(decoder.PixelWidth, decoder.PixelHeight)) return false;
            using var probe = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
                new BitmapTransform { ScaledWidth = 1, ScaledHeight = 1 }, ExifOrientationMode.IgnoreExifOrientation,
                ColorManagementMode.DoNotColorManage).AsTask().ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return true;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException ||
            ((uint)ex.HResult & 0xffffff00u) == 0x88982f00u)
        {
            return false;
        }
    }

    internal static async Task<(int Width, int Height, byte[] Bytes)?> DecodeAsync(byte[] bytes, int size, CancellationToken token)
    {
        if (!CoverImageLimits.IsEncodedSizeSupported(bytes.Length)) return null;
        try
        {
            using var input = new MemoryStream(bytes, writable: false);
            using var stream = input.AsRandomAccessStream();
            var decoder = await BitmapDecoder.CreateAsync(stream).AsTask(token).ConfigureAwait(false);
            uint width = decoder.PixelWidth;
            uint height = decoder.PixelHeight;
            if (!CoverImageLimits.IsSourceSizeSupported(width, height)) return null;
            var (scaledWidth, scaledHeight) = CoverImageLimits.LimitSize(width, height, (uint)size, (uint)size);
            using var bitmap = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
                new BitmapTransform
                {
                    ScaledWidth = scaledWidth,
                    ScaledHeight = scaledHeight,
                    InterpolationMode = BitmapInterpolationMode.Fant
                },
                ExifOrientationMode.RespectExifOrientation, ColorManagementMode.ColorManageToSRgb).AsTask(token).ConfigureAwait(false);
            width = (uint)bitmap.PixelWidth;
            height = (uint)bitmap.PixelHeight;
            if (width == 0 || height == 0 || width > size || height > size) return null;
            var pixels = GC.AllocateUninitializedArray<byte>(checked((int)(width * height * 4)));
            bitmap.CopyToBuffer(pixels.AsBuffer());
            return ((int)width, (int)height, pixels);
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException ||
            ((uint)ex.HResult & 0xffffff00u) == 0x88982f00u)
        {
            return null;
        }
    }
}
