using System;
using System.IO;
using System.Threading;
using FFmpeg.AutoGen;

namespace WinUIMusicPlayer.Services.Automation;

/// <summary>
/// 面向 CLI / MCP 音频识词的轻量 FFmpeg 转码器：
/// 按需懒加载同目录 FFmpeg 9.0.1 共享库，将大体积或非 MP3 音频转为单声道 24 kHz 64 kbps MP3（剥离封面与元数据）。
/// 仅依赖 System.* 与 FFmpeg.AutoGen，供主程序与 NativeAOT CLI 共用。
/// </summary>
internal static unsafe class AutomationAudioTranscoder
{
    private const int TargetSampleRate = 24000;
    private const int TargetChannels = 1;
    private const long TargetBitRate = 64_000;
    private static readonly int AverrorEagain = ffmpeg.AVERROR(ffmpeg.EAGAIN);

    private static readonly Lock InitLock = new();
    private static bool _initialized;

    private static void NormalizeChannelLayout(AVChannelLayout* layout)
    {
        if (layout->order == AVChannelOrder.AV_CHANNEL_ORDER_UNSPEC)
        {
            int channels = Math.Max(1, layout->nb_channels);
            ffmpeg.av_channel_layout_uninit(layout);
            ffmpeg.av_channel_layout_default(layout, channels);
        }
    }

    private static void EnsureInitialized()
    {
        if (Volatile.Read(ref _initialized)) return;
        lock (InitLock)
        {
            if (_initialized) return;
            ffmpeg.RootPath = AppContext.BaseDirectory;
#if SINCERUS_CLI
            ffmpeg.av_log_set_level(ffmpeg.AV_LOG_QUIET);
#endif
            Volatile.Write(ref _initialized, true);
        }
    }

