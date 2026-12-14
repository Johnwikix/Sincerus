using FFmpeg.AutoGen;
using MqaVerification.Core;

namespace AudioPlayer.Decode;

internal enum MqaCoreMode { Off, Auto, Reopen, Pinned }

internal static class MqaExperiment
{
#if EXPERIMENTAL_MQA_CORE
    private static readonly string? FileName = Environment.GetEnvironmentVariable("AP_MQA_CORE_FILE");
    private static readonly string? Endpoint = Environment.GetEnvironmentVariable("AP_MQA_CORE_ENDPOINT");
    internal static readonly string? CaptureDirectory = Environment.GetEnvironmentVariable("AP_MQA_CAPTURE_DIR");

    internal static bool RequiresCore => CaptureDirectory != null;

    internal static void Initialize()
    {
        if (FileName == null && Endpoint == null && CaptureDirectory == null) return;
        if (FileName == null || !Path.IsPathFullyQualified(FileName) || FileName.StartsWith(@"\\") ||
            !File.Exists(FileName) || string.IsNullOrWhiteSpace(Endpoint))
            throw new InvalidOperationException("Expected a local MQA carrier and an explicit WASAPI endpoint.");
        if (CaptureDirectory == null) return;
        if (!Path.IsPathFullyQualified(CaptureDirectory) || Directory.EnumerateFileSystemEntries(CaptureDirectory).Any())
            throw new InvalidOperationException("Expected an empty capture directory.");
        using var marker = new FileStream(Path.Combine(CaptureDirectory, "capability.txt"), FileMode.CreateNew, FileAccess.Write);
        marker.Write("MQA_CORE_CAPTURE_V1"u8);
    }

    internal static bool Matches(string path) => FileName != null && Path.IsPathFullyQualified(path)
        && string.Equals(Path.GetFullPath(path), Path.GetFullPath(FileName), StringComparison.OrdinalIgnoreCase);

    internal static bool Allows(string? id) => !string.IsNullOrWhiteSpace(Endpoint)
        && string.Equals(Endpoint, id, StringComparison.OrdinalIgnoreCase);
#else
    internal static bool RequiresCore => false;
    internal static void Initialize() { }
    internal static bool Matches(string path) => false;
    internal static bool Allows(string? id) => false;
#endif
}

internal sealed unsafe partial class PcmDecoder
{
    private MqaCoreStream? _core;
    private int[] _carrier = [];
    private int _carrierOffset, _carrierFrames;
    // Output-rate frames. During preroll the requested position may lead actual decode.
    private long _nextCoreFrame, _resampledFrames;
    private bool _coreFaulted;
    private bool _draining;
    internal bool IsMqaCore => _core != null;
    internal Func<bool>? InterruptPreroll { get; set; }

    private Queue<nint>? _probeFrames;
    private double[]? _resampleInput;
    internal int CoreSampleRate { get; private set; }

    private bool IsCoreCarrier(AVCodecParameters* par, string path)
    {
        if (!CanSeek || _dec->ch_layout.nb_channels != 2 || _dec->sample_rate is not (44100 or 48000)
            || _dec->sample_fmt is not (AVSampleFormat.AV_SAMPLE_FMT_S32 or AVSampleFormat.AV_SAMPLE_FMT_S32P))
            return false;
        var extension = Path.GetExtension(path.AsSpan());
        bool supported = par->codec_id == AVCodecID.AV_CODEC_ID_PCM_S24LE && extension.Equals(".wav", StringComparison.OrdinalIgnoreCase)
            || par->codec_id == AVCodecID.AV_CODEC_ID_FLAC && par->bits_per_raw_sample == 24
                && extension.Equals(".flac", StringComparison.OrdinalIgnoreCase);
        return supported && IsLocalCorePath(path);
    }

    internal static bool IsLocalCorePath(string path)
    {
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\") || path.StartsWith("//")) return false;
        try
        {
            return new DriveInfo(path).DriveType is DriveType.Fixed or DriveType.Removable;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or System.Security.SecurityException)
        {
            return false;
        }
    }

    // Hold FFmpeg frame references until the route is known. Replay the entire last frame
    // even if the probe stopped partway through it. Neither path seeks or opens a second file.
    private bool ProbeCore(CancellationToken token)
    {
        EnableMqaDetection();
        if (Mqa == null) return false;
        _probeFrames = new();
        long start = Environment.TickCount64;
        while (Mqa.HasBudget && _probeFrames.Count < 256)
        {
            if (!ReceiveCarrier(token, start)) break;
            try
            {
                _probeFrames.EnsureCapacity(_probeFrames.Count + 1);
                AVFrame* saved = ffmpeg.av_frame_clone(_frame);
                if (saved == null) throw new OutOfMemoryException();
                _probeFrames.Enqueue((nint)saved);
                Mqa.Inspect(_frame, _frame->extended_data, _frame->nb_samples);
            }
            finally { ffmpeg.av_frame_unref(_frame); }
        }
        return Mqa.Detected;
    }

