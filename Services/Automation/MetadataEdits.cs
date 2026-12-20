using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using SQLitePCL;

namespace WinUIMusicPlayer.Services.Automation;

internal sealed record FieldOrigin(long Generation, long? Owner, bool Protected, string? FileKey,
    string? FileValue, int? FileFallback);

internal sealed record TagBaseline(Dictionary<string, string?> Unread, Dictionary<string, string> Tags);

internal sealed record MediaBaseline(string Hash, long Length, Dictionary<string, string> Tags);

internal sealed record GroupRestore(int FromSongId, int ToSongId, bool RemoveCreatedSong, bool RemoveCreatedOverride);

internal sealed record EditPreview(Dictionary<string, string?> Before, bool RequiresApproval, bool AdditionalBaseline,
    bool WriteFile, long? BackupBytes, Dictionary<string, string>? FileBefore, GroupImpact? Group, GroupRestore? RestoreGroup = null);

internal sealed record MetadataPlan(string Title, string Artist, string Album, string PathHash, int? TitleFallback,
    Dictionary<string, FieldOrigin> Origins, TagBaseline? Baseline, MediaBaseline? File, GroupPlan? Group,
    Dictionary<string, string>? OriginalTags)
{
    internal EditPreview Preview(Dictionary<string, string?> before, Proposal proposal, bool requireFileApproval, GroupEdits.Operation? reverse = null) =>
        new(before, requireFileApproval && proposal.WriteFile == true, Baseline != null, File != null, File?.Length, File?.Tags, Group?.Impact,
            reverse == null ? null : new(reverse.Destination, Group!.Impact.SourceSongId, reverse.CreatedSong, reverse.CreatedOverride));
}

internal static class MetadataEdits
{
    internal static readonly string[] Additional = ["albumArtist", "genre", "composer", "lyricist", "conductor", "catalogNumber"];
    internal static bool IsGroup(string field) => field is "title" or "artist" or "album";

    // SQL 标识符也必须来自白名单，不能信任历史计划中的字段名。
    internal static string Column(string field) => field switch
    {
        "artist" => "Author",
        _ when Array.IndexOf(LibraryReader.Fields, field) >= 0 => field,
        _ => throw new InvalidDataException("invalid_proposal")
    };

    internal static void Capture(sqlite3 db, TrackSnapshot track, Proposal proposal, bool planGroups)
    {
        using var row = new BatchSql(db, """
            SELECT FieldKey,Generation,CurrentChangeId,Protected,FileKey,FileValue,FileFallback
            FROM AutomationFieldState WHERE MusicId=? ORDER BY FieldKey
            """, proposal.MusicId);
        while (row.Next())
            track.Origins.Add(row.Text(0)!, new(row.Number(1), row.Number(2) == 0 ? null : row.Number(2),
                row.Number(3) != 0, row.Text(4), row.Text(5), row.Text(6) == null ? null : (int)row.Number(6)));
        if (track.SharedSource) track.Error = "shared_source";
        else if (planGroups && proposal.Intent == "regroup")
        {
            try { track.Group = GroupEdits.Plan(db, track, proposal); }
            catch (InvalidDataException ex) { track.Error = ex.Message; }
        }
    }

    internal static ReadItem Preview(TrackSnapshot track, Proposal proposal, bool requireFileApproval, bool allowFileWrites, CancellationToken token)
    {
        if (proposal.WriteFile == true && !allowFileWrites)
            return new(track.Track with { TaskId = null }, "file_write_disabled");
        // 没有写权限的查询仍可获取不带基线的字段提示。带基线的预演与暂存逐项执行同一检查。
        if (!proposal.Advanced && proposal.TaskId == null)
            return track.Error != null ? new(track.Track, track.Error) : LibraryReader.PreviewFields(track.Track, proposal);
        try
        {
            using var stream = AutomationIdentity.HoldAudio(track.Path, out var key);
            var plan = Prepare(track, proposal, stream, key, token);
            var current = track.Track with { TaskId = proposal.TaskId };
            return proposal.Advanced
                ? new(current, "would_edit", Proposed: proposal.Fields, Edit: plan.Edit!.Preview(plan.Before!, proposal, requireFileApproval))
                : new(current, "would_fill", Proposed: proposal.Fields);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or ArgumentException or UnauthorizedAccessException)
        {
            return new(track.Track with { TaskId = null }, Wire.Failure(ex).Code);
        }
    }

