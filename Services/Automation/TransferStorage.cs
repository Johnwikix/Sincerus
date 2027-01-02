using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;
using WinUIMusicPlayer.Reader;
using WinUIMusicPlayer.Utils;

namespace WinUIMusicPlayer.Services.Automation;

internal interface ITransferRuntime
{
    Task<IAsyncDisposable> HoldUsbAsync(CancellationToken token);
}

internal sealed record TransferFile(string Relative, long Size, long Modified, string? Hash = null,
    string? Title = null, string? Artist = null, string? Album = null);

internal partial class TransferStorage(TransferDevice info, string libraryKey, string root, string identity)
{
    internal TransferDevice Info => info;
    internal string LibraryKey => libraryKey;
    internal string Root => root;
    internal virtual bool Portable => false;
    internal string Resolve(string path) => Portable ? path : Path.Combine(root, path);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern unsafe bool GetVolumeNameForVolumeMountPointW(string path, char* name, int size);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetVolumeInformationW(string root, IntPtr name, int size, out uint serial,
        out uint length, out uint flags, IntPtr fileSystem, int fsSize);

    private static unsafe string Identity(string path)
    {
        char* name = stackalloc char[64];
        if (!GetVolumeNameForVolumeMountPointW(path, name, 64) ||
            !GetVolumeInformationW(path, 0, 0, out uint serial, out _, out _, 0, 0))
            throw new IOException("volume");
        return new string(name) + serial.ToString("X8", System.Globalization.CultureInfo.InvariantCulture);
    }

