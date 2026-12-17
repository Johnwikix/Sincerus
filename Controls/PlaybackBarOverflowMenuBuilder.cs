using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using System;
using System.Collections.Generic;
using System.Windows.Input;
using WinUIMusicPlayer.Utils;
using WinUIMusicPlayer.ViewModel;

namespace WinUIMusicPlayer.Controls;

/// <summary>将播放栏按宽度隐藏的非核心按钮构建为“更多操作”顶部溢出菜单项。</summary>
internal static class PlaybackBarOverflowMenuBuilder
{
    public static void Populate(
        PlaybackBarOverflow mask,
        IList<MenuFlyoutItemBase> items,
        AppViewModel app,
        ICommand? togglePlayModeCommand,
        Action? toggleDesktopLyrics,
        Func<bool>? isDesktopLyricsEnabled,
        Action? openQueue,
        Action? openSettings,
        Action? openLyricsOffset)
    {
        if ((mask & PlaybackBarOverflow.Favourite) != 0)
        {
            var music = app.DisplayedPlaybackMusic;
            items.Add(new MenuFlyoutItem
            {
                Text = BindUtils.FavouriteStatusToTextConverter(music?.IsFavorite == true),
                Icon = CreateFontIcon(BindUtils.FavouriteGlyphConverter(music?.IsFavorite == true)),
                Command = music?.UpdateFavouriteCommand,
                CommandParameter = music,
                IsEnabled = music is not null
            });
        }

        if ((mask & PlaybackBarOverflow.SkipBackward) != 0)
        {
            items.Add(new MenuFlyoutItem
            {
                Text = ToolUtils.GetString("PlaybackFastBackward"),
                Icon = CreateFontIcon("\uED3C"),
                Command = app.FastBackwardButtonCommand,
                IsEnabled = BindUtils.IsPlaybackEntryEnabled(app.IsPlaybackEngineReady, app.CurrentPlayingMusic?.IsPlayable == true)
            });
        }

        if ((mask & PlaybackBarOverflow.SkipForward) != 0)
        {
            items.Add(new MenuFlyoutItem
            {
                Text = ToolUtils.GetString("PlaybackFastForward"),
                Icon = CreateFontIcon("\uED3D"),
                Command = app.FastForwardButtonCommand,
                IsEnabled = BindUtils.IsPlaybackEntryEnabled(app.IsPlaybackEngineReady, app.CurrentPlayingMusic?.IsPlayable == true)
            });
        }

        if ((mask & PlaybackBarOverflow.Stop) != 0)
        {
            items.Add(new MenuFlyoutItem
            {
                Text = ToolUtils.GetString("PlaybackStop"),
                Icon = CreateFontIcon("\uEE95"),
                Command = app.StopButtonChangedCommand,
                IsEnabled = BindUtils.IsPlayButtonEnabled(app.IsPlaybackEngineReady, app.CurrentPlayingMusic)
            });
        }

        if ((mask & PlaybackBarOverflow.PlayMode) != 0 && togglePlayModeCommand is not null)
        {
            items.Add(new MenuFlyoutItem
            {
                Text = BindUtils.PlayModeToTextConverter(app.CurrentPlayMode),
                Icon = CreateFontIcon(
                    BindUtils.PlayModeToGlyphConverter(app.CurrentPlayMode),
                    BindUtils.PlayModeToFontFamilyConverter(app.CurrentPlayMode)),
                Command = togglePlayModeCommand
            });
        }

        if ((mask & PlaybackBarOverflow.DesktopLyrics) != 0 && toggleDesktopLyrics is not null)
        {
            bool enabled = isDesktopLyricsEnabled?.Invoke() == true;
            var item = new MenuFlyoutItem
            {
                Text = BindUtils.DesktopLyricsTextConverter(enabled),
                Icon = CreateFontIcon(BindUtils.DesktopLyricsGlyphConverter(enabled))
            };
            item.Click += (_, _) => toggleDesktopLyrics();
            items.Add(item);
        }

        if ((mask & PlaybackBarOverflow.LyricsTranslation) != 0)
        {
            items.Add(new ToggleMenuFlyoutItem
            {
                Text = ToolUtils.GetString("LyricsTranslationToggle"),
                Icon = CreateFontIcon("\uE8C1"),
                IsChecked = app.IsLyricsTranslationEnabled,
                Command = app.ToggleLyricsTranslationCommand
            });
        }

        if ((mask & PlaybackBarOverflow.LyricsPronunciation) != 0)
        {
            items.Add(new ToggleMenuFlyoutItem
            {
                Text = ToolUtils.GetString("LyricsPronunciationToggle"),
                Icon = CreateFontIcon("\uEFA9"),
                IsChecked = app.IsLyricsPronunciationEnabled,
                Command = app.ToggleLyricsPronunciationCommand
            });
        }

        if ((mask & PlaybackBarOverflow.LyricsOffset) != 0 && openLyricsOffset is not null)
        {
            var item = new MenuFlyoutItem
            {
                Text = ToolUtils.GetString("PlaybackLyricsOffset"),
                Icon = CreateFontIcon("\uE917"),
                IsEnabled = app.DisplayedPlaybackMusic is not null
            };
            item.Click += (_, _) => openLyricsOffset();
            items.Add(item);
        }

        if ((mask & PlaybackBarOverflow.Queue) != 0 && openQueue is not null)
        {
            var item = new MenuFlyoutItem
            {
                Text = ToolUtils.GetString("PlaybackQueue"),
                Icon = CreateFontIcon("\uE90B")
            };
            item.Click += (_, _) => openQueue();
            items.Add(item);
        }

        if ((mask & PlaybackBarOverflow.Settings) != 0 && openSettings is not null)
        {
            var item = new MenuFlyoutItem
            {
                Text = ToolUtils.GetString("PlaybackSettings"),
                Icon = CreateFontIcon("\uE713")
            };
            item.Click += (_, _) => openSettings();
            items.Add(item);
        }
    }

    private static FontIcon CreateFontIcon(string glyph, FontFamily? fontFamily = null)
    {
        var icon = new FontIcon { Glyph = glyph };
        if (fontFamily is not null)
            icon.FontFamily = fontFamily;
        return icon;
    }
}