    internal static void TranscodeToSpeechMp3(string inputPath, string outputPartPath, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        EnsureInitialized();

        AVFormatContext* inFmt = null;
        AVDictionary* inputOptions = null;
        AVCodecContext* decCtx = null;
        AVFormatContext* ofmtCtx = null;
        AVCodecContext* encCtx = null;
        SwrContext* swr = null;
        AVPacket* pkt = null;
        AVPacket* outPkt = null;
        AVFrame* decFrame = null;
        AVFrame* swrFrame = null;
        FrameChunker? chunker = null;

        try
        {
            pkt = ffmpeg.av_packet_alloc();
            outPkt = ffmpeg.av_packet_alloc();
            decFrame = ffmpeg.av_frame_alloc();
            swrFrame = ffmpeg.av_frame_alloc();
            if (pkt == null || outPkt == null || decFrame == null || swrFrame == null)
                throw new InvalidDataException("transcode_failed");

            ffmpeg.av_dict_set(&inputOptions, "protocol_whitelist", "file", 0);
            int ret = ffmpeg.avformat_open_input(&inFmt, inputPath, null, &inputOptions);
            if (ret < 0 || inFmt == null)
                throw new InvalidDataException("transcode_failed");
            if (ffmpeg.avformat_find_stream_info(inFmt, null) < 0)
                throw new InvalidDataException("transcode_failed");

            int streamIndex = ffmpeg.av_find_best_stream(inFmt, AVMediaType.AVMEDIA_TYPE_AUDIO, -1, -1, null, 0);
            if (streamIndex < 0)
                throw new InvalidDataException("transcode_failed");

            AVStream* inStream = inFmt->streams[streamIndex];
            AVCodec* decoder = ffmpeg.avcodec_find_decoder(inStream->codecpar->codec_id);
            if (decoder == null)
                throw new InvalidDataException("transcode_failed");

            decCtx = ffmpeg.avcodec_alloc_context3(decoder);
            if (decCtx == null || ffmpeg.avcodec_parameters_to_context(decCtx, inStream->codecpar) < 0)
                throw new InvalidDataException("transcode_failed");
            if (ffmpeg.avcodec_open2(decCtx, decoder, null) < 0)
                throw new InvalidDataException("transcode_failed");

            NormalizeChannelLayout(&decCtx->ch_layout);

            ffmpeg.avformat_alloc_output_context2(&ofmtCtx, null, "mp3", outputPartPath);
            if (ofmtCtx == null)
                throw new InvalidDataException("transcode_failed");

            AVCodec* encoder = ffmpeg.avcodec_find_encoder(AVCodecID.AV_CODEC_ID_MP3);
            if (encoder == null)
                throw new InvalidDataException("transcode_failed");

            encCtx = ffmpeg.avcodec_alloc_context3(encoder);
            if (encCtx == null)
                throw new InvalidDataException("transcode_failed");

            AVSampleFormat encFmt = SelectSampleFormat(encCtx, encoder);
            int outRate = SnapRateToEncoder(encCtx, encoder, TargetSampleRate);

            encCtx->sample_fmt = encFmt;
            encCtx->sample_rate = outRate;
            encCtx->bit_rate = TargetBitRate;
            ffmpeg.av_channel_layout_default(&encCtx->ch_layout, TargetChannels);
            if ((ofmtCtx->oformat->flags & ffmpeg.AVFMT_GLOBALHEADER) != 0)
                encCtx->flags |= ffmpeg.AV_CODEC_FLAG_GLOBAL_HEADER;

            if (ffmpeg.avcodec_open2(encCtx, encoder, null) < 0)
                throw new InvalidDataException("transcode_failed");

            AVStream* outStream = ffmpeg.avformat_new_stream(ofmtCtx, null);
            if (outStream == null)
                throw new InvalidDataException("transcode_failed");
            outStream->time_base = new AVRational { num = 1, den = outRate };
            if (ffmpeg.avcodec_parameters_from_context(outStream->codecpar, encCtx) < 0)
                throw new InvalidDataException("transcode_failed");

            ret = ffmpeg.swr_alloc_set_opts2(&swr, &encCtx->ch_layout, encFmt, outRate,
                &decCtx->ch_layout, decCtx->sample_fmt, decCtx->sample_rate, 0, null);
            if (ret < 0 || swr == null || ffmpeg.swr_init(swr) < 0)
                throw new InvalidDataException("transcode_failed");

            AVSampleFormat swrInFmt = decCtx->sample_fmt;
            int swrInRate = decCtx->sample_rate;
            int swrInNbCh = decCtx->ch_layout.nb_channels;
            int swrInOrder = (int)decCtx->ch_layout.order;
            ulong swrInMask = decCtx->ch_layout.u.mask;

            static bool SwrMatchesFrame(AVFrame* f, AVSampleFormat inFmt, int inRate, int inNbCh, int inOrder, ulong inMask) =>
                (AVSampleFormat)f->format == inFmt && f->sample_rate == inRate &&
                f->ch_layout.nb_channels == inNbCh && (int)f->ch_layout.order == inOrder &&
                (f->ch_layout.order != AVChannelOrder.AV_CHANNEL_ORDER_NATIVE || f->ch_layout.u.mask == inMask);

            static void RebuildSwr(ref SwrContext* current, AVCodecContext* encoderCtx, AVSampleFormat outFmt, int targetRate,
                AVFrame* f, AVFrame* resampled, FrameChunker feeder, ref AVSampleFormat inFmt, ref int inRate, ref int inNbCh, ref int inOrder, ref ulong inMask,
                CancellationToken ct)
            {
                if (current != null)
                {
                    while (true)
                    {
                        ct.ThrowIfCancellationRequested();
                        PrepareFrame(resampled, outFmt, targetRate, &encoderCtx->ch_layout);
                        int flushRet = ffmpeg.swr_convert_frame(current, resampled, null);
                        if (flushRet < 0) throw new InvalidDataException("transcode_failed");
                        if (resampled->nb_samples == 0) break;
                        feeder.Push(resampled);
                        if (ffmpeg.swr_get_out_samples(current, 0) <= 0) break;
                    }
                }
                SwrContext* fresh = null;
                try
                {
                    int allocRet = ffmpeg.swr_alloc_set_opts2(&fresh, &encoderCtx->ch_layout, outFmt, targetRate,
                        &f->ch_layout, (AVSampleFormat)f->format, f->sample_rate, 0, null);
                    if (allocRet < 0 || fresh == null || ffmpeg.swr_init(fresh) < 0)
                        throw new InvalidDataException("transcode_failed");
                    SwrContext* old = current;
                    current = fresh;
                    fresh = null;
                    if (old != null) ffmpeg.swr_free(&old);
                }
                finally
                {
                    if (fresh != null) ffmpeg.swr_free(&fresh);
                }
                inFmt = (AVSampleFormat)f->format;
                inRate = f->sample_rate;
                inNbCh = f->ch_layout.nb_channels;
                inOrder = (int)f->ch_layout.order;
                inMask = f->ch_layout.u.mask;
            }

            if ((ofmtCtx->oformat->flags & ffmpeg.AVFMT_NOFILE) == 0)
            {
                ret = ffmpeg.avio_open(&ofmtCtx->pb, outputPartPath, ffmpeg.AVIO_FLAG_WRITE);
                if (ret < 0)
                    throw new InvalidDataException("transcode_failed");
            }

            AVDictionary* headerOpts = null;
            ffmpeg.av_dict_set(&headerOpts, "write_id3v1", "0", 0);
            ffmpeg.av_dict_set(&headerOpts, "id3v2_version", "0", 0);
            int headerRet = ffmpeg.avformat_write_header(ofmtCtx, &headerOpts);
            ffmpeg.av_dict_free(&headerOpts);
            if (headerRet < 0)
                throw new InvalidDataException("transcode_failed");

            static void DrainPackets(AVCodecContext* encoderCtx, AVFormatContext* formatCtx, AVStream* stream, AVPacket* packet, int rate)
            {
                int recvRet;
                while ((recvRet = ffmpeg.avcodec_receive_packet(encoderCtx, packet)) >= 0)
                {
                    ffmpeg.av_packet_rescale_ts(packet,
                        new AVRational { num = 1, den = rate },
                        stream->time_base);
                    packet->stream_index = stream->index;
                    int writeRet = ffmpeg.av_interleaved_write_frame(formatCtx, packet);
                    ffmpeg.av_packet_unref(packet);
                    if (writeRet < 0)
                        throw new InvalidDataException("transcode_failed");
                }
                if (recvRet != AverrorEagain && recvRet != ffmpeg.AVERROR_EOF)
                    throw new InvalidDataException("transcode_failed");
            }

            chunker = new FrameChunker(encCtx, ofmtCtx, outStream, outRate, outPkt);

            static bool DrainDecodedFrames(AVCodecContext* decoderCtx, AVCodecContext* encoderCtx, AVFrame* decoded,
                AVFrame* resampled, AVSampleFormat outFmt, int targetRate, ref SwrContext* resampler, FrameChunker feeder,
                ref AVSampleFormat inFmt, ref int inRate, ref int inNbCh, ref int inOrder, ref ulong inMask, CancellationToken ct)
            {
                int received;
                while ((received = ffmpeg.avcodec_receive_frame(decoderCtx, decoded)) >= 0)
                {
                    ct.ThrowIfCancellationRequested();
                    NormalizeChannelLayout(&decoded->ch_layout);
                    if (!SwrMatchesFrame(decoded, inFmt, inRate, inNbCh, inOrder, inMask))
                        RebuildSwr(ref resampler, encoderCtx, outFmt, targetRate, decoded, resampled, feeder, ref inFmt, ref inRate, ref inNbCh, ref inOrder, ref inMask, ct);

                    PrepareFrame(resampled, outFmt, targetRate, &encoderCtx->ch_layout);
                    int convRet = ffmpeg.swr_convert_frame(resampler, resampled, decoded);
                    if (convRet < 0)
                        throw new InvalidDataException("transcode_failed");
                    if (resampled->nb_samples > 0)
                        feeder.Push(resampled);
                }
                if (received == ffmpeg.AVERROR_INVALIDDATA) return false;
                if (received != AverrorEagain && received != ffmpeg.AVERROR_EOF)
                    throw new InvalidDataException("transcode_failed");
                return true;
            }

            // DTS-WAV 首尾和有局部 CRC 损坏的 FLAC 可能丢弃少量包。允许解码器重新同步，
            // 连续坏包、无有效采样、读取或写入失败均不得提交缓存。
            int invalidPackets = 0;
            int read;
            while ((read = ffmpeg.av_read_frame(inFmt, pkt)) >= 0)
            {
                token.ThrowIfCancellationRequested();
                if (pkt->stream_index == streamIndex)
                {
                    int sendRet = ffmpeg.avcodec_send_packet(decCtx, pkt);
                    if (sendRet < 0 && sendRet != ffmpeg.AVERROR_INVALIDDATA)
                        throw new InvalidDataException("transcode_failed");
                    bool decoded = sendRet >= 0 && DrainDecodedFrames(decCtx, encCtx, decFrame, swrFrame, encFmt,
                        outRate, ref swr, chunker, ref swrInFmt, ref swrInRate, ref swrInNbCh, ref swrInOrder, ref swrInMask, token);
                    invalidPackets = decoded ? 0 : invalidPackets + 1;
                    if (invalidPackets > 16) throw new InvalidDataException("transcode_failed");
                }
                ffmpeg.av_packet_unref(pkt);
            }

            token.ThrowIfCancellationRequested();
            if (read != ffmpeg.AVERROR_EOF || ffmpeg.avcodec_send_packet(decCtx, null) < 0)
                throw new InvalidDataException("transcode_failed");
            if (!DrainDecodedFrames(decCtx, encCtx, decFrame, swrFrame, encFmt, outRate, ref swr, chunker,
                ref swrInFmt, ref swrInRate, ref swrInNbCh, ref swrInOrder, ref swrInMask, token))
                throw new InvalidDataException("transcode_failed");

            while (true)
            {
                token.ThrowIfCancellationRequested();
                PrepareFrame(swrFrame, encFmt, outRate, &encCtx->ch_layout);
                int flushRet = ffmpeg.swr_convert_frame(swr, swrFrame, null);
                if (flushRet < 0) throw new InvalidDataException("transcode_failed");
                if (swrFrame->nb_samples == 0) break;
                chunker.Push(swrFrame);
                if (ffmpeg.swr_get_out_samples(swr, 0) <= 0) break;
            }

            chunker.Flush();

            if (ffmpeg.avcodec_send_frame(encCtx, null) < 0)
                throw new InvalidDataException("transcode_failed");
            DrainPackets(encCtx, ofmtCtx, outStream, outPkt, outRate);

            if (!chunker.HasSamples || ffmpeg.av_write_trailer(ofmtCtx) < 0 || ofmtCtx->pb != null && ofmtCtx->pb->error < 0)
                throw new InvalidDataException("transcode_failed");
        }
        finally
        {
            chunker?.Dispose();
            if (swrFrame != null) ffmpeg.av_frame_free(&swrFrame);
            if (decFrame != null) ffmpeg.av_frame_free(&decFrame);
            if (outPkt != null) ffmpeg.av_packet_free(&outPkt);
            if (pkt != null) ffmpeg.av_packet_free(&pkt);
            if (swr != null) ffmpeg.swr_free(&swr);
            if (encCtx != null) ffmpeg.avcodec_free_context(&encCtx);
            if (ofmtCtx != null)
            {
                if (ofmtCtx->pb != null && (ofmtCtx->oformat->flags & ffmpeg.AVFMT_NOFILE) == 0)
                    ffmpeg.avio_closep(&ofmtCtx->pb);
                ffmpeg.avformat_free_context(ofmtCtx);
            }
            if (decCtx != null) ffmpeg.avcodec_free_context(&decCtx);
            if (inFmt != null) ffmpeg.avformat_close_input(&inFmt);
            if (inputOptions != null) ffmpeg.av_dict_free(&inputOptions);
        }
    }

