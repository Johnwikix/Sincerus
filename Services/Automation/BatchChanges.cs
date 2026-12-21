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
        if (item.Proposal.Fields != null) return item.Proposal.Fields.Keys.Any(k => Array.IndexOf(keys, k) >= 0);
        if (item.Proposal.IsLyricsProposal)
            return Array.IndexOf(keys, "lyrics") >= 0 ||
                item.Plan?.Lyrics?.NormalizedTranslation != null && Array.IndexOf(keys, "translation") >= 0;
        return Array.IndexOf(keys, "translation") >= 0;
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
            IEnumerable<string> fields = proposal.Fields != null ? proposal.Fields.Keys :
                proposal.IsLyricsProposal ? (item.Plan?.Lyrics?.NormalizedTranslation != null ? new[] { "lyrics", "translation" } : new[] { "lyrics" }) :
                new[] { "translation" };
            var edit = item.Plan?.Edit;
            bool dependent = edit?.Group != null || edit?.File != null ||
                item.Plan?.Lyrics?.Files != null || item.Plan?.Translation?.File != null ||
                item.Plan?.Lyrics is { NormalizedTranslation: not null, PreviousTranslationChangeId: not null };
            if ((dependent || edit?.Baseline != null) && Selected(item, null) && !fields.All(f => Selected(item, f)))
                throw new InvalidDataException("partial_dependency");
            if (reverse && proposal.IsLyricsProposal && item.Plan?.Lyrics?.NormalizedTranslation != null &&
                Selected(item, "lyrics") && !Selected(item, "translation"))
            {
                bool translationUnreversed = Scalar(db, """
                    SELECT 1 FROM AutomationChange c WHERE c.BatchId=? AND c.Ordinal=? AND c.FieldKey='translation'
                        AND NOT EXISTS(SELECT 1 FROM AutomationChange r WHERE r.ReversesChangeId=c.ChangeId)
                    """, _header.Parent, item.Ordinal) != null;
                if (translationUnreversed) throw new InvalidDataException("partial_dependency");
            }
            int start = entries.Count, offset = changes.Count, errors = conflicts;
            if (error == null && edit?.Group != null && Selected(item, null))
            {
                try { item.Group = GroupEdits.Check(db, _header.Parent, item.Ordinal, proposal.MusicId, edit.Group); }
                catch (InvalidDataException ex) { error = ex.Message; }
            }
            if (error == null && reverse && (edit?.File != null || item.Plan?.Lyrics?.Files != null || item.Plan?.Translation?.File != null) && item.Original == null)
                error = "file_changed";
            foreach (string field in fields)
            {
                if (field is not ("translation" or "lyrics") && Array.IndexOf(LibraryReader.Fields, field) < 0)
                    throw new InvalidDataException("invalid_proposal");
                if (!Selected(item, field))
                {
                    entries.Add(new(item.Ordinal, proposal.MusicId, "not_selected", field));
                    continue;
                }
                var change = InspectField(db, item, track, field, error, out string state);
                if (change != null) changes.Add(change);
                else if (state != "already_undone" && state != "not_applied") conflicts++;
                LyricsPreview? lyricsPreview = entries.Count == start ? BuildLyricsPreview(item, reverse) : null;
                entries.Add(new(item.Ordinal, proposal.MusicId, state, field,
                    field is "translation" or "lyrics" ? null : change?.Before,
                    field is "translation" or "lyrics" ? null : change?.After, Edit: entries.Count == start && edit != null ?
                        edit.Preview(item.Plan!.Before!, proposal, grant.Policy.RequireFileApproval, reverse ? item.Group : null) : null,
                    GroupOperationId: item.Group?.Id, LyricsEdit: lyricsPreview));
            }
            if (edit?.Baseline != null && Selected(item, null))
            {
                var baseline = InspectBaseline(db, item, track, error ?? (conflicts != errors ? "baseline_in_use" : null), out var state);
                if (baseline != null) changes.Add(baseline);
                else if (state != "already_undone" && state != "not_applied") conflicts++;
                entries.Add(new(item.Ordinal, proposal.MusicId, state, "additionalBaseline"));
            }
            // 译轨先单独撤销后，用户可能又补了新译文。恢复原词时不能让触发器清掉它。
            if (reverse && track?.TranslationChangeId != null && item.Plan?.Lyrics?.NormalizedTranslation != null &&
                changes.Count == offset + 1 && changes[offset].Field == "lyrics" && conflicts == errors)
            {
                entries[start] = entries[start] with { State = "translation_dependency" };
                conflicts++;
            }
            // 文件、分组和配套歌词必须整项处理，跳过冲突也不能提交其中一部分字段。
            if ((dependent || item.Plan?.Lyrics?.NormalizedTranslation != null || !reverse && edit?.Baseline != null) &&
                conflicts != errors)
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
            var work = first.Item;
            if (work.Proposal.Fields == null)
            {
                if (work.Files != null)
                {
                    ReleaseSourceHandlesFor(first.Track.Path);
                    work.Files.Swap(db, work.Audio!, token);
                }
                var lyricsChange = group.FirstOrDefault(c => c.Field == "lyrics");
                var translationChange = group.FirstOrDefault(c => c.Field == "translation");
                if (lyricsChange != null) SaveLyrics(db, lyricsChange);
                if (translationChange != null) SaveTranslation(db, translationChange);
                ChangedLyrics.Add(id);
            }
            else
            {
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

    private static LyricsPreview? BuildLyricsPreview(Work item, bool reverse)
    {
        if (item.Plan?.Lyrics is { } lp)
        {
            bool hasFiles = lp.Files is { Length: > 0 };
            long? backup = hasFiles ? lp.Files!.Sum(f => f.BackupBytes) : null;
            return new(lp.Source.Storage, hasFiles ? LyricTasks.SidecarLrcPath(item.Snapshot?.Path ?? "") : null,
                lp.Source.Override && (lp.Source.ExistingSource != "none" || hasFiles && lp.Files!.Any(f => f.Existed)),
                backup, lp.NormalizedTranslation != null,
                hasFiles && lp.NormalizedTranslation != null ? LyricTasks.SidecarTranslatedLrcPath(item.Snapshot?.Path ?? "") : null,
                Instrumental: lp.Source.Instrumental ? true : null);
        }
        if (item.Plan?.Translation is { } tp && item.Plan.Source is { } ts)
        {
            bool hasFile = tp.File != null;
            return new(ts.Storage, hasFile ? LyricTasks.SidecarTranslatedLrcPath(item.Snapshot?.Path ?? "") : null,
                ts.Override && (tp.PreviousChangeId != null || tp.File?.Existed == true),
                tp.File?.BackupBytes, true, hasFile ? LyricTasks.SidecarTranslatedLrcPath(item.Snapshot?.Path ?? "") : null);
        }
        return null;
    }

    private Change? InspectField(sqlite3 db, Work item, TrackSnapshot? track, string field, string? error, out string state)
    {
        bool lyric = field == "translation";
        bool originalLyric = field == "lyrics";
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
            : originalLyric
                ? new BatchSql(db, "SELECT CurrentChangeId,Generation,Lyrics,Source FROM AutomationLyrics WHERE MusicId=?", id)
                : new BatchSql(db, "SELECT CurrentChangeId,Generation,Protected,FileKey FROM AutomationFieldState WHERE MusicId=? AND FieldKey=?", id, field);
        bool found = owner.Next();
        long generation = found ? owner.Number(1) : 0;
        long current = found ? owner.Number(0) : 0;
        string? value = lyric || originalLyric ? (found ? owner.Text(2) : null) : track.RawFields[field];
        if (reverse.HasValue)
        {
            bool restored = generation != expectedGeneration &&
                Scalar(db, "SELECT 1 FROM AutomationChange WHERE RestoresChangeId=? AND Generation=? AND MusicId=? AND FieldKey=?",
                    reverse, generation, id, field) != null;
            if (current != reverse || generation != expectedGeneration && !restored || value != before ||
                !MatchesOwner(item, field, owner.Text(3)))
            {
                state = "ownership_changed";
                return null;
            }
        }
        else if (originalLyric)
        {
            var lp = item.Plan!.Lyrics!;
            if (current != 0 && !lp.Source.Override) { state = "ownership_changed"; return null; }
            before = lp.PreviousLyrics;
            if (value != before) { state = "target_changed"; return null; }
            after = lp.Source.Storage == "file" ? null : lp.NormalizedLyrics;
        }
        else if (lyric)
        {
            var ts = item.Proposal.Lyrics != null ? item.Plan!.Lyrics!.TranslationSource! : item.Plan!.Source!;
            if (current != 0 && !ts.Override) { state = "ownership_changed"; return null; }
            before = item.Proposal.Lyrics != null ? item.Plan!.Lyrics!.PreviousTranslation : item.Plan!.Translation?.PreviousTranslation;
            if (value != before) { state = "target_changed"; return null; }
            string rawText = item.Proposal.Lyrics != null ? item.Plan!.Lyrics!.NormalizedTranslation! : item.Translation!;
            after = ts.Storage == "file" && ts.Source == "file" ? null : rawText;
        }
        else
        {
            if ((current != 0 || found && owner.Number(2) != 0) &&
                (item.Proposal.Intent is null or "fill" || item.Plan?.Edit == null))
            {
                state = "ownership_changed";
                return null;
            }
            before = item.Plan!.Before![field];
            if (value != before) { state = "target_changed"; return null; }
            after = item.Proposal.Fields![field];
            if (item.Plan!.Edit?.Baseline?.Tags.TryGetValue(field, out var disk) == true) before = disk;
        }
        state = "eligible";
        return new(item, track, field, before, after, generation + 1, reverse);
    }

    // 升级前保存的 JSON 不包含 Storage、Override 或 Instrumental。按默认值还原后比较归属。
    private static bool MatchesOwner(Work item, string field, string? payload)
    {
        if (payload == null) return false;
        try
        {
            return field switch
            {
                "lyrics" => JsonSerializer.Deserialize(payload, AutomationJson.Default.AutomationLyricsSource) == item.Plan!.Lyrics!.Source,
                "translation" => JsonSerializer.Deserialize(payload, AutomationJson.Default.TranslationSource) == item.Plan!.Source,
                _ => payload == item.CurrentFileKey
            };
        }
        catch (JsonException) { return false; }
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

    private void SaveLyrics(sqlite3 db, Change change)
    {
        var lp = change.Item.Plan!.Lyrics!;
        bool reverse = change.Reverse != null;
        long? restores = reverse && lp.PreviousChangeId != null ? lp.PreviousChangeId : null;
        long id = Record(db, change, restores);
        string source = reverse && lp.PreviousSource != null
            ? lp.PreviousSource
            : JsonSerializer.Serialize(lp.Source, AutomationJson.Default.AutomationLyricsSource);
        string? text = reverse ? lp.PreviousLyrics : change.After;
        int format = text == null ? 0 : (int)new Lyrics.LyricsParser().Detect(text);
        long? changeId = reverse ? lp.PreviousChangeId : id;
        RequireOne(db, """
            INSERT INTO AutomationLyrics(MusicId,Source,Lyrics,LyricsFormat,CurrentChangeId,Generation) VALUES(?,?,?,?,?,?)
            ON CONFLICT(MusicId) DO UPDATE SET Source=excluded.Source,Lyrics=excluded.Lyrics,
                LyricsFormat=excluded.LyricsFormat,CurrentChangeId=excluded.CurrentChangeId,Generation=excluded.Generation
            """, change.Track.Track.MusicId, source, text, format, changeId, change.Generation);
    }

    private void SaveTranslation(sqlite3 db, Change change)
    {
        bool reverse = change.Reverse != null;
        bool fromLyrics = change.Item.Proposal.Lyrics != null;
        var ts = fromLyrics ? change.Item.Plan!.Lyrics!.TranslationSource! : change.Item.Plan!.Source!;
        string? prevSource = fromLyrics ? change.Item.Plan!.Lyrics!.PreviousTranslationSource : change.Item.Plan!.Translation?.PreviousSource;
        long? prevChangeId = fromLyrics ? change.Item.Plan!.Lyrics!.PreviousTranslationChangeId : change.Item.Plan!.Translation?.PreviousChangeId;
        string? prevText = fromLyrics ? change.Item.Plan!.Lyrics!.PreviousTranslation : change.Item.Plan!.Translation?.PreviousTranslation;
        // Re-read current generation because SaveLyrics triggers may have bumped AutomationTranslation.Generation.
        string? currentGenText = Scalar(db, "SELECT Generation FROM AutomationTranslation WHERE MusicId=? AND LanguageKey=?",
            change.Track.Track.MusicId, _header.Target);
        long nextGen = (currentGenText == null ? 0 : long.Parse(currentGenText, System.Globalization.CultureInfo.InvariantCulture)) + 1;
        long? restores = reverse && prevChangeId != null ? prevChangeId : null;
        long id = Record(db, change with { Generation = nextGen }, restores);
        string source = reverse && prevSource != null ? prevSource : BatchJson.Serialize(ts);
        string? text = reverse ? prevText : change.After;
        long? changeId = reverse ? prevChangeId : id;
        RequireOne(db, """
            INSERT INTO AutomationTranslation(MusicId,LanguageKey,Source,TranslationLrc,CurrentChangeId,Generation) VALUES(?,?,?,?,?,?)
            ON CONFLICT(MusicId,LanguageKey) DO UPDATE SET Source=excluded.Source,TranslationLrc=excluded.TranslationLrc,
                CurrentChangeId=excluded.CurrentChangeId,Generation=excluded.Generation
            """, change.Track.Track.MusicId, _header.Target, source, text, changeId, nextGen);
    }
}
