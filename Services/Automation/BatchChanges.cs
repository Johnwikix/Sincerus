using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using SQLitePCL;
using static WinUIMusicPlayer.Services.Automation.BatchSql;

namespace WinUIMusicPlayer.Services.Automation;

internal sealed partial class BatchEngine
{
    private sealed record Change(Work Item, TrackSnapshot Track, string Field, string? Before, string? After,
        long Generation, long? Reverse);

    private bool Selected(Work item, string? field)
    {
        if (_header.Parent == null) return true;
        if (_header.OnlyMusicId is { } id && id != item.Proposal.MusicId) return false;
        if (_header.OnlyFields == null) return true;
        string[] keys = _header.OnlyFields.Split(',');
        if (field != null) return Array.IndexOf(keys, field) >= 0;
        return item.Proposal.Fields?.Keys.Any(k => Array.IndexOf(keys, k) >= 0) ?? Array.IndexOf(keys, "translation") >= 0;
    }

    private List<BatchEntry> ExecuteBlock(sqlite3 db, CancellationToken token)
    {
        var entries = new List<BatchEntry>();
        var changes = new List<Change>();
        var current = Capture(db);
        bool reverse = _header.Parent != null;
        int conflicts = 0;
        foreach (var item in _work)
        {
            var proposal = item.Proposal;
            var track = current.GetValueOrDefault(proposal.MusicId);
            string? error = Selected(item, null) ? Conflict(item, track) : null;
            IEnumerable<string> fields = proposal.Fields is null ? new[] { "translation" } : proposal.Fields.Keys;
            var edit = item.Plan?.Edit;
            bool dependent = edit?.Group != null || edit?.File != null;
            if ((dependent || edit?.Baseline != null) && Selected(item, null) && !fields.All(f => Selected(item, f)))
                throw new InvalidDataException("partial_dependency");
            int start = entries.Count, offset = changes.Count, errors = conflicts;
            if (error == null && edit?.Group != null && Selected(item, null))
            {
                try { item.Group = GroupEdits.Check(db, _header.Parent, item.Ordinal, proposal.MusicId, edit.Group); }
                catch (InvalidDataException ex) { error = ex.Message; }
            }
            if (error == null && reverse && edit?.File != null && item.Original == null) error = "file_changed";
            foreach (string field in fields)
            {
                if (field != "translation" && Array.IndexOf(LibraryReader.Fields, field) < 0)
                    throw new InvalidDataException("invalid_proposal");
                if (!Selected(item, field))
                {
                    entries.Add(new(item.Ordinal, proposal.MusicId, "not_selected", field));
                    continue;
                }
                var change = InspectField(db, item, track, field, error, out string state);
                if (change != null) changes.Add(change);
                else if (state != "already_undone" && state != "not_applied") conflicts++;
                entries.Add(new(item.Ordinal, proposal.MusicId, state, field,
                    field == "translation" ? null : change?.Before,
                    field == "translation" ? null : change?.After, Edit: entries.Count == start && edit != null ?
                        edit.Preview(item.Plan!.Before!, proposal, grant.Policy.RequireFileApproval, reverse ? item.Group : null) : null, GroupOperationId: item.Group?.Id));
            }
            if (edit?.Baseline != null && Selected(item, null))
            {
                var baseline = InspectBaseline(db, item, track, error ?? (conflicts != errors ? "baseline_in_use" : null), out var state);
                if (baseline != null) changes.Add(baseline);
                else if (state != "already_undone" && state != "not_applied") conflicts++;
                entries.Add(new(item.Ordinal, proposal.MusicId, state, "additionalBaseline"));
            }
            // 文件替换和分组只接受完整的一首歌。跳过冲突也不能提交其中一部分字段。
            if ((dependent || !reverse && edit?.Baseline != null) && conflicts != errors)
            {
                changes.RemoveRange(offset, changes.Count - offset);
                for (int index = start; index < entries.Count; index++)
                    if (entries[index].State == "eligible") entries[index] = entries[index] with { State = "dependency_conflict" };
            }
        }
        if (_command.Action == "undo-plan") return entries;
        if (conflicts > 0 && _header.OnConflict == "pause")
        {
            _header = _header with { State = "paused" };
            return entries;
        }

        Charge(db, 0, 0, reverse ? 0 : changes.Count, reverse ? changes.Count : 0);
        foreach (var group in changes.GroupBy(c => c.Item))
        {
            var first = group.First();
            int id = first.Track.Track.MusicId;
            if (first.Field == "translation")
            {
                SaveTranslation(db, first);
                ChangedLyrics.Add(id);
            }
            else
            {
                var work = first.Item;
                work.Files?.Swap(db, work.Audio!, token);
                SaveFields(db, group.ToList());
                if (work.Group != null)
                {
                    work.GroupOperationId = GroupEdits.Apply(db, _header.BatchId, work.Ordinal, id, work.Group, work.Plan!.Edit!.Group!.Impact);
                    foreach (var member in work.Group.Before.Members)
                    {
                        ChangedTracks.Add(member.Id);
                        ChangedLyrics.Add(member.Id);
                    }
                    GroupsChanged = true;
                }
            }
            ChangedTracks.Add(id);
        }
        for (int i = 0; i < entries.Count; i++)
        {
            if (entries[i].State != "eligible") continue;
            var work = _work.First(w => w.Ordinal == entries[i].Ordinal);
            entries[i] = entries[i] with { State = reverse ? "restored" : "applied",
                GroupOperationId = work.GroupOperationId, FileState = work.Files == null ? null : reverse ? "restored" : "backed_up" };
        }
        foreach (var item in _work)
        {
            string summary = string.Join(",", entries.Where(e => e.Ordinal == item.Ordinal).Select(e => e.Field + "=" + e.State));
            if (reverse)
                RequireOne(db, "INSERT INTO AutomationItem(BatchId,Ordinal,Target,Payload,Result) VALUES(?,?,?,?,?)",
                    _header.BatchId, item.Ordinal, item.Ordinal.ToString(System.Globalization.CultureInfo.InvariantCulture), "{}", summary);
            else
                RequireOne(db, "UPDATE AutomationItem SET Result=? WHERE BatchId=? AND Ordinal=? AND Result IS NULL",
                    summary, _header.BatchId, item.Ordinal);
        }
        int next = _header.Next + _work.Count;
        int totalConflicts = _header.Conflicts + conflicts;
        _header = _header with
        {
            Next = next, Changed = _header.Changed + changes.Count, Conflicts = totalConflicts,
            State = next < _header.Count ? "applying" : totalConflicts == 0 ? "completed" : "completed_with_conflicts"
        };
        return entries;
    }

