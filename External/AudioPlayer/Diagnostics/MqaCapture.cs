#if EXPERIMENTAL_MQA_CORE
namespace AudioPlayer.Diagnostics;

// Single render thread. A block becomes evidence only once WASAPI accepts ReleaseBuffer.
// The bounded prefix excludes prebuffer silence and the final block's unused suffix.
internal sealed class MqaCapture
{
    private readonly string _directory;
    private readonly string _format;
    private readonly int _rate, _stride, _limit;
    private readonly byte[] _decode, _endpoint;
    private int _frames, _pending, _underruns;
    private bool _gap;

    internal MqaCapture(string directory, int rate, string format, int stride)
    {
        _directory = directory;
        _rate = rate;
        _format = format;
        _stride = stride;
        _limit = checked(rate * 12);
        _decode = new byte[_limit * 6];
        _endpoint = new byte[_limit * stride];
    }

    internal void BeforeDsp(ReadOnlySpan<double> samples, int audible)
    {
        _pending = Math.Min(audible, _limit - _frames);
        int index = _frames * 6;
        for (int i = 0; i < _pending * 2; i++)
        {
            int word = (int)(samples[i] * 8388608);
            _decode[index++] = (byte)word;
            _decode[index++] = (byte)(word >> 8);
            _decode[index++] = (byte)(word >> 16);
        }
    }

    internal unsafe void Stage(byte* data)
    {
        if (_pending > 0)
            new ReadOnlySpan<byte>(data, _pending * _stride).CopyTo(_endpoint.AsSpan(_frames * _stride));
    }

    internal void Commit(int requested)
    {
        if (_pending > 0 && _gap) _underruns++;
        _frames += _pending;
        _gap = _frames > 0 && _pending < requested;
        _pending = 0;
    }

    internal void Save(bool failed)
    {
        try
        {
            WriteNew("decode.pcm", _decode.AsSpan(0, _frames * 6));
            WriteNew("endpoint.pcm", _endpoint.AsSpan(0, _frames * _stride));
            var report = $"SampleRate={_rate}\r\nFrames={_frames}\r\nFormat={_format}\r\nUnderruns={_underruns}\r\nFailed={(failed ? 1 : 0)}\r\n";
            WriteNew("capture.txt", System.Text.Encoding.ASCII.GetBytes(report));
        }
        catch (Exception ex) { Console.WriteLine($"[mqa] Capture failed: {ex.Message}"); }
    }

    private void WriteNew(string name, ReadOnlySpan<byte> bytes)
    {
        using var stream = new FileStream(Path.Combine(_directory, name), FileMode.CreateNew, FileAccess.Write);
        stream.Write(bytes);
    }
}
#endif
