using System;
using System.IO;

namespace WinUIMusicPlayer.Services;

/// <summary>只探测文件。建目录、选择旧库与恢复日志由播放器负责。</summary>
internal readonly record struct LibraryLocation(string? Documents, string Local)
{
    internal const string ActiveFile = "MusicDatabase.song-v1.db";
    internal const string LegacyFile = "MusicDatabase.db";

    internal static LibraryLocation ForUser(string local)
    {
        string documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
#if LIBRARY_MSIX_TEST
        string name = Windows.ApplicationModel.Package.Current.Id.Name;
        if (string.IsNullOrEmpty(documents) || !name.StartsWith("Sincerus.LibraryTest.", StringComparison.Ordinal))
            throw new UnauthorizedAccessException();
        documents = Path.Combine(documents, name);
#endif
        return new(string.IsNullOrEmpty(documents) ? null : Path.Combine(documents, "OriginalSoundPlayer", "DataBase"), local);
    }

    internal string Preferred => Documents ?? Local;
    internal string PreferredPath => Path.Combine(Preferred, ActiveFile);
    internal string LocalPath => Path.Combine(Local, ActiveFile);

    internal string? FindActive(bool requireUnique)
    {
        string preferred = PreferredPath;
        string local = LocalPath;
        if (!Exists(preferred)) return Exists(local) ? local : null;
        if (requireUnique && !string.Equals(preferred, local, StringComparison.OrdinalIgnoreCase) && Exists(local))
            throw new InvalidDataException("ambiguous_library");
        return preferred;
    }

    internal string? FindLegacy()
    {
        string preferred = Path.Combine(Preferred, LegacyFile);
        if (Exists(preferred)) return preferred;
        string local = Path.Combine(Local, LegacyFile);
        return Exists(local) ? local : null;
    }

    // LocalState 根由当前包提供，根本身可能是系统重解析点。其下及文档目录的每级路径都须核对。
    internal static bool IsLocalFile(string path, string local)
    {
        if (!Path.IsPathFullyQualified(path) || path.Length < 3 || path[1] != ':' ||
            new DriveInfo(path[..3]).DriveType != DriveType.Fixed) throw new InvalidDataException("unsupported_location");
        string full = Path.GetFullPath(path);
        int start = full.StartsWith(local + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            ? local.Length + 1 : 3;
        for (int i = start; i <= full.Length; i++)
        {
            if (i < full.Length && full[i] != Path.DirectorySeparatorChar) continue;
            try
            {
                if ((File.GetAttributes(full[..i]) & (FileAttributes.ReparsePoint | FileAttributes.Offline)) != 0)
                    throw new InvalidDataException("unsupported_location");
            }
            catch (FileNotFoundException) { return false; }
            catch (DirectoryNotFoundException) { return false; }
        }
        return true;
    }

    internal void ValidateAutomationPaths()
    {
        IsLocalFile(PreferredPath, Local);
        IsLocalFile(LocalPath, Local);
        IsLocalFile(Path.Combine(Local, "LibraryAutomation", "player.gate"), Local);
    }

    internal static bool HasJournal(string path) => Exists(path + "-wal") || Exists(path + "-shm") || Exists(path + "-journal");

    // File.Exists 会把拒绝访问也当作不存在，不能因此改选旧库或创建空库。
    internal static bool Exists(string path)
    {
        try { File.GetAttributes(path); return true; }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    internal (string Active, string? Source) SelectForPlayer()
    {
        if (FindActive(requireUnique: false) is { } existing) return (existing, existing);
        string? legacy = FindLegacy();
        string active = PreferredPath;
        try { Directory.CreateDirectory(Preferred); }
        catch (Exception ex) when (Preferred != Local && (ex is IOException or UnauthorizedAccessException))
        {
            active = LocalPath;
        }
        if (HasJournal(active)) throw new IOException($"曲库主文件缺失，请先恢复数据库：{active}");
        return (active, legacy);
    }
}

internal readonly record struct LibraryVersions(int Main, int Song, int PendingTarget)
{
    internal bool RequiresNewerPlayer(int main, int song) =>
        Main < 0 || Main > main || PendingTarget > main || Song > song;

    internal string? ProbeError(int main, int song)
    {
        if (RequiresNewerPlayer(main, song)) return "client_outdated";
        if (PendingTarget != 0) return "migration_incomplete";
        if (Main < main || Song < song) return "upgrade_required";
        return null;
    }
}
