using CommunityToolkit.WinUI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Input;
using System.Linq;
using Windows.System;
using WinUIMusicPlayer.Services;
using System;
using System.Threading;
using System.Threading.Tasks;
using Windows.Foundation;
using WinUIMusicPlayer.Helper;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Utils;

namespace WinUIMusicPlayer.View.SubView
{
    public sealed partial class AddPlayListDialog : ContentDialog
    {
        private bool _showing;
        private bool _pickerDetached;
        private bool _confirmed;
        private bool _importRequested;
        internal bool OpenOnlineRequested { get; private set; }

        public AddPlayListDialog()
        {
            InitializeComponent();
            Title = ToolUtils.GetString("FlyoutAddToPlaylist");
            NameTextBox.PlaceholderText = ToolUtils.GetString("EnterPlaylistName");
            ImportButtonText.Text = ToolUtils.GetString("ImportM3u8");
            ConfirmButton.Content = ToolUtils.GetString("PrimaryButton");
            CancelButton.Content = ToolUtils.GetString("CloseButton");
        }

        public async Task<(string? Name, bool ImportRequested)> ShowForActionAsync(XamlRoot xamlRoot)
        {
            if (_pickerDetached)
                throw new InvalidOperationException("Picker AddPlayListDialog instances cannot be reused.");
            if (_showing) return default;

            _showing = true;
            try
            {
                NameTextBox.Text = string.Empty;
                _confirmed = false;
                _importRequested = false;
                await this.ShowThemedAsync(xamlRoot);
                string? name = _confirmed && !string.IsNullOrEmpty(NameTextBox.Text) ? NameTextBox.Text : null;
                return (name, _importRequested);
            }
            finally
            {
                _showing = false;
            }
        }

        // Picker instances are short-lived. The cached import dialog never enters this mode.
        internal async Task<PlaylistDestination?> PickAsync(XamlRoot root, PlaylistChoices choices,
            string? errorKey, CancellationToken token, string? provider = null)
        {
            if (_pickerDetached || _showing)
                throw new InvalidOperationException("Picker AddPlayListDialog instances are single-use.");
            _showing = true;
            SelectionChangedEventHandler? onSelectionChanged = null;
            TextChangedEventHandler? onTextChanged = null;
            TypedEventHandler<ContentDialog, ContentDialogOpenedEventArgs>? onOpened = null;
            try
            {
                if (!string.IsNullOrWhiteSpace(provider))
                {
                    OnlinePlaylistText.Text = string.Format(ToolUtils.GetString("PlaylistPickerOnline"), provider);
                    AutomationProperties.SetName(OnlinePlaylistButton, OnlinePlaylistText.Text);
                    OnlinePlaylistButton.Visibility = Visibility.Visible;
                }
                ImportM3u8Button.Visibility = Visibility.Collapsed;
                PickerPanel.Visibility = Visibility.Visible;
                bool writable = !choices.ReadOnly && choices.Available > 0;
                var summary = string.Format(ToolUtils.GetString("PlaylistPickerSummary"), choices.Available,
                    choices.Total, choices.Total - choices.Available);
                SelectionSummary.Text = string.IsNullOrWhiteSpace(choices.Title) ? summary : choices.Title + Environment.NewLine + summary;
                AutomationProperties.SetName(PlaylistDestinationBox, Title + " · " + SelectionSummary.Text);
                AutomationProperties.SetName(NameTextBox, NameTextBox.PlaceholderText + " · " + SelectionSummary.Text);
                PlaylistDestinationBox.Items.Add(ToolUtils.GetString("PlaylistPickerCreate"));
                string Coverage(int id) => string.Format(ToolUtils.GetString("PlaylistPickerCoverage"),
                    choices.Count(id), choices.DistinctTargets);
                foreach (var item in choices.Lists)
                {
                    string origin = PlaylistPresentation.OriginText(item.CreationOrigin, item.OriginProviderId);
                    PlaylistDestinationBox.Items.Add(string.Format(ToolUtils.GetString("PlaylistPickerOption"),
                        item.Id, item.Name, origin, item.SongCount) + " · " + Coverage(item.Id));
                }
                PlaylistDestinationBox.IsEnabled = writable;
                PlaylistDestinationBox.SelectedIndex = choices.Lists.Count > 0 ? 1 : 0;

                void Refresh(string? notice = null)
                {
                    int index = PlaylistDestinationBox.SelectedIndex;
                    NameTextBox.Visibility = writable && index == 0 ? Visibility.Visible : Visibility.Collapsed;
                    string name = NameTextBox.Text.Trim();
                    string? status = choices.ReadOnly ? "PlaylistPickerReadOnly" :
                        !writable ? "MusicActionUnavailable" :
                        index == 0 && name.Length > 0 && choices.Lists.Any(x =>
                            string.Equals(name, x.Name?.Trim(), StringComparison.OrdinalIgnoreCase)) ? "PlaylistPickerDuplicate" :
                        null;
                    ConfirmButton.IsEnabled = writable && index >= 0 && (index != 0 || name.Length > 0 && status is null);
                    string? message = notice ?? status;
                    string coverage = index > 0 ? Coverage(choices.Lists[index - 1].Id) : "";
                    PickerStatus.Text = message is null ? coverage : ToolUtils.GetString(message);
                    PickerStatus.Visibility = PickerStatus.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
                    AutomationProperties.SetName(ConfirmButton, ConfirmButton.Content + " · " + Title + " · " +
                        SelectionSummary.Text + (PickerStatus.Text.Length == 0 ? "" : " · " + PickerStatus.Text));
                }

                Refresh(errorKey);
                onSelectionChanged = (_, _) => Refresh();
                onTextChanged = (_, _) => Refresh();
                onOpened = (_, _) =>
                {
                    Control initial = !writable ? CancelButton : choices.Lists.Count == 0 ? NameTextBox : PlaylistDestinationBox;
                    initial.Focus(FocusState.Keyboard);
                };
                PlaylistDestinationBox.SelectionChanged += onSelectionChanged;
                NameTextBox.TextChanged += onTextChanged;
                Opened += onOpened;
                KeyDown += OnPickerKeyDown;
                token.ThrowIfCancellationRequested();
                var dispatcher = DispatcherQueue;
                var operation = this.ShowThemedAsync(root);
                using var cancellation = token.Register(() => dispatcher.TryEnqueue(Hide));
                await operation;
                token.ThrowIfCancellationRequested();
                if (!_confirmed) return null;
                return PlaylistDestinationBox.SelectedIndex == 0
                    ? new(NewName: NameTextBox.Text.Trim())
                    : new(choices.Lists[PlaylistDestinationBox.SelectedIndex - 1].Id);
            }
            finally
            {
                _showing = false;
                _pickerDetached = true;
                // Detach picker delegates so short-lived dialogs do not wait for multi-pass WinRT cycle GC.
                if (onSelectionChanged is not null) PlaylistDestinationBox.SelectionChanged -= onSelectionChanged;
                if (onTextChanged is not null) NameTextBox.TextChanged -= onTextChanged;
                if (onOpened is not null) Opened -= onOpened;
                KeyDown -= OnPickerKeyDown;
                ImportM3u8Button.Click -= ImportM3u8Button_Click;
                OnlinePlaylistButton.Click -= OnlinePlaylistButton_Click;
                ConfirmButton.Click -= ConfirmButton_Click;
                CancelButton.Click -= CancelButton_Click;
            }
        }

