using BassPlayerIpc.Shared;
using Sincerus.Cli;
using SQLitePCL;
using System.Diagnostics;
using System.Text.Json;
using WinUIMusicPlayer.AudioConverters;

namespace WinUIMusicPlayer.Services.Automation;

internal static class TransferRegression
{
    private static void Check(bool ok, string reason)
    {
        if (!ok) throw new InvalidOperationException(reason);
    }

    private static void Reject(Action action)
    {
        try { action(); }
        catch (Exception ex) when (ex is InvalidDataException or UnauthorizedAccessException) { return; }
        throw new InvalidOperationException("Unsafe input accepted");
    }

    private static void Main()
    {
        var directory = Directory.CreateTempSubdirectory("Sincerus.Transfer.");
        try { Run(directory.FullName); }
        finally { directory.Delete(true); }
    }

    private static void Run(string root)
    {
        string disk = "disk-" + Wire.Digest("mock");
        var preview = new TransferCommand("devices sync-preview", MusicIds: [1], DeviceId: disk);
        var sync = preview with { Command = "devices sync", Apply = true, PlanHash = new('A', 64), PlanToken = "token" };
        preview.Validate(null);
        sync.Validate("request");
        Check(sync.Parameters() == preview.Parameters(), "device preview/apply drift");
        Check(AutomationCommands.Describe(new("transfer", Transfer: preview)).MinTier == 2, "device preview tier");
        Check(AutomationCommands.Describe(new("transfer", Transfer: sync, RequestId: "request")).MinTier == 3, "device write tier");
        Reject(() => (preview with { DeviceId = "default" }).Validate(null));
        Reject(() => (preview with { MusicIds = [1, 1] }).Validate(null));
        Reject(() => (preview with { MusicIds = [.. Enumerable.Range(1, 501)] }).Validate(null));
        Reject(() => (preview with { Fallback = "original" }).Validate(null));
        Reject(() => (sync with { Apply = false }).Validate("request"));
        Reject(() => (sync with { OutputDir = root }).Validate("request"));
        var transport = new McpTools(2).List()["tools"]!.AsArray();
        Check(transport.Any(t => t!["name"]!.GetValue<string>() == "devices_sync_preview")
              && !transport.Any(t => t!["name"]!.GetValue<string>() is "devices_scan" or "devices_sync"),
            "read-only listing exposed a write");
        var schema = transport.Single(t => t!["name"]!.GetValue<string>() == "convert")!["inputSchema"]!["properties"]!;
        Check(schema["apply"] == null && schema["requestId"] == null && schema["planHash"] == null && schema["planToken"] == null,
            "export schema exposed apply parameters");

        string path = Path.Combine(root, "audio.wav");
        string target = Path.Combine(root, "output.wav");
        var command = new TransferCommand("convert", MusicId: 1, Output: target, Format: "wav");
        command.Validate(null);
        Reject(() => (command with { Bitrate = 320 }).Validate(null));
        Reject(() => (command with { MusicIds = [2] }).Validate(null));
        Reject(() => (command with { Output = Path.Combine(root, "..", "out.wav") }).Validate(null));
        Reject(() => (command with { Apply = true }).Validate(null));
        Reject(() => (command with { Format = "mp3", Bitrate = 500, Output = target + ".mp3" }).Validate(null));
        var query = new Query("transfer", Transfer: command);
        Check(AutomationCommands.Describe(query).MinTier == 2, "preview tier");
        var apply = query with { Transfer = command with { Apply = true, PlanHash = new('A', 64), PlanToken = "token" }, RequestId = "receipt" };
        Check(AutomationCommands.Describe(apply).MinTier == 3, "apply tier");
        string escaped = target.Replace("\\", "\\\\");
        var args = JsonElement.Parse($$"""{"format":"wav","musicId":1,"output":"{{escaped}}"}""");
        Reject(() => new McpTools(1).Bind("convert", args));
        Check(new McpTools(2).Bind("convert", args).Query.Transfer == command, "MCP preview");
        Reject(() => new McpTools(2).Bind("convert", JsonElement.Parse(
            $$"""{"format":"wav","musicId":1,"output":"{{escaped}}","apply":true,"requestId":"test","planHash":"{{new string('A', 64)}}","planToken":"fake"}""")));
        using (var stream = new BinaryWriter(File.Create(path)))
        {
            stream.Write("RIFF"u8);
            stream.Write(36 + 192000 * 2);
            stream.Write("WAVEfmt "u8);
            stream.Write(16);
            stream.Write((short)1);
            stream.Write((short)2);
            stream.Write(48000);
            stream.Write(192000);
            stream.Write((short)4);
            stream.Write((short)16);
            stream.Write("data"u8);
            stream.Write(192000 * 2);
            for (int i = 0; i < 96000; i++) stream.Write(i < 48000 ? 0x00100010 : 0x00400040);
        }
        SharedFileAsync(root, path).GetAwaiter().GetResult();
        using var parent = new TransferDirectory(target, false);
        var input = TransferAudio.Probe(path);
        Check(input.Samples == 96000 && input.Channels == 2, "source");
        foreach (string codec in new[] { "wav", "flac", "alac", "mp3", "ogg", "opus", "aac" })
        {
            string temp = target + codec + ".tmp";
            using var guard = new FileStream(temp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.ReadWrite);
            var result = input.Encode(new AudioInput(path), temp, command with { Format = codec }, null, 0, 0, default);
            Check(result.Channels == 2 && guard.Length > 0, codec);
            Console.WriteLine($"PASS {codec} {result.DurationMs} ms");
        }

        for (int i = 0; i < 2; i++)
        {
            string temp = target + i + ".tmp";
            var result = input.Encode(new AudioInput(path, new AudioSampleRange(48000 * i, 48000 * (i + 1), 48000)),
                temp, command, null, 0, 0, default);
            Check(result.Samples == 48000, "cue length");
            var wav = File.ReadAllBytes(temp).AsSpan();
            int at = wav.IndexOf("data"u8) + 8;
            for (int frame = 0; frame < 48000; frame++)
                Check(BitConverter.ToInt32(wav[(at + frame * 4)..]) == (i == 0 ? 0x00100010 : 0x00400040), "cue overrun");
        }
        string longFolder = Directory.CreateDirectory(Path.Combine(root, new string('a', 115), new string('b', 115), "音频转换")).FullName;
        string longSource = Path.Combine(longFolder, "本地音乐测试.wav");
        File.Copy(path, longSource);
        using (var folder = new TransferDirectory(longSource, false))
        {
            var output = input.Encode(new AudioInput(longSource), Path.Combine(longFolder, "完成.tmp"),
                command with { Format = "flac" }, null, 0, 0, default);
            Check(output.Samples == input.Samples && longSource.Length > 260, "long path");
        }

        // 生成 2 声道 DSD64 静音。按完整 DSF 块写入，覆盖 DSD→PCM 采样率和增益转换。
        string dsf = Path.Combine(root, "source.dsf");
        const int blockSize = 4096, blocks = 86, dataBytes = blockSize * 2 * blocks;
        using (var source = new BinaryWriter(File.Create(dsf)))
        {
            source.Write("DSD "u8);
            source.Write(28L);
            source.Write(dataBytes + 92L);
            source.Write(0L);
            source.Write("fmt "u8);
            source.Write(52L);
            source.Write(1);
            source.Write(0);
            source.Write(2);
            source.Write(2);
            source.Write(2822400);
            source.Write(1);
            source.Write(blocks * blockSize * 8L);
            source.Write(blockSize);
            source.Write(0);
            source.Write("data"u8);
            source.Write(dataBytes + 12L);
            source.Write(Enumerable.Repeat((byte)0x69, dataBytes).ToArray());
        }
        var dsd = TransferAudio.Probe(dsf);
        var pcm = dsd.Encode(new AudioInput(dsf), dsf + ".tmp", command with { Format = "flac" }, null, 88200, 6, default);
        Check(pcm.Channels == 2 && pcm.Rate == 88200 && Math.Abs(pcm.DurationMs - 1000) < 10, "DSD output");
        string invalid = Path.Combine(root, "invalid.flac");
        File.WriteAllText(invalid, "not audio");
        Reject(() => TransferAudio.Probe(invalid));
        Console.WriteLine("PASS long path, DSD64 → 88200 Hz, invalid audio");

        using var cancel = new CancellationTokenSource();
        var converter = new FFmpegAudioConverter();
        converter.progressEvent += (_, _) => cancel.Cancel();
        bool stopped = false;
        try { converter.Convert(new AudioInput(path), target, "flac", token: cancel.Token, strictLocal: true); }
        catch (OperationCanceledException) { stopped = true; }
        Check(stopped, "conversion ignored cancellation");
        File.Delete(target);
        File.CreateHardLink(target, path);
        Reject(() => AutomationIdentity.HoldAudio(path, root, out _).Dispose());
        Console.WriteLine("PASS CUE bounds, cancellation, hard links, permission and MCP contracts");
        string folderName = Directory.CreateDirectory(Path.Combine(root, "MUSIC", "Artist")).FullName;
        File.Copy(path, Path.Combine(folderName, "Imported.wav"));
        File.WriteAllText(Path.Combine(folderName, "Imported.lrc"), "[00:00]Test");
        var simulated = new FixtureVolume(root, disk);
        var files = simulated.ScanAsync(default).GetAwaiter().GetResult();
        Check(files.Count == 1 && files[0].Relative == Path.Combine("MUSIC", "Artist", "Imported.wav"), "device scan scope");
        simulated.Present = false;
        Reject(() => simulated.ScanAsync(default).GetAwaiter().GetResult());
        Console.WriteLine("PASS mocked disk, scan scope and replacement");
    }