    private static AVSampleFormat SelectSampleFormat(AVCodecContext* encCtx, AVCodec* encoder)
    {
        void* cfg = null;
        int count = 0;
        int ret = ffmpeg.avcodec_get_supported_config(encCtx, encoder,
            AVCodecConfig.AV_CODEC_CONFIG_SAMPLE_FORMAT, 0, &cfg, &count);
        if (ret < 0 || cfg == null || count <= 0)
            return AVSampleFormat.AV_SAMPLE_FMT_S32P;
        AVSampleFormat* fmts = (AVSampleFormat*)cfg;
        for (int i = 0; i < count; i++)
            if (fmts[i] == AVSampleFormat.AV_SAMPLE_FMT_S32P)
                return AVSampleFormat.AV_SAMPLE_FMT_S32P;
        return fmts[0];
    }

    private static int SnapRateToEncoder(AVCodecContext* encCtx, AVCodec* encoder, int rate)
    {
        void* cfg = null;
        int count = 0;
        int ret = ffmpeg.avcodec_get_supported_config(encCtx, encoder,
            AVCodecConfig.AV_CODEC_CONFIG_SAMPLE_RATE, 0, &cfg, &count);
        if (ret < 0 || cfg == null || count <= 0) return rate;
        int* rates = (int*)cfg;
        int best = 0, bestDiff = int.MaxValue;
        for (int i = 0; i < count; i++)
        {
            int diff = Math.Abs(rates[i] - rate);
            if (diff < bestDiff)
            {
                bestDiff = diff;
                best = rates[i];
            }
        }
        return best != 0 ? best : rate;
    }

