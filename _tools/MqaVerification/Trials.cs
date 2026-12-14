using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace MqaVerification;

internal static class Trials
{
    private const string Header = "RunId,Trial,StartMs,EndMs,OutputHz,Indication,LockMs,Dropouts";
    private static readonly string[] Order = ["N0", "A1", "B1", "N1", "B2", "A2", "N2"];

    // Strict unquoted CSV. Times are offsets in a single continuous recording on the external bench.
    internal static void Check(string dir, Program.Bench bench, Program.Baseline reference)
    {
        using var input = File.OpenRead(Path.Combine(dir, "trials.csv"));
        if (input.Length > 65536) throw new InvalidDataException("Trial log too large");
        byte[] data = new byte[input.Length];
        input.ReadExactly(data);
        Program.EqualHash(Convert.ToHexString(SHA256.HashData(data)), bench.TrialsSha256, "trials.csv");

        using var rows = new StringReader(new UTF8Encoding(false, true).GetString(data));
        if (rows.ReadLine() != Header) throw new InvalidDataException("Trial log header mismatch");
        int previousEnd = 0;
        string? control = null;
        foreach (string id in Order)
        {
            string[] values = (rows.ReadLine() ?? "").Split(',');
            if (values.Length != 8 || values[0] != bench.RunId || values[1] != id)
                throw new InvalidDataException($"Trial {id} missing, out of order or wrong run");

            int start = Number(values[2]);
            int end = Number(values[3]);
            int rate = Number(values[4]);
            string state = values[5];
            int delay = Number(values[6]);
            if (start < previousEnd || end - start < 10000L + delay || rate != reference.OutputHz
                || delay > 5000 || Number(values[7]) != 0)
                throw new InvalidDataException($"Trial {id} failed timing, sample rate or dropout criteria");
            previousEnd = end;

            if (id[0] == 'N')
            {
                if (state != "PCM" || delay != 0) throw new InvalidDataException($"Trial {id} false positive");
                continue;
            }
            control ??= state; // A1 determines the positive state. Every A/B trial must agree.
            bool valid = reference.Profile == "Carrier" ? state is "MQA" or "Studio" : state == "Renderer";
            if (!valid || state != control) throw new InvalidDataException($"Trial {id} inconsistent DAC state");
        }
        if (rows.ReadLine() != null) throw new InvalidDataException("Trial log has extra rows");
    }

    private static int Number(string text) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int value)
            ? value : throw new InvalidDataException("Trial field must be a nonnegative integer");
}