        private void OnPickerKeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (PlaylistDestinationBox.IsDropDownOpen || OnlinePlaylistButton.FocusState != FocusState.Unfocused &&
                e.Key == VirtualKey.Enter) return;
            if (e.Key is VirtualKey.Escape or VirtualKey.GoBack)
            {
                e.Handled = true;
                Hide();
            }
            else if (e.Key == VirtualKey.Enter && ConfirmButton.IsEnabled && CancelButton.FocusState == FocusState.Unfocused)
            {
                e.Handled = true;
                ConfirmButton_Click(sender, e);
            }
        }

        private void OnlinePlaylistButton_Click(object sender, RoutedEventArgs e)
        {
            if (_confirmed || OpenOnlineRequested || OnlinePlaylistButton.Visibility != Visibility.Visible) return;
            OpenOnlineRequested = true;
            Hide();
        }

        private void ConfirmButton_Click(object sender, RoutedEventArgs e)
        {
            if (_confirmed || OpenOnlineRequested || !ConfirmButton.IsEnabled) return;
            _confirmed = true;
            Hide();
        }

        private void CancelButton_Click(object sender, RoutedEventArgs e) => Hide();

        private void ImportM3u8Button_Click(object sender, RoutedEventArgs e)
        {
            _importRequested = true;
            Hide();
        }

        internal static Task<bool> ConfirmM3u8UpdateAsync(XamlRoot root, M3u8ImportConflict conflict, CancellationToken token)
        {
            var dispatcher = App.MainWindow.DispatcherQueue;
            return dispatcher.EnqueueAsync(async () =>
            {
                token.ThrowIfCancellationRequested();
                var content = new StackPanel { Spacing = 12 };
                content.Children.Add(new TextBlock
                {
                    Text = string.Format(ToolUtils.GetString("M3u8UpdateDescription"), conflict.PlaylistName),
                    TextWrapping = TextWrapping.Wrap
                });
                var path = new TextBlock
                {
                    Text = conflict.SourcePath,
                    IsTextSelectionEnabled = true,
                    MaxLines = 4,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    TextWrapping = TextWrapping.Wrap
                };
                ToolTipService.SetToolTip(path, conflict.SourcePath);
                content.Children.Add(path);
                if (conflict.HasLocalChanges)
                {
                    content.Children.Add(new TextBlock
                    {
                        Text = ToolUtils.GetString("M3u8UpdateLocalChanges"),
                        TextWrapping = TextWrapping.Wrap
                    });
                }
                var dialog = new ContentDialog
                {
                    Title = ToolUtils.GetString("M3u8UpdateTitle"),
                    Content = content,
                    PrimaryButtonText = ToolUtils.GetString("M3u8UpdateButton"),
                    CloseButtonText = ToolUtils.GetString("M3u8KeepPlaylist"),
                    DefaultButton = ContentDialogButton.Close
                };
                var result = dialog.ShowThemedAsync(root);
                using var cancellation = token.Register(() => dispatcher.TryEnqueue(dialog.Hide));
                return await result == ContentDialogResult.Primary;
            });
        }
    }
}
