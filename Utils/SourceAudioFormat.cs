using System;
using System.Globalization;
using WinUIMusicPlayer.Model;

namespace WinUIMusicPlayer.Utils;

/// <summary>Formats stored file metadata for display, including compressed file bit rates.</summary>
internal static partial class SourceAudioFormat
{
    internal static string Describe(Music music)
    {
        string extension = music.Extension.Trim().TrimStart('.').ToUpperInvariant();
        ReadOnlySpan<char> codec = CodecName(music.CodecId);
        bool sourceIsLossy = music.EncodingKind == 2 || IsLossyCodec(codec);
        string detail;
        if (!sourceIsLossy && IsDsd(extension, codec, music.BitDepth))
        {
            int multiplier = GetDsdMultiplier(music.SampleRate);
            detail = multiplier > 0 ? $"DSD{multiplier}" : "DSD";
            if (extension == detail || extension == "DSD") extension = "";
        }
        else
        {
            string sampleRate = music.SampleRate > 0
                ? (music.SampleRate / 1000m).ToString("0.##", CultureInfo.CurrentCulture) + " kHz" : "";
            string bitDepth = !sourceIsLossy && IsLossless(extension, codec, music.EncodingKind) && music.BitDepth > 0
                ? $"{music.BitDepth} bit" : "";
            detail = Join(bitDepth, sampleRate, " / ");
        }
        return Join(Join(extension, detail, " · "), FormatBitRate(music.BitRate), " · ");
    }

    internal static bool IsLossy(Music music)
    {
        // Legacy rows can identify a codec by its extension alone (for example, MP3).
        ReadOnlySpan<char> extension = music.Extension.AsSpan().Trim().TrimStart('.');
        return music.EncodingKind == 2 || IsLossyCodec(CodecName(music.CodecId))
            || music.EncodingKind == 0 && IsLossyCodec(extension);
    }

    internal static string FormatBitRate(int kbps)
    {
        if (kbps <= 0) return "";
        decimal value = kbps;
        string unit = "kbps";
        if (kbps >= 1000)
        {
            value = Math.Round(kbps / 1000m, 2, MidpointRounding.AwayFromZero);
            unit = "Mbps";
            // Carry after rounding as well (for example, 999995 kbps becomes 1 Gbps).
            if (value >= 1000)
            {
                value = Math.Round(kbps / 1000000m, 2, MidpointRounding.AwayFromZero);
                unit = "Gbps";
            }
        }
        return value.ToString("0.##", CultureInfo.CurrentCulture) + " " + unit;
    }

    private static int GetDsdMultiplier(int sampleRate)
    {
        // Old fallback rows may contain FFmpeg's packed-byte rate. Match only exact standard rates.
        if (sampleRate > 0 && sampleRate < 2822400) sampleRate *= 8;
        return sampleRate switch
        {
            2822400 or 3072000 => 64,
            5644800 or 6144000 => 128,
            11289600 or 12288000 => 256,
            22579200 or 24576000 => 512,
            45158400 or 49152000 => 1024,
            _ => 0
        };
    }

    private static string Join(string first, string second, string separator)
        => first.Length == 0 ? second : second.Length == 0 ? first : first + separator + second;
}