    private static async Task SharedFileAsync(string root, string wav)
    {
        const int count = 100;
        int payload = Environment.GetEnvironmentVariable("SINCERUS_TRANSFER_GIB") == "1" ? 1 << 30 : 1 << 21;
        string path = Path.Combine(root, "album.wav");
        using (var output = new BinaryWriter(File.Create(path)))
        {
            using var source = File.OpenRead(wav);
            byte[] header = new byte[44];
            source.ReadExactly(header);
            output.Write(header);
            output.BaseStream.Position = 4;
            output.Write(payload + 36);
            output.BaseStream.Position = 40;
            output.Write(payload);
            output.BaseStream.SetLength(payload + 44);
        }
        raw.SetProvider(new SQLite3Provider_e_sqlite3());
        BatchSql.Check(raw.sqlite3_open(":memory:", out var handle));
        using var db = handle;
        BatchSql.Execute(db, "CREATE TABLE Music(Id INTEGER PRIMARY KEY, Path TEXT, SourceId INTEGER)");
        var ids = Enumerable.Range(1, count).ToArray();
        foreach (int id in ids) BatchSql.Execute(db, "INSERT INTO Music VALUES(?,?,0)", id, path);
        var previousTime = File.GetLastWriteTimeUtc(path);
        string? previousDigest = null;
        foreach (var phase in new[] { "preview", "apply" })
        {
            var timer = Stopwatch.StartNew();
            long bytes = 0;
            int reads = 0;
            string? digest = null;
            using (var inputs = TransferInputs.Create(db, ids, default))
            {
                foreach (int[] page in ids.Chunk(32))
                {
                    foreach (int track in page)
                    {
                        using var file = AutomationIdentity.HoldAudio(path, root, out var stamp);
                        var material = await TransferInputs.InspectAsync(file, stamp, root, default, inputs);
                        // SHA256.HashDataAsync 前定位到起点。每个文件都是新句柄，返回时可直接读出实际消耗的字节数。
                        if (file.Position > 0) reads++;
                        bytes += file.Position;
                        digest ??= material.Hash;
                        Check(material.Hash == digest && material.Audio.Samples == payload / 4, "CUE fingerprint mismatch");
                        if (track != 1) continue;
                        file.Dispose();
                        bool locked = false;
                        try { using var writer = File.OpenWrite(path); }
                        catch (IOException) { locked = true; }
                        Check(locked, "shared source was writable between tracks");
                    }
                }
            }
            Check(reads == 1 && bytes == payload + 44, "source read more than once");
            Console.WriteLine($"PASS {phase}: {count} CUE rows, {reads} full hash, {bytes} bytes, {timer.ElapsedMilliseconds} ms");
            if (phase == "preview")
            {
                previousDigest = digest;
                using (var edit = File.OpenWrite(path))
                {
                    edit.Position = 50;
                    edit.WriteByte(77);
                }
                File.SetLastWriteTimeUtc(path, previousTime);
            }
            else Check(previousDigest != digest, "reused stale fingerprint after same-size edit");
        }
        using (var inputs = TransferInputs.Create(db, ids, default))
        {
            using var file = AutomationIdentity.HoldAudio(path, root, out var stamp);
            await TransferInputs.InspectAsync(file, stamp, root, default, inputs);
            bool canceled = false;
            try { await TransferInputs.InspectAsync(file, stamp, root, new CancellationToken(true), inputs); }
            catch (OperationCanceledException) { canceled = true; }
            Check(canceled, "cached read ignored cancellation");
        }
        using var exclusive = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    }

    private sealed class FixtureVolume(string root, string id)
        : TransferStorage(new(id, "Test", "disk", "Test", 0, true), "mock", root, "test")
    {
        internal bool Present { get; set; } = true;
        internal override void Check()
        {
            if (!Present) throw new InvalidDataException("device_unavailable");
        }
    }
}
