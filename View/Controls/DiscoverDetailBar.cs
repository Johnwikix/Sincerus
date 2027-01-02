#nullable enable
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using System;
using System.Collections.Immutable;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Utils;
using WinUIMusicPlayer.ViewModel.Pages;

namespace WinUIMusicPlayer.View.Controls;

// Shared native header. Source layouts may select or reorder playback actions, but never supply UI.
public sealed partial class DiscoverDetailBar : UserControl
{
    private static readonly ImmutableArray<string> DefaultActions = ["playAll", "queueAllNext"];
    private int _playbackCount;
    private bool _compact;

    public DiscoverDetailBar() => InitializeComponent();
    internal TextBlock HeadingElement => EntityTitle;

    public string Title
    {
        get => EntityTitle.Text;
        set
        {
            EntityTitle.Text = value;
            ToolTipService.SetToolTip(EntityTitle, value);
        }
    }

    public string Subtitle
    {
        get;
        set
        {
            field = value;
            UpdateMetadata();
        }
    } = "";

    public Music? Cover
    {
        get => EntityCover.Music;
        set
        {
            if (value == null) EntityCover.SetRealized(false);
            EntityCover.Music = value;
            EntityCover.Visibility = value == null ? Visibility.Collapsed : Visibility.Visible;
            if (value != null) EntityCover.SetRealized(true);
        }
    }

    public bool Circle
    {
        get;
        set
        {
            field = value;
            EntityCover.CornerRadius = new CornerRadius(value ? 60 : 8);
        }
    }

    public DiscoverDetailInfo? Info
    {
        get;
        set
        {
            if (ReferenceEquals(field, value)) return;
            field = value;
            while (DetailActions.Children.Count > _playbackCount)
                DetailActions.Children.RemoveAt(_playbackCount);

            ArtistLink.Command = null;
            ArtistName.Text = "";
            ArtistLink.Visibility = Visibility.Collapsed;
            if (value != null)
            {
                foreach (var link in value.Links)
                {
                    if (link.IsArtist)
                    {
                        ArtistName.Text = link.Label;
                        ArtistLink.Command = link.Command;
                        ArtistLink.Visibility = Visibility.Visible;
                        Label(ArtistLink, link.Label);
                        continue;
                    }
                    var button = ActionButton(link.Label, link.Glyph, "SubtleButtonStyle");
                    button.Command = link.Command;
                    DetailActions.Children.Add(button);
                }
                if (value.Description.Length > 0) AddIntroduction(value.Description);
            }
            UpdateMetadata();
            UpdateLayoutMode();
        }
    }

    private void UpdateMetadata()
    {
        string subtitle = Subtitle.Trim();
        string facts = Info?.Facts.Trim() ?? "";
        string artist = ArtistName.Text.Trim();
        if (subtitle.Equals(artist, StringComparison.OrdinalIgnoreCase) ||
            subtitle.Equals(facts, StringComparison.OrdinalIgnoreCase)) subtitle = "";
        else if (artist.Length > 0 && subtitle.StartsWith(artist, StringComparison.OrdinalIgnoreCase) &&
            subtitle.AsSpan(artist.Length).StartsWith(" / ", StringComparison.Ordinal))
            subtitle = subtitle[(artist.Length + 1)..];
        string text = subtitle.Length == 0 ? facts : facts.Length == 0 ? subtitle : subtitle + " · " + facts;
        EntitySubtitle.Text = text;
        EntitySubtitle.Visibility = text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        Metadata.Visibility = text.Length > 0 || ArtistLink.Visibility == Visibility.Visible
            ? Visibility.Visible : Visibility.Collapsed;
    }

    public static DiscoverViewModel? DefaultPlayback(DiscoverViewModel model, bool playable, bool custom)
        => playable && !custom ? model : null;

    public DiscoverViewModel? Playback
    {
        get;
        set
        {
            if (ReferenceEquals(field, value)) return;
            field = value;
            SetPlayback(value, value == null ? [] : DefaultActions);
        }
    }

    internal void SetPlayback(DiscoverViewModel? model, ImmutableArray<string> actions)
    {
        while (_playbackCount > 0) DetailActions.Children.RemoveAt(--_playbackCount);
        foreach (string action in actions)
            DetailActions.Children.Insert(_playbackCount++, PlaybackButton(model, action));
        UpdateLayoutMode();
    }

    internal static Button PlaybackButton(DiscoverViewModel? model, string action)
    {
        bool play = action == "playAll";
        var button = play
            ? ActionButton(ToolUtils.GetString("DiscoverPlayAll"), "\uE768", "FluentAccentButtonStyle")
            : ActionButton(ToolUtils.GetString("DiscoverPlayNext"), "\uE710");
        if (model == null) button.IsEnabled = false;
        else button.Command = play ? model.PlayAllDetailCommand : model.QueueAllDetailNextCommand;
        return button;
    }

    private void HeaderSizeChanged(object sender, SizeChangedEventArgs args)
    {
        bool compact = args.NewSize.Width < 560;
        if (_compact == compact) return;
        _compact = compact;
        EntityCover.Width = EntityCover.Height = compact ? 80 : 120;
        EntityCover.Margin = new Thickness(0, 0, compact ? 12 : 20, 0);
        EntityTitle.FontSize = compact ? 22 : 28;
        Grid.SetRowSpan(EntityCover, compact ? 1 : 2);
        Grid.SetColumn(DetailActions, compact ? 0 : 1);
        Grid.SetColumnSpan(DetailActions, compact ? 2 : 1);
        UpdateLayoutMode();
    }

    private void UpdateLayoutMode()
    {
        bool hasActions = DetailActions.Children.Count > 0;
        DetailActions.Visibility = hasActions ? Visibility.Visible : Visibility.Collapsed;
        Identity.VerticalAlignment = hasActions && !_compact ? VerticalAlignment.Bottom : VerticalAlignment.Center;
        Grid.SetRowSpan(Identity, hasActions ? 1 : 2);
    }

    private void AddIntroduction(string description)
    {
        var button = ActionButton(ToolUtils.GetString("DiscoverIntroduction"), "\uE946", "SubtleButtonStyle");
        button.Flyout = new Flyout
        {
            Content = new ScrollViewer
            {
                MaxWidth = 400, MaxHeight = 320,
                HorizontalScrollMode = ScrollMode.Disabled, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Content = new TextBlock { Text = description, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true }
            }
        };
        DetailActions.Children.Add(button);
    }

    private static Button ActionButton(string label, string glyph, string? style = null)
    {
        var content = new Grid { ColumnSpacing = 8 };
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        content.Children.Add(new FontIcon { Glyph = glyph, FontSize = 15 });
        var text = new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap };
        Grid.SetColumn(text, 1);
        content.Children.Add(text);
        var button = new Button { Content = content };
        if (style != null) button.Style = (Style)Application.Current.Resources[style];
        Label(button, label);
        return button;
    }

    private static void Label(Button button, string label)
    {
        AutomationProperties.SetName(button, label);
        ToolTipService.SetToolTip(button, label);
    }
}