    private static void PrepareFrame(AVFrame* frame, AVSampleFormat fmt, int outRate, AVChannelLayout* outLayout)
    {
        ffmpeg.av_frame_unref(frame);
        frame->format = (int)fmt;
        frame->sample_rate = outRate;
        ffmpeg.av_channel_layout_copy(&frame->ch_layout, outLayout);
    }

    private sealed class FrameChunker : IDisposable
    {
        private readonly AVCodecContext* _encCtx;
        private readonly AVFormatContext* _ofmtCtx;
        private readonly AVStream* _outStream;
        private readonly int _outRate;
        private readonly AVPacket* _outPkt;
        private AVFrame* _frame;
        private readonly bool _planar;
        private readonly int _bytesPerSample;
        private readonly int _channels;
        private readonly int _capacity;
        private int _filled;
        private long _nextPts;
        internal bool HasSamples => _nextPts > 0;

        internal FrameChunker(AVCodecContext* encCtx, AVFormatContext* ofmtCtx, AVStream* outStream, int outRate, AVPacket* outPkt)
        {
            _encCtx = encCtx;
            _ofmtCtx = ofmtCtx;
            _outStream = outStream;
            _outRate = outRate;
            _outPkt = outPkt;
            _capacity = encCtx->frame_size > 0 ? encCtx->frame_size : 0;
            _bytesPerSample = ffmpeg.av_get_bytes_per_sample(encCtx->sample_fmt);
            _channels = encCtx->ch_layout.nb_channels;
            _planar = ffmpeg.av_sample_fmt_is_planar(encCtx->sample_fmt) != 0;

            if (_capacity > 0)
            {
                _frame = ffmpeg.av_frame_alloc();
                if (_frame == null)
                    throw new InvalidDataException("transcode_failed");
                try { InitializeFrame(); }
                catch
                {
                    Dispose();
                    throw;
                }
            }
        }

