using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using WinUIMusicPlayer.Model;

namespace WinUIMusicPlayer.ViewModel;

public partial class SettingsViewModel
{
    public ObservableCollection<OnlineLyricsProviderItem> OnlineLyricsProviders { get; } = [];

    internal void AddLyricsProvider(OnlineLyricsPreference preference, string name, string? host)
    {
        OnlineLyricsProviders.Add(new(this, preference, name, host));
        if (OnlineLyricsProviders.Count > 1) OnlineLyricsProviders[^2].RefreshCommands();
    }

    internal void MoveProvider(OnlineLyricsProviderItem item, int offset)
    {
        int from = OnlineLyricsProviders.IndexOf(item);
        int to = from + offset;
        if (from < 0 || (uint)to >= OnlineLyricsProviders.Count) return;
        OnlineLyricsProviders.Move(from, to);
        OnlineLyricsProviders[from].RefreshCommands();
        OnlineLyricsProviders[to].RefreshCommands();
        SaveProviders();
    }

    internal void SaveProviders()
    {
        var ordered = OnlineLyricsProviders.Select(item => item.Preference).ToList();
        // 目录暂时不可读时，编辑内置项也不应丢失先前确认的插件和位置。
        var seen = new HashSet<string>(ordered.Select(item => item.Id));
        var previous = State.Preferences.Lyrics.OnlineLyricsProviders;
        for (int i = 0; i < previous.Length; i++)
        {
            var old = previous[i];
            if (old?.Id is { Length: <= 71 } id && id.StartsWith("plugin.", System.StringComparison.Ordinal)
                && seen.Add(id) && ordered.Count < 128)
                ordered.Insert(System.Math.Min(i, ordered.Count), old);
        }
        State.Preferences.Lyrics.OnlineLyricsProviders = ordered.ToArray();
    }
}

public sealed class OnlineLyricsProviderItem : ObservableObject
{
    private readonly SettingsViewModel _owner;
    internal OnlineLyricsPreference Preference { get; private set; }
    public string Name { get; }
    public string? Host { get; }
    public RelayCommand MoveUpCommand { get; }
    public RelayCommand MoveDownCommand { get; }

    public bool Enabled
    {
        get => Preference.Enabled;
        set
        {
            if (Preference.Enabled == value) return;
            Preference = Preference with { Enabled = value };
            OnPropertyChanged();
            _owner.SaveProviders();
        }
    }

    internal OnlineLyricsProviderItem(SettingsViewModel owner, OnlineLyricsPreference preference, string name, string? host)
    {
        _owner = owner;
        Preference = preference;
        Name = name;
        Host = host;
        MoveUpCommand = new(() => owner.MoveProvider(this, -1), () => owner.OnlineLyricsProviders.IndexOf(this) > 0);
        MoveDownCommand = new(() => owner.MoveProvider(this, 1), () => owner.OnlineLyricsProviders.IndexOf(this) < owner.OnlineLyricsProviders.Count - 1);
    }

    internal void RefreshCommands()
    {
        MoveUpCommand.NotifyCanExecuteChanged();
        MoveDownCommand.NotifyCanExecuteChanged();
    }
}
