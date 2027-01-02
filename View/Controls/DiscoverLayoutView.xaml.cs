#nullable enable
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Windows.Input;
using WinUIMusicPlayer.Services.SourcePlugins;
using WinUIMusicPlayer.Utils;
using WinUIMusicPlayer.ViewModel.Pages;

namespace WinUIMusicPlayer.View.Controls;

/// <summary>Native rendering of a compiled route. Never runs code or loads remote XAML.</summary>
public sealed partial class DiscoverLayoutView : UserControl
{
    private readonly List<ItemsRepeater> _lists = [];
    private DiscoverViewModel? _model;
    private DiscoverLayoutPage? _page;
    private string? _scope;
    internal TextBlock HeadingElement => Entity.HeadingElement;
    internal ScrollViewer Scroller => LayoutScroll;
    internal event Action<ItemsRepeater, ItemsRepeaterElementPreparedEventArgs>? RowPrepared;
    internal event Action<ItemsRepeater, ItemsRepeaterElementClearingEventArgs>? RowClearing;
    internal event Action<ItemsRepeater>? RowsDetached;
    public AutoSuggestBox SearchInput => LayoutSearch;
    public string State { get; private set; } = "empty";

    public DiscoverLayoutView()
    {
        InitializeComponent();
        // These two precompiled controls are placed in declaration order, at most once.
        LayoutContent.Children.Remove(SearchSlot);
        LayoutContent.Children.Remove(Entity);
        Unloaded += (_, _) =>
        {
            if (!IsLoaded) Clear();
        };
    }

    public void Preview(DiscoverLayoutPage page, DiscoverViewModel model, string language)
        => Render(page, model, language, false);

    // The host keeps its native search box and input session. Only the preview owns a separate input.
    internal bool Render(DiscoverLayoutPage page, DiscoverViewModel model, string language, bool interactive)
    {
        try
        {
            if (interactive && ReferenceEquals(_model, model) && ReferenceEquals(_page, page) &&
                _scope == model.SelectedScope?.Kind && TryExtend(page, model)) return true;

            var presentation = DiscoverLayoutPreview.Build(page, model, language);
            if (interactive && presentation.Unavailable) return false;
            if (interactive && ReferenceEquals(_page, page) && _scope == model.SelectedScope?.Kind &&
                TryPopulateSearch(presentation))
            {
                UpdateStatus(presentation);
                return true;
            }
            Clear();
            _model = interactive ? model : null;
            _page = page;
            _scope = model.SelectedScope?.Kind;
            bool beforeSearch = interactive && page.Blocks.Any(static block => block is DiscoverSearchBox);
            foreach (var part in presentation.Parts)
            {
                switch (part)
                {
                    case DiscoverPreviewTitle title:
                        if (!beforeSearch) LayoutBlocks.Children.Add(Heading(title.Text));
                        break;
                    case DiscoverPreviewSearch search:
                        beforeSearch = false;
                        if (!interactive) AddSearch(search);
                        break;
                    case DiscoverPreviewEntity entity:
                        Entity.Title = entity.Title;
                        Entity.Subtitle = entity.Subtitle;
                        Entity.Circle = entity.Circle;
                        Entity.Cover = entity.Cover;
                        Entity.Info = _model?.DetailInfo;
                        LayoutBlocks.Children.Add(Entity);
                        break;
                    case DiscoverPreviewCommands commands:
                        // Only merge adjacent blocks. Standalone or reordered action bars keep their position.
                        if (LayoutBlocks.Children.LastOrDefault() == Entity)
                            Entity.SetPlayback(_model, commands.Actions);
                        else
                        {
                            var bar = new MusicLibraryFilterPanel();
                            foreach (string action in commands.Actions)
                                bar.Children.Add(DiscoverDetailBar.PlaybackButton(_model, action));
                            LayoutBlocks.Children.Add(bar);
                        }
                        break;
                    case DiscoverPreviewItems items:
                        AddItems(items);
                        break;
                }
            }

            UpdateStatus(presentation);
            return true;
        }
        catch
        {
            Clear();
            throw;
        }
    }

