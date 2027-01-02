using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using SQLitePCL;

namespace WinUIMusicPlayer.Services.Automation;

internal sealed partial class BatchEngine
{
    private static string ValidateOutput(string path)
    {
        if (!Path.GetExtension(path).Equals(".lrc", StringComparison.OrdinalIgnoreCase) ||
            !AutomationPlaylistEdits.IsSafeAutomationLocalPath(path) ||
            !Directory.Exists(Path.GetDirectoryName(path)) || Directory.Exists(path))
            throw new InvalidDataException("access_denied");
        return Path.GetFullPath(path);
    }

    internal static bool ConfirmLyricOutput(Reply reply, CancellationToken token) =>
        reply.Lyric?.Outputs is { Length: > 0 } outputs &&
        outputs.All(o => o.OutputPath != null && o.Digest != null &&
            CollectionFiles.Inspect(o.OutputPath, token, ValidateOutput).Digest == o.Digest);

    private async Task<Reply> ExportLyricAsync(Func<bool, Action<sqlite3>, Task> transaction, TrackSnapshot track,
        LyricResult result, CancellationToken token)
    {
        string main = ValidateOutput(query.Lyric!.Output!);
        string id = query.RequestId ?? Guid.NewGuid().ToString("N");
        var data = result.Outputs!;
        var outputs = new LyricOutput[data.Length];
        var targets = new CollectionFiles.Target[data.Length];
        var bytes = new byte[data.Length][];
        for (int i = 0; i < data.Length; i++)
        {
            string path = data[i].Track switch
            {
                "translation" => LyricTasks.SidecarTranslatedLrcPath(main),
                "pronunciation" => LyricTasks.SidecarPronunciationLrcPath(main),
                _ => main
            };
            if (_sources.Any(handle => string.Equals(handle.Name, path, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("access_denied");
            if (track.SourceId == 0)
            {
                string original = track.LyricContext!.SidecarBase;
                if (new[] { original, LyricTasks.SidecarLrcPath(original), LyricTasks.SidecarTranslatedLrcPath(original),
                    LyricTasks.SidecarPronunciationLrcPath(original) }.Contains(path, StringComparer.OrdinalIgnoreCase))
                    throw new InvalidDataException("access_denied");
            }
            targets[i] = CollectionFiles.Inspect(path, token, ValidateOutput);
            if (targets[i].Stamp != null && !query.Lyric.Overwrite) throw new InvalidDataException("file_exists");
            bytes[i] = Encoding.UTF8.GetBytes(data[i].Content!);
            if (bytes[i].Length > Lyrics.LyricsParser.MaxContentLength) throw new InvalidDataException("too_large");
            outputs[i] = new(data[i].Track, OutputPath: path, WrittenBytes: bytes[i].Length, Digest: Wire.Digest(data[i].Content!));
        }
        void VerifySnapshot(sqlite3 db)
        {
            VerifyLyric(db);
            var reader = new LibraryReader(query, grant);
            reader.Capture(db);
            var current = reader.Tracks.SingleOrDefault();
            if (current == null || current.Document != track.Document || current.Path != track.Path ||
                current.Revision != track.Revision || current.LyricContext != track.LyricContext ||
                !current.TranslationRows!.SequenceEqual(track.TranslationRows!) || _absent.Any(LibraryLocation.Exists))
                throw new InvalidDataException("source_changed");
        }
        string digest = Wire.Digest(string.Join("|", outputs.Select(o => o.Digest)));
        CollectionReceipts.Saved? existing = null;
        Reply saved = new("ok", Lyric: result with { Outputs = outputs });
        await transaction(true, db =>
        {
            VerifyLyric(db);
            if ((existing = CollectionReceipts.Find(db, grant, id, _digest)) != null) return;
            VerifySnapshot(db);
            saved = CollectionReceipts.Save(db, grant, id, query.Lyric.Command, _digest, saved, digest);
        }).ConfigureAwait(false);
        if (existing != null)
            return await CollectionReceipts.ResolveAsync(existing, transaction, grant, VerifyLyric, token).ConfigureAwait(false);
        try
        {
            // 先记录全组意图。中断后的重试只核实全部摘要，不重放已产生的外部写入。
            for (int i = 0; i < outputs.Length; i++)
                await CollectionFiles.PublishAsync(outputs[i].OutputPath!, bytes[i], targets[i], write => transaction(false, db =>
                {
                    VerifySnapshot(db);
                    write();
                }), token, ValidateOutput).ConfigureAwait(false);
            return await CollectionReceipts.ResolveAsync(new(saved, digest, query.Lyric.Command), transaction,
                grant, VerifyLyric, token).ConfigureAwait(false);
        }
        catch (Exception) { return saved with { Code = "outcome_unknown" }; }
    }
}
