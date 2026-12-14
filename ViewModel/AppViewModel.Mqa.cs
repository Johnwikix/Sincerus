using BassPlayerIpc.Shared;
using WinUIMusicPlayer.Model;

namespace WinUIMusicPlayer.ViewModel;

public partial class AppViewModel
{
    private long _mqaPlaybackId;
    private Music? _mqaTrack;

    internal void ApplyMqaState(MqaInfo info)
    {
        // 仅有编码器标签的文件保留原音质徽标。
        _mqaPlaybackId = info.Evidence == MqaEvidence.ControlPacket ? info.PlaybackId : 0;
        RefreshMqaPresentation();
    }

    private void RefreshMqaPresentation()
    {
        // 识别结果和曲目提交可能先后到达，过渡预览不能继承上一首的徽标。
        var playback = State.Playback;
        var track = _mqaPlaybackId > 0 && playback.LocalPlaybackId == _mqaPlaybackId
            && playback.IsPlaybackEngineReady && playback.TransitionPresentation is not { IsCommitted: false }
            && playback.CurrentPlayingMusic is { IsRemote: false } current ? current : null;
        if (ReferenceEquals(track, _mqaTrack)) return;
        if (_mqaTrack != null) _mqaTrack.IsMqa = false;
        _mqaTrack = track;
        if (track != null) track.IsMqa = true;
    }
}