    internal static PlanItem Prepare(TrackSnapshot snapshot, Proposal proposal, FileStream stream, string key, CancellationToken token)
    {
        if (snapshot.Error != null) throw new InvalidDataException(snapshot.Error);
        var track = snapshot.Track;
        var preview = LibraryReader.PreviewFields(track, proposal);
        if (preview.State is not ("would_fill" or "would_edit")) throw new InvalidDataException(preview.State);
        if (proposal.TaskId != Wire.Digest(track.TaskId + key)) throw new InvalidDataException("source_changed");
        var fields = proposal.Fields!;
        var before = fields.Keys.ToDictionary(name => name, name => snapshot.RawFields[name]);
        var origins = new Dictionary<string, FieldOrigin>();
        foreach (string field in fields.Keys.Concat(proposal.ReadTags == true ? Additional : []).Distinct())
        {
            if (!snapshot.Origins.TryGetValue(field, out var origin)) continue;
            if (origin.Owner != null && origin.FileKey != key) throw new InvalidDataException("source_changed");
            if ((origin.Owner != null || origin.Protected) &&
                (proposal.Intent is null or "fill" || !fields.ContainsKey(field)))
                throw new InvalidDataException("ownership_changed");
            origins[field] = origin;
        }

        TagBaseline? baseline = null;
        MediaBaseline? file = null;
        // 旧库的空值并不证明文件标签为空。播放器日后写其他标签时也要沿用实际的磁盘值。
        var tags = AudioTags.Read(stream, snapshot.Path, proposal.WriteFile == true ? fields : null, token);
        var disk = fields.Keys.ToDictionary(k => k, k => tags[k]);
        if (proposal.Intent is null or "fill" && disk.Values.Any(v => !string.IsNullOrWhiteSpace(v)))
            throw new InvalidDataException("present_in_file");
        if (proposal.ReadTags == true)
        {
            var unread = Additional.ToDictionary(k => k, k => snapshot.RawFields[k]);
            if (unread.Values.Any(v => !string.IsNullOrWhiteSpace(v))) throw new InvalidDataException("needs_tag_read");
            if (Additional.Any(k => fields.ContainsKey(k) && tags[k].Length > 0)) throw new InvalidDataException("present_in_file");
            baseline = new(unread, Additional.ToDictionary(k => k, k => tags[k]));
        }
        if (proposal.WriteFile == true)
        {
            if (fields.All(pair => disk[pair.Key] == pair.Value)) throw new InvalidDataException("file_unchanged");
            file = new(AudioTags.Hash(stream, token), stream.Length, disk);
        }
        if (proposal.Intent == "regroup" && snapshot.Group == null) throw new InvalidDataException("group_changed");
        return new(proposal, track.SongId, key, null, before,
            new(track.Title, track.Artist, track.Album, Wire.Digest(snapshot.Path), snapshot.TitleFallback, origins, baseline, file, snapshot.Group, file == null ? disk : null));
    }

    internal static string? Conflict(PlanItem plan, TrackSnapshot track)
    {
        if (track.Error != null) return track.Error;
        if (plan.Edit is not { } edit) return plan.Proposal.Advanced ? "plan_changed" : null;
        if (edit.Group != track.Group) return "group_changed";
        if (edit.TitleFallback != track.TitleFallback && plan.Before!.ContainsKey("title")) return "target_changed";
        foreach (string key in plan.Before!.Keys.Concat(edit.Baseline != null ? Additional : []))
            if (edit.Origins.GetValueOrDefault(key) != track.Origins.GetValueOrDefault(key))
                return "ownership_changed";
        if (edit.Baseline != null && (track.Track.AdditionalMetadataRead ||
            edit.Baseline.Unread.Any(pair => pair.Value != track.RawFields[pair.Key]))) return "baseline_changed";
        return null;
    }
}
