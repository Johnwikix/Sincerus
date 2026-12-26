using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Windows.Storage;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Reader;
using WinUIMusicPlayer.Utils;

namespace WinUIMusicPlayer.Services.Automation;

// MTP 仅在播放器进程可用。每次操作重新按设备和存储区身份寻址，通道持有到 WinRT 实际返回。
internal sealed class TransferPortable(UsbStorageDevice device, TransferDevice info)
    : TransferStorage(info, device.UniqueId, "", "")
{
    internal override bool Portable => true;

    internal static async Task AppendAsync(List<TransferStorage> devices, CancellationToken token)
    {
        var connected = await UsbStorageDeviceReader.GetUsbStorageDevicesAsync().ConfigureAwait(false);
        foreach (var entry in connected)
        {
            token.ThrowIfCancellationRequested();
            if (!entry.IsPortable || string.IsNullOrEmpty(entry.PortableStorageId)) continue;
            await UsbStorageDeviceReader.PortableIoGate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                var storage = await UsbStorageDeviceReader.OpenPortableStorageAsync(entry).ConfigureAwait(false);
                long? available = null;
                try
                {
                    var properties = await storage.Properties.RetrievePropertiesAsync(new[] { "System.FreeSpace" });
                    if (properties.TryGetValue("System.FreeSpace", out var free) && free != null)
                        available = Convert.ToInt64(free, System.Globalization.CultureInfo.InvariantCulture);
                }
                catch (Exception ex) when (ex is not OperationCanceledException) { /* 驱动可能不提供容量。 */ }
                devices.Add(new TransferPortable(entry, new("mtp-" + Wire.Digest(entry.PortableDeviceId + "\0" + entry.PortableStorageId),
                    entry.Name, "mtp", storage.Name, available, true)));
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { /* 拔出的存储区不再列出。 */ }
            finally { UsbStorageDeviceReader.PortableIoGate.Release(); }
        }
    }

    internal override void Check() { }

    private async Task<StorageFolder?> ParentAsync(string relative, bool create, CancellationToken token)
    {
        var folder = await UsbStorageDeviceReader.OpenPortableStorageAsync(device).ConfigureAwait(false);
        foreach (string part in Path.GetDirectoryName(relative)!.Split('\\'))
        {
            token.ThrowIfCancellationRequested();
            try { folder = await folder.GetFolderAsync(part); }
            catch (FileNotFoundException)
            {
                if (!create) return null;
                folder = await folder.CreateFolderAsync(part, CreationCollisionOption.OpenIfExists);
            }
        }
        return folder;
    }

    internal override async Task<TransferFile?> PortableFileAsync(string relative, CancellationToken token)
    {
        await UsbStorageDeviceReader.PortableIoGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var folder = await ParentAsync(relative, false, token).ConfigureAwait(false);
            if (folder == null) return null;
            StorageFile file;
            try { file = await folder.GetFileAsync(Path.GetFileName(relative)); }
            catch (FileNotFoundException) { return null; }
            var basic = await file.GetBasicPropertiesAsync();
            using var stream = await file.OpenStreamForReadAsync().ConfigureAwait(false);
            string hash = await HashAsync(stream, token).ConfigureAwait(false);
            return new(relative, checked((long)basic.Size), basic.DateModified.UtcTicks, hash);
        }
        finally { UsbStorageDeviceReader.PortableIoGate.Release(); }
    }

    internal override async Task CopyAsync(string file, string relative, CancellationToken token)
    {
        await UsbStorageDeviceReader.PortableIoGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var folder = await ParentAsync(relative, true, token).ConfigureAwait(false);
            var source = await StorageFile.GetFileFromPathAsync(file);
            token.ThrowIfCancellationRequested();
            // CopyAsync 在取消后仍可能提交设备操作。等待实际完成，再由调用方复读并核对。
            await source.CopyAsync(folder!, Path.GetFileName(relative), NameCollisionOption.FailIfExists);
        }
        finally { UsbStorageDeviceReader.PortableIoGate.Release(); }
    }

    internal override async Task<List<TransferFile>> ScanAsync(CancellationToken token)
    {
        await UsbStorageDeviceReader.PortableIoGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            List<TransferFile> files = [];
            var music = await ParentAsync("MUSIC\\file", false, token).ConfigureAwait(false);
            if (music == null) return files;
            var queue = new Queue<(StorageFolder Folder, string Relative)>();
            queue.Enqueue((music, "MUSIC"));
            int count = 0;
            while (queue.TryDequeue(out var dir))
            {
                token.ThrowIfCancellationRequested();
                if (++count > 100_000) throw new InvalidDataException("too_large");
                foreach (var child in await dir.Folder.GetFoldersAsync())
                    queue.Enqueue((child, Path.Combine(dir.Relative, child.Name)));
                foreach (var file in await dir.Folder.GetFilesAsync())
                {
                    token.ThrowIfCancellationRequested();
                    if (!MusicFileTypes.Contains(file.FileType)) continue;
                    if (files.Count >= 100_000) throw new InvalidDataException("too_large");
                    var basic = await file.GetBasicPropertiesAsync();
                    files.Add(new(Path.Combine(dir.Relative, file.Name), checked((long)basic.Size), basic.DateModified.UtcTicks));
                }
            }
            _ = await UsbStorageDeviceReader.OpenPortableStorageAsync(device).ConfigureAwait(false);
            return files;
        }
        finally { UsbStorageDeviceReader.PortableIoGate.Release(); }
    }
}
