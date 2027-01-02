using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SQLitePCL;
using WinUIMusicPlayer.AudioConverters;

namespace WinUIMusicPlayer.Services.Automation;

internal sealed record TransferPlan(TransferItem Item, string? Revision = null, string? Digest = null,
    string? Parent = null, string? Existing = null, string[]? Sidecars = null, string? Baseline = null);
internal sealed record TransferProof(string Target, string Format, string? AudioHash = null, long Bytes = 0,
    long DurationMs = 0, string? Temporary = null, string? FileKey = null, string? Publishing = null,
    string? Expected = null, string[]? Finished = null, bool Recorded = false);

internal static partial class TransferActions
{
    private static JobPlan ToPlan(TransferPlan item)
    {
        string json = JsonSerializer.Serialize(item, AutomationJson.Default.TransferPlan);
        return new(Wire.Digest(json), json);
    }

    internal static async Task<Reply> ExecuteAsync(AutomationContext context)
    {
        var command = context.Query.Transfer!;
        if (await JobActions.ReceiptAsync(context).ConfigureAwait(false) is { } receipt) return receipt;
        if (command.Command == "devices list")
        {
            var devices = await TransferStorage.DevicesAsync(context).ConfigureAwait(false);
            return new("ok", Transfer: new(Devices: devices.Select(d => d.Info).ToArray()));
        }
        var device = await TransferStorage.FindAsync(context, command).ConfigureAwait(false);
        if (command.Scan)
            return await JobActions.AcceptAsync(context, "devices-scan", device!.Info.DeviceId,
                [new JobPlan(device.Info.DeviceId, "scan")]).ConfigureAwait(false);

        var token = context.Token;
        var (items, inputs) = await context.ReadAsync(db =>
        {
            var selection = Entries(db, command, token);
            return (selection, TransferInputs.Create(db, selection.Select(e => e.Id).ToArray(), token));
        }).ConfigureAwait(false);
        using var held = inputs;
        if (items.Count == 0) throw new InvalidDataException(command.Apply ? "plan_changed" : "no_playable_items");
        var ledger = device == null ? null : await context.ReadAsync(db => Ledger(db, device, token)).ConfigureAwait(false);
        var plans = new List<TransferPlan>(items.Count);
        var reserved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long? free = device?.Info.AvailableBytes;
        if (device == null)
        {
            try { free = new DriveInfo((command.Output ?? command.OutputDir!)[..3]).AvailableFreeSpace; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        long bytes = 0;
        foreach (var page in items.Chunk(32))
        {
            int[] ids = page.Select(e => e.Id).Distinct().ToArray();
            var tracks = await context.ReadAsync(db => Sources(db, context, ids)).ConfigureAwait(false);
            foreach (var entry in page)
            {
                token.ThrowIfCancellationRequested();
                TransferPlan plan;
                if (entry.Missing || !tracks.TryGetValue(entry.Id, out var source))
                    plan = new(new(entry.Id, "unavailable", Reason: "missing", EntryId: entry.EntryId));
                else
                {
                    plan = await InspectAsync(context, command, device, ledger, source, reserved, held).ConfigureAwait(false);
                    if (entry.EntryId.HasValue) plan = plan with { Item = plan.Item with { EntryId = entry.EntryId } };
                }
                if (plan.Item.State == "new")
                {
                    bytes = checked(bytes + plan.Item.EstimatedBytes);
                    if (free == null || bytes > free)
                        plan = plan with { Item = plan.Item with
                        {
                            State = free == null ? "unknown" : "unavailable", Reason = free == null ? "capacity_unknown" : "storage_full"
                        }};
                }
                plans.Add(plan);
            }
        }

        var normalized = command.Parameters();
        var work = plans.Select(ToPlan).ToArray();
        string digest = Wire.Digest("transfer/1|" + JsonSerializer.Serialize(normalized, AutomationJson.Default.TransferCommand)
            + "|" + string.Join('|', work.Select(p => p.Fingerprint)));
        int Count(string state) => plans.Count(p => p.Item.State == state);
        bool blocked = plans.Any(p => p.Item.State switch
        {
            "new" or "existing" => false,
            "conflict" when command.Convert => command.OnConflict != "skip",
            _ => command.Convert || p.Item.Reason is "capacity_unknown" or "storage_full"
        });
        if (!command.Apply)
        {
            var proof = blocked ? null : AutomationPlan.Create(context.Grant, normalized.Command, digest);
            return new("ok", DryRun: true, Transfer: new(Items: plans.Select(p => p.Item).ToArray(),
                EstimatedBytes: bytes, AvailableBytes: free, Added: Count("new"), Existing: Count("existing"),
                Conflicts: Count("conflict"), Unknown: Count("unknown"), Unavailable: Count("unavailable"),
                OggQuality: command.Codec == "ogg" ? FFmpegAudioConverter.VorbisQualityFor(command.Rate) : null,
                PlanHash: proof?.PlanHash, PlanToken: proof?.PlanToken, ExpiresAt: proof?.ExpiresAt));
        }

        AutomationPlan.Check(context.Grant, normalized.Command, digest, command.PlanHash, command.PlanToken);
        if (blocked) throw new InvalidDataException("plan_changed");
        string resource = device?.Info.DeviceId ?? "convert|" +
            Path.TrimEndingDirectorySeparator(command.OutputDir ?? Path.GetDirectoryName(command.Output!)!).ToUpperInvariant();
        return await JobActions.AcceptAsync(context, command.Convert ? "convert" : "devices-sync", resource, work, (db, _) =>
        {
            if (!Entries(db, command, token).SequenceEqual(items)) throw new InvalidDataException("plan_changed");
            foreach (var page in plans.Where(p => p.Revision != null).Chunk(32))
            {
                var now = Sources(db, context, page.Select(p => p.Item.MusicId).Distinct().ToArray());
                if (page.Any(p => !now.TryGetValue(p.Item.MusicId, out var row) || row.Revision != p.Revision))
                    throw new InvalidDataException("plan_changed");
            }
        }).ConfigureAwait(false);
    }

    private static string Sidecar(string target, string track) => track switch
    {
        "original" => LyricTasks.SidecarLrcPath(target),
        "translation" => LyricTasks.SidecarTranslatedLrcPath(target),
        "pronunciation" => LyricTasks.SidecarPronunciationLrcPath(target),
        _ => throw new InvalidDataException("invalid_arguments")
    };

    private static async Task<TransferPlan> InspectAsync(AutomationContext context, TransferCommand command,
        TransferStorage? device, Dictionary<string, (string Source, string Hash)>? ledger, Source source,
        HashSet<string> reserved, TransferInputs inputs)
    {
        string? target = null;
        var token = context.Token;
        TransferPlan Denied(string reason, string state = "unavailable", string? baseline = null) =>
            new(new(source.Track.MusicId, state, target, reason), source.Revision, Baseline: baseline);
        if (source.Row.SourceId != 0) return Denied("remote_unsupported");
        if (source.Row.Pending) return Denied("metadata_pending");
        if (source.Cue && (command.Codec == "original" || command.Fallback == "original"))
            return Denied("cue_requires_conversion");
        try
        {
            target = source.Target(command);
            string? fallback = command.Fallback == "original" ? source.Target(command, true) : null;
            if (string.Equals(target, source.Row.Path, StringComparison.OrdinalIgnoreCase)) return Denied("same_source");
            string? parent = null;
            if (device == null)
            {
                if (!Directory.Exists(Path.GetDirectoryName(target))) return Denied("parent_missing");
                using var directory = new TransferDirectory(target, false);
                parent = directory.Key;
            }
            using var stream = AutomationIdentity.HoldAudio(source.Row.Path, context.Local, out string stamp);
            var media = await ReadMaterialAsync(context, command, source, stream, stamp, inputs).ConfigureAwait(false);
            string[] names = [target, .. media.Sidecars.Select(s => Sidecar(target, s.Track))];
            if (fallback != null && !string.Equals(fallback, target, StringComparison.OrdinalIgnoreCase)) names = [.. names, fallback];
            if (names.Any(reserved.Contains)) return Denied("duplicate_target", "conflict");
            var existing = await TransferStorage.InspectAsync(device, target, token).ConfigureAwait(false);
            if (fallback != null && !string.Equals(fallback, target, StringComparison.OrdinalIgnoreCase))
            {
                var alternate = await TransferStorage.InspectAsync(device, fallback, token).ConfigureAwait(false);
                if (alternate != null)
                {
                    if (existing != null) return Denied("fallback_exists", "conflict", alternate.Hash);
                    target = fallback;
                    existing = alternate;
                }
            }
            if (existing != null)
            {
                if (ledger == null) return Denied("file_exists", "conflict", existing.Hash);
                if (!ledger.TryGetValue(target, out var record)) return Denied("untracked", "unknown", existing.Hash);
                if (record.Source != media.Digest || record.Hash != existing.Hash)
                    return Denied("different_version", "conflict", existing.Hash);
            }
            long estimate = existing == null ? media.Estimate : 0;
            List<string> missing = [];
            List<string> tracks = [];
            foreach (var output in media.Sidecars)
            {
                var file = await TransferStorage.InspectAsync(device, Sidecar(target, output.Track), token).ConfigureAwait(false);
                string hash = Wire.Digest(output.Content!);
                if (file == null)
                {
                    missing.Add(output.Track);
                    estimate += Encoding.UTF8.GetByteCount(output.Content!);
                }
                else if (file.Hash != hash) return Denied("lyrics_conflict", "conflict", file.Hash);
                tracks.Add(output.Track + "|" + hash);
            }
            foreach (string path in names) reserved.Add(path);
            string state = existing != null && missing.Count == 0 ? "existing" : "new";
            return new(new(source.Track.MusicId, state, target, EstimatedBytes: estimate, FallbackTarget: fallback,
                Warnings: media.Warnings, Cover: media.Cover, Lyrics: media.Lyrics, MissingLyrics: missing.ToArray()),
                source.Revision, media.Digest, parent, existing?.Hash, tracks.ToArray());
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
        {
            return Denied(Wire.Failure(error).Code);
        }
    }
}
