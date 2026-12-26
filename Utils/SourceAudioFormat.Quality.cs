using System;

namespace WinUIMusicPlayer.Utils;

internal static partial class SourceAudioFormat
{
    internal static string QualityBadge(string? extension, string? codecId, int encodingKind, int sampleRate, int bitDepth, int channels)
    {
        ReadOnlySpan<char> format = extension.AsSpan().Trim().TrimStart('.');
        ReadOnlySpan<char> codec = CodecName(codecId);
        if (encodingKind == 2 || IsLossyCodec(codec)) return "";
        if (IsDsd(format, codec, bitDepth)) return "DSD";
        if (sampleRate <= 0 || bitDepth <= 0 || !IsLossless(format, codec, encodingKind)) return "";
        if (sampleRate >= 48000 && bitDepth >= 24) return "HR";
        if (sampleRate == 44100 && bitDepth == 16 && channels == 2) return "CD";
        return "SQ";
    }

    internal static string ClassifyQualityTier(string? extension, string? codecId, int encodingKind, int sampleRate, int bitDepth)
    {
        ReadOnlySpan<char> format = extension.AsSpan().Trim().TrimStart('.');
        ReadOnlySpan<char> codec = CodecName(codecId);
        if (encodingKind == 2 || IsLossyCodec(codec)) return "lossy";
        if (IsDsd(format, codec, bitDepth) || sampleRate >= 2822400) return "dsd";
        if (IsLossless(format, codec, encodingKind))
        {
            if (bitDepth <= 0) return "other";
            return sampleRate > 48000 || bitDepth > 16 ? "hi_res" : "cd_lossless";
        }
        if (encodingKind == 0 && IsLossyCodec(format)) return "lossy";
        return "other";
    }

    private static bool IsDsd(ReadOnlySpan<char> extension, ReadOnlySpan<char> codec, int bitDepth)
    {
        return extension.Equals("DSF", StringComparison.OrdinalIgnoreCase)
            || extension.Equals("DFF", StringComparison.OrdinalIgnoreCase)
            || extension.Equals("DSD", StringComparison.OrdinalIgnoreCase)
            || codec.StartsWith("DSD", StringComparison.OrdinalIgnoreCase)
            || codec.Equals("DST", StringComparison.OrdinalIgnoreCase)
            || bitDepth == 1 && extension.Equals("WV", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsLossless(ReadOnlySpan<char> extension, ReadOnlySpan<char> codec, int encodingKind)
    {
        // Older WAV metadata can label any RIFF codec as lossless and store the container width.
        if (WaveSourceFormat.IsWave(extension)) return WaveSourceFormat.IsLinearPcm(codec);
        if (encodingKind != 0) return encodingKind == 1;
        // Legacy rows can lack a codec. File types like WAV, AIFF and M4A can carry lossy audio.
        return codec.StartsWith("PCM_", StringComparison.OrdinalIgnoreCase)
            || codec.Equals("WMA LOSSLESS", StringComparison.OrdinalIgnoreCase)
            || codec.Equals("WMALOSSLESS", StringComparison.OrdinalIgnoreCase)
            || IsLosslessFormat(codec)
            || IsLosslessFormat(extension);
    }

    private static bool IsLosslessFormat(ReadOnlySpan<char> format)
        => format.Equals("FLAC", StringComparison.OrdinalIgnoreCase)
            || format.Equals("ALAC", StringComparison.OrdinalIgnoreCase)
            || format.Equals("APE", StringComparison.OrdinalIgnoreCase)
            || format.Equals("TAK", StringComparison.OrdinalIgnoreCase)
            || format.Equals("TTA", StringComparison.OrdinalIgnoreCase);

    private static bool IsLossyCodec(ReadOnlySpan<char> codec)
        => codec.StartsWith("ADPCM_", StringComparison.OrdinalIgnoreCase)
            || codec.Equals("AAC", StringComparison.OrdinalIgnoreCase)
            || codec.Equals("MP2", StringComparison.OrdinalIgnoreCase)
            || codec.Equals("MP3", StringComparison.OrdinalIgnoreCase)
            || codec.Equals("OPUS", StringComparison.OrdinalIgnoreCase)
            || codec.Equals("VORBIS", StringComparison.OrdinalIgnoreCase)
            || codec.Equals("AC3", StringComparison.OrdinalIgnoreCase)
            || codec.Equals("EAC3", StringComparison.OrdinalIgnoreCase)
            || codec.Equals("WMAV1", StringComparison.OrdinalIgnoreCase)
            || codec.Equals("WMAV2", StringComparison.OrdinalIgnoreCase)
            || codec.Equals("WMAPRO", StringComparison.OrdinalIgnoreCase)
            || codec.Equals("WMAVOICE", StringComparison.OrdinalIgnoreCase)
            || codec.Equals("PCM_ALAW", StringComparison.OrdinalIgnoreCase)
            || codec.Equals("PCM_MULAW", StringComparison.OrdinalIgnoreCase)
            || codec.Equals("PCM_VIDC", StringComparison.OrdinalIgnoreCase);

    private static ReadOnlySpan<char> CodecName(string? value)
    {
        ReadOnlySpan<char> codec = value.AsSpan().Trim();
        const string ffmpegPrefix = "AV_CODEC_ID_";
        return codec.StartsWith(ffmpegPrefix, StringComparison.OrdinalIgnoreCase) ? codec[ffmpegPrefix.Length..] : codec;
    }
}
