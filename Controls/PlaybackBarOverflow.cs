using System;

namespace WinUIMusicPlayer.Controls;

/// <summary>在宽度不足时收入“更多操作”菜单的播放栏功能项。</summary>
[Flags]
public enum PlaybackBarOverflow
{
    None = 0,
    SkipBackward = 1 << 0,
    SkipForward = 1 << 1,
    Stop = 1 << 2,
    Favourite = 1 << 3,
    DesktopLyrics = 1 << 4,
    PlayMode = 1 << 5,
    Queue = 1 << 6,
    Settings = 1 << 7,
    LyricsOffset = 1 << 8,
    LyricsTranslation = 1 << 9,
    LyricsPronunciation = 1 << 10
}

/// <summary>播放栏面板的三段水平槽位。</summary>
public enum PlaybackBarSlot
{
    Left,
    Center,
    Right
}