    // Keep the viewport and native recycling pool only. Discard the last response,
    // controller-owned projections, and any open row menu as soon as the view is hidden.
    internal void Suspend()
    {
        if (_page?.Data != "search" || _lists.Count != 1)
        {
            Clear();
            return;
        }

        var rows = _lists[0];
        rows.ItemsSource = null;
        rows.Tag = null;
        RowsDetached?.Invoke(rows);
        LayoutNext.Command = null;
        LayoutStatus.Visibility = Visibility.Collapsed;
        LayoutScroll.ChangeView(null, 0, null, true);
    }

    private bool TryExtend(DiscoverLayoutPage page, DiscoverViewModel model)
    {
        if (page.Id == "home" || _lists.Count != 1 ||
            _lists[0].ItemsSource is not ObservableCollection<DiscoverPreviewRow> { Count: > 0 } visible)
            return false;
        var items = page.Data == "search"
            ? model.SearchGroups.Count == 1 ? model.SearchGroups[0].Items : null
            : model.DetailTracks;
        // A detail visit reuses the collection but replaces its rows. Never carry over
        // commands or a header across a reset, refresh, or source change.
        if (items == null || !ReferenceEquals(items, _lists[0].Tag) || items.Count < visible.Count ||
            !ReferenceEquals(items[0], visible[0].Item) ||
            !ReferenceEquals(items[visible.Count - 1], visible[^1].Item) ||
            DiscoverLayoutPreview.Append(page, model, items, visible.Count) is not { } status)
            return false;
        var template = visible[0];
        for (int i = visible.Count; i < items.Count; i++) visible.Add(template.WithItem(items[i]));
        UpdateStatus(status);
        return true;
    }

    private bool TryPopulateSearch(DiscoverLayoutPreview presentation)
    {
        if (_model == null || _page?.Data != "search" || _lists.Count != 1 ||
            _lists[0].ItemsSource is not (null or ObservableCollection<DiscoverPreviewRow> { Count: 0 }) ||
            presentation.Parts.OfType<DiscoverPreviewItems>().FirstOrDefault() is not { } group)
            return false;
        if (group.Rows.Count == 0) return true;
        _lists[0].Tag = group.Original;
        _lists[0].ItemsSource = new ObservableCollection<DiscoverPreviewRow>(group.Rows);
        return true;
    }

    internal void Prepend(UIElement child) => LayoutBlocks.Children.Insert(0, child);
    internal void RemovePrefix(UIElement child) => LayoutBlocks.Children.Remove(child);

    private void UpdateStatus(DiscoverLayoutPreview presentation)
    {
        State = presentation.State;
        LayoutMessage.Text = presentation.Message;
        bool waiting = State == "loading";
        bool failed = State == "error";
        LayoutMessage.Visibility = State == "ready" ? Visibility.Collapsed : Visibility.Visible;
        LayoutProgress.IsActive = waiting && _model == null;
        LayoutProgress.Visibility = LayoutProgress.IsActive ? Visibility.Visible : Visibility.Collapsed;
        LayoutNext.Visibility = failed ? Visibility.Visible : Visibility.Collapsed;
        LayoutNext.Content = ToolUtils.GetString("DiscoverRetry");
        LayoutNext.IsEnabled = _model != null;
        LayoutNext.Command = failed ? _model?.RefreshCommand : null;
        LayoutStatus.Visibility = State != "ready" ? Visibility.Visible : Visibility.Collapsed;
    }

