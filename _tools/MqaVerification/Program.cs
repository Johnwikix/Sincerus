using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MqaVerification;

internal static class Program
{
    private static readonly JsonSerializerOptions Strict = new()
    {
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    public static int Main(string[] args)
    {
        try
        {
            switch (args)
            {
                case ["unfold", var source, var destination]:
                    Console.WriteLine(JsonSerializer.Serialize(CoreWave.Export(source, destination)));
                    return 0;
                case ["compare-fiio", var wav, var core, var jni]:
                    var comparison = CoreWave.CompareFiio(wav, core, jni);
                    Console.WriteLine(JsonSerializer.Serialize(comparison));
                    return comparison.Status == "CORE_PCM_MATCH" ? 0 : 1;
                case ["fiio-tables", var apk]:
                    Console.WriteLine(JsonSerializer.Serialize(Core.Unfold.CheckFiioTables(apk)));
                    return 0;
                case ["selftest"]:
                    SelfTest.Run();
                    return 0;
                case ["vectors", var directory]:
                    ResearchVectors.Check(directory);
                    return 0;
                case ["compare" or "bench", var folder, var pin]:
                    var evidence = Compare(folder, pin);
                    if (args[0] == "bench")
                    {
                        Console.WriteLine(JsonSerializer.Serialize(CheckBench(folder, evidence)));
                        return 3; // Device observations always need independent review.
                    }
                    Console.WriteLine(JsonSerializer.Serialize(evidence));
                    return 0;
                default:
                    Console.Error.WriteLine("Use selftest | unfold INPUT.wav OUTPUT.wav | fiio-tables APK | compare-fiio INPUT.wav CORE.raw JNI.raw | vectors DIR | compare DIR REFERENCE_SHA256 | bench DIR REFERENCE_SHA256");
                    return 2;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException
            or JsonException or ArgumentException or OverflowException or FormatException)
        {
            Console.Error.WriteLine(JsonSerializer.Serialize(new { Status = "REJECTED", Reason = ex.Message }));
            return 1;
        }
    }

    internal sealed record Baseline(string CaseId, string Profile, int CarrierHz, int CarrierBits, int OutputHz, long Frames,
        string ReferenceProducer, string SourceSha256, string PcmSha256, string FirstLogSha256, string RepeatLogSha256);

    internal sealed record Capture(string CaseId, string Profile, int OutputHz, int Channels, string Format,
        string SourceSha256, string PlayerSha256, string LogSha256, string Tap, string OutputMode);

    internal sealed record Evidence(string Status, string ReferenceSha256, string CaptureSha256,
        Baseline Reference, Capture Candidate, string CandidatePcmSha256);

    internal sealed record Bench(string CaseId, string HostAlias, string Model, string Firmware, string Driver,
        string Input, string RunId, string Operator, string CaptureSha256, string CandidatePcmSha256,
        string NegativeSourceSha256, string VideoSha256, string TrialsSha256);

    internal static Evidence Compare(string dir, string pin)
    {
        var reference = Read<Baseline>(dir, "reference.json", out string referenceHash);
        EqualHash(referenceHash, pin, "reference.json");
        var candidate = Read<Capture>(dir, "capture.json", out string captureHash);
        RequireText(reference.CaseId, reference.ReferenceProducer, candidate.OutputMode);
        int multiplier = reference.Profile switch
        {
            "Carrier" or "Plain" => 1,
            "Core" or "RendererFeed" => 2,
            "Render2" => 4,
            "Render4" => 8,
            _ => throw new InvalidDataException("Unknown profile")
        };
        if (reference.CarrierHz is not (44100 or 48000) || reference.OutputHz != multiplier * reference.CarrierHz
            || reference.Frames <= 0 || candidate.CaseId != reference.CaseId || candidate.Profile != reference.Profile
            || candidate.Channels != 2 || candidate.OutputHz != reference.OutputHz
            || candidate.Tap is not ("PreDsp" or "Endpoint" or "Wire"))
            throw new InvalidDataException("Invalid case, channel count, capture point or sample rate");
        if (reference.CarrierBits is not (16 or 24)
            || (candidate.Format == "s16le" && (reference.CarrierBits != 16 || multiplier != 1)))
            throw new InvalidDataException("Insufficient precision or unsupported carrier depth");

        EqualHash(candidate.SourceSha256, reference.SourceSha256, "candidate source");
        CheckedFile(dir, "source.bin", reference.SourceSha256);
        CheckedFile(dir, "first.log", reference.FirstLogSha256);
        CheckedFile(dir, "repeat.log", reference.RepeatLogSha256);
        if (Same(reference.FirstLogSha256, reference.RepeatLogSha256))
            throw new InvalidDataException("Reference runs require distinct logs");
        CheckedFile(dir, "repeat.pcm", reference.PcmSha256);
        CheckedFile(dir, "player.exe", candidate.PlayerSha256);
        CheckedFile(dir, "candidate.log", candidate.LogSha256);
        if (Same(candidate.LogSha256, reference.FirstLogSha256) || Same(candidate.LogSha256, reference.RepeatLogSha256))
            throw new InvalidDataException("Reused reference log");
        using var gold = File.OpenRead(Path.Combine(dir, "reference.pcm"));
        using var actual = File.OpenRead(Path.Combine(dir, "candidate.pcm"));
        string actualHash = Pcm.Compare(gold, actual, reference.Frames, candidate.Format, reference.PcmSha256);
        return new("PCM_MATCH", referenceHash, captureHash, reference, candidate, actualHash);
    }

    // Only links the evidence files. This process never opens a device or runs a supplied executable.
    internal static object CheckBench(string dir, Evidence evidence)
    {
        var bench = Read<Bench>(dir, "bench.json", out string benchHash);
        RequireText(bench.HostAlias, bench.Model, bench.Firmware, bench.Driver, bench.Input, bench.RunId, bench.Operator);
        if (bench.CaseId != evidence.Reference.CaseId || evidence.Candidate.Tap is not ("Endpoint" or "Wire")
            || evidence.Candidate.OutputMode is not ("WasapiExclusivePush" or "WasapiExclusiveEvent" or "ASIO")
            || evidence.Reference.Profile is not ("Carrier" or "RendererFeed")
            || evidence.Reference.Frames < 10L * evidence.Reference.OutputHz
            || Same(bench.NegativeSourceSha256, evidence.Reference.SourceSha256))
            throw new InvalidDataException("Ineligible hardware route or missing independent negative control");
        EqualHash(evidence.CaptureSha256, bench.CaptureSha256, "capture.json");
        EqualHash(evidence.CandidatePcmSha256, bench.CandidatePcmSha256, "candidate.pcm");
        CheckedFile(dir, "negative.bin", bench.NegativeSourceSha256);
        CheckedFile(dir, "continuous.mp4", bench.VideoSha256);
        Trials.Check(dir, bench, evidence.Reference);
        return new { Status = "AWAITING_REVIEW", BenchSha256 = benchHash, Bench = bench, Comparison = evidence };
    }

    private static T Read<T>(string dir, string name, out string hash) where T : class
    {
        using var input = File.OpenRead(Path.Combine(dir, name));
        if (input.Length > 65536) throw new InvalidDataException($"Oversized {name}");
        var data = new byte[input.Length];
        input.ReadExactly(data);
        hash = Convert.ToHexString(SHA256.HashData(data));
        return JsonSerializer.Deserialize<T>(data, Strict) ?? throw new InvalidDataException($"Missing {name}");
    }

    private static void RequireText(params ReadOnlySpan<string> fields)
    {
        foreach (string value in fields)
            if (string.IsNullOrWhiteSpace(value)) throw new InvalidDataException("Blank identifier");
    }

    private static void CheckedFile(string dir, string name, string expected)
    {
        using var input = File.OpenRead(Path.Combine(dir, name));
        if (input.Length == 0) throw new InvalidDataException($"Empty {name}");
        EqualHash(Convert.ToHexString(SHA256.HashData(input)), expected, name);
    }

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    internal static void EqualHash(string actual, string expected, string name)
    {
        if (!Same(actual, expected)) throw new InvalidDataException($"SHA-256 mismatch for {name}");
    }
}