    private Change? InspectField(sqlite3 db, Work item, TrackSnapshot? track, string field, string? error, out string state)
    {
        bool lyric = field == "translation";
        int id = item.Proposal.MusicId;
        long? reverse = null;
        long expectedGeneration = 0;
        string? before = null, after = null;
        if (_header.Parent != null)
        {
            using var original = new BatchSql(db, """
                SELECT c.ChangeId,c.AfterValue,c.BeforeValue,c.Generation,
                    EXISTS(SELECT 1 FROM AutomationChange r WHERE r.ReversesChangeId=c.ChangeId)
                FROM AutomationChange c WHERE c.BatchId=? AND c.Ordinal=? AND c.FieldKey=? AND c.MusicId=?
                """, _header.Parent, item.Ordinal, field, id);
            if (!original.Next()) { state = "not_applied"; return null; }
            if (original.Number(4) != 0) { state = "already_undone"; return null; }
            reverse = original.Number(0);
            before = original.Text(1);
            after = original.Text(2);
            expectedGeneration = original.Number(3);
        }
        if (error != null || track == null) { state = error ?? "target_changed"; return null; }
        using var owner = lyric
            ? new BatchSql(db, "SELECT CurrentChangeId,Generation,TranslationLrc,Source FROM AutomationTranslation WHERE MusicId=? AND LanguageKey=?",
                id, _header.Target)
            : new BatchSql(db, "SELECT CurrentChangeId,Generation,Protected,FileKey FROM AutomationFieldState WHERE MusicId=? AND FieldKey=?", id, field);
        bool found = owner.Next();
        long generation = found ? owner.Number(1) : 0;
        long current = found ? owner.Number(0) : 0;
        string? value = lyric ? (found ? owner.Text(2) : null) : track.RawFields[field];
        if (reverse.HasValue)
        {
            bool restored = !lyric && generation != expectedGeneration &&
                Scalar(db, "SELECT 1 FROM AutomationChange WHERE RestoresChangeId=? AND Generation=? AND MusicId=? AND FieldKey=?",
                    reverse, generation, id, field) != null;
            if (current != reverse || generation != expectedGeneration && !restored || value != before ||
                owner.Text(3) != (lyric ? BatchJson.Serialize(item.Plan!.Source!) : item.CurrentFileKey))
            {
                state = "ownership_changed";
                return null;
            }
        }
        else
        {
            if ((current != 0 || !lyric && found && owner.Number(2) != 0) &&
                (lyric || item.Proposal.Intent is null or "fill" || item.Plan?.Edit == null))
            {
                state = "ownership_changed";
                return null;
            }
            before = lyric ? null : item.Plan!.Before![field];
            if (value != before) { state = "target_changed"; return null; }
            after = lyric ? item.Translation! : item.Proposal.Fields![field];
            if (!lyric && item.Plan!.Edit?.Baseline?.Tags.TryGetValue(field, out var disk) == true) before = disk;
        }
        state = "eligible";
        return new(item, track, field, before, after, generation + 1, reverse);
    }

