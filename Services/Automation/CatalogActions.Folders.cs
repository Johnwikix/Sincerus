using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SQLitePCL;

namespace WinUIMusicPlayer.Services.Automation;

internal static partial class CatalogActions
{
    private sealed partial class ReadPage
    {
        private const string ExternalRoot = "external://imports";

        private sealed class DirectoryEntry(int source, string path, string name, DirectoryEntry? parent)
        {
            internal int Source => source;
            internal string Path => path;
            internal string Name => name;
            internal DirectoryEntry? Parent => parent;
            internal bool HasChildren;
            internal int Direct;
            internal int Total;
        }

        private static string NormalizeFolder(int source, string path) => source == 0
            ? path.Replace('/', '\\').TrimEnd('\\').ToUpperInvariant() : path.TrimEnd('/');

        private static string? ParentPath(int source, string path)
        {
            if (source == 0)
            {
                int separator = path.LastIndexOf('\\');
                return separator < 2 ? null : path[..separator];
            }
            int scheme = path.IndexOf("://", StringComparison.Ordinal);
            int slash = path.LastIndexOf('/');
            return scheme < 0 || slash <= scheme + 2 ? null : path[..slash];
        }

        // 不显示根路径、WebDAV 权限信息或查询参数。远程目录比较保留大小写。
        private static string FolderName(string name, string fallback)
        {
            if (string.IsNullOrWhiteSpace(name) || name.AsSpan().IndexOfAny('\\', '/', ':') >= 0 ||
                name.AsSpan().IndexOfAny('?', '#', '@') >= 0 || name.Any(char.IsControl)) return fallback;
            return name;
        }

        private CatalogResult Folders(sqlite3 db)
        {
            Dictionary<(int Source, string Path), DirectoryEntry> directories = [];
            var pending = new List<(string Path, string Name)>();
            DirectoryEntry Register(int source, string folder, string rootName, string album, bool root = false)
            {
                string path = NormalizeFolder(source, folder);
                if (directories.TryGetValue((source, path), out var known)) return known;
                DirectoryEntry? parent;
                pending.Clear();
                while (!directories.TryGetValue((source, path), out parent))
                {
                    Token.ThrowIfCancellationRequested();
                    if (pending.Count > 1024) throw new InvalidDataException("too_large");
                    string? upper = ParentPath(source, path);
                    if (source == 0 && upper == null)
                    {
                        if (root)
                        {
                            string key = NormalizeFolder(0, folder);
                            return directories[(0, key)] = new(0, key, FolderName(rootName, "Local"), null);
                        }
                        if (!directories.TryGetValue((0, ExternalRoot), out var external))
                            directories.Add((0, ExternalRoot), external = new(0, ExternalRoot, "External imports", null));
                        return external;
                    }
                    string segment = upper == null ? rootName :
                        source == 0 ? folder.Substring(upper.Length + 1, path.Length - upper.Length - 1) :
                        path.StartsWith("remote://", StringComparison.Ordinal) ? album :
                        Uri.UnescapeDataString(path[(upper.Length + 1)..]);
                    pending.Add((path, FolderName(segment, source == 0 ? "Local" : "Source " + Id(source))));
                    if (upper == null) break;
                    path = upper;
                }

                for (int i = pending.Count - 1; i >= 0; i--)
                {
                    if (parent != null) parent.HasChildren = true;
                    var item = pending[i];
                    parent = directories[(source, item.Path)] = new(source, item.Path, item.Name, parent);
                }
                return parent!;
            }

            if (sourceId is null or 0)
            {
                using var roots = new BatchSql(db, "SELECT Path,Name,Type FROM Folder ORDER BY length(Path),Id");
                while (roots.Next(Token))
                {
                    string path = roots.Text(0) ?? "";
                    if (roots.Text(2) == "external" || path == ExternalRoot)
                        directories.TryAdd((0, ExternalRoot), new(0, ExternalRoot, "External imports", null));
                    else if (path.Length > 0)
                        Register(0, path, FolderName(roots.Text(1) ?? "", Path.GetFileName(path.TrimEnd('\\', '/'))), "", true);
                }
            }

            var sources = new Dictionary<int, string>();
            using (var source = new BatchSql(db, "SELECT Id,Name FROM WebDavSource"))
                while (source.Next(Token)) sources.Add(source.Int(0), source.Text(1) ?? "");

            // 按已索引目录聚合，既不枚举文件系统，也不构造 UI 节点或按曲目复制祖先列表。
            using (var rows = new BatchSql(db, $"""
                SELECT COALESCE(m.SourceId,0),m.FolderPath,MIN(m.Album),COUNT(*) {Visible}
                GROUP BY COALESCE(m.SourceId,0),m.FolderPath
                """, sourceId))
                while (rows.Next(Token))
                {
                    int source = rows.Int(0);
                    string path = rows.Text(1) ?? "";
                    if (source != 0 && path.Length == 0) continue;
                    var item = Register(source, path, sources.GetValueOrDefault(source, ""), rows.Text(2) ?? "");
                    item.Direct += rows.Int(3);
                    for (var ancestor = item; ancestor != null; ancestor = ancestor.Parent)
                        ancestor.Total += rows.Int(3);
                }

            string Key(DirectoryEntry item) => EntityKey(context, "folder", item.Path, item.Source);
            if (command.Command == "folders list")
            {
                var parent = command.Parent == null ? null :
                    directories.Values.FirstOrDefault(item => Key(item) == command.Parent) ?? throw NotFound();
                var children = directories.Values.Where(item => item.Parent == parent)
                    .OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(item => item.Source).ThenBy(item => item.Path, StringComparer.Ordinal).ToList();
                var page = Page(children, Key, out var cursor);
                return new(command.Command, cursor, children.Count, Folders: page.ConvertAll(item =>
                    new CatalogFolder(Key(item), item.Source, item.Name, item.HasChildren,
                        item.Direct, item.Total, item.Path == ExternalRoot)));
            }

            var matches = directories.Values.Where(item => command.FolderKey == null ? item.Name == command.Name :
                Key(item) == command.FolderKey).ToList();
            if (matches.Count == 0) throw NotFound();
            if (matches.Count > 1)
            {
                var keys = matches.Select(Key).Order(StringComparer.Ordinal).ToList();
                var candidates = Page(keys, key => key, out var next);
                return new(command.Command, next, matches.Count, CandidateKeys: candidates);
            }
            var selected = matches[0];
            var tracks = new List<(string Path, string File, CatalogTrack Item)>();
            using var media = new BatchSql(db, $"SELECT {TrackColumns},m.FolderPath,m.Path {Visible}", selected.Source);
            while (media.Next(Token))
            {
                string folder = NormalizeFolder(selected.Source, media.Text(17) ?? "");
                if (!directories.TryGetValue((selected.Source, folder), out var current))
                {
                    if (selected.Path != ExternalRoot) continue;
                }
                else if (current != selected)
                {
                    if (!command.Recursive) continue;
                    while (current != null && current != selected) current = current.Parent;
                    if (current == null) continue;
                }
                tracks.Add((folder, Path.GetFileName(media.Text(18) ?? ""), ReadTrack(media)));
            }
            var comparer = selected.Source == 0 ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            var ordered = tracks.OrderBy(t => t.Path, comparer).ThenBy(t => t.File, comparer)
                .ThenBy(t => t.Item.CueTrackNo).ThenBy(t => t.Item.MusicId).Select(t => t.Item).ToList();
            var output = Page(ordered, track => Id(track.MusicId), out var continuation);
            return new(command.Command, continuation, ordered.Count, Tracks: output);
        }
    }
}