        private void Write(AVFrame* frame)
        {
            int sendRet = ffmpeg.avcodec_send_frame(_encCtx, frame);
            if (sendRet < 0)
                throw new InvalidDataException("transcode_failed");
            int recvRet;
            while ((recvRet = ffmpeg.avcodec_receive_packet(_encCtx, _outPkt)) >= 0)
            {
                ffmpeg.av_packet_rescale_ts(_outPkt,
                    new AVRational { num = 1, den = _outRate },
                    _outStream->time_base);
                _outPkt->stream_index = _outStream->index;
                int writeRet = ffmpeg.av_interleaved_write_frame(_ofmtCtx, _outPkt);
                ffmpeg.av_packet_unref(_outPkt);
                if (writeRet < 0)
                    throw new InvalidDataException("transcode_failed");
            }
            if (recvRet != AverrorEagain && recvRet != ffmpeg.AVERROR_EOF)
                throw new InvalidDataException("transcode_failed");
        }

        internal void Push(AVFrame* src)
        {
            if (_capacity == 0)
            {
                src->pts = _nextPts;
                _nextPts += src->nb_samples;
                Write(src);
                return;
            }
            int srcOffset = 0;
            while (srcOffset < src->nb_samples)
            {
                int copy = Math.Min(src->nb_samples - srcOffset, _capacity - _filled);
                CopySamples(src, srcOffset, _filled, copy);
                _filled += copy;
                srcOffset += copy;
                if (_filled == _capacity)
                {
                    _frame->nb_samples = _capacity;
                    _frame->pts = _nextPts;
                    _nextPts += _capacity;
                    Write(_frame);
                    if (ffmpeg.av_frame_make_writable(_frame) < 0)
                        throw new InvalidDataException("transcode_failed");
                    _filled = 0;
                }
            }
        }

        internal void Flush()
        {
            if (_capacity > 0 && _filled > 0)
            {
                _frame->nb_samples = _filled;
                _frame->pts = _nextPts;
                Write(_frame);
                _filled = 0;
            }
        }

        private void InitializeFrame()
        {
            ffmpeg.av_frame_unref(_frame);
            _frame->format = (int)_encCtx->sample_fmt;
            _frame->sample_rate = _encCtx->sample_rate;
            ffmpeg.av_channel_layout_copy(&_frame->ch_layout, &_encCtx->ch_layout);
            _frame->nb_samples = _capacity > 0 ? _capacity : 1152;
            if (ffmpeg.av_frame_get_buffer(_frame, 0) < 0)
                throw new InvalidDataException("transcode_failed");
            _filled = 0;
        }

        private void CopySamples(AVFrame* src, int srcStart, int dstStart, int count)
        {
            long byteCount = (long)count * _bytesPerSample;
            if (_planar)
            {
                for (int ch = 0; ch < _channels; ch++)
                {
                    Buffer.MemoryCopy(
                        src->extended_data[ch] + (long)srcStart * _bytesPerSample,
                        _frame->data[(uint)ch] + (long)dstStart * _bytesPerSample,
                        byteCount,
                        byteCount);
                }
            }
            else
            {
                long totalBytes = byteCount * _channels;
                Buffer.MemoryCopy(
                    src->extended_data[0] + (long)srcStart * _channels * _bytesPerSample,
                    _frame->data[0] + (long)dstStart * _channels * _bytesPerSample,
                    totalBytes,
                    totalBytes);
            }
        }

        public void Dispose()
        {
            if (_frame != null)
            {
                fixed (AVFrame** pp = &_frame)
                    ffmpeg.av_frame_free(pp);
            }
        }
    }
}
