using BassPlayerIpc.Shared;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Utils;

namespace WinUIMusicPlayer.ViewModel;

public partial class AppViewModel
{
    private MqaInfo _mqa;
    private Music? _mqaTrack;
    private bool _mqaCoreFailed;

    public string MqaCoreDescription => !MqaCoreAllowed
        ? ToolUtils.GetString("LicenseMqaCoreLocked")
        : _mqaCoreFailed
            ? ToolUtils.GetString("MqaCoreFailed")
            : ToolUtils.GetString("MqaCoreDescription");

    partial void NotifyMqaCoreLicenseChanged() => OnPropertyChanged(nameof(MqaCoreDescription));

    internal void ApplyMqaState(MqaInfo info)
    {
        if (_mqa == info) return;
        _mqa = info;
        RefreshMqaPresentation();
    }

    private void RefreshMqaPresentation()
    {
        var playback = State.Playback;
        bool matches = playback.MatchesLocalPresentation(_mqa.PlaybackId);
        bool failed = matches && _mqa.CoreStatus == MqaCoreStatus.Failed;
        if (_mqaCoreFailed != failed)
        {
            _mqaCoreFailed = failed;
            OnPropertyChanged(nameof(MqaCoreDescription));
        }
        bool detected = _mqa.Evidence == MqaEvidence.ControlPacket || _mqa.CoreStatus == MqaCoreStatus.Active;
        var track = matches && detected ? playback.CurrentPlayingMusic : null;
        if (ReferenceEquals(track, _mqaTrack)) return;
        if (_mqaTrack != null) _mqaTrack.PlaybackMqa = false;
        _mqaTrack = track;
        if (track != null) track.PlaybackMqa = true;
    }
}
