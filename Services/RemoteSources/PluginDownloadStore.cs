#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using WinUIMusicPlayer.Model;

namespace WinUIMusicPlayer.Services.RemoteSources;

// Plugin state stays outside the scanned package. JS receives neither file paths nor filesystem access.
internal sealed class PluginDownloadStore(string directory, string key)
{
    // Only index writers use this lock. Playback reads the atomically replaced files without waiting.
    private static readonly Lock IndexWrites = new();
    internal readonly record struct SavedFile(string Path, long Length, long Modified);
    private const string FolderFile = "folder.txt";
    internal sealed record DownloadOrigin(int SourceId, string TrackId, string CoverId, string ExtraMetaJson);
    internal DownloadOrigin? Origin { get; private init; }
    internal string ResourceId => "download:" + key;

    internal static PluginDownloadStore? For(WebDavSource source, MusicSourceProviderDescriptor? descriptor, string id,
        string coverId = "", string extraMetaJson = "")
    {
        if (source is not { Id: > 0, Enabled: true, Kind: RemoteSourceKind.Plugin } ||
            descriptor is not { Status: MusicSourceProviderStatus.Ready, Capabilities.Download: true,
                SourcesRootDirectory: { Length: > 0 } root } || !descriptor.AcceptsApproval(source.ApprovedPermissionsHash) ||
            !descriptor.Id.Equals(source.EffectiveProviderId, StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(id)) return null;
        // The scanner restricts plugin IDs to lowercase ASCII letters, digits, dot, hyphen and underscore.
        string folder = DirectoryFor(root, descriptor.Id);
        string identity = OnlineCoverIdentity.CaptureSource(source) + ":" + id;
        return new(folder, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(identity))))
        {
            Origin = descriptor.CatalogMode == SourceCatalogMode.OnDemand && id == id.Trim() && !id.Contains('\0')
                ? new(source.Id, id, coverId, extraMetaJson) : null
        };
    }

    private string Folder => directory;

    internal bool Matches(WebDavSource source, MusicSourceProviderDescriptor? descriptor) =>
        Origin != null && For(source, descriptor, Origin.TrackId) is { Origin: not null } current &&
        current.ResourceId == ResourceId && string.Equals(directory, current.Folder, StringComparison.OrdinalIgnoreCase);

    private static string DirectoryFor(string root, string provider) =>
        Path.Combine(root, ".state", "downloads", "plugin-" + provider + "-v1");

    // The original three-line record remains the sole authority for the actual file.
    // Only pending imports need the reverse lookup. Never pass these paths to JS.
    internal void MarkPending() => WriteOrigin(replace: false);

    private void WriteOrigin(bool replace)
    {
        if (Origin == null) return;
        try
        {
            string name = key + ".pending";
            if (replace || !File.Exists(Path.Combine(directory, name)))
                Write(name, JsonSerializer.Serialize(Origin, DownloadOriginContext.Default.DownloadOrigin));
        }
        catch (Exception ex) when (StorageError(ex)) { Warn(ex); }
    }

    internal void CompleteImport(SavedFile verified)
    {
        try
        {
            string pending = Path.Combine(directory, key + ".pending");
            if (!File.Exists(pending)) return;
            lock (IndexWrites)
            {
                // A later download of the same track may have committed while this one was being linked.
                if (ReadFile() == verified) File.Delete(pending);
            }
        }
        catch (Exception ex) when (StorageError(ex)) { Warn(ex); }
    }

    internal static IEnumerable<PluginDownloadStore> Pending(MusicSourceProviderDescriptor descriptor,
        IReadOnlyDictionary<int, WebDavSource> sources, CancellationToken token)
    {
        if (descriptor is not { CatalogMode: SourceCatalogMode.OnDemand, Capabilities.Download: true,
            SourcesRootDirectory: { Length: > 0 } root }) yield break;
        string folder = DirectoryFor(root, descriptor.Id);
        if (!Directory.Exists(folder)) yield break;
        foreach (string path in Directory.EnumerateFiles(folder, "*.pending"))
        {
            token.ThrowIfCancellationRequested();
            string name = Path.GetFileNameWithoutExtension(path);
            if (name.Length != 64) continue;
            DownloadOrigin? origin;
            try
            {
                string? value = new PluginDownloadStore(folder, name).Read(name + ".pending");
                if (value == null) continue;
                origin = JsonSerializer.Deserialize(value, DownloadOriginContext.Default.DownloadOrigin);
            }
            catch (Exception ex) when (StorageError(ex) || ex is JsonException) { continue; }
            if (origin == null || !sources.TryGetValue(origin.SourceId, out var row)) continue;
            var verified = For(row, descriptor, origin.TrackId, origin.CoverId ?? "", origin.ExtraMetaJson ?? "");
            if (verified?.ResourceId == "download:" + name) yield return verified;
        }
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
    internal bool Remember(string path)
    {
        try
        {
            var file = new FileInfo(path);
            var record = FormattableString.Invariant($"{file.Length}\n{file.LastWriteTimeUtc.Ticks}\n{file.FullName}");
            lock (IndexWrites)
            {
                Write(key + ".txt", record);
                WriteOrigin(replace: true);
            }
            return true;
        }
        catch (Exception ex) when (StorageError(ex))
        {
            Warn(ex);
            return false;
        }
    }

    private static void Warn(Exception ex) =>
        Trace.TraceWarning("Plugin download state could not be saved ({0}).", ex.GetType().Name);

    internal SavedFile? ReadFile()
    {
        try
        {
            if (Read(key + ".txt")?.Split('\n', 3) is not [var size, var stamp, var path] ||
                !long.TryParse(size, NumberStyles.None, CultureInfo.InvariantCulture, out long length) || length < 12 ||
                !long.TryParse(stamp, NumberStyles.None, CultureInfo.InvariantCulture, out long ticks) ||
                !Path.IsPathFullyQualified(path)) return null;
            return new(path, length, ticks);
        }
        catch (Exception ex) when (StorageError(ex)) { return null; }
    }

    internal FileStream? TryOpen() => ReadFile() is { } saved ? TryOpen(saved) : null;

    internal static FileStream? TryOpen(SavedFile saved)
    {
        FileStream? file = null;
        try
        {
            if (!File.Exists(saved.Path)) return null;
            file = new FileStream(saved.Path, FileMode.Open, FileAccess.Read, FileShare.Read, 1,
                FileOptions.RandomAccess | FileOptions.Asynchronous);
            if (file.Length != saved.Length || File.GetLastWriteTimeUtc(file.SafeFileHandle).Ticks != saved.Modified) return null;
            var result = file;
            file = null;
            return result;
        }
        catch (Exception ex) when (StorageError(ex)) { return null; }
        finally { file?.Dispose(); }
    }
}

[JsonSerializable(typeof(PluginDownloadStore.DownloadOrigin))]
internal partial class DownloadOriginContext : JsonSerializerContext;
