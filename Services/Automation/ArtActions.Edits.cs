using System;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SQLitePCL;
using WinUIMusicPlayer.Helper;

namespace WinUIMusicPlayer.Services.Automation;

internal static partial class ArtActions
{
    private static async Task<Reply> EditAsync(AutomationContext context)
    {
        var command = context.Query.Art!;
        string local = context.Local;
        string? id = context.Query.RequestId;
        string digest = Wire.Digest("art/1|" + JsonSerializer.Serialize(context.Query with { RequestId = null },
            AutomationJson.Default.Query));
        CollectionReceipts.Saved? existing = null;
        if (id != null)
        {
            existing = await context.ReadAsync(db => CollectionReceipts.Find(db, context.Grant, id, digest)).ConfigureAwait(false);
            if (existing != null && existing.Result.ReceiptState != "pending") return existing.Result;
            if (existing != null && command.Portrait)
            {
                var confirmed = await ReplayAsync(context, existing).ConfigureAwait(false);
                if (confirmed != null) return confirmed;
            }
        }

        context.VerifyCacheRoot();
        var target = await context.ReadAsync(db => Resolve(db, context)).ConfigureAwait(false);
        string root = CacheRoot(context);
        var token = context.Token;
        var inspector = new Inspector(local, token);
        var previousAsset = target.Asset(context);
        var previous = await inspector.InspectAsync(previousAsset).ConfigureAwait(false);
        var old = target.Identify(previous.Image);
        var track = target.Track;
        using var audio = track is { SourceId: 0 } ? AutomationIdentity.HoldAudio(track.Path, context.Local, out _) : null;
        using var input = command.Input == null ? null : Open(local, command.Input);
        string? inputStamp = input == null ? null : AutomationIdentity.Stamp(input, command.Input!);
        string? audioStamp = audio == null ? null : AutomationIdentity.Stamp(audio, track!.Path);
        byte[]? bytes = null;
        string? hash = null;
        string path;
        ArtImage image;
        CheckedImage? fallback = null;
        if (input != null)
        {
            bytes = await ReadBytesAsync(input, token).ConfigureAwait(false);
            var decoded = await DecodeAsync(bytes, false, command.Input, token).ConfigureAwait(false);
            hash = Convert.ToHexString(SHA256.HashData(bytes));
            path = track == null ? ManualCoverStore.ArtistPath(root, target.Name!) :
                ManualCoverStore.SongPath(root, $"{track.Id}-{hash}");
            image = old with { Status = "available", Source = "manual", Manual = true, Fallback = false,
                Width = decoded.Width, Height = decoded.Height, Format = decoded.Format, Revision = hash };
        }
        else
        {
            path = track == null ? ManualCoverStore.ArtistPath(root, target.Name!) : track.ResetPath(context.DatabaseDirectory);
            fallback = old.Manual ? await inspector.InspectAsync(target.Asset(context, true)).ConfigureAwait(false) : previous;
            image = target.Identify(fallback.Image) with { Manual = false };
        }

        bool changed = command.Set ? !old.Manual || previous.Digest != hash || old.Status != "available" : old.Manual;
        if (changed && track != null) image = image with { MetadataRevision = checked(track.Revision + 1) };
        var reply = new Reply("ok", Art: new(image, old, changed));
        if (track == null || command.Set) _ = FileAt(local, path);
        string parameters = JsonSerializer.Serialize(context.Query with
        {
            Art = command with { Apply = false, PlanHash = null, PlanToken = null },
            RequestId = null
        }, AutomationJson.Default.Query);
        string baseline = Wire.Digest(string.Join('\0', "art/1", parameters, root, target.Key, track?.Id.ToString(),
            track?.SourceId.ToString(), track?.Path, track?.Revision.ToString(), track?.Cover, track?.Hash, track?.Stamp,
            track?.AudioTicks.ToString(), audioStamp, previous.Stamp, previous.Digest, previousAsset.Status,
            fallback?.Stamp, fallback?.Digest, inputStamp, hash));
        context.VerifyCacheRoot();
        if (!command.Apply)
        {
            var proof = AutomationPlan.Create(context.Grant, command.Command, baseline);
            return reply with { DryRun = true, Art = reply.Art! with
            {
                PlanHash = proof.PlanHash, PlanToken = proof.PlanToken, ExpiresAt = proof.ExpiresAt
            } };
        }

        // Same-name repairs can restore the bytes before SQLite commits. Persist the original
        // plan and the independent row/input identity so retry can finish that exact revision.
        bool samePath = command.Set && track != null && path.Equals(track.Cover, StringComparison.OrdinalIgnoreCase);
        string? repair = samePath ? Wire.Digest(string.Join('\0', "repair/1", parameters, root, track!.Id.ToString(),
            track.SourceId.ToString(), track.Path, track.Revision.ToString(), track.Cover, track.Hash, track.Stamp,
            track.AudioTicks.ToString(), audioStamp, inputStamp, hash)) : null;
        bool resumeRepair = samePath && !changed && existing?.OutputDigest is { } repairProof &&
            repairProof.Length == 129 && repairProof.StartsWith(repair + ":", StringComparison.Ordinal);
        if (resumeRepair)
        {
            baseline = existing!.OutputDigest![65..];
            changed = true;
        }

        void Verify(sqlite3 db)
        {
            AutomationPlan.Check(context.Grant, command.Command, baseline, command.PlanHash, command.PlanToken);
            if (target != Resolve(db, context) || previousAsset != target.Asset(context) ||
                previousAsset.Path != null && Stamp(local, previousAsset.Path) != previous.Stamp ||
                input != null && Stamp(local, command.Input!) != inputStamp || audio != null && Stamp(local, track!.Path) != audioStamp)
                throw new InvalidDataException("plan_changed");
            if (track == null && Stamp(local, path) != (old.Manual ? previous.Stamp : null))
                throw new InvalidDataException("plan_changed");
            context.VerifyCacheRoot();
            token.ThrowIfCancellationRequested();
        }

        AutomationPlan.Check(context.Grant, command.Command, baseline, command.PlanHash, command.PlanToken);
        // A previous process can leave a valid but unreferenced content-addressed file.
        // Deny writes/deletion until the row is committed. Never adopt mismatching or aliased bytes.
        using var reuse = changed && track != null && command.Set && (!samePath || resumeRepair) && FileAt(local, path)
            ? Open(local, path) : null;
        string? reuseStamp = null;
        if (reuse != null)
        {
            reuseStamp = AutomationIdentity.Stamp(reuse, path);
            if (reuse.Length != bytes!.Length ||
                Convert.ToHexString(await SHA256.HashDataAsync(reuse, token).ConfigureAwait(false)) != hash)
                throw new InvalidDataException("file_exists");
        }
        context.VerifyCacheRoot();
        using var staged = changed && bytes != null && reuse == null && !resumeRepair
            ? await StageAsync(local, path, bytes, token).ConfigureAwait(false) : null;
        if (changed) reply = reply with { Publication = "next_start" };
        bool replaced = false;
        bool committed = false;
        string? expected = !changed ? null : track == null ? PortraitDigest(path, hash) :
            samePath ? repair + ":" + baseline : null;
        var metadata = track == null ? null : await context.EnterMetadataAsync().ConfigureAwait(false);
        if (track == null) await ManualCoverStore.ArtistGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            // Fixed names require an intent before replacement. An unchanged old baseline can
            // resume an existing intent. A completed receipt always wins over plan validation.
            if (expected != null)
            {
                reply = await context.WriteAsync(db =>
                {
                    var saved = CollectionReceipts.Find(db, context.Grant, id!, digest);
                    if (saved?.Result.ReceiptState == "committed") return saved.Result;
                    Verify(db);
                    if (saved == null)
                        return CollectionReceipts.Save(db, context.Grant, id!, command.Command, digest, reply, expected);
                    if (saved.OutputDigest != expected) throw new InvalidDataException("plan_changed");
                    return saved.Result;
                }).ConfigureAwait(false);
                if (reply.ReceiptState == "committed") return reply;
#if LIBRARY_MSIX_TEST && SINCERUS_CLI
                InterruptForTest(context, "pending");
#endif
            }
            reply = await context.WriteAsync(db =>
            {
                var saved = CollectionReceipts.Find(db, context.Grant, id!, digest);
                if (saved?.Result.ReceiptState == "committed") return saved.Result;
                if (saved?.OutputDigest != expected) throw new InvalidDataException("plan_changed");
                Verify(db);
                if (changed && track != null)
                {
                    if (reuse != null && Stamp(local, path) != reuseStamp) throw new InvalidDataException("plan_changed");
                    if (staged != null)
                    {
                        if (samePath && BatchSql.Scalar(db,
                            "SELECT 1 FROM Music WHERE Id<>? AND CoverOverridePath=? COLLATE NOCASE LIMIT 1", track.Id, path) != null)
                            throw new InvalidDataException("state_conflict");
                        staged.Publish(path, samePath ? previous.Stamp : null);
                        replaced = true;
#if LIBRARY_MSIX_TEST && SINCERUS_CLI
                        InterruptForTest(context, "published");
#endif
                    }
                    BatchSql.RequireOne(db, """
                        UPDATE Music SET CoverOverridePath=?, MetadataRevision=MetadataRevision+1
                        WHERE Id=? AND SourceId=? AND Path=? AND MetadataRevision=?
                        AND coalesce(CoverOverridePath,'')=? AND coalesce(ImageHash,'')=?
                        """, path, track.Id, track.SourceId, track.Path, track.Revision, track.Cover, track.Hash);
                }
                else if (changed)
                {
                    if (staged == null) File.Delete(path);
                    else staged.Publish(path, old.Manual ? previous.Stamp : null);
                    replaced = true;
#if LIBRARY_MSIX_TEST && SINCERUS_CLI
                    InterruptForTest(context, "published");
#endif
                }
                context.VerifyCacheRoot();
                return expected == null
                    ? CollectionReceipts.Save(db, context.Grant, id!, command.Command, digest, reply, null)
                    : CompleteIntent(db, context.Grant, reply, expected);
            }).ConfigureAwait(false);
            committed = true;
        }
        catch (Exception) when (expected != null && replaced)
        {
            return reply with { Code = "outcome_unknown" };
        }
        finally
        {
            if (track == null) ManualCoverStore.ArtistGate.Release();
            else if (committed && changed && !samePath && old.Manual && previous.Stamp != null)
                await CleanupSongAsync(context, track.Id, track.Cover, previous.Stamp).ConfigureAwait(false);
            else if (!committed && !samePath && replaced && staged != null)
                await CleanupSongAsync(context, track.Id, path, staged.PublishedStamp).ConfigureAwait(false);
            metadata?.Dispose();
        }
        if (!changed || !context.Online) return reply;
        try
        {
            context.VerifyCacheRoot();
            if (!await context.PublishArtAsync(track?.Id, target.Name).ConfigureAwait(false)) return reply;
            var published = reply with { Publication = "published" };
            return await context.WriteAsync(db =>
            {
                context.VerifyCacheRoot();
                BatchSql.RequireOne(db, """
                    UPDATE AutomationReceipt SET Result=? WHERE InstanceId=? AND RequestId=? AND Digest=?
                    """, CollectionReceipts.Serialize(published), context.Grant.InstanceId, id, digest);
                return published;
            }).ConfigureAwait(false);
        }
        catch (Exception) { return reply; }
    }