    internal virtual void Check()
    {
#if LIBRARY_MSIX_TEST
        if (identity == "fixture")
        {
            if (!Directory.Exists(root) || (File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("device_unavailable");
            return;
        }
#endif
        if (Identity(root) != identity) throw new InvalidDataException("device_unavailable");
    }

    internal static async Task<List<TransferStorage>> DevicesAsync(AutomationContext context, bool? portable = null)
    {
        List<TransferStorage> devices = [];
#if LIBRARY_MSIX_TEST
        string fixture = Path.Combine(context.DatabaseDirectory, "TestVolume");
        if (LibraryLocation.IsLocalFile(fixture, context.Local) && Directory.Exists(fixture))
            devices.Add(new(new("disk-" + Wire.Digest("fixture"), "Fixture", "disk", "Fixture", 1L << 32, true),
                "fixture", fixture, "fixture"));
        await Task.CompletedTask;
#else
        if (portable != true)
        {
            foreach (var drive in DriveInfo.GetDrives())
            {
                context.Token.ThrowIfCancellationRequested();
                try
                {
                    if (drive.DriveType != DriveType.Removable || !drive.IsReady) continue;
                    string key = Identity(drive.Name);
                    string? instance = null;
                    try { instance = await UsbVolume.InstanceAsync(drive.Name).ConfigureAwait(false); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or COMException) { }
                    string ledger = instance != null ? UsbVolume.LibraryKey(instance) :
                        $"{drive.Name}_{drive.VolumeLabel}_{drive.TotalSize}";
                    if (key != Identity(drive.Name)) continue;
                    string id = "disk-" + Wire.Digest(key + "|" + instance);
                    devices.Add(new(new(id, drive.VolumeLabel, "disk", drive.VolumeLabel, drive.AvailableFreeSpace, true),
                        ledger, drive.Name, key));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
#if !SINCERUS_CLI
        if (portable != false && context.Online)
            await TransferPortable.AppendAsync(devices, context.Token).ConfigureAwait(false);
#else
        await Task.CompletedTask;
#endif
#endif
        return devices;
    }

    internal static async Task<TransferStorage?> FindAsync(AutomationContext context, TransferCommand command)
    {
        if (command.Convert) return null;
        if (!context.Online && command.Mtp) throw new InvalidDataException("online_required");
        var list = await DevicesAsync(context, command.Mtp).ConfigureAwait(false);
        return list.SingleOrDefault(device => device.Info.DeviceId == command.DeviceId) ??
            throw new InvalidDataException("not_ready");
    }

    internal static async Task<string> HashAsync(Stream stream, CancellationToken token)
    {
        if (stream.CanSeek) stream.Position = 0;
        if (stream.Length is < 0 or > 32L * 1024 * 1024 * 1024) throw new InvalidDataException("too_large");
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, token).ConfigureAwait(false));
    }

    internal static async Task<TransferFile?> InspectAsync(TransferStorage? device, string target, CancellationToken token)
    {
        if (device is { Portable: true }) return await device.PortableFileAsync(target, token).ConfigureAwait(false);
        device?.Check();
        string path = device?.Resolve(target) ?? target;
        Validate(path);
        if (!LibraryLocation.Exists(path)) return null;
        using var file = File.OpenRead(path);
        _ = AutomationIdentity.Key(file.SafeFileHandle, path);
        return new(target, file.Length, File.GetLastWriteTimeUtc(file.SafeFileHandle).Ticks,
            await HashAsync(file, token).ConfigureAwait(false));
    }

    internal static void Validate(string path)
    {
        if (!AutomationPlaylistEdits.IsSafeAutomationLocalPath(path) || Path.GetFullPath(path) != path ||
            new DriveInfo(path[..3]).DriveType is not (DriveType.Fixed or DriveType.Removable))
            throw new InvalidDataException("access_denied");
        for (string? dir = Path.GetDirectoryName(path); dir != null; dir = Path.GetDirectoryName(dir))
        {
            if (!LibraryLocation.Exists(dir)) continue;
            var attrs = File.GetAttributes(dir);
            if ((attrs & (FileAttributes.ReparsePoint | FileAttributes.Offline | FileAttributes.Directory)) != FileAttributes.Directory)
                throw new InvalidDataException("access_denied");
        }
    }

    internal virtual Task<TransferFile?> PortableFileAsync(string relative, CancellationToken token) =>
        throw new InvalidOperationException();
    internal virtual Task CopyAsync(string file, string relative, CancellationToken token) =>
        throw new InvalidOperationException();

    internal virtual Task<List<TransferFile>> ScanAsync(CancellationToken token)
    {
        Check();
        List<TransferFile> files = [];
        string music = Resolve("MUSIC");
        Validate(Path.Combine(music, "media"));
        if (LibraryLocation.Exists(music))
        {
            foreach (var item in new DirectoryInfo(music).EnumerateFiles("*", new EnumerationOptions
            {
                IgnoreInaccessible = false, RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint
            }))
            {
                token.ThrowIfCancellationRequested();
                if (!MusicFileTypes.Contains(item.Extension)) continue;
                if (files.Count >= 100_000) throw new InvalidDataException("too_large");
                files.Add(new(Path.GetRelativePath(root, item.FullName), item.Length, item.LastWriteTimeUtc.Ticks));
            }
        }
        Check();
        return Task.FromResult(files);
    }
}

// 不共享 DELETE，避免在长时间编码期间将已校验目录换成链接或挂载点。
internal sealed class TransferDirectory : IDisposable
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share, IntPtr security,
        FileMode mode, uint flags, IntPtr template);
    private readonly List<SafeFileHandle> _handles = [];
    internal string Key { get; private set; } = "";

    internal TransferDirectory(string path, bool create, bool write = true, string? local = null)
    {
        // LocalState 根可能是系统重解析点，与 LibraryLocation 一致，仅信任宿主提供的根。
        bool managed = local != null && path.StartsWith(local + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        if (managed) LibraryLocation.IsLocalFile(path, local!);
        else TransferStorage.Validate(path);
        string parent = Path.GetDirectoryName(path)!;
        try
        {
            string current = managed ? local! : path[..3];
            var segments = parent[current.Length..].Split('\\', StringSplitOptions.RemoveEmptyEntries);
            foreach (string segment in managed ? segments : segments.Prepend(""))
            {
                if (segment.Length > 0) current = Path.Combine(current, segment);
                if (create && !LibraryLocation.Exists(current)) Directory.CreateDirectory(current);
                uint access = current == parent && write ? 2u : 0u;
                var handle = CreateFileW(@"\\?\" + current, access, FileShare.ReadWrite, 0, FileMode.Open, 0x02200000, 0);
                _handles.Add(handle);
                if (handle.IsInvalid || (File.GetAttributes(handle) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                    throw new InvalidDataException("access_denied");
                if (current == parent) Key = AutomationIdentity.Key(handle, current);
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        foreach (var handle in _handles) handle.Dispose();
        _handles.Clear();
    }
}
