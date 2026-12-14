using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using AudioPlayer.Decode;
using FFmpeg.AutoGen;

namespace WinUIMusicPlayer.AudioConverters;

/// <summary>只读本地载体前缀。仅有效控制包为阳性，读取或解码失败不缓存。</summary>
internal static unsafe class MqaFileProbe
{
    // 包含 FLAC 封面等元数据。自定义只读、不可定位的输入，禁止解复用器跳到文件尾。
    private const int MaxBytes = 8 * 1024 * 1024;
    private const int BufferSize = 32768;

    internal static bool? Detect(string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (path.Length < 3 || !Path.IsPathFullyQualified(path) || path[1] != ':') return false;
        string extension = Path.GetExtension(path);
        bool flac = extension.Equals(".flac", StringComparison.OrdinalIgnoreCase);
        if (!flac && !extension.Equals(".wav", StringComparison.OrdinalIgnoreCase)) return false;

        bool? result = ReadPrefix(path, flac, token);
        token.ThrowIfCancellationRequested();
        return result;
    }

    private static bool? ReadPrefix(string path, bool flac, CancellationToken token)
    {
        long started = Stopwatch.GetTimestamp();
        bool Expired() => token.IsCancellationRequested || Stopwatch.GetElapsedTime(started) >= TimeSpan.FromSeconds(3);
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1);
            bool failed = false;
            // 原生回调不得抛出托管异常。超时、I/O 失败与正常 EOF 分开处理。
            int Read(void* opaque, byte* destination, int size)
            {
                try
                {
                    if (!failed && !Expired() && file.Position < MaxBytes)
                    {
                        int count = file.Read(new Span<byte>(destination, Math.Min(size, MaxBytes - (int)file.Position)));
                        return count > 0 ? count : ffmpeg.AVERROR_EOF;
                    }
                }
                catch (Exception) { }
                failed = true;
                return ffmpeg.AVERROR_EXIT;
            }

            avio_alloc_context_read_packet read = Read;
            AVIOContext* input = null;
            AVFormatContext* format = null;
            try
            {
                var demuxer = ffmpeg.av_find_input_format(flac ? "flac" : "wav");
                if (demuxer == null || Expired()) return null;
                byte* buffer = (byte*)ffmpeg.av_malloc(BufferSize);
                if (buffer == null) return null;
                input = ffmpeg.avio_alloc_context(buffer, BufferSize, 0, null, read, default, default);
                if (input == null)
                {
                    ffmpeg.av_free(buffer);
                    return null;
                }
                format = ffmpeg.avformat_alloc_context();
                if (format == null) return null;
                format->pb = input;
                format->flags |= ffmpeg.AVFMT_FLAG_CUSTOM_IO;
                if (ffmpeg.avformat_open_input(&format, "", demuxer, null) < 0 || failed || Expired()) return null;
                // FLAC 的有效位数可能要解析第一帧才能取得。缓存的包仍会交给 Inspect。
                if (flac)
                {
                    format->probesize = 128 * 1024;
                    format->max_analyze_duration = 100_000;
                    format->max_probe_packets = 32;
                    if (ffmpeg.avformat_find_stream_info(format, null) < 0 || failed || Expired()) return null;
                }
                int index = ffmpeg.av_find_best_stream(format, AVMediaType.AVMEDIA_TYPE_AUDIO, -1, -1, null, 0);
                if (index < 0) return null;
                AVStream* stream = format->streams[index];
                var parameters = stream->codecpar;
                if (parameters->sample_rate <= 0 || parameters->ch_layout.nb_channels <= 0
                    || (parameters->bits_per_raw_sample <= 0 && parameters->bits_per_coded_sample <= 0)) return null;
                MqaProbe? probe = MqaProbe.Create(format, stream);
                if (probe == null) return false;
                bool? detected = Inspect(format, stream, probe, Expired);
                return failed || Expired() ? null : detected;
            }
            finally
            {
                if (format != null) ffmpeg.avformat_close_input(&format);
                if (input != null)
                {
                    ffmpeg.av_free(input->buffer);
                    ffmpeg.avio_context_free(&input);
                }
                GC.KeepAlive(read);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DllNotFoundException
            or EntryPointNotFoundException or NotSupportedException or ArgumentException)
        {
            return null;
        }
    }

    private static bool? Inspect(AVFormatContext* format, AVStream* stream, MqaProbe probe, Func<bool> expired)
    {
        var codec = ffmpeg.avcodec_find_decoder(stream->codecpar->codec_id);
        if (codec == null) return null;
        AVCodecContext* decoder = ffmpeg.avcodec_alloc_context3(codec);
        AVPacket* packet = null;
        AVFrame* frame = null;
        try
        {
            if (decoder == null || ffmpeg.avcodec_parameters_to_context(decoder, stream->codecpar) < 0
                || ffmpeg.avcodec_open2(decoder, codec, null) < 0) return null;
            packet = ffmpeg.av_packet_alloc();
            frame = ffmpeg.av_frame_alloc();
            if (packet == null || frame == null) return null;

            // 每个包都取完所有帧，EOF 时送空包，避免丢掉最后一个完整控制包。
            bool haveSamples = false;
            for (int i = 0; i < 512 && !expired(); i++)
            {
                int result = ffmpeg.av_read_frame(format, packet);
                bool eof = result == ffmpeg.AVERROR_EOF;
                if (result < 0 && !eof) return null;
                if (!eof && packet->stream_index != stream->index)
                {
                    ffmpeg.av_packet_unref(packet);
                    continue;
                }
                if (!eof && (packet->flags & ffmpeg.AV_PKT_FLAG_CORRUPT) != 0) return null;
                result = ffmpeg.avcodec_send_packet(decoder, eof ? null : packet);
                ffmpeg.av_packet_unref(packet);
                if (result < 0) return null;
                while (!expired())
                {
                    result = ffmpeg.avcodec_receive_frame(decoder, frame);
                    if (result == ffmpeg.AVERROR_EOF) return haveSamples ? false : null;
                    if (result == ffmpeg.AVERROR(ffmpeg.EAGAIN) && !eof) break;
                    if (result < 0 || frame->nb_samples <= 0 || frame->decode_error_flags != 0
                        || (frame->flags & ffmpeg.AV_FRAME_FLAG_CORRUPT) != 0
                        || frame->ch_layout.nb_channels != 2 || frame->sample_rate != stream->codecpar->sample_rate)
                        return null;
                    haveSamples = true;
                    probe.Inspect(frame, frame->extended_data, frame->nb_samples);
                    ffmpeg.av_frame_unref(frame);
                    if (!probe.HasBudget) return probe.Detected;
                }
            }
            return null;
        }
        finally
        {
            if (frame != null) ffmpeg.av_frame_free(&frame);
            if (packet != null) ffmpeg.av_packet_free(&packet);
            if (decoder != null) ffmpeg.avcodec_free_context(&decoder);
        }
    }
}
