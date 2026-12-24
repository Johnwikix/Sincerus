using FFmpeg.AutoGen;

namespace AudioPlayer.Decode;

/// <summary>仓库的 DSF 解复用器把有效采样数写入 duration，单位为每声道字节。
/// 部分文件的 data 长度少算了 12 字节块头，解复用器会返回带填充的短末包。
/// 此时每个声道仍从固定块边界开始，不能按短包长度平分。</summary>
internal static unsafe class DsfPacket
{
    // DSF 文件头已给出完整音频参数和时长。不要为了探测不可解码的封面再缓存数秒音频。
    internal static void LimitProbe(AVFormatContext* format)
    {
        if (format->nb_streams == 0) return;
        var stream = format->streams[0];
        var codec = stream->codecpar;
        if (codec->codec_id is AVCodecID.AV_CODEC_ID_DSD_LSBF_PLANAR or AVCodecID.AV_CODEC_ID_DSD_MSBF_PLANAR
            && stream->duration > 0 && codec->sample_rate > 0 && codec->ch_layout.nb_channels > 0)
            format->probesize = Math.Min(format->probesize, 32768);
    }

    internal static void TrimPadding(AVStream* stream, AVPacket* packet)
    {
        var codec = stream->codecpar;
        if (codec->codec_id is not (AVCodecID.AV_CODEC_ID_DSD_LSBF_PLANAR or AVCodecID.AV_CODEC_ID_DSD_MSBF_PLANAR)
            || stream->duration <= 0 || packet->pts < 0 || codec->ch_layout.nb_channels <= 0
            || stream->time_base.num != 1 || stream->time_base.den != codec->sample_rate) return;

        int channels = codec->ch_layout.nb_channels;
        int stride = codec->block_align / channels;
        long remaining = stream->duration - packet->pts;
        if (remaining >= stride || stride <= 0) return;
        if (remaining <= 0)
        {
            ffmpeg.av_shrink_packet(packet, 0);
            return;
        }

        int valid = (int)remaining;
        // 标准 DSF 的末包已经由 FFmpeg 按声道紧凑排列。
        if (packet->size == valid * channels) return;
        if (packet->size < (channels - 1) * stride + valid)
            throw new InvalidDataException("Truncated DSF channel block.");
        if (ffmpeg.av_packet_make_writable(packet) < 0) throw new OutOfMemoryException();
        var data = new Span<byte>(packet->data, packet->size);
        for (int ch = 1; ch < channels; ch++)
            data.Slice(ch * stride, valid).CopyTo(data[(ch * valid)..]);
        ffmpeg.av_shrink_packet(packet, valid * channels);
        packet->duration = valid;
    }
}
