using System;

namespace AnimatedWin2dControls.Controls;

/// <summary>通过不可变的 IPC 快照提供原始双声道 FFT，画布串行调用。</summary>
public interface IPlaybackSpectrumSource
{
    void SetActive(bool active);
    bool TryRead(out PlaybackSpectrumFrame frame);
}

/// <summary>读取至画布自己的缓冲区。下次读取前，需自行保存要保留的历史数据。</summary>
public interface IBufferedPlaybackSpectrumSource : IPlaybackSpectrumSource
{
    bool TryCopy(ref float[] left, ref float[] right, out PlaybackSpectrumFrame frame);
}

public readonly record struct PlaybackSpectrumFrame(long Sequence, long Epoch, long ReceivedAtMs,
    int SampleRate, int FftSize, ReadOnlyMemory<float> Left, ReadOnlyMemory<float> Right)
{
    public bool IsAvailable => SampleRate > 0 && FftSize > 0 && Left.Length > 1 && Right.Length > 1;
}
