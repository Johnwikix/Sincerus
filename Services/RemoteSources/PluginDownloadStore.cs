#nullable enable
using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using WinUIMusicPlayer.Model;

namespace WinUIMusicPlayer.Services.RemoteSources;

// Plugin state stays outside the scanned package. JS receives neither file paths nor filesystem access.
internal sealed class PluginDownloadStore(string directory, string key)
{
    private const string FolderFile = "folder.txt";
    internal string ResourceId => "download:" + key;

    internal static PluginDownloadStore? For(WebDavSource source, MusicSourceProviderDescriptor? descriptor, string id)
    {
        if (source is not { Id: > 0, Enabled: true, Kind: RemoteSourceKind.Plugin } ||
            descriptor is not { Status: MusicSourceProviderStatus.Ready, Capabilities.Download: true,
                PluginDirectory: { Length: > 0 } plugin } || !descriptor.AcceptsApproval(source.ApprovedPermissionsHash) ||
            !descriptor.Id.Equals(source.EffectiveProviderId, StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(id) || Path.GetDirectoryName(plugin) is not { Length: > 0 } root) return null;
        // The scanner restricts plugin IDs to lowercase ASCII letters, digits, dot, hyphen and underscore.
        string folder = Path.Combine(root, ".state", "downloads", "plugin-" + descriptor.Id + "-v1");
        string identity = OnlineCoverIdentity.CaptureSource(source) + ":" + id;
        return new(folder, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(identity))));
    }

    private string? Read(string name)
    {
        string path = Path.Combine(directory, name);
        if (new FileInfo(path) is not { Exists: true, Length: > 0 and <= 131072 }) return null;
        return File.ReadAllText(path);
    }

    private void Write(string name, string value)
    {
        Directory.CreateDirectory(directory);
        string temp = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            File.WriteAllText(temp, value);
            File.Move(temp, Path.Combine(directory, name), overwrite: true);
        }
        finally { File.Delete(temp); }
    }

    private static bool StorageError(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException;

    internal Task<string> GetFolderAsync(CancellationToken token) => Task.Run(() =>
    {
        try
        {
            string? folder = Read(FolderFile);
            if (folder != null && Path.IsPathFullyQualified(folder) && Directory.Exists(folder)) return folder;
        }
        catch (Exception ex) when (StorageError(ex)) { }
        return "";
    }, token);

    internal Task SaveFolderAsync(string folder) => Task.Run(() =>
    {
        try { Write(FolderFile, folder); }
        catch (Exception ex) when (StorageError(ex)) { Warn(ex); }
    });

    // Once the audio file has been committed, an index write failure must not trigger a second download.
    internal void Remember(string path)
    {
        try
        {
            var file = new FileInfo(path);
            Write(key + ".txt", FormattableString.Invariant($"{file.Length}\n{file.LastWriteTimeUtc.Ticks}\n{file.FullName}"));
        }
        catch (Exception ex) when (StorageError(ex)) { Warn(ex); }
    }

    private static void Warn(Exception ex) =>
        Trace.TraceWarning("Plugin download state could not be saved ({0}).", ex.GetType().Name);

    internal FileStream? TryOpen()
    {
        FileStream? file = null;
        try
        {
            if (Read(key + ".txt")?.Split('\n', 3) is not [var size, var stamp, var path] ||
                !long.TryParse(size, NumberStyles.None, CultureInfo.InvariantCulture, out long length) || length < 12 ||
                !long.TryParse(stamp, NumberStyles.None, CultureInfo.InvariantCulture, out long ticks) ||
                !Path.IsPathFullyQualified(path) || !File.Exists(path)) return null;
            file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1,
                FileOptions.RandomAccess | FileOptions.Asynchronous);
            if (file.Length != length || File.GetLastWriteTimeUtc(file.SafeFileHandle).Ticks != ticks) return null;
            var result = file;
            file = null;
            return result;
        }
        catch (Exception ex) when (StorageError(ex)) { return null; }
        finally { file?.Dispose(); }
    }
}
