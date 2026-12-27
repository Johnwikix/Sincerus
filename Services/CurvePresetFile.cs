using BassPlayerIpc.Shared;
using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using WinUIMusicPlayer.Model;

namespace WinUIMusicPlayer.Services;

// Only the response travels with a preset. Preamp and device bindings belong to the local player.
internal sealed record CurvePresetFile(string Name, CurvePresetFile.Point[] Points)
{
    internal sealed record Point(double Frequency, double GainDb);

    internal static async Task<CurvePreset> ReadAsync(string path)
    {
        using var stream = File.OpenRead(path);
        if (stream.Length > 16 * 1024) throw new InvalidDataException();
        var file = await JsonSerializer.DeserializeAsync(stream, CurvePresetFileContext.Default.CurvePresetFile);
        if (file is null || string.IsNullOrWhiteSpace(file.Name) || file.Name.Length > 80
            || file.Name.Any(char.IsControl) || file.Points is not { Length: >= 2 and <= CorrectionCurve.MaxPoints }
            || file.Points.Any(p => p is null))
            throw new InvalidDataException();

        string points = CorrectionCurve.Encode(file.Points.Select(p => new CurvePoint(p.Frequency, p.GainDb)));
        CorrectionCurve.Parse(points); // Enforce the same bounds, ordering and spacing as playback.
        return new CurvePreset(file.Name.Trim(), points);
    }

    internal static async Task WriteAsync(string path, CurvePreset preset)
    {
        var points = CorrectionCurve.Parse(preset.Points).Select(p => new Point(p.Frequency, p.GainDb)).ToArray();
        var file = new CurvePresetFile(preset.Name, points);
        string temp = Path.Combine(Path.GetDirectoryName(path)!, Path.GetRandomFileName());
        try
        {
            await File.WriteAllBytesAsync(temp, JsonSerializer.SerializeToUtf8Bytes(file, CurvePresetFileContext.Default.CurvePresetFile));
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            File.Delete(temp);
        }
    }
}

[JsonSourceGenerationOptions(WriteIndented = true, RespectRequiredConstructorParameters = true,
    PropertyNameCaseInsensitive = true, AllowDuplicateProperties = false)]
[JsonSerializable(typeof(CurvePresetFile))]
internal partial class CurvePresetFileContext : JsonSerializerContext { }
