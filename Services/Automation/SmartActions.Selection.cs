using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using SQLitePCL;

namespace WinUIMusicPlayer.Services.Automation;

internal static partial class SmartActions
{
    private static SmartRule ReadRule(SmartCommand command, FileStream? file)
    {
        if (file != null)
        {
            if (file.Length > 65536) throw new InvalidDataException("too_large");
            using var document = JsonDocument.Parse(file, new JsonDocumentOptions { AllowDuplicateProperties = false, MaxDepth = 6 });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Any(p => p.Value.ValueKind == JsonValueKind.Null))
                throw new InvalidDataException("invalid_arguments");
            return (root.Deserialize(AutomationJson.Default.SmartRule) ?? throw new InvalidDataException("invalid_arguments"))
                .Normalize(command.Limit);
        }

        List<SmartCondition> filters = [];
        if (command.Genre is { } genre) filters.Add(new("genre", "contains",
            JsonSerializer.SerializeToElement(genre, AutomationJson.Default.String)));
        if (command.MinBitDepth is int depth) filters.Add(new("bitDepth", "gte",
            JsonSerializer.SerializeToElement(depth, AutomationJson.Default.Int32)));
        if (command.NotPlayedDays is int days) filters.Add(new("notPlayedDays", "gte",
            JsonSerializer.SerializeToElement(days, AutomationJson.Default.Int32)));
        if (command.SourceId is int source) filters.Add(new("sourceId", "eq",
            JsonSerializer.SerializeToElement(source, AutomationJson.Default.Int32)));
        if (command.Favorite is bool favorite) filters.Add(new("favorite", "eq",
            JsonSerializer.SerializeToElement(favorite, AutomationJson.Default.Boolean)));
        return new SmartRule(1, All: filters.ToArray()).Normalize(command.Limit);
    }

    private sealed record Selection(int Matched, List<SmartTrack> Tracks);

    // 只从白名单拼入列和比较符。先按版本过滤，再在合格版本内优先用户指定版本。
    private static Selection Select(sqlite3 db, SmartRule rule, long asOf, CancellationToken token)
    {
        var conditions = rule.All ?? rule.Any!;
        var sorts = rule.OrderBy!;
        bool history = conditions.Any(c => c.Field is "hasHistory" or "notPlayedDays") ||
            sorts.Any(s => s.Field == "lastPlayed");
        List<object?> values = [];
        string Predicate(SmartCondition c)
        {
            if (c.Field is "genre" or "format")
            {
                string column = c.Field == "genre" ? "NULLIF(m.Genre,'')" : "NULLIF(ltrim(m.Extension,'.'),'')";
                values.Add(c.Value.GetString());
                return c.Op == "contains" ? $"instr(lower({column}),lower(?))>0" : $"{column}=? COLLATE NOCASE";
            }
            if (c.Field is "favorite" or "hasHistory")
            {
                values.Add(c.Value.GetBoolean() ? 1 : 0);
                return c.Field == "favorite" ? "COALESCE(s.IsFavorite,0)=?" : "(h.LastPlayed IS NOT NULL)=?";
            }
            string compare = c.Op switch
            {
                "eq" => "=", "gte" => ">=", "lte" => "<=", "gt" => ">", "lt" => "<",
                _ => throw new InvalidDataException("invalid_arguments")
            };
            if (c.Field == "notPlayedDays")
            {
                values.Add(DateTimeOffset.FromUnixTimeSeconds(asOf).UtcTicks);
                values.Add(c.Value.GetInt32());
                string days = $"((?-h.LastPlayed)/864000000000){compare}?";
                return c.Op is "gt" or "gte" ? $"(h.LastPlayed IS NULL OR {days})" : days;
            }
            string field = c.Field switch
            {
                "bitDepth" => "NULLIF(m.BitDepth,0)", "sourceId" => "COALESCE(m.SourceId,0)", "year" => "NULLIF(m.Year,0)",
                _ => throw new InvalidDataException("invalid_arguments")
            };
            values.Add(c.Value.GetInt32());
            return field + compare + "?";
        }

        string predicate = conditions.Length == 0 ? "1" : string.Join(rule.All == null ? " OR " : " AND ", conditions.Select(Predicate));
        string order = string.Join(",", sorts.Select(s => (s.Field switch
        {
            "lastPlayed" => "LastPlayed", "title" => "Title COLLATE NOCASE", "artist" => "Author COLLATE NOCASE",
            "year" => "Year", _ => throw new InvalidDataException("invalid_arguments")
        }) + (s.Direction == "asc" ? " ASC" : " DESC")));
        string join = history ? """
            LEFT JOIN (SELECT MusicId,MAX(StartedAt) AS LastPlayed FROM PlaybackHistory WHERE StartedAt>0 GROUP BY MusicId) h
            ON h.MusicId=m.Id
            """ : "";
        using var row = new BatchSql(db, $"""
            WITH matches AS (
                SELECT m.Id,m.SongId,COALESCE(m.SourceId,0) AS SourceId,m.Title,m.Author,m.Year,
                       {(history ? "h.LastPlayed" : "NULL")} AS LastPlayed,
                       row_number() OVER (PARTITION BY m.SongId ORDER BY (s.PreferredMusicId=m.Id) DESC,m.Id) AS choice
                FROM Music m JOIN Song s ON s.Id=m.SongId AND s.MergedIntoSongId IS NULL
                {join}
                WHERE m.SongId>0 AND COALESCE(m.IsDetached,0)=0 AND COALESCE(m.IsCueContainer,0)=0
                  AND (COALESCE(m.CueTrackNo,0)=0 OR m.CueMappingActive=1)
                  AND (COALESCE(m.SourceId,0)=0 AND COALESCE(m.IsMissing,0)=0 OR
                       m.SourceId IN (SELECT Id FROM WebDavSource WHERE Enabled=1))
                  AND ({predicate})
            )
            SELECT Id,SongId,SourceId,count(*) OVER () FROM matches WHERE choice=1 ORDER BY {order},Id LIMIT ?
            """, [.. values, rule.Limit]);
        var result = new List<SmartTrack>();
        int matched = 0;
        while (row.Next(token))
        {
            result.Add(new(row.Int(0), row.Int(1), row.Int(2)));
            matched = row.Int(3);
        }
        return new(matched, result);
    }
}
