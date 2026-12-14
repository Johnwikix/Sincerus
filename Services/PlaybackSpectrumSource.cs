using AnimatedWin2dControls.Controls;

namespace WinUIMusicPlayer.Services;

internal sealed class PlaybackSpectrumSource(BassPlayerCommandService player) : IBufferedPlaybackSpectrumSource
{
    public void SetActive(bool active) => player.SetFftEnabled(FftConsumer.PlaybackSpectrum, active);

    public bool TryRead(out PlaybackSpectrumFrame frame)
    {
        float[] left = [], right = [];
        return TryCopy(ref left, ref right, out frame);
    }

    public bool TryCopy(ref float[] left, ref float[] right, out PlaybackSpectrumFrame frame)
    {
        if (!player.TryCopyFft(ref left, ref right, out var snapshot))
        {
            frame = default;
            return false;
        }

        frame = new(snapshot.Sequence, snapshot.Epoch, snapshot.ReceivedAtMs, snapshot.SampleRate, snapshot.FftSize, snapshot.Left, snapshot.Right);
        return true;
    }
}
