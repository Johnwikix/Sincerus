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
        if (item.Plan?.LyricEdit?.Track == "pronunciation" && Array.IndexOf(keys, "pronunciation") >= 0)
            return field is null or "lyrics";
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
                        edit.Preview(item.Plan!.Before!, proposal, reverse ? item.Group : null) : null,
                    GroupOperationId: item.Group?.Id, LyricsEdit: lyricsPreview));
            }
            if (edit?.Baseline != null && Selected(item, null))
            {
                var baseline = InspectBaseline(db, item, track, error ?? (conflicts != errors ? "baseline_in_use" : null), out var state);
                if (baseline != null) changes.Add(baseline);
                else if (state != "already_undone" && state != "not_applied") conflicts++;
                entries.Add(new(item.Ordinal, proposal.MusicId, state, "additionalBaseline"));
            }
            // 译轨先单独撤销后，用户可能又补了新译文。恢复原词时不能覆盖或失效它。
            if (reverse && item.Plan?.Lyrics?.NormalizedTranslation != null &&
                changes.Count == offset + 1 && changes[offset].Field == "lyrics" && conflicts == errors &&
                track?.TranslationRows?.Any(r =>
                    r.LanguageKey == _header.Target &&
                    r.OriginalSource == Lyrics.LyricsDocumentPolicy.SourceDatabase &&
                    r.OriginalOwnerKind == Lyrics.LyricsDocumentPolicy.OwnerVersion &&
                    r.OriginalOwnerId == item.Proposal.MusicId &&
                    r.Suppressed == 0) == true)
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
                if (first.Track.Track.SongId > 0)
                {
                    using var peers = new BatchSql(db, "SELECT Id FROM Music WHERE SongId=? AND COALESCE(IsDetached,0)=0",
                        first.Track.Track.SongId);
                    while (peers.Next()) ChangedLyrics.Add((int)peers.Number(0));
                }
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
            return new(lp.Source.Storage, hasFiles && item.Plan.LyricEdit?.Track != "pronunciation" ? LyricTasks.SidecarLrcPath(item.Snapshot?.Path ?? "") : null,
                lp.Source.Override && (lp.Source.ExistingSource != "none" || hasFiles && lp.Files!.Any(f => f.Existed)),
                backup, lp.NormalizedTranslation != null,
                hasFiles && lp.NormalizedTranslation != null ? LyricTasks.SidecarTranslatedLrcPath(item.Snapshot?.Path ?? "") : null,
                Instrumental: lp.Source.Instrumental ? true : null,
                IncludesPronunciation: lp.NormalizedPronunciation != null ? true : null,
                PronunciationFile: hasFiles && lp.NormalizedPronunciation != null ? LyricTasks.SidecarPronunciationLrcPath(item.Snapshot?.Path ?? "") : null);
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
        long generation = 0;
        long current = 0;
        string? value;
        bool found = false;
        bool protectedField = false;
        if (originalLyric)
        {
            var lp = item.Plan!.Lyrics!;
            bool isFile = lp.Source.Storage == "file";
            string resKey = isFile
                ? lp.PhysicalFileKeys![0]
                : Lyrics.LyricsDocumentPolicy.DbOriginalVersionKey(id);
            (generation, long? ownerId) = ReadMutationState(db, resKey);
            current = ownerId ?? 0;
            found = generation > 0 || ownerId != null;
            value = isFile ? null : (track.VersionOverrideRow?.Existed == true
                ? (lp.Source.Instrumental && track.VersionOverrideRow.SourceKind == Lyrics.LyricsDocumentPolicy.InstrumentalKind
                    ? null
                    : track.VersionOverrideRow.Lyrics)
                : null);
        }
        else if (lyric)
        {
            bool fromLyrics = item.Proposal.Lyrics != null;
            var ts = fromLyrics ? item.Plan!.Lyrics!.TranslationSource! : item.Plan!.Source!;
            bool isFile = ts.Storage == "file";
            string bindingKey = (fromLyrics ? item.Plan!.Lyrics!.OriginalBindingKey : item.Plan!.Translation?.OriginalBindingKey) ?? "";
            string resKey = isFile
                ? (fromLyrics ? Lyrics.LyricsDocumentPolicy.PhysicalFileKey(item.Plan!.Lyrics!.TranslationPathHash!) : item.Plan!.Translation!.PhysicalFileKeys![0])
                : Lyrics.LyricsDocumentPolicy.DbTranslationKey(id, _header.Target, bindingKey);
            (generation, long? ownerId) = ReadMutationState(db, resKey);
            current = ownerId ?? 0;
            found = generation > 0 || ownerId != null;
            var existingRow = track.TranslationRows?.FirstOrDefault(r =>
                r.LanguageKey == _header.Target && r.OriginalBindingKey == bindingKey);
            value = isFile ? null : existingRow?.TranslationLrc;
        }
        else
        {
            using var owner = new BatchSql(db, "SELECT CurrentChangeId,Generation,Protected,FileKey FROM AutomationFieldState WHERE MusicId=? AND FieldKey=?", id, field);
            found = owner.Next();
            generation = found ? owner.Number(1) : 0;
            current = found ? owner.Number(0) : 0;
            protectedField = found && owner.Number(2) != 0;
            value = track.RawFields[field];
            if (reverse.HasValue && !MatchesOwner(item, field, owner.Text(3)))
            {
                state = "ownership_changed";
                return null;
            }
        }
        if (reverse.HasValue)
        {
            bool restored = generation != expectedGeneration &&
                Scalar(db, "SELECT 1 FROM AutomationChange WHERE RestoresChangeId=? AND Generation=? AND MusicId=? AND FieldKey=?",
                    reverse, generation, id, field) != null;
            if (current != reverse || (generation != expectedGeneration && !restored) || value != before)
            {
                state = "ownership_changed";
                return null;
            }
            if (originalLyric && item.Plan?.Lyrics is { } undoLp && undoLp.Source.Storage != "file" && !undoLp.Source.Instrumental &&
                (track.VersionOverrideRow?.PronunciationLyrics != undoLp.NormalizedPronunciation ||
                    item.Plan.LyricEdit is { } direct && track.VersionOverrideRow?.TranslatedLyrics != direct.NativeTranslation))
            {
                state = "ownership_changed";
                return null;
            }
            if (lyric && item.Proposal.Lyrics != null && item.Plan?.Lyrics?.TranslationSource?.Storage == "file")
            {
                var lpFile = item.Plan.Lyrics;
                string bindingKey = lpFile.OriginalBindingKey ?? "";
                var row = track.TranslationRows?.FirstOrDefault(r =>
                    r.LanguageKey == _header.Target && r.OriginalBindingKey == bindingKey);
                if (row is not { StorageKind: "file", Provenance: "Automation", Suppressed: 0 } ||
                    (lpFile.TranslationFileHashAfter != null && !string.Equals(row.TranslationFileHash, lpFile.TranslationFileHashAfter, StringComparison.Ordinal)))
                {
                    state = "ownership_changed";
                    return null;
                }
            }
            else if (lyric && item.Proposal.Lyrics == null && item.Plan?.Source?.Storage == "file")
            {
                var tpFile = item.Plan.Translation;
                string bindingKey = tpFile?.OriginalBindingKey ?? "";
                var row = track.TranslationRows?.FirstOrDefault(r =>
                    r.LanguageKey == _header.Target && r.OriginalBindingKey == bindingKey);
                if (row is not { StorageKind: "file", Provenance: "Automation", Suppressed: 0 } ||
                    (tpFile?.TranslationFileHashAfter != null && !string.Equals(row.TranslationFileHash, tpFile.TranslationFileHashAfter, StringComparison.Ordinal)))
                {
                    state = "ownership_changed";
                    return null;
                }
            }
        }
        else if (originalLyric)
        {
            var lp = item.Plan!.Lyrics!;
            if (current != 0 && !lp.Source.Override) { state = "ownership_changed"; return null; }
            before = lp.Source.Storage == "file" ? null : lp.PreviousLyrics;
            if (value != before) { state = "target_changed"; return null; }
            after = lp.Source.Storage == "file" ? null : lp.NormalizedLyrics;
        }
        else if (lyric)
        {
            bool fromLyrics = item.Proposal.Lyrics != null;
            var ts = fromLyrics ? item.Plan!.Lyrics!.TranslationSource! : item.Plan!.Source!;
            if (current != 0 && !ts.Override) { state = "ownership_changed"; return null; }
            before = ts.Storage == "file" ? null : (fromLyrics ? item.Plan!.Lyrics!.PreviousTranslation : item.Plan!.Translation?.PreviousTranslation);
            if (value != before) { state = "target_changed"; return null; }
            string rawText = fromLyrics ? item.Plan!.Lyrics!.NormalizedTranslation! : item.Translation!;
            after = ts.Storage == "file" ? null : rawText;
        }
        else
        {
            if ((current != 0 || protectedField) &&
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

    private static (long Generation, long? CurrentChangeId) ReadMutationState(sqlite3 db, string resourceKey)
    {
        using var row = new BatchSql(db, "SELECT Generation,CurrentChangeId FROM LyricsMutationState WHERE ResourceKey=?", resourceKey);
        if (!row.Next()) return (0, null);
        return (row.Number(0), row.Text(1) == null ? null : row.Number(1));
    }

    private static bool IsReversiblePreviousChange(sqlite3 db, long? changeId) =>
        changeId != null && Scalar(db, """
            SELECT 1 FROM AutomationChange c JOIN AutomationBatch b ON b.BatchId=c.BatchId
            WHERE c.ChangeId=? AND b.Archived=0 AND COALESCE(json_extract(b.Header,'$.planVersion'),1)>=2
            """, changeId) != null;

    private static void UpsertMutationState(sqlite3 db, string resourceKey, int musicId, string kind,
        string? lang, long generation, long? currentChangeId) =>
        RequireOne(db, """
            INSERT INTO LyricsMutationState(ResourceKey,MusicId,Kind,LanguageKey,Generation,CurrentChangeId,Meta)
            VALUES(?,?,?,?,?,?,NULL)
            ON CONFLICT(ResourceKey) DO UPDATE SET
                MusicId=excluded.MusicId,Kind=excluded.Kind,LanguageKey=excluded.LanguageKey,
                Generation=excluded.Generation,CurrentChangeId=excluded.CurrentChangeId
            """, resourceKey, musicId, kind, lang, generation, currentChangeId);

    private static bool MatchesOwner(Work item, string field, string? payload) =>
        payload != null && payload == item.CurrentFileKey;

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
        int musicId = change.Track.Track.MusicId;
        bool isFile = lp.Source.Storage == "file";
        string resKey = isFile
            ? lp.PhysicalFileKeys![0]
            : Lyrics.LyricsDocumentPolicy.DbOriginalVersionKey(musicId);
        string kind = isFile ? Lyrics.LyricsDocumentPolicy.KindFileOriginal : Lyrics.LyricsDocumentPolicy.KindDbOriginal;
        var (genBefore, _) = ReadMutationState(db, resKey);

        if (!isFile)
        {
            if (reverse)
            {
                if (lp.PreviousRow is { Existed: true } prev)
                {
                    Execute(db, """
                        INSERT INTO VersionLyricsOverride(MusicId,Lyrics,LyricsFormat,TranslatedLyrics,PronunciationLyrics,Revision,SourceKind,SourceKey,Diagnostic)
                        VALUES(?,?,?,?,?,?,?,?,?)
                        ON CONFLICT(MusicId) DO UPDATE SET
                            Lyrics=excluded.Lyrics,LyricsFormat=excluded.LyricsFormat,
                            TranslatedLyrics=excluded.TranslatedLyrics,PronunciationLyrics=excluded.PronunciationLyrics,
                            Revision=VersionLyricsOverride.Revision+1,
                            SourceKind=excluded.SourceKind,SourceKey=excluded.SourceKey,Diagnostic=excluded.Diagnostic
                        """, musicId, prev.Lyrics, prev.LyricsFormat, prev.TranslatedLyrics, prev.PronunciationLyrics,
                        prev.Revision + 1, prev.SourceKind, prev.SourceKey, prev.Diagnostic);
                }
                else
                {
                    Execute(db, "DELETE FROM VersionLyricsOverride WHERE MusicId=?", musicId);
                }
            }
            else if (lp.Source.Instrumental)
            {
                Execute(db, """
                    INSERT INTO VersionLyricsOverride(MusicId,Lyrics,LyricsFormat,TranslatedLyrics,PronunciationLyrics,Revision,SourceKind,SourceKey,Diagnostic)
                    VALUES(?,'',0,NULL,NULL,1,'Instrumental','','')
                    ON CONFLICT(MusicId) DO UPDATE SET
                        Lyrics='',LyricsFormat=0,TranslatedLyrics=NULL,PronunciationLyrics=NULL,
                        Revision=VersionLyricsOverride.Revision+1,SourceKind='Instrumental',SourceKey='',Diagnostic=''
                    """, musicId);
            }
            else
            {
                string text = change.After!;
                int format = (int)new Lyrics.LyricsParser().Detect(text);
                Execute(db, """
                    INSERT INTO VersionLyricsOverride(MusicId,Lyrics,LyricsFormat,TranslatedLyrics,PronunciationLyrics,Revision,SourceKind,SourceKey,Diagnostic)
                    VALUES(?,?,?,?,?,1,'Automation','','')
                    ON CONFLICT(MusicId) DO UPDATE SET
                        Lyrics=excluded.Lyrics,LyricsFormat=excluded.LyricsFormat,
                        TranslatedLyrics=excluded.TranslatedLyrics,PronunciationLyrics=excluded.PronunciationLyrics,
                        Revision=VersionLyricsOverride.Revision+1,SourceKind='Automation',SourceKey='',Diagnostic=''
                    """, musicId, text, format, change.Item.Plan.LyricEdit?.NativeTranslation, lp.NormalizedPronunciation);
            }
        }

        if (change.Item.Plan.LyricEdit?.Rebound is { } rebound)
        {
            foreach (var row in rebound)
            {
                if (reverse)
                    RequireOne(db, "DELETE FROM LyricsTranslation WHERE MusicId=? AND LanguageKey=? AND OriginalBindingKey=?",
                        row.MusicId, row.LanguageKey, row.OriginalBindingKey);
                else UpsertTranslationRow(db, row with { Revision = 0 });
            }
        }

        // 单一推进协议：若元数据触发器已递增代次则直接使用，否则（首次插入/纯文件）手动 +1。
        var (genAfter, _) = ReadMutationState(db, resKey);
        long exactGen = genAfter > genBefore ? genAfter : genBefore + 1;
        long? restores = reverse && IsReversiblePreviousChange(db, lp.PreviousChangeId) ? lp.PreviousChangeId : null;
        long id = Record(db, change with { Generation = exactGen }, restores);
        long? newOwner = reverse ? restores : id;
        UpsertMutationState(db, resKey, musicId, kind, null, exactGen, newOwner);
    }

    private void SaveTranslation(sqlite3 db, Change change)
    {
        bool reverse = change.Reverse != null;
        bool fromLyrics = change.Item.Proposal.Lyrics != null;
        int musicId = change.Track.Track.MusicId;
        var ts = fromLyrics ? change.Item.Plan!.Lyrics!.TranslationSource! : change.Item.Plan!.Source!;
        bool isFile = ts.Storage == "file";
        string bindingKey = (fromLyrics ? change.Item.Plan!.Lyrics!.OriginalBindingKey : change.Item.Plan!.Translation?.OriginalBindingKey) ?? "";
        string resKey = isFile
            ? (fromLyrics ? Lyrics.LyricsDocumentPolicy.PhysicalFileKey(change.Item.Plan!.Lyrics!.TranslationPathHash!) : change.Item.Plan!.Translation!.PhysicalFileKeys![0])
            : Lyrics.LyricsDocumentPolicy.DbTranslationKey(musicId, _header.Target, bindingKey);
        string kind = isFile ? Lyrics.LyricsDocumentPolicy.KindFileTranslation : Lyrics.LyricsDocumentPolicy.KindDbTranslation;
        var prevRow = fromLyrics ? change.Item.Plan!.Lyrics!.PreviousTranslationRow : change.Item.Plan!.Translation?.PreviousRow;
        var retired = fromLyrics ? change.Item.Plan!.Lyrics!.RetiredFileBinding : change.Item.Plan!.Translation?.RetiredFileBinding;
        long? prevChangeId = fromLyrics ? change.Item.Plan!.Lyrics!.PreviousTranslationChangeId : change.Item.Plan!.Translation?.PreviousChangeId;
        string? tPathHash = fromLyrics ? change.Item.Plan!.Lyrics!.TranslationPathHash : change.Item.Plan!.Translation?.TranslationPathHash;
        string? tFileHashAfter = fromLyrics ? change.Item.Plan!.Lyrics!.TranslationFileHashAfter : change.Item.Plan!.Translation?.TranslationFileHashAfter;

        var (genBefore, _) = ReadMutationState(db, resKey);
        if (reverse)
        {
            if (prevRow != null)
            {
                UpsertTranslationRow(db, prevRow);
            }
            else
            {
                Execute(db, "DELETE FROM LyricsTranslation WHERE MusicId=? AND LanguageKey=? AND OriginalBindingKey=?",
                    musicId, _header.Target, bindingKey);
            }
            if (retired != null)
                UpsertTranslationRow(db, retired);
        }
        else
        {
            if (retired != null)
                Execute(db, "DELETE FROM LyricsTranslation WHERE MusicId=? AND LanguageKey=? AND OriginalBindingKey=?",
                    retired.MusicId, retired.LanguageKey, retired.OriginalBindingKey);

            string origSource = ts.Source == "file" ? Lyrics.LyricsDocumentPolicy.SourceFile : Lyrics.LyricsDocumentPolicy.SourceDatabase;
            string origOwnerKind = ts.Source == "file" ? Lyrics.LyricsDocumentPolicy.OwnerFile : ts.OwnerKind;
            int origOwnerId = ts.Source == "file" ? musicId : ts.OwnerId;
            string? lrc = isFile ? null : change.After;
            string storage = isFile ? Lyrics.LyricsDocumentPolicy.StorageFile : Lyrics.LyricsDocumentPolicy.StorageDatabase;
            Execute(db, """
                INSERT INTO LyricsTranslation(
                    MusicId,LanguageKey,OriginalBindingKey,OriginalSource,OriginalOwnerKind,OriginalOwnerId,
                    OriginalRevision,OriginalHash,SourceHash,LocatorHash,TranslationLrc,StorageKind,
                    TranslationPathHash,TranslationFileHash,Provenance,Override,Suppressed,Revision)
                VALUES(?,?,?,?,?,?,?,?,?,?,?,?,?,?,'Automation',?,0,1)
                ON CONFLICT(MusicId,LanguageKey,OriginalBindingKey) DO UPDATE SET
                    OriginalRevision=excluded.OriginalRevision,
                    TranslationLrc=excluded.TranslationLrc,
                    StorageKind=excluded.StorageKind,
                    TranslationPathHash=excluded.TranslationPathHash,
                    TranslationFileHash=excluded.TranslationFileHash,
                    Provenance='Automation',
                    Override=excluded.Override,
                    Suppressed=0,
                    Revision=LyricsTranslation.Revision+1
                """, musicId, _header.Target, bindingKey, origSource, origOwnerKind, origOwnerId,
                ts.Revision, ts.OriginalHash, ts.SourceHash, ts.LocatorHash, lrc, storage,
                tPathHash, tFileHashAfter, ts.Override ? 1 : 0);
        }

        var (genAfter, _) = ReadMutationState(db, resKey);
        long exactGen = genAfter > genBefore ? genAfter : genBefore + 1;
        long? restores = reverse && IsReversiblePreviousChange(db, prevChangeId) ? prevChangeId : null;
        long id = Record(db, change with { Generation = exactGen }, restores);
        long? newOwner = reverse ? restores : id;
        UpsertMutationState(db, resKey, musicId, kind, _header.Target, exactGen, newOwner);
    }

    private static void UpsertTranslationRow(sqlite3 db, TranslationRowSnapshot row) =>
        Execute(db, """
            INSERT INTO LyricsTranslation(
                MusicId,LanguageKey,OriginalBindingKey,OriginalSource,OriginalOwnerKind,OriginalOwnerId,
                OriginalRevision,OriginalHash,SourceHash,LocatorHash,TranslationLrc,StorageKind,
                TranslationPathHash,TranslationFileHash,Provenance,Override,Suppressed,Revision)
            VALUES(?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?)
            ON CONFLICT(MusicId,LanguageKey,OriginalBindingKey) DO UPDATE SET
                OriginalRevision=excluded.OriginalRevision,
                TranslationLrc=excluded.TranslationLrc,
                StorageKind=excluded.StorageKind,
                TranslationPathHash=excluded.TranslationPathHash,
                TranslationFileHash=excluded.TranslationFileHash,
                Provenance=excluded.Provenance,
                Override=excluded.Override,
                Suppressed=excluded.Suppressed,
                Revision=LyricsTranslation.Revision+1
            """, row.MusicId, row.LanguageKey, row.OriginalBindingKey, row.OriginalSource, row.OriginalOwnerKind,
            row.OriginalOwnerId, row.OriginalRevision, row.OriginalHash, row.SourceHash, row.LocatorHash,
            row.TranslationLrc, row.StorageKind, row.TranslationPathHash, row.TranslationFileHash,
            row.Provenance, row.Override, row.Suppressed, row.Revision + 1);
}
