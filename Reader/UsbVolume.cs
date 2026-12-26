using System;
using System.Threading.Tasks;
using Windows.Storage;

namespace WinUIMusicPlayer.Reader;

internal static class UsbVolume
{
    internal static async Task<string?> InstanceAsync(string path)
    {
        var folder = await StorageFolder.GetFolderFromPathAsync(path);
        var props = await folder.Properties.RetrievePropertiesAsync(new[] { "System.Devices.DeviceInstanceId" });
        return props.TryGetValue("System.Devices.DeviceInstanceId", out var value) &&
            value is string { Length: > 0 } id ? id : null;
    }

    // 保留已有设备台账键。自动化的写入授权另外绑定卷 GUID 及序列号。
    internal static string LibraryKey(string id)
    {
        int sep = id.LastIndexOf('\\');
        if (sep >= 0 && sep < id.Length - 1) return id[(sep + 1)..];
        int vid = id.IndexOf("VID_", StringComparison.Ordinal);
        int pid = id.IndexOf("PID_", StringComparison.Ordinal);
        return vid >= 0 && pid >= 0 && vid + 8 <= id.Length && pid + 8 <= id.Length
            ? $"VID_{id.Substring(vid + 4, 4)}_PID_{id.Substring(pid + 4, 4)}" : id;
    }
}