    private int ReceiveFrame()
    {
        if (_probeFrames == null || !_probeFrames.TryDequeue(out nint saved))
            return ffmpeg.avcodec_receive_frame(_dec, _frame);
        var frame = (AVFrame*)saved;
        ffmpeg.av_frame_move_ref(_frame, frame);
        ffmpeg.av_frame_free(&frame);
        if (_probeFrames.Count == 0) _probeFrames = null;
        return 0;
    }

    private void ReleaseProbeFrames()
    {
        while (_probeFrames != null && _probeFrames.TryDequeue(out nint saved))
        {
            var frame = (AVFrame*)saved;
            ffmpeg.av_frame_free(&frame);
        }
        _probeFrames = null;
    }

    private bool OpenMqaCore(int rate, int channels)
    {
        CoreSampleRate = _dec->sample_rate * 2;
        SampleRate = rate;
        Channels = channels;
        _core = new(_dec->sample_rate);
        if (rate == CoreSampleRate && channels == 2)
            return true;

        // Only reconstructed stereo PCM may enter the normal device rate/layout conversion.
        _resampleInput = new double[2 * MqaCoreStream.OutputCapacityFrames];
        AVChannelLayout input = default, output = default;
        ffmpeg.av_channel_layout_default(&input, 2);
        ffmpeg.av_channel_layout_default(&output, channels);
        SwrContext* swr = null;
        int result = ffmpeg.swr_alloc_set_opts2(&swr, &output, AVSampleFormat.AV_SAMPLE_FMT_DBL, rate,
            &input, AVSampleFormat.AV_SAMPLE_FMT_DBL, CoreSampleRate, 0, null);
        _swr = swr;
        ffmpeg.av_channel_layout_uninit(&input);
        ffmpeg.av_channel_layout_uninit(&output);
        return result >= 0 && swr != null && ffmpeg.swr_init(swr) >= 0;
    }

    private bool SeekMqaCore(long ms)
    {
        long target = checked((Math.Max(ms, 0) * SampleRate + 500) / 1000);
        // The direct path can also rewind within the last validated block. With
        // swr, only frames already returned by swr_convert have been consumed.
        long earliest = _swr == null ? _core!.OutputFrames - _core.LastOutput.Length / 2 : _resampledFrames;
        if (!_coreFaulted && target >= earliest)
        {
            _nextCoreFrame = target;
            return true;
        }

        // Earlier samples depend on the full predictor and resampler history.
        _coreFaulted = true;
        if (ffmpeg.av_seek_frame(_fmt, _streamIndex, 0, ffmpeg.AVSEEK_FLAG_BACKWARD) < 0) return false;
        ReleaseProbeFrames();
        ffmpeg.avcodec_flush_buffers(_dec);
        if (_swr != null)
        {
            ffmpeg.swr_close(_swr);
            if (ffmpeg.swr_init(_swr) < 0) return false;
        }
        Mqa?.Discontinuity();
        _core!.Reset();
        _carrierOffset = 0;
        _carrierFrames = 0;
        _resampledFrames = 0;
        _nextCoreFrame = target;
        _draining = false;
        _eof = false;
        _coreFaulted = false;
        return true;
    }

    private int ReadMqaCore(Span<double> buffer)
    {
        int capacity = buffer.Length / Channels;
        if (capacity == 0) return 0;
        if (_coreFaulted) throw new InvalidDataException("Cannot continue a failed Core decode.");
        try
        {
            if (_swr == null) return ReadDirectCore(buffer, capacity);
            while (true)
            {
                if (InterruptPreroll?.Invoke() == true) return 0;
                int frames = ResampleCore(buffer, capacity);
                if (frames == 0) return 0;
                // Process all preroll through swr, including interrupted seeks.
                int skip = (int)Math.Min(_nextCoreFrame - _resampledFrames, frames);
                _resampledFrames += frames;
                if (skip == frames) continue;
                if (skip != 0)
                    buffer.Slice(skip * Channels, (frames - skip) * Channels).CopyTo(buffer);
                _nextCoreFrame = _resampledFrames;
                return frames - skip;
            }
        }
        catch
        {
            _coreFaulted = true;
            throw;
        }
    }

    private int ReadDirectCore(Span<double> buffer, int capacity)
    {
        var core = _core!;
        if (InterruptPreroll?.Invoke() == true) return 0;
        while (_nextCoreFrame >= core.OutputFrames)
        {
            if (Unfold().IsEmpty) return 0;
        }
        // Do not advance the decoder until the requested suffix is consumed.
        // Discarded preroll never needs a copy or conversion to double.
        int remaining = (int)(core.OutputFrames - _nextCoreFrame);
        int frames = Math.Min(remaining, capacity);
        var output = core.LastOutput;
        WriteCore(output.Slice(output.Length - 2 * remaining, 2 * frames), buffer);
        _nextCoreFrame += frames;
        return frames;
    }

