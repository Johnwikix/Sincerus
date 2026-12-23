using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace WinUIMusicPlayer.Services.Automation;

internal static class AutomationIdentity
{
    internal static string Local => Windows.Storage.ApplicationData.Current.LocalFolder.Path;
    internal static string Family => Windows.ApplicationModel.Package.Current.Id.FamilyName;
    internal static string RegistrationPath(string local) => Path.Combine(local, "LibraryAutomation", "access.json");

    internal static Registration? Load(string local)
    {
        try
        {
            string path = RegistrationPath(local);
            if (!LibraryLocation.IsLocalFile(path, local)) return null;
            using var stream = File.OpenRead(path);
            _ = Key(stream.SafeFileHandle, path);
            if (stream.Length is <= 0 or > 16384) return null;
            return JsonSerializer.Deserialize(stream, AutomationJson.Default.Registration);
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException or InvalidDataException) { return null; }
    }

    internal static string Key(string path)
    {
        using var file = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return Key(file, path);
    }

    internal static string Key(SafeFileHandle file, string path, bool deletePending = false)
    {
        // NTFS 会把标记为关闭即删除的唯一文件名从链接数中扣除。此例外只适用于自己独占的新建副本。
        if (!GetFileInformationByHandle(file, out var info) ||
            ((FileAttributes)info.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Offline)) != 0 ||
            info.Links != 1 && !(deletePending && info.Links == 0) || (info.IndexHigh | info.IndexLow) == 0)
            throw new InvalidDataException("unsupported_location");
        return Wire.Digest($"{Path.GetFullPath(path).ToUpperInvariant()}|{info.Volume:X8}|{info.IndexHigh:X8}{info.IndexLow:X8}");
    }

    internal static string Stamp(FileStream file, string path, bool deletePending = false) =>
        Key(file.SafeFileHandle, path, deletePending) +
        FormattableString.Invariant($"|{file.Length}|{File.GetLastWriteTimeUtc(file.SafeFileHandle).Ticks}");

    internal static FileStream HoldAudio(string path, out string stamp) => HoldAudio(path, Local, out stamp);

    internal static FileStream HoldAudio(string path, string local, out string stamp)
    {
        if (path.AsSpan(Math.Min(2, path.Length)).IndexOf(':') >= 0 || !LyricTasks.IsLocalFile(path, local))
            throw new InvalidDataException("unsupported_location");
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            stamp = Stamp(stream, path);
            return stream;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInformation
    {
        public uint Attributes, CreationLow, CreationHigh, AccessLow, AccessHigh, WriteLow, WriteHigh,
            Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }

    [DllImport("kernel32.dll")]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out FileInformation info);
}