#if LIBRARY_MSIX_TEST && SINCERUS_CLI
    private static void InterruptForTest(AutomationContext context, string point)
    {
        string marker = Path.Combine(context.Local, "interrupt-art-" + point);
        if (!File.Exists(marker)) return;
        File.Delete(marker);
        Environment.Exit(89);
    }
#endif

    private static string? Stamp(string local, string path)
    {
        if (!FileAt(local, path)) return null;
        using var file = Open(local, path);
        return AutomationIdentity.Stamp(file, path);
    }

    private sealed class Stage(string local, string temporary, string key) : IDisposable
    {
        private bool _published;
        internal string? PublishedStamp { get; private set; }

        internal void Publish(string path, string? expectedStamp)
        {
            if (!FileAt(local, temporary) || AutomationIdentity.Key(temporary) != key || Stamp(local, path) != expectedStamp)
                throw new InvalidDataException("plan_changed");
            File.Move(temporary, path, overwrite: expectedStamp != null);
            _published = true;
            PublishedStamp = Stamp(local, path) ?? throw new InvalidDataException("outcome_unknown");
        }

        public void Dispose()
        {
            if (_published) return;
            try
            {
                if (FileAt(local, temporary) && AutomationIdentity.Key(temporary) == key) File.Delete(temporary);
            }
            catch (Exception ex) when (Unreadable(ex)) { }
        }
    }

    private static async Task<Stage> StageAsync(string local, string path, byte[] bytes, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        _ = FileAt(local, path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        _ = FileAt(local, temporary);
        Stage? stage = null;
        try
        {
            using var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 8192, true);
            stage = new(local, temporary, AutomationIdentity.Key(file.SafeFileHandle, temporary));
            await file.WriteAsync(bytes, token).ConfigureAwait(false);
            file.Flush(flushToDisk: true);
            return stage;
        }
        catch
        {
            stage?.Dispose();
            throw;
        }
    }

    private static async Task CleanupSongAsync(AutomationContext context, int id, string path, string? stamp)
    {
        if (stamp == null) return;
        try
        {
            await context.WriteAsync(db =>
            {
                if (BatchSql.Scalar(db, "SELECT 1 FROM Music WHERE CoverOverridePath=? COLLATE NOCASE LIMIT 1", path) == null &&
                    Stamp(context.Local, path) == stamp)
                    ManualCoverStore.DeleteSong(CacheRoot(context), id, path);
                return true;
            }).ConfigureAwait(false);
        }
        catch (Exception) { /* A cleanup failure never changes a committed result. */ }
    }

    private static string PortraitDigest(string path, string? hash) =>
        Wire.Digest("portrait/1\0" + path + "\0" + (hash ?? "absent"));

    internal static bool ConfirmPortrait(CollectionReceipts.Saved saved, Registration grant, string local)
    {
        string? name = saved.Result.Art?.Image?.Artist;
        if (name == null || !CatalogActions.CanCustomize(name)) return false;
        string path = ManualCoverStore.ArtistPath(AutomationAudioCache.ResolveCacheRoot(local, grant.Policy), name);
        if (saved.Command == "artists image-reset") return !FileAt(local, path) && saved.OutputDigest == PortraitDigest(path, null);
        if (saved.Command != "artists image-set" || !FileAt(local, path)) return false;
        using var file = Open(local, path);
        return file.Length is > 0 and <= 16777216 &&
            saved.OutputDigest == PortraitDigest(path, Convert.ToHexString(SHA256.HashData(file)));
    }

    private static Reply CompleteIntent(sqlite3 db, Registration grant, Reply reply, string expected)
    {
        reply = reply with { ReceiptState = "committed" };
        BatchSql.RequireOne(db, """
            UPDATE AutomationReceipt SET Result=? WHERE InstanceId=? AND RequestId=? AND OutputDigest=?
              AND Command IN ('artists image-set','artists image-reset','covers set')
            """, CollectionReceipts.Serialize(reply), grant.InstanceId, reply.RequestId, expected);
        return reply;
    }

    private static async Task<Reply?> ReplayAsync(AutomationContext context, CollectionReceipts.Saved saved)
    {
        context.VerifyCacheRoot();
        try
        {
            if (ConfirmPortrait(saved, context.Grant, context.Local))
                return await context.WriteAsync(db =>
                {
                    context.VerifyCacheRoot();
                    return CompleteIntent(db, context.Grant, saved.Result, saved.OutputDigest!);
                }).ConfigureAwait(false);
        }
        catch (Exception ex) when (Unreadable(ex)) { return saved.Result with { Code = "outcome_unknown" }; }
        return null;
    }
}
