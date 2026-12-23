using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using BassPlayerIpc.Shared;
using FFmpeg.AutoGen;

namespace AudioPlayer.Decode;

/// <summary>
/// 只读原始载体的控制信道。帧格式与校验参考 audioburro/mqa 的研究文档 §4
/// (4b00b659)。校验仅用于识别数据包，不验证来源或展开音频。
/// </summary>
internal sealed class MqaProbe(int carrierRate, bool hasTag)
{
    private const ulong Sync = 0x11319207D5;
    private const int SyncBits = 40;
    private const int HeaderBits = 80;
    private const int CheckBits = 4;
    // 7 位条目数，每项两个描述字节和最多 255 位内容，另有可选的 32 位位置。
    private const int MaxPacketBits = HeaderBits + 127 * (16 + 255) + 32 + CheckBits;

    [InlineArray(8)]
    private struct Histories { private ulong _first; }

    private Histories _history;
    private int _remaining = carrierRate * 2;
    private int _plane;
    private byte[]? _packet;
    private int _count, _headerEnd, _packetEnd;
    private int _originalRate = -1; // -1 未识别，0 已识别但原始采样率未知

    internal MqaInfo Snapshot(long playbackId)
    {
        if (playbackId <= 0) return default;
        int rate = Volatile.Read(ref _originalRate);
        if (rate >= 0) return new(playbackId, MqaEvidence.ControlPacket, rate);
        return hasTag ? new(playbackId, MqaEvidence.Tag, 0) : default;
    }

    internal bool Detected => _originalRate >= 0;
    internal bool HasBudget => _remaining > 0;

    internal static unsafe MqaProbe? Create(AVFormatContext* format, AVStream* stream)
    {
        var par = stream->codecpar;
        if (par->ch_layout.nb_channels != 2 || par->sample_rate is not (44100 or 48000)
            || par->codec_id is not (AVCodecID.AV_CODEC_ID_FLAC or AVCodecID.AV_CODEC_ID_PCM_S16LE
                or AVCodecID.AV_CODEC_ID_PCM_S24LE)) return null;
        int bits = par->bits_per_raw_sample > 0 ? par->bits_per_raw_sample : par->bits_per_coded_sample;
        if (bits is not (16 or 24)) return null;
        return new(par->sample_rate, Tagged(format->metadata) || Tagged(stream->metadata));
    }

    private static unsafe bool Tagged(AVDictionary* tags)
    {
        if (tags == null) return false;
        return HasValue(tags, "MQAENCODER") || HasValue(tags, "MQAENCODERVERSION")
            || HasValue(tags, "MQA_ENCODER") || HasValue(tags, "MQA_ENCODER_VERSION");
    }

    private static unsafe bool HasValue(AVDictionary* tags, string key)
    {
        var entry = ffmpeg.av_dict_get(tags, key, null, 0);
        if (entry == null || entry->value == null) return false;
        // Only inspect a bounded prefix of untrusted tag text.
        int size = 0;
        while (size < 256 && entry->value[size] != 0) size++;
        if (size == 256) return false;
        string? value = Marshal.PtrToStringUTF8((nint)entry->value, size)?.Trim();
        return !string.IsNullOrEmpty(value) && value != "0" && !value.Equals("false", StringComparison.OrdinalIgnoreCase)
            && !value.Equals("no", StringComparison.OrdinalIgnoreCase) && !value.Equals("off", StringComparison.OrdinalIgnoreCase)
            && !value.Equals("none", StringComparison.OrdinalIgnoreCase);
    }

    internal void Discontinuity()
    {
        // Never join a partial packet across a seek. A confirmed source stays known.
        _history = default;
        _count = 0;
        if (!Detected) _remaining = carrierRate * 2;
    }

