using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace WinUIMusicPlayer.Helper;

// User originals live outside the evictable Cache and WebDav subtrees. Only derived
// thumbnails participate in the normal cover quota and cache clear.
internal static class ManualCoverStore
{
    internal static readonly SemaphoreSlim ArtistGate = new(1, 1);

    internal static string ArtistPath(string root, string name)
    {
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(name.ToUpperInvariant())));
        return Path.Combine(root, "ManualCovers", "Artists", key + ".manual");
    }

    internal static string SongPath(string root, string key) =>
        Path.Combine(root, "ManualCovers", "Songs", key + ".manual");

    internal static Task<string> SaveSongAsync(string root, int id, byte[] bytes, CancellationToken token) =>
        Task.Run(async () =>
        {
            if (id <= 0) throw new ArgumentOutOfRangeException(nameof(id));
            var hash = Convert.ToHexString(SHA256.HashData(bytes));
            var path = SongPath(root, $"{id}-{hash}");
            await StoreAsync(root, path, bytes, token).ConfigureAwait(false);
            return path;
        }, token);

    internal static void DeleteSong(string root, int id, string path)
    {
        // Only files created by SaveSongAsync in this cache root are ours to remove.
        var file = Path.GetFileName(path);
        var prefix = $"{id}-";
        if (file.Length != prefix.Length + 64 + ".manual".Length ||
            !file.StartsWith(prefix, StringComparison.Ordinal) || !file.EndsWith(".manual", StringComparison.Ordinal) ||
            file.AsSpan(prefix.Length, 64).IndexOfAnyExcept("0123456789ABCDEF") >= 0 ||
            !path.Equals(Path.Combine(root, "ManualCovers", "Songs", file), StringComparison.OrdinalIgnoreCase)) return;
        CheckDirectory(root, path, create: false);
        File.Delete(path);
    }

    internal static Task SetArtistAsync(string root, string name, byte[]? bytes, CancellationToken token) =>
        Task.Run(async () =>
        {
            var path = ArtistPath(root, name);
            if (bytes is not null)
                await StoreAsync(root, path, bytes, token).ConfigureAwait(false);
            else
            {
                token.ThrowIfCancellationRequested();
                CheckDirectory(root, path, create: false);
                if (File.Exists(path)) File.Delete(path);
            }
        }, token);

    private static void CheckDirectory(string root, string path, bool create)
    {
        if (!Path.IsPathFullyQualified(root)) throw new InvalidOperationException("Invalid image directory.");
        var directory = new DirectoryInfo(Path.GetDirectoryName(path)!);
        Check(directory.Parent!);
        Check(directory);

        void Check(DirectoryInfo folder)
        {
            if (!folder.Exists && create) folder.Create();
            if (folder.Exists && (folder.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Invalid image directory.");
        }
    }

    private static async Task StoreAsync(string root, string path, byte[] bytes, CancellationToken token)
    {
        if (!await CoverEncodedData.IsDecodableAsync(bytes, token).ConfigureAwait(false))
            throw new InvalidDataException("Invalid image.");
        CheckDirectory(root, path, create: true);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllBytesAsync(temporary, bytes, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            File.Move(temporary, path, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