    internal bool GroupsChanged { get; private set; }

    private Change? InspectBaseline(sqlite3 db, Work item, TrackSnapshot? track, string? error, out string state)
    {
        var edit = item.Plan!.Edit!;
        var baseline = edit.Baseline!;
        long? reverse = null;
        if (_header.Parent != null)
        {
            using var original = new BatchSql(db, """
                SELECT c.ChangeId,EXISTS(SELECT 1 FROM AutomationChange r WHERE r.ReversesChangeId=c.ChangeId)
                FROM AutomationChange c WHERE c.BatchId=? AND c.Ordinal=? AND c.FieldKey='additionalBaseline'
                """, _header.Parent, item.Ordinal);
            if (!original.Next()) { state = "not_applied"; return null; }
            if (original.Number(1) != 0) { state = "already_undone"; return null; }
            reverse = original.Number(0);
        }
        if (error != null || track == null) { state = error ?? "target_changed"; return null; }
        if (reverse != null)
        {
            if (item.BaselineChanged || !track.Track.AdditionalMetadataRead || item.CurrentFileKey != (item.Original?.AfterKey ?? item.Plan.FileKey))
            { state = "baseline_in_use"; return null; }
            foreach (var pair in baseline.Tags)
            {
                var origin = track.Origins.GetValueOrDefault(pair.Key);
                if (item.Proposal.Fields!.ContainsKey(pair.Key))
                {
                    // 本块尚未补偿的补丁已逐项通过 InspectField。此前已撤销的补丁也必须保持撤销时的代次。
                    string? restored = Scalar(db, """
                        SELECT r.Generation FROM AutomationChange c JOIN AutomationChange r ON r.ReversesChangeId=c.ChangeId
                        WHERE c.BatchId=? AND c.Ordinal=? AND c.FieldKey=?
                        """, _header.Parent, item.Ordinal, pair.Key);
                    if (restored == null) continue;
                    if (origin == null || origin.Generation.ToString(System.Globalization.CultureInfo.InvariantCulture) != restored ||
                        origin.Owner != null || track.RawFields[pair.Key] != pair.Value)
                    { state = "baseline_in_use"; return null; }
                    continue;
                }
                long expected = (edit.Origins.GetValueOrDefault(pair.Key)?.Generation ?? 0) + 1;
                if (track.RawFields[pair.Key] != pair.Value || origin is not { Owner: null, Protected: false } ||
                    origin.Generation != expected)
                { state = "baseline_in_use"; return null; }
            }
        }
        state = "eligible";
        string snapshot = JsonSerializer.Serialize(baseline, AutomationJson.Default.TagBaseline);
        return new(item, track, "additionalBaseline", reverse == null ? null : snapshot, reverse == null ? snapshot : null, 1, reverse);
    }

    private long Record(sqlite3 db, Change change, long? restores = null)
    {
        RequireOne(db, """
            INSERT INTO AutomationChange(BatchId,Ordinal,MusicId,FieldKey,BeforeValue,AfterValue,Generation,ReversesChangeId,CreatedUtc,RestoresChangeId)
            VALUES(?,?,?,?,?,?,?,?,?,?)
            """, _header.BatchId, change.Item.Ordinal, change.Item.Proposal.MusicId, change.Field, change.Before,
            change.After, change.Generation, change.Reverse, Now, restores);
        return raw.sqlite3_last_insert_rowid(db);
    }