    internal unsafe void Inspect(AVFrame* frame, byte** samples, int frames)
    {
        if (_remaining <= 0 || frames <= 0) return;
        var format = (AVSampleFormat)frame->format;
        if (frame->ch_layout.nb_channels != 2 || frame->sample_rate != carrierRate
            || format is not (AVSampleFormat.AV_SAMPLE_FMT_S16 or AVSampleFormat.AV_SAMPLE_FMT_S16P
                or AVSampleFormat.AV_SAMPLE_FMT_S32 or AVSampleFormat.AV_SAMPLE_FMT_S32P))
        {
            _remaining = 0;
            return;
        }

        // FFmpeg 将有效位左对齐。24 位载体的 bit 8..15 分别对应 S16 的第 0 字节、S32 的第 2 字节。
        bool planar = format is AVSampleFormat.AV_SAMPLE_FMT_S16P or AVSampleFormat.AV_SAMPLE_FMT_S32P;
        int width = format is AVSampleFormat.AV_SAMPLE_FMT_S16P or AVSampleFormat.AV_SAMPLE_FMT_S16 ? 2 : 4;
        int stride = planar ? width : width * 2;
        byte* left = samples[0] + width - 2;
        byte* right = planar ? samples[1] + width - 2 : left + width;
        int take = Math.Min(_remaining, frames);
        _remaining -= take;
        for (int i = 0; i < take; i++, left += stride, right += stride)
        {
            if (Push(*left ^ *right))
            {
                _remaining = 0;
                _packet = null;
                return;
            }
        }
        if (_remaining == 0) _packet = null;
    }

    private bool Push(int sample)
    {
        if (_count == 0)
        {
            for (int bit = 0; bit < 8; bit++)
            {
                ref ulong history = ref _history[bit];
                history = (history >> 1) | ((ulong)((sample >> bit) & 1) << (SyncBits - 1));
                if (history != Sync) continue;
                _plane = bit;
                _packet ??= new byte[MaxPacketBits];
                for (int i = 0; i < SyncBits; i++) _packet[i] = (byte)((Sync >> i) & 1);
                _count = SyncBits;
                _headerEnd = _packetEnd = 0;
                break;
            }
            return false;
        }

        _packet![_count++] = (byte)((sample >> _plane) & 1);
        if (_count == HeaderBits)
        {
            if (Rate(Read(47, 5)) != carrierRate || Read(73, 7) == 0) return Reject();
            _headerEnd = HeaderBits + 16 * Read(73, 7) + 32 * Read(40, 1);
        }
        if (_count == _headerEnd)
        {
            int items = Read(73, 7);
            _packetEnd = _headerEnd + CheckBits;
            for (int i = 0; i < items; i++)
            {
                int length = Read(HeaderBits + i * 8, 8);
                int type = Read(HeaderBits + (items + i) * 8, 8);
                if (type == 0 && length < (Read(40, 1) == 0 ? 20 : 48)) return Reject();
                _packetEnd += length;
            }
        }
        if (_count != _packetEnd) return false;

        int payloadEnd = _packetEnd - CheckBits;
        uint check = Read(40, 1) == 0 ? 0u : (uint)Read(_headerEnd - 32, 4);
        int padded = (payloadEnd + 31) & ~31;
        for (int i = 0; i < padded; i++)
        {
            uint input = i < payloadEnd ? _packet[i] : 0u;
            check = (check >> 1) ^ ((check & 1) * 3) ^ (input << 31);
        }
        if ((check & 15) != Read(payloadEnd, CheckBits)) return Reject();
        Volatile.Write(ref _originalRate, Rate(Read(42, 5)));
        return true;
    }

    private bool Reject()
    {
        _count = 0;
        _history = default;
        return false;
    }

    private int Read(int start, int width)
    {
        int value = 0;
        for (int i = 0; i < width; i++) value |= _packet![start + i] << i;
        return value;
    }

    private static int Rate(int code) => ((code >> 3) switch
    {
        0 => 44100,
        1 => 48000,
        2 => 64000,
        _ => 0
    }) << (code & 7);
}
