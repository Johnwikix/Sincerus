using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;

namespace WinUIMusicPlayer.Utils;

internal static partial class MusicPlaylistFile
{
    private const string ExtInfoPrefix = "#EXTINF:";
    private const string CuePrefix = "#OSP-CUE:";
    private const string CueStartPrefix = "#EXTVLCOPT:start-time=";
    private const string CueStopPrefix = "#EXTVLCOPT:stop-time=";

    internal readonly partial record struct Entry(string Path, string? ExtInfo, string? Cue, string? CueStart, string? CueStop)
    {
        internal bool IsCueSheet => Cue is null && !IsRemote(Path) &&
            System.IO.Path.GetExtension(Path).Equals(".cue", StringComparison.OrdinalIgnoreCase);

        internal bool TryGetCue(out int track, out string path)
        {
            track = 0;
            path = "";
            if (Cue is null) return false;
            int separator = Cue.IndexOf('|');
            if (separator <= 0 || !int.TryParse(Cue.AsSpan(0, separator), NumberStyles.None, CultureInfo.InvariantCulture, out track) ||
                track <= 0) return false;
            if (IsRemote(Path) || !System.IO.Path.IsPathFullyQualified(Path)) return false;
            string reference = Cue[(separator + 1)..];
            if (reference.Length == 0 || Normalize(reference, System.IO.Path.GetDirectoryName(Path)) is not { } fullPath ||
                IsRemote(fullPath) || !System.IO.Path.GetExtension(fullPath).Equals(".cue", StringComparison.OrdinalIgnoreCase)) return false;
            path = fullPath;
            return true;
        }
    }

    internal static void WriteEntry(StringBuilder output, Entry entry)
    {
        if (entry.ExtInfo is not null) output.AppendLine(ExtInfoPrefix + entry.ExtInfo);
        if (entry.Cue is not null) output.AppendLine(CuePrefix + entry.Cue);
        if (entry.CueStart is not null) output.AppendLine(CueStartPrefix + entry.CueStart);
        if (entry.CueStop is not null) output.AppendLine(CueStopPrefix + entry.CueStop);
        output.AppendLine(entry.Path);
    }

    internal static void WriteEntry(StringBuilder output, string title, string author, TimeSpan duration, int cueTrackNo,
        string cuePath, long startSample, long endSample, int sampleRate, string path, string? pathOverride = null)
    {
        string label = $"{author} - {title}".Replace('\r', ' ').Replace('\n', ' ');
        output.AppendLine(FormattableString.Invariant($"{ExtInfoPrefix}{duration.TotalSeconds:0.###},{label}"));
        if (cueTrackNo > 0 && sampleRate > 0)
        {
            output.AppendLine(FormattableString.Invariant($"{CuePrefix}{CueMarker(cueTrackNo, cuePath, path)}"));
            output.AppendLine(FormattableString.Invariant($"{CueStartPrefix}{(double)startSample / sampleRate:0.#########}"));
            output.AppendLine(FormattableString.Invariant($"{CueStopPrefix}{(double)endSample / sampleRate:0.#########}"));
        }
        output.AppendLine(pathOverride ?? path);
    }

    internal static List<Entry> Parse(string content, string sourcePath) =>
        ParseWithBaseDirectory(content, Path.GetDirectoryName(sourcePath));

