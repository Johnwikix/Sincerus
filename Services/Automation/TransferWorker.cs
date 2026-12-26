using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SQLitePCL;

namespace WinUIMusicPlayer.Services.Automation;

internal static partial class TransferActions
{
    private static string Save(TransferProof proof) => JsonSerializer.Serialize(proof, AutomationJson.Default.TransferProof);

    internal static async Task<JobOutcome> StepAsync(AutomationContext context, JobLease lease)
    {
        var command = lease.Payload.Transfer!;
        if (command.Mtp && !context.Online) return new(lease.Stage, Error: "online_required", Pause: true);
        var token = context.Token;
        await using var pause = command.Convert || context.Runtime is not ITransferRuntime runtime ? null :
            await runtime.HoldUsbAsync(token).ConfigureAwait(false);
        try
        {
            var device = await TransferStorage.FindAsync(context, command).ConfigureAwait(false);
            if (command.Scan) return await ScanAsync(context, lease, device!).ConfigureAwait(false);
            var plan = JsonSerializer.Deserialize(lease.Plan.Payload, AutomationJson.Default.TransferPlan)!;
            if (ToPlan(plan).Fingerprint != lease.Plan.Fingerprint) throw new InvalidDataException("state_conflict");
            var item = plan.Item;
            if (item.State != "new")
                return new("recorded", Data(new(item.MusicId, Target: item.Target, Audio: item.State)),
                    Error: item.Reason, Skipped: true);
            var transfer = new Delivery(context, lease, command, plan, device);
            return await transfer.RunAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (!command.Convert && ex is IOException or UnauthorizedAccessException or
            System.Runtime.InteropServices.COMException || ex is InvalidDataException { Message: "device_unavailable" or "not_ready" })
        {
            return new(lease.Stage, Error: "device_unavailable", Pause: true);
        }
    }

    private static JsonElement Data(TransferOutcome value) =>
        JsonSerializer.SerializeToElement(value, AutomationJson.Default.TransferOutcome);

    private sealed class Delivery(AutomationContext context, JobLease lease, TransferCommand command,
        TransferPlan plan, TransferStorage? device)
    {
        private readonly CancellationToken _token = context.Token;
        private readonly int _id = plan.Item.MusicId;
        private TransferProof _proof = lease.Proof == null
            ? new(plan.Item.Target!, command.Codec, AudioHash: plan.Existing)
            : JsonSerializer.Deserialize(lease.Proof, AutomationJson.Default.TransferProof)!;
        private Source _source = null!;
        private Material _media = null!;
        private string _stamp = "";
        private FileStream _input = null!;
        private readonly List<string> _lyrics = [];
        private string _audio = "pending";
        private string? _ledger = device == null ? null : "pending";

        private JobOutcome Result(string? error = null, bool pause = false, bool review = false) =>
            new(lease.Stage, Data(new(_id, _proof.Format, _proof.Target, _proof.Bytes, _proof.DurationMs, plan.Item.Warnings,
                _audio, _lyrics.ToArray(), _ledger)), error, Pause: pause, NeedsReview: review);

        private Source Read(sqlite3 db)
        {
            var sources = Sources(db, context, [_id]);
            if (!sources.TryGetValue(_id, out var source) || source.Revision != plan.Revision)
                throw new InvalidDataException("source_changed");
            return source;
        }

        private void Recheck(sqlite3 db)
        {
            _ = Read(db);
            if (AutomationIdentity.Stamp(_input, _source.Row.Path) != _stamp)
                throw new InvalidDataException("source_changed");
            device?.Check();
            _token.ThrowIfCancellationRequested();
        }

        internal async Task<JobOutcome> RunAsync()
        {
            try
            {
                _source = await context.ReadAsync(Read).ConfigureAwait(false);
                using var sourceDir = new TransferDirectory(_source.Row.Path, false, write: false, local: context.Local);
                using var stream = AutomationIdentity.HoldAudio(_source.Row.Path, context.Local, out _stamp);
                _input = stream;
                _media = await ReadMaterialAsync(context, command, _source, stream, _stamp).ConfigureAwait(false);
                if (plan.Digest != _media.Digest || !plan.Sidecars!.SequenceEqual(
                    _media.Sidecars.Select(o => o.Track + "|" + Wire.Digest(o.Content!))))
                    throw new InvalidDataException("source_changed");
                if (_proof.Target != _source.Target(command) &&
                    (command.Fallback != "original" || _proof.Target != _source.Target(command, true)))
                    throw new InvalidDataException("state_conflict");
                string folder = device?.Portable == true ? Path.Combine(context.Local, "LibraryAutomation") :
                    Path.GetDirectoryName(device?.Resolve(_proof.Target) ?? _proof.Target)!;
                using var parent = new TransferDirectory(Path.Combine(folder, "output"), device is { Portable: false },
                    local: device?.Portable == true ? context.Local : null);
                if (command.Convert && parent.Key != plan.Parent) throw new InvalidDataException("plan_changed");
                if (_proof.Temporary != null)
                {
                    // 断电遗留文件只能清理由本项登记、文件身份仍然相同的临时产物。
                    if (Path.GetDirectoryName(_proof.Temporary) != folder ||
                        !DeleteOwned(_proof.Temporary, _proof.FileKey!)) return Result(review: true);
                    _proof = _proof with { Temporary = null, FileKey = null };
                }
                var file = await TransferStorage.InspectAsync(device, _proof.Target, _token).ConfigureAwait(false);
                if (file == null)
                {
                    if (_proof.Recorded || plan.Existing != null || lease.Stage == "verified" && _proof.AudioHash != null)
                        return Result(review: true);
                    await PublishAsync(folder, null).ConfigureAwait(false);
                    file = await TransferStorage.InspectAsync(device, _proof.Target, _token).ConfigureAwait(false);
                }
                if (file == null || file.Hash != _proof.AudioHash ||
                    _proof.Bytes > 0 && file.Size != _proof.Bytes) return Result(review: true);
                _audio = plan.Existing == null ? "verified" : "existing";
                _proof = _proof with { Bytes = file.Size, Publishing = null, Expected = null };
                await lease.UpdateAsync("verified", Save(_proof), Recheck).ConfigureAwait(false);

                foreach (var line in _media.Sidecars)
                {
                    string name = Sidecar(_proof.Target, line.Track);
                    var existing = await TransferStorage.InspectAsync(device, name, _token).ConfigureAwait(false);
                    if (existing == null)
                    {
                        if (!plan.Item.MissingLyrics!.Contains(line.Track) || _proof.Finished?.Contains(line.Track) == true)
                            return Result(review: true);
                        await PublishAsync(folder, line).ConfigureAwait(false);
                        existing = await TransferStorage.InspectAsync(device, name, _token).ConfigureAwait(false);
                    }
                    if (existing?.Hash != Wire.Digest(line.Content!)) return Result(review: true);
                    _lyrics.Add(line.Track);
                    _proof = _proof with { Finished = _lyrics.ToArray(), Publishing = null, Expected = null };
                    await lease.UpdateAsync("verified", Save(_proof), Recheck).ConfigureAwait(false);
                }
                if (!_proof.Recorded)
                {
                    _proof = _proof with { Recorded = true };
                    await lease.UpdateAsync("recorded", Save(_proof), db =>
                    {
                        Recheck(db);
#if LIBRARY_MSIX_TEST
                        if (device != null && File.Exists(Path.Combine(context.Local, "transfer.ledger")))
                            throw new InvalidDataException("storage_full");
#endif
                        if (device != null) Record(db, device, _source, plan.Digest!, file);
                    }).ConfigureAwait(false);
                }
                else await lease.UpdateAsync("recorded", Save(_proof), Recheck).ConfigureAwait(false);
                if (device != null) _ledger = "recorded";
                return Result();
            }
            catch (Exception error) when (!context.Token.IsCancellationRequested)
            {
                string code = Wire.Failure(error).Code;
                if (code is "owner_busy" or "not_ready") throw;
                bool changed = code is "source_changed" or "plan_changed" or "state_conflict" or "file_changed" or "access_denied";
                return Result(code, pause: changed || device != null || code == "storage_full",
                    review: code == "needs_review" || changed && _proof.AudioHash != null);
            }
        }

        private static bool DeleteOwned(string path, string key)
        {
            if (!LibraryLocation.Exists(path)) return true;
            if (AutomationIdentity.Key(path) != key) return false;
            File.Delete(path);
            return true;
        }

        private async Task PublishAsync(string folder, LyricOutput? sidecar)
        {
            device?.Check();
            string temp = Path.Combine(folder, $".sincerus-{Guid.NewGuid():N}.tmp");
            string? key = null;
            try
            {
                using (var stage = new FileStream(temp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.ReadWrite, 65536, true))
                {
                    key = AutomationIdentity.Key(stage.SafeFileHandle, temp);
                    _proof = _proof with { Temporary = temp, FileKey = key };
                    await lease.UpdateAsync("prepared", Save(_proof), Recheck).ConfigureAwait(false);
                    if (sidecar == null) await PrepareAudioAsync(stage, temp).ConfigureAwait(false);
                    else await stage.WriteAsync(Encoding.UTF8.GetBytes(sidecar.Content!), _token).ConfigureAwait(false);
                    stage.Flush(true);
                }
                string target = sidecar == null ? _proof.Target : Sidecar(_proof.Target, sidecar.Track);
                using var prepared = new FileStream(temp, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                if (AutomationIdentity.Key(prepared.SafeFileHandle, temp) != key)
                    throw new InvalidDataException("file_changed");
                string hash = await TransferStorage.HashAsync(prepared, _token).ConfigureAwait(false);
                if (sidecar == null) _proof = _proof with { AudioHash = hash, Bytes = prepared.Length };
                _proof = _proof with { Publishing = target, Expected = hash };
                // 先独立提交意图。若改名成功但下一事务未提交，恢复时只对账，不覆盖。
                await lease.UpdateAsync("publishing", Save(_proof), Recheck).ConfigureAwait(false);
                if (device is { Portable: true })
                {
                    await device.CopyAsync(temp, target, _token).ConfigureAwait(false);
                }
                else
                {
                    await lease.UpdateAsync("publishing", Save(_proof), db =>
                    {
                        Recheck(db);
                        string final = device?.Resolve(target) ?? target;
                        TransferStorage.Validate(final);
                        if (AutomationIdentity.Key(temp) != key || LibraryLocation.Exists(final))
                            throw new InvalidDataException("needs_review");
                        File.Move(temp, final, overwrite: false);
                    }).ConfigureAwait(false);
                    key = null;
                }
                _proof = _proof with { Temporary = null, FileKey = null };
            }
            finally
            {
                if (key != null) DeleteOwned(temp, key);
            }
        }

        private async Task PrepareAudioAsync(FileStream stage, string path)
        {
            if (command.Codec != "original")
            {
                try
                {
                    var output = _media.Audio.Encode(_source.Input, path, command, _media.Metadata, _media.Frequency, _media.Gain, _token);
                    _proof = _proof with { DurationMs = output.DurationMs, Format = command.Codec, Target = plan.Item.Target! };
                    return;
                }
                catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException)
                {
                    if (command.Fallback != "original" || _source.Cue || plan.Item.FallbackTarget == null)
                        throw new InvalidDataException("encode_failed", ex);
                    stage.SetLength(0);
                    _proof = _proof with { Target = plan.Item.FallbackTarget };
                }
            }
            _input.Position = 0;
            await _input.CopyToAsync(stage, _token).ConfigureAwait(false);
            _proof = _proof with { DurationMs = _media.Audio.DurationMs, Format = "original" };
        }
    }
}