    private int ResampleCore(Span<double> buffer, int capacity)
    {
        fixed (double* dst = buffer)
        fixed (double* src = _resampleInput!)
        {
            while (true)
            {
                byte* target = (byte*)dst;
                byte* samples = (byte*)src;
                int count = ffmpeg.swr_convert(_swr, &target, capacity, _eof ? null : &samples, 0);
                if (count < 0) throw new InvalidDataException("Core PCM resampler drain failed.");
                if (count != 0 || _eof) return count;
                int input = WriteCore(Unfold(), _resampleInput);
                if (input == 0 && !_eof) return 0; // interrupted by seek or shutdown
                if (input == 0) continue;
                count = ffmpeg.swr_convert(_swr, &target, capacity, &samples, input);
                if (count < 0) throw new InvalidDataException("Core PCM resampling failed.");
                if (count != 0) return count;
            }
        }
    }

    private ReadOnlySpan<int> Unfold()
    {
        if (_eof) return [];
        while (true)
        {
            if (InterruptPreroll?.Invoke() == true) return [];
            if (_carrierFrames == 0 && !_draining) _draining = !ReadCarrier();
            ReadOnlySpan<int> output;
            if (_draining)
            {
                output = _core!.Drain();
                if (output.IsEmpty)
                {
                    _eof = true;
                    Console.WriteLine($"[mqa] Core complete rate={CoreSampleRate} frames={_core.OutputFrames} crc={_core.OutputCrcChecks}");
                    return [];
                }
            }
            else
            {
                output = _core!.Step(_carrier, _carrierOffset, _carrierFrames, out int consumed);
                _carrierOffset += consumed;
                _carrierFrames -= consumed;
            }
            if (!output.IsEmpty) return output;
        }
    }

    private static int WriteCore(ReadOnlySpan<int> samples, Span<double> buffer)
    {
        for (int i = 0; i < samples.Length; i++)
            buffer[i] = (samples[i] >> 8) * (1.0 / 8388608);
        return samples.Length / 2;
    }

    private bool ReadCarrier()
    {
        if (!ReceiveCarrier(default)) return false;
        try { CopyCarrier(); }
        finally { ffmpeg.av_frame_unref(_frame); }
        return true;
    }

    private bool ReceiveCarrier(CancellationToken token, long? probeStart = null)
    {
        bool probing = probeStart.HasValue;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            // Stop between complete packet operations. The regular decoder inherits any
            // queued codec output and the demuxer's current position, including flush state.
            if (probing && Environment.TickCount64 - probeStart.GetValueOrDefault() >= 250) return false;
            int result = probing ? ffmpeg.avcodec_receive_frame(_dec, _frame) : ReceiveFrame();
            if (result == ffmpeg.AVERROR_EOF) return false;
            if (result == 0) return true;
            // Ordinary PCM tolerates invalid codec packets (e.g. a FLAC with trailing junk).
            // Abandon selection, replay the saved prefix, and let ReadDecoded recover as usual.
            if (probing && result == ffmpeg.AVERROR_INVALIDDATA) return false;
            if (result != EAgain) throw new InvalidDataException($"MQA carrier decode failed ({result}).");
            result = ffmpeg.av_read_frame(_fmt, _pkt);
            if (result == EAgain) continue;
            if (result < 0 && result != ffmpeg.AVERROR_EOF) throw new IOException($"Input read error {result}.");
            if (result == ffmpeg.AVERROR_EOF)
                result = ffmpeg.avcodec_send_packet(_dec, null);
            else
            {
                try
                {
                    if (_pkt->stream_index != _streamIndex) continue;
                    result = ffmpeg.avcodec_send_packet(_dec, _pkt);
                }
                finally { ffmpeg.av_packet_unref(_pkt); }
            }
            if (probing && result == ffmpeg.AVERROR_INVALIDDATA) return false;
            if (result < 0) throw new InvalidDataException($"MQA carrier packet failed ({result}).");
        }
    }

    private void CopyCarrier()
    {
        var format = (AVSampleFormat)_frame->format;
        int frames = _frame->nb_samples;
        if (_frame->ch_layout.nb_channels != 2 || _frame->sample_rate != CoreSampleRate / 2
            || frames is <= 0 or > 65536 || _frame->decode_error_flags != 0
            || (_frame->flags & ffmpeg.AV_FRAME_FLAG_CORRUPT) != 0
            || format is not (AVSampleFormat.AV_SAMPLE_FMT_S32 or AVSampleFormat.AV_SAMPLE_FMT_S32P))
            throw new InvalidDataException("Invalid MQA PCM24 carrier frame.");
        if (_carrier.Length < frames * 2) _carrier = new int[frames * 2];
        byte** planes = _frame->extended_data;
        Mqa?.Inspect(_frame, planes, frames);
        if (format == AVSampleFormat.AV_SAMPLE_FMT_S32)
            new ReadOnlySpan<int>(planes[0], frames * 2).CopyTo(_carrier);
        else
            for (int i = 0; i < frames; i++)
            {
                _carrier[2 * i] = ((int*)planes[0])[i];
                _carrier[2 * i + 1] = ((int*)planes[1])[i];
            }
        _carrierOffset = 0;
        _carrierFrames = frames;
    }
}