    internal static List<Entry> ParseWithBaseDirectory(string content, string? baseDirectory, CancellationToken token = default)
    {
        using var reader = new StringReader(content);
        if (!string.Equals(reader.ReadLine()?.TrimStart('\uFEFF').Trim(), "#EXTM3U", StringComparison.OrdinalIgnoreCase))
            throw new FormatException("The playlist must start with #EXTM3U.");

        string? directory = string.IsNullOrWhiteSpace(baseDirectory) ? null : baseDirectory;
        List<Entry> result = [];
        string? extInfo = null, cue = null, start = null, stop = null;
        while (reader.ReadLine() is { } line)
        {
            token.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(line)) continue;
            if (line.StartsWith(ExtInfoPrefix, StringComparison.OrdinalIgnoreCase)) extInfo = line[ExtInfoPrefix.Length..];
            else if (line.StartsWith(CuePrefix, StringComparison.OrdinalIgnoreCase)) cue = line[CuePrefix.Length..];
            else if (line.StartsWith(CueStartPrefix, StringComparison.OrdinalIgnoreCase)) start = line[CueStartPrefix.Length..];
            else if (line.StartsWith(CueStopPrefix, StringComparison.OrdinalIgnoreCase)) stop = line[CueStopPrefix.Length..];
            else if (line[0] != '#')
            {
                result.Add(new(Normalize(line, directory) ?? line, extInfo, cue, start, stop));
                extInfo = cue = start = stop = null;
            }
        }
        return result;
    }

    internal static string NormalizeSourcePath(string path) => Path.GetFullPath(WithoutExtendedPrefix(path));

    internal static string? NormalizeLocalPath(string path) => Normalize(path) is { } value && !IsRemote(value) ? value : null;

    private static string? Normalize(string path, string? directory = null)
    {
        if (path.Contains("://", StringComparison.Ordinal) && Uri.TryCreate(path, UriKind.Absolute, out var uri))
        {
            if (!uri.IsFile) return path;
            path = uri.LocalPath;
        }
        path = WithoutExtendedPrefix(path);
        // Drive-relative paths depend on process state rather than the playlist directory.
        if (path.Length >= 2 && path[1] == ':' && !Path.IsPathFullyQualified(path)) return null;
        if (path.StartsWith(@"\\.\", StringComparison.Ordinal) || path.StartsWith(@"\\?\", StringComparison.Ordinal))
            return null;
        try
        {
            if (Path.IsPathFullyQualified(path)) return Path.GetFullPath(path);
            return directory is null ? null : Path.GetFullPath(path, directory);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    private static string WithoutExtendedPrefix(string path)
    {
        if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) return @"\\" + path[8..];
        if (path.Length >= 7 && path.StartsWith(@"\\?\", StringComparison.Ordinal) && path[5] == ':') return path[4..];
        return path;
    }

    internal static bool IsRemote(string path) => path.Contains("://", StringComparison.Ordinal);

    internal static bool MatchesScope(string path, int scope)
    {
        if (scope == -1) return true;
        if (!IsRemote(path)) return scope == 0;
        if (scope == -2) return true;
        int host = path.IndexOf("://", StringComparison.Ordinal) + 3;
        int end = path.IndexOf('/', host);
        return end > host && int.TryParse(path.AsSpan(host, end - host), NumberStyles.None, CultureInfo.InvariantCulture, out int sourceId) &&
            sourceId == scope;
    }

    internal static string DisplayTitle(Entry entry) =>
        MusicPlaylistEntry.ExtInfoTitle(entry.ExtInfo) ?? MusicPlaylistEntry.FileName(entry.Path);

    internal static string CueMarker(int track, string cuePath, string audioPath)
    {
        string reference = string.Equals(Path.GetDirectoryName(audioPath), Path.GetDirectoryName(cuePath), StringComparison.OrdinalIgnoreCase)
            ? MusicPlaylistEntry.FileName(cuePath) : cuePath;
        return FormattableString.Invariant($"{track}|{reference}");
    }

    internal readonly partial record struct TrackKey(string Path, int CueTrack, string CuePath)
    {
        internal static TrackKey? From(string path, string cuePath, int cueTrackNo, bool cueMappingActive)
        {
            if (cueTrackNo > 0 && !cueMappingActive) return null;
            string? audio = Normalize(path);
            if (audio is null) return null;
            if (cueTrackNo <= 0) return new(PathKey(audio), 0, "");
            string? cue = Normalize(cuePath, System.IO.Path.GetDirectoryName(audio));
            return cue is null ? null : new(PathKey(audio), cueTrackNo, PathKey(cue));
        }

        internal static TrackKey? From(Entry entry)
        {
            string? path = Normalize(entry.Path);
            if (path is null) return null;
            string key = PathKey(path);
            if (entry.Cue is null) return new(key, 0, "");
            return entry.TryGetCue(out int track, out string cuePath) ? new(key, track, PathKey(cuePath)) : null;
        }
    }

    private static string PathKey(string path) => IsRemote(path) ? path : path.ToUpperInvariant();

    internal static bool MatchesCueRange(Entry entry, long startSample, long endSample, int sampleRate) =>
        MatchesCueRange(entry.CueStart, entry.CueStop, startSample, endSample, sampleRate);

    internal static bool MatchesCueRange(string? start, string? stop, long startSample, long endSample, int rate) =>
        MusicPlaylistEntry.MatchesCueRange(start, stop, startSample, endSample, rate);
}