    private void AddSearch(DiscoverPreviewSearch search)
    {
        SearchSlot.Visibility = Visibility.Visible;
        bool centered = search.Variant == "centered";
        LayoutContent.VerticalAlignment = centered ? VerticalAlignment.Center : VerticalAlignment.Top;
        SearchSlot.MaxWidth = centered ? 600 : double.PositiveInfinity;
        LayoutSearch.Text = search.Draft;
        SearchColumn.MaxWidth = search.Variant == "inline" ? 400 : double.PositiveInfinity;
        foreach (var scope in search.Scopes)
        {
            var item = new SelectorBarItem { Text = scope.DisplayName, Tag = scope.Kind };
            Categories.Items.Add(item);
            if (scope.Kind == search.Kind) Categories.SelectedItem = item;
        }
        UpdateCategoryVisibility();
        LayoutBlocks.Children.Add(SearchSlot);
    }

    private void LayoutSearch_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
        => UpdateCategoryVisibility();

    private void UpdateCategoryVisibility()
    {
        CategoryScroll.Visibility = Categories.Items.Count > 1 && !string.IsNullOrWhiteSpace(LayoutSearch.Text)
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private static TextBlock Heading(string title) => new()
    {
        Text = title,
        FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
        FontSize = 20,
        TextWrapping = TextWrapping.Wrap
    };

    private void AddItems(DiscoverPreviewItems content)
    {
        Grid? label = null;
        if (content.Section is { } section)
        {
            label = new Grid { ColumnSpacing = 12 };
            label.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            label.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            label.Children.Add(Heading(section.Title));
            if (section.HasMore)
            {
                var more = new DiscoverMoreButton { IsEnabled = _model != null };
                if (_model != null)
                {
                    more.CommandParameter = section;
                    more.Command = section.OpenMoreCommand;
                }
                Grid.SetColumn(more, 1);
                label.Children.Add(more);
            }
        }

        var rows = new ItemsRepeater
        {
            // Limit speculative artwork and command creation to half a viewport in either direction.
            VerticalCacheLength = 1,
            ItemTemplate = (DataTemplate)Resources[content.View == DiscoverItemView.List ? "LayoutListEntry" : "LayoutCardEntry"],
            Layout = content.View switch
            {
                DiscoverItemView.Grid => new UniformGridLayout
                {
                    MinItemWidth = content.Size, MinColumnSpacing = 12, MinRowSpacing = 12,
                    ItemsStretch = UniformGridLayoutItemsStretch.Fill
                },
                DiscoverItemView.Shelf => new StackLayout { Orientation = Orientation.Horizontal, Spacing = 12 },
                _ => new StackLayout { Spacing = 4 }
            }
        };
        _lists.Add(rows);
        rows.ElementPrepared += Prepare;
        rows.ElementClearing += Recycle;
        rows.Tag = content.Original;
        rows.ItemsSource = _model == null ? content.Rows : new ObservableCollection<DiscoverPreviewRow>(content.Rows);
        if (content.View == DiscoverItemView.Shelf)
        {
            var shelf = new DiscoverShelf { Header = label, Rows = rows, CardWidth = content.Size };
            shelf.BindSection(_model?.CurrentFrame, content.Section);
            LayoutBlocks.Children.Add(shelf);
        }
        else
        {
            if (label != null) LayoutBlocks.Children.Add(label);
            LayoutBlocks.Children.Add(rows);
        }
    }

    internal bool HasPendingShelves()
    {
        foreach (var child in LayoutBlocks.Children)
            if (child is DiscoverShelf { Restoring: true }) return true;
        return false;
    }

    private void Prepare(ItemsRepeater sender, ItemsRepeaterElementPreparedEventArgs args)
    {
        if (args.Element is not FrameworkElement root || sender.ItemsSourceView.GetAt(args.Index) is not DiscoverPreviewRow row)
            return;
        if (root.FindName("LayoutPrimary") is Button primary)
        {
            // During recycling the button can already own the cover while its
            // content is still absent from the template name scope.
            if (primary.Content is MusicCoverControl cover) cover.SetRealized(true);
            bool enabled = _model != null && row.HasPrimary;
            primary.IsEnabled = enabled;
            primary.Command = enabled ? row.Item.PrimaryActionCommand : null;
        }
        if (_model != null) RowPrepared?.Invoke(sender, args);
        if (root.FindName("LayoutItemTools") is not Grid actions ||
            root.FindName("LayoutFavorite") is not Button favorite) return;

        ResetActions(actions, favorite);
        var slots = actions.Tag as ActionSlots;
        if (slots == null)
        {
            slots = new ActionSlots();
            actions.Tag = slots;
        }
        var item = row.Item;
        foreach (var (id, slot) in row.Actions())
        {
            if (slot >= 2)
            {
                // Avoid constructing hidden menu items (and their command bindings) for
                // every realized row. Re-evaluate the labels when the user opens the menu.
                if (slots.Overflow is not { } more || slots.OverflowMenu is not { } menu)
                {
                    more = IconButton(ToolUtils.GetString("PlaybackMoreActions"), "\uE712");
                    menu = new MenuFlyout();
                    Grid.SetColumn(more, 2);
                    actions.Children.Add(more);
                    slots.Overflow = more;
                    slots.OverflowMenu = menu;
                }
                more.Tag = row;
                more.IsEnabled = true;
                menu.Opening += PrepareOverflow;
                more.Flyout = menu;
                more.Visibility = Visibility.Visible;
                break;
            }

            var button = favorite;
            if (id == "favorite") favorite.Visibility = Visibility.Visible;
            else
            {
                string label = ActionText(item, id);
                string glyph = id switch
                {
                    "queueNext" => "\uE710",
                    "openAlbum" => "\uE93C",
                    _ => "\uE8F1"
                };
                button = GetOrCreateSlotButton(actions, slots, slot, label, glyph);
                button.CommandParameter = item;
                button.Visibility = Visibility.Visible;
            }
            Grid.SetColumn(button, slot);
            button.IsEnabled = _model != null;
            button.Command = ActionCommand(item, id);
        }
    }

    private sealed class ActionSlots
    {
        internal Button? Slot0;
        internal Button? Slot1;
        internal Button? Overflow;
        internal MenuFlyout? OverflowMenu;
    }

    private Button GetOrCreateSlotButton(Grid actions, ActionSlots slots, int slot, string label, string glyph)
    {
        var existing = slot == 0 ? slots.Slot0 : slots.Slot1;
        if (existing is null)
        {
            existing = IconButton(label, glyph);
            if (slot == 0)
            {
                actions.Children.Insert(0, existing);
                slots.Slot0 = existing;
            }
            else
            {
                int index = slots.Overflow is null ? actions.Children.Count : actions.Children.Count - 1;
                actions.Children.Insert(index, existing);
                slots.Slot1 = existing;
            }
            return existing;
        }
        if (existing.Content is FontIcon icon && icon.Glyph != glyph) icon.Glyph = glyph;
        AutomationProperties.SetName(existing, label);
        ToolTipService.SetToolTip(existing, label);
        return existing;
    }

    private static string ActionText(DiscoverItemViewModel item, string id) => id switch
    {
        "favorite" => item.FavoriteActionLabel(item.IsFavoriteOrPinned),
        "queueNext" => ToolUtils.GetString("DiscoverPlayNext") + " · " + item.Title,
        "openAlbum" => item.AlbumActionLabel,
        "download" => item.DownloadActionLabel,
        _ => item.PlaylistActionLabel
    };

    private ICommand? ActionCommand(DiscoverItemViewModel item, string id) => _model == null ? null : id switch
    {
        "favorite" => item.ToggleFavoriteOrPinCommand,
        "queueNext" => item.PlayNextCommand,
        "openAlbum" => item.OpenAlbumCommand,
        "download" => item.DownloadCommand,
        _ => item.AddToPlaylistCommand
    };

    private void PrepareOverflow(object? sender, object args)
    {
        if (sender is not MenuFlyout { Target: Button { Tag: DiscoverPreviewRow row } } menu) return;
        menu.Items.Clear();
        foreach (var (id, slot) in row.Actions())
        {
            if (slot < 2) continue;
            menu.Items.Add(new MenuFlyoutItem
            {
                Text = ActionText(row.Item, id),
                Icon = id == "download" ? new FontIcon { Glyph = "\uE896" } : id == "favorite" ? new FontIcon
                {
                    Glyph = row.Item.FavoriteGlyph(row.Item.IsFavoriteOrPinned),
                    Foreground = new SolidColorBrush(Microsoft.UI.Colors.Red)
                } : null,
                IsEnabled = _model != null,
                CommandParameter = row.Item,
                Command = ActionCommand(row.Item, id)
            });
        }
    }

    private Button IconButton(string name, string glyph)
    {
        var button = new Button
        {
            Style = (Style)Resources["LayoutItemButton"],
            IsEnabled = false,
            Content = new FontIcon { Glyph = glyph, FontSize = 14 }
        };
        AutomationProperties.SetName(button, name);
        ToolTipService.SetToolTip(button, name);
        return button;
    }

    private void ResetActions(Grid actions, Button favorite)
    {
        if (actions.Tag is ActionSlots slots)
        {
            HideSlot(slots.Slot0);
            HideSlot(slots.Slot1);
            if (slots.Overflow is { } more)
            {
                if (slots.OverflowMenu is { } menu)
                {
                    menu.Opening -= PrepareOverflow;
                    menu.Hide();
                    menu.Items.Clear();
                }
                more.Flyout = null;
                more.Tag = null;
                more.Visibility = Visibility.Collapsed;
            }
        }
        favorite.Command = null;
        favorite.Visibility = Visibility.Collapsed;

        static void HideSlot(Button? button)
        {
            if (button is null) return;
            button.Command = null;
            button.CommandParameter = null;
            button.IsEnabled = false;
            button.Visibility = Visibility.Collapsed;
        }
    }

    private void Recycle(ItemsRepeater sender, ItemsRepeaterElementClearingEventArgs args)
    {
        if (args.Element is not FrameworkElement root) return;
        if (root.FindName("LayoutItemTools") is Grid actions && root.FindName("LayoutFavorite") is Button favorite)
            ResetActions(actions, favorite);
        if (root.FindName("LayoutPrimary") is Button primary)
        {
            if (primary.Content is MusicCoverControl cover) cover.SetRealized(false);
            primary.Command = null;
        }
        RowClearing?.Invoke(sender, args);
    }

    public void Clear()
    {
        foreach (var rows in _lists)
        {
            rows.ItemsSource = null;
            rows.Tag = null;
            RowsDetached?.Invoke(rows);
            rows.ElementPrepared -= Prepare;
            rows.ElementClearing -= Recycle;
        }
        _lists.Clear();
        LayoutNext.Command = null;
        _model = null;
        _page = null;
        _scope = null;
        LayoutBlocks.Children.Clear();
        LayoutContent.VerticalAlignment = VerticalAlignment.Top;
        Entity.Cover = null;
        Entity.Title = Entity.Subtitle = "";
        Entity.Info = null;
        Entity.SetPlayback(null, []);
        Categories.Items.Clear();
        LayoutSearch.Text = "";
        LayoutProgress.IsActive = false;
        LayoutStatus.Visibility = Visibility.Collapsed;
        LayoutMessage.Text = "";
        LayoutScroll.ChangeView(null, 0, null, true);
        State = "empty";
    }
}

// Native sections, aggregated search and compiled layouts share one accessible action.
public sealed partial class DiscoverMoreButton : Button
{
    public DiscoverMoreButton()
    {
        var label = ToolUtils.GetString("DiscoverViewMore");
        Style = (Style)Application.Current.Resources["SubtleButtonStyle"];
        MinHeight = 32;
        HorizontalAlignment = HorizontalAlignment.Right;
        VerticalAlignment = VerticalAlignment.Center;
        AutomationProperties.SetName(this, label);
        Content = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 4,
            Children =
            {
                new TextBlock { Text = label, FontSize = 14, VerticalAlignment = VerticalAlignment.Center },
                new FontIcon { Glyph = "\uE76C", FontSize = 12, VerticalAlignment = VerticalAlignment.Center }
            }
        };
    }
}
