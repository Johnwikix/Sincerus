using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using BassPlayerIpc.Shared;
using FFmpeg.AutoGen;
using WinUIMusicPlayer.AudioConverters;
using WinUIMusicPlayer.Model;

namespace WinUIMusicPlayer.Services.Automation;

internal readonly record struct TransferAudio(long DurationMs, int Rate, int Channels, long Samples)
{
    internal static unsafe TransferAudio Probe(string path, string? expected = null)
    {
#if SINCERUS_CLI
        ffmpeg.RootPath = AppContext.BaseDirectory;
        ffmpeg.av_log_set_level(ffmpeg.AV_LOG_QUIET);
#endif
        AVFormatContext* format = null;
        AVDictionary* options = null;
        try
        {
            FFmpegAudioConverter.SetLocalOptions(&options);
            if (ffmpeg.avformat_open_input(&format, path, null, &options) < 0 ||
                ffmpeg.avformat_find_stream_info(format, null) < 0)
                throw new InvalidDataException("invalid_audio");
            int index = ffmpeg.av_find_best_stream(format, AVMediaType.AVMEDIA_TYPE_AUDIO, -1, -1, null, 0);
            if (index < 0) throw new InvalidDataException("invalid_audio");
            var stream = format->streams[index];
            var info = stream->codecpar;
            int rate = info->sample_rate;
            int channels = info->ch_layout.nb_channels;
            if (rate is <= 0 or > 6144000 || channels is < 1 or > 64) throw new InvalidDataException("invalid_audio");
            long samples = stream->duration > 0
                ? ffmpeg.av_rescale_q(stream->duration, stream->time_base, new AVRational { num = 1, den = rate })
                : ffmpeg.av_rescale(format->duration, rate, ffmpeg.AV_TIME_BASE);
            if (samples <= 0 || samples > 7L * 86400 * rate) throw new InvalidDataException("invalid_duration");
            var codec = info->codec_id;
            string? container = Marshal.PtrToStringAnsi((nint)format->iformat->name);
            bool valid = expected switch
            {
                null => true,
                "wav" => container == "wav" && ffmpeg.avcodec_get_name(codec)?.StartsWith("pcm_", StringComparison.Ordinal) == true,
                "mp3" => container == "mp3" && codec == AVCodecID.AV_CODEC_ID_MP3,
                "aac" or "alac" => container?.StartsWith("mov,", StringComparison.Ordinal) == true &&
                    codec == (expected == "aac" ? AVCodecID.AV_CODEC_ID_AAC : AVCodecID.AV_CODEC_ID_ALAC),
                "flac" => container == "flac" && codec == AVCodecID.AV_CODEC_ID_FLAC,
                "ogg" => container == "ogg" && codec == AVCodecID.AV_CODEC_ID_VORBIS,
                "opus" => container == "ogg" && codec == AVCodecID.AV_CODEC_ID_OPUS,
                _ => false
            };
            if (!valid) throw new InvalidDataException("invalid_output");
            return new(ffmpeg.av_rescale(samples, 1000, rate), rate, channels, samples);
        }
        finally
        {
            if (format != null) ffmpeg.avformat_close_input(&format);
            ffmpeg.av_dict_free(&options);
        }
    }

    internal TransferAudio Encode(AudioInput input, string temporary, TransferCommand command,
        ConversionMetadata? metadata, int frequency, int gain, CancellationToken token)
    {
        new FFmpegAudioConverter().Convert(input, temporary, command.Codec, frequency, gain, command.Rate, metadata,
            token, strictLocal: true);
        token.ThrowIfCancellationRequested();
        var output = Probe(temporary, command.Codec);
        long expectedSamples = input.SampleRange?.FrameCount ?? Samples;
        long expectedRate = input.SampleRange?.SampleRate ?? Rate;
        double expectedMs = expectedSamples * 1000d / expectedRate;
        int maximumChannels = command.Codec == "mp3" ? 2 : Channels;
        if (output.Channels > maximumChannels || Math.Abs(output.DurationMs - expectedMs) > (command.Lossy ? 150 : 50) ||
            input.SampleRange != null && !command.Lossy && expectedRate == output.Rate && expectedSamples != output.Samples)
            throw new InvalidDataException("invalid_output");
        return output;
    }
}