    private void SaveFields(sqlite3 db, List<Change> fields)
    {
        var track = fields[0].Track.Track;
        Work item = fields[0].Item;
        var plan = item.Plan!;
        var values = new Dictionary<string, string?>();
        bool reverse = _header.Parent != null;
        var read = fields.Find(c => c.Field == "additionalBaseline");
        if (read != null && !reverse)
        {
            foreach (var tag in plan.Edit!.Baseline!.Tags) values.Add(tag.Key, tag.Value);
            Record(db, read);
        }
        foreach (var change in fields)
            if (change != read) values[change.Field] = change.After;
        if (read != null && reverse)
            foreach (var tag in plan.Edit!.Baseline!.Unread) values[tag.Key] = tag.Value;

        string columns = string.Join(",", values.Keys.Select(k => MetadataEdits.Column(k) + "=?"));
        var args = new List<object?>(values.Values);
        if (read != null) columns += reverse ? ",AdditionalMetadataRead=0" : ",AdditionalMetadataRead=1";
        if (item.Files != null)
        {
            columns += ",UpdateTime=?";
            args.Add(item.Files.LastWriteTicks);
        }
        if (values.ContainsKey("title"))
        {
            columns += ",TitleFromFileName=?";
            args.Add(reverse ? plan.Edit!.TitleFallback : 0);
        }
        args.Add(track.MusicId);
        args.Add(track.MetadataRevision);
        RequireOne(db, $"UPDATE Music SET {columns},MetadataRevision=MetadataRevision+1 WHERE Id=? AND MetadataRevision=?", args.ToArray());
        string key = item.Files?.AfterKey ?? item.CurrentFileKey!;
        if (item.Files != null)
            Execute(db, "UPDATE AutomationFieldState SET FileKey=? WHERE MusicId=? AND FileKey=? AND CurrentChangeId IS NOT NULL",
                key, track.MusicId, item.CurrentFileKey);
        foreach (var change in fields)
        {
            if (change == read) continue;
            var origin = plan.Edit?.Origins.GetValueOrDefault(change.Field);
            long id = Record(db, change, reverse && origin is { Owner: not null, Protected: false } ? origin.Owner : null);
            string? diskValue = origin?.Owner != null ? origin.FileValue :
                plan.Edit?.OriginalTags?.GetValueOrDefault(change.Field) ?? plan.Before![change.Field];
            int? fallback = change.Field == "title" ? origin?.FileFallback ?? plan.Edit?.TitleFallback : null;
            if (change.Field == "title" && origin?.Owner == null && plan.Edit?.OriginalTags != null)
                fallback = string.IsNullOrWhiteSpace(diskValue) ? 1 : 0;
            if (!reverse && item.Files != null)
            {
                diskValue = change.After;
                if (change.Field == "title") fallback = 0;
            }
            RequireOne(db, """
                INSERT INTO AutomationFieldState(MusicId,FieldKey,Generation,CurrentChangeId,FileKey,Protected,FileValue,FileFallback)
                VALUES(?,?,?,?,?,?,?,?)
                ON CONFLICT(MusicId,FieldKey) DO UPDATE SET Generation=excluded.Generation,
                    CurrentChangeId=excluded.CurrentChangeId,FileKey=excluded.FileKey,Protected=excluded.Protected,
                    FileValue=excluded.FileValue,FileFallback=excluded.FileFallback
                """, track.MusicId, change.Field, change.Generation, reverse ? origin?.Owner : id, key,
                reverse && origin?.Protected == true ? 1 : 0, diskValue, fallback);
        }
        if (read != null)
        {
            // 即使本次只补一个标签，也要跟踪其余五项从补读开始的代次，避免 ABA 后回退已读标记。
            foreach (string name in MetadataEdits.Additional)
            {
                if (item.Proposal.Fields!.ContainsKey(name)) continue;
                long generation = (read.Track.Origins.GetValueOrDefault(name)?.Generation ?? 0) + 1;
                RequireOne(db, """
                    INSERT INTO AutomationFieldState(MusicId,FieldKey,Generation,Protected) VALUES(?,?,?,0)
                    ON CONFLICT(MusicId,FieldKey) DO UPDATE SET Generation=excluded.Generation,Protected=0,
                        CurrentChangeId=NULL,FileKey=NULL,FileValue=NULL,FileFallback=NULL
                    """, track.MusicId, name, generation);
            }
            if (reverse) Record(db, read);
        }
    }

    private void SaveTranslation(sqlite3 db, Change change)
    {
        long id = Record(db, change);
        RequireOne(db, """
            INSERT INTO AutomationTranslation(MusicId,LanguageKey,Source,TranslationLrc,CurrentChangeId,Generation) VALUES(?,?,?,?,?,?)
            ON CONFLICT(MusicId,LanguageKey) DO UPDATE SET Source=excluded.Source,TranslationLrc=excluded.TranslationLrc,
                CurrentChangeId=excluded.CurrentChangeId,Generation=excluded.Generation
            """, change.Track.Track.MusicId, _header.Target, BatchJson.Serialize(change.Item.Plan!.Source!), change.After,
            change.Reverse == null ? id : null, change.Generation);
    }
}
