using System;
using System.IO;
using System.Linq;

namespace WinUIMusicPlayer.Services.Automation;

internal static partial class AutomationPlaylistEdits
{
    private const long MaxM3u8ImportBytes = 16 * 1024 * 1024;

    internal static string ValidateM3u8Path(string rawPath, bool mustExist, bool overwrite)
    {
        if (string.IsNullOrWhiteSpace(rawPath) || rawPath.Any(char.IsControl) ||
            rawPath.StartsWith(@"\\.\", StringComparison.Ordinal) || rawPath.StartsWith(@"\\?\", StringComparison.Ordinal))
            throw new InvalidDataException("invalid_arguments");
        if (!Path.IsPathFullyQualified(rawPath) || !mustExist && rawPath.Split('\\', '/').Contains(".."))
            throw new InvalidDataException("invalid_arguments");

        string full;
        try { full = Path.GetFullPath(rawPath); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new InvalidDataException("invalid_arguments", ex);
        }

        EnsureLocalDriveNoAds(full);

        string ext = Path.GetExtension(full);
        if (!ext.Equals(".m3u8", StringComparison.OrdinalIgnoreCase) && !ext.Equals(".m3u", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("invalid_arguments");

        string? parent = Path.GetDirectoryName(full);
        if (string.IsNullOrEmpty(parent) || !Directory.Exists(parent))
            throw new InvalidDataException("not_found");
        EnsureNoReparseAncestors(parent);

        if (mustExist)
        {
            if (!File.Exists(full))
                throw new InvalidDataException("not_found");
            var attrs = File.GetAttributes(full);
            if ((attrs & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
                throw new InvalidDataException("access_denied");
            if (new FileInfo(full).Length > MaxM3u8ImportBytes)
                throw new InvalidDataException("too_large");
        }
        else
        {
            if (Directory.Exists(full))
                throw new InvalidDataException("access_denied");
            if (File.Exists(full))
            {
                var attrs = File.GetAttributes(full);
                if ((attrs & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("access_denied");
                if (!overwrite)
                    throw new InvalidDataException("file_exists");
            }
        }
        return full;
    }

    internal static string? ValidateBaseDirectory(string? rawDir)
    {
        if (rawDir == null) return null;
        if (string.IsNullOrWhiteSpace(rawDir) || rawDir.Any(char.IsControl) ||
            rawDir.StartsWith(@"\\.\", StringComparison.Ordinal) || rawDir.StartsWith(@"\\?\", StringComparison.Ordinal) ||
            !Path.IsPathFullyQualified(rawDir))
            throw new InvalidDataException("invalid_arguments");

        string full;
        try { full = Path.GetFullPath(rawDir); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new InvalidDataException("invalid_arguments", ex);
        }
        EnsureLocalDriveNoAds(full);
        if (!Directory.Exists(full))
            throw new InvalidDataException("not_found");
        EnsureNoReparseAncestors(full);
        return full;
    }

    internal static bool IsSafeAutomationLocalPath(string rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath) || rawPath.Any(char.IsControl) ||
            rawPath.StartsWith(@"\\.\", StringComparison.Ordinal) || rawPath.StartsWith(@"\\?\", StringComparison.Ordinal) ||
            !Path.IsPathFullyQualified(rawPath))
            return false;

        string full;
        try { full = Path.GetFullPath(rawPath); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }

        try
        {
            EnsureLocalDriveNoAds(full);
            string? parent = Path.GetDirectoryName(full);
            if (!string.IsNullOrEmpty(parent) && Directory.Exists(parent))
                EnsureNoReparseAncestors(parent);
            if (File.Exists(full) && (File.GetAttributes(full) & FileAttributes.ReparsePoint) != 0)
                return false;
            return true;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    private static void EnsureLocalDriveNoAds(string full)
    {
        // Reject UNC shares (\\server\share), non-drive roots, and NTFS alternate data streams (: after drive root).
        if (full.Length < 3 || !char.IsAsciiLetter(full[0]) || full[1] != ':' || full[2] != '\\')
            throw new InvalidDataException("access_denied");
        if (full.IndexOf(':', 2) >= 0)
            throw new InvalidDataException("invalid_arguments");
        try
        {
            var drive = new DriveInfo(full[..3]);
            if (drive.DriveType == DriveType.Network)
                throw new InvalidDataException("access_denied");
        }
        catch (InvalidDataException) { throw; }
        catch (Exception ex) when (ex is ArgumentException or IOException)
        {
            throw new InvalidDataException("access_denied", ex);
        }
    }

    private static void EnsureNoReparseAncestors(string directory)
    {
        string? current = directory;
        while (!string.IsNullOrEmpty(current))
        {
            var attrs = File.GetAttributes(current);
            if ((attrs & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("access_denied");
            string? next = Path.GetDirectoryName(current);
            if (string.Equals(next, current, StringComparison.OrdinalIgnoreCase)) break;
            current = next;
        }
    }
}
