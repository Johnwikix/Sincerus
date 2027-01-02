#nullable enable
using CommunityToolkit.Mvvm.ComponentModel;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using WinUIMusicPlayer.Model;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Services.WebDav;
using WinUIMusicPlayer.Utils;

namespace WinUIMusicPlayer.ViewModel;

public sealed class MusicDownloadViewModel : ObservableObject
{
    private enum Phase { Checking, Ready, Picking, Downloading, Finished }

    private readonly MusicDownloadBackend _backend;
    private readonly Music _music;
    private MusicDownloadPlan? _plan;
    private CancellationToken _token;
    private Phase _phase = Phase.Checking;

    internal MusicDownloadViewModel(MusicDownloadBackend backend, Music music)
    {
        _backend = backend;
        _music = music;
    }

    public string TrackTitle => _music.Title;
    public string TrackArtist => _music.Author;
    public IReadOnlyList<string> Qualities { get; private set => SetProperty(ref field, value); } = [];
    public bool HasChoices => Qualities.Count > 1;
    public string SingleQuality => Qualities.Count == 1 ? Qualities[0] : "";
    public int SelectedIndex
    {
        get;
        set
        {
            if (!SetProperty(ref field, value)) return;
            OnPropertyChanged(nameof(CanDownload));
            OnPropertyChanged(nameof(FallbackHint));
        }
    } = -1;

    public string Folder { get; private set => SetProperty(ref field, value); } = "";
    public string Status { get; private set => SetProperty(ref field, value); } = ToolUtils.GetString("DownloadChecking");
    public double Percent { get; private set => SetProperty(ref field, value); }
    public bool Indeterminate { get; private set => SetProperty(ref field, value); } = true;
    public bool Busy => _phase is Phase.Checking or Phase.Downloading;
    public bool CanEdit => _phase == Phase.Ready;
    public bool ShowOptions => _phase is Phase.Ready or Phase.Picking;
    public bool CanDownload => CanEdit && Folder.Length > 0 && (uint)SelectedIndex < (uint)Qualities.Count;
    public string ConfirmLabel => ShowOptions ? ToolUtils.GetString("DownloadMusic") : "";
    public string CloseLabel => _phase == Phase.Finished ? ToolUtils.GetString("DialogClose") : ToolUtils.GetString("CloseButton");
    public string FallbackHint => Qualities.Count > 1 && SelectedIndex >= 0 && SelectedIndex < Qualities.Count - 1
        ? ToolUtils.GetString("DownloadFallback") : "";

    // Checking, folder selection and transfer are mutually exclusive. Closing drains the current step.
    internal Task Pending { get; private set; } = Task.CompletedTask;

    internal void Start(CancellationToken token)
    {
        _token = token;
        Pending = PrepareAsync();
    }

    internal void PickFolder(Func<CancellationToken, Task<string?>> pick)
    {
        if (CanEdit && !_token.IsCancellationRequested) Pending = PickFolderAsync(pick);
    }

    internal void Confirm()
    {
        if (CanDownload && _plan is not null && !_token.IsCancellationRequested)
            Pending = SaveAsync(_plan, _plan.Qualities[SelectedIndex]);
    }

    private async Task PrepareAsync()
    {
        try
        {
            _plan = await _backend.PrepareAsync(_music, _token);
            if (_token.IsCancellationRequested) return;
            if (_plan is null || _plan.Qualities.Count == 0)
            {
                SetPhase(Phase.Finished, ToolUtils.GetString("DownloadUnsupported"));
                return;
            }
            if (_plan.Store is { } store)
            {
                string previous = await store.GetFolderAsync(_token);
                if (_token.IsCancellationRequested) return;
                Folder = previous;
            }
            Qualities = _plan.Qualities.Select(QualityLabel).ToArray();
            OnPropertyChanged(nameof(HasChoices));
            OnPropertyChanged(nameof(SingleQuality));
            SelectedIndex = OnlineAudioQuality.SelectDefaultDownloadIndex(_plan.Qualities, _plan.PreferredQuality);
            SetPhase(Phase.Ready, "");
        }
        catch (Exception ex) { ReportError(ex, Phase.Finished); }
    }

    private async Task PickFolderAsync(Func<CancellationToken, Task<string?>> pick)
    {
        SetPhase(Phase.Picking, "");
        try
        {
            var path = await pick(_token);
            if (_token.IsCancellationRequested) return;
            if (!string.IsNullOrWhiteSpace(path) && path != Folder)
            {
                Folder = path;
                if (_plan?.Store is { } store) await store.SaveFolderAsync(path);
                if (_token.IsCancellationRequested) return;
            }
            SetPhase(Phase.Ready, "");
        }
        catch (Exception)
        {
            if (!_token.IsCancellationRequested) SetPhase(Phase.Ready, ToolUtils.GetString("DownloadFolderError"));
        }
    }

    private async Task SaveAsync(MusicDownloadPlan plan, string quality)
    {
        Indeterminate = true;
        Percent = 0;
        SetPhase(Phase.Downloading, string.Format(ToolUtils.GetString("DownloadProgress"), QualityLabel(quality)));
        try
        {
            var progress = new Progress<MusicDownloadProgress>(UpdateProgress);
            string folder = Folder;
            var result = await Task.Run(() => _backend.SaveAsync(plan, quality, folder, progress, _token), _token);
            if (!_token.IsCancellationRequested)
                SetPhase(Phase.Finished, string.Format(ToolUtils.GetString("DownloadSaved"),
                    QualityLabel(result.Quality), Path.GetFileName(result.FilePath)));
        }
        catch (Exception ex) when (ex is DirectoryNotFoundException or UnauthorizedAccessException)
        {
            if (_token.IsCancellationRequested) return;
            Folder = "";
            SetPhase(Phase.Ready, ToolUtils.GetString("DownloadFolderError"));
        }
        catch (Exception ex) { ReportError(ex, Phase.Ready); }
    }

    private void UpdateProgress(MusicDownloadProgress progress)
    {
        if (_phase != Phase.Downloading || _token.IsCancellationRequested) return;
        Indeterminate = progress.Total is not > 0;
        string size = $"{progress.Bytes / 1048576d:N1} MiB";
        if (progress.Total is > 0)
        {
            Percent = Math.Clamp(progress.Bytes * 100d / progress.Total.Value, 0, 100);
            size += $" / {progress.Total.Value / 1048576d:N1} MiB";
        }
        Status = $"{QualityLabel(progress.Quality)} · {size}";
    }

    private void ReportError(Exception error, Phase next)
    {
        if (_token.IsCancellationRequested) return;
        if (error is WebDavException { Code: "DownloadUnavailable" })
            SetPhase(Phase.Finished, ToolUtils.GetString("DownloadUnavailable"));
        else SetPhase(next, ToolUtils.GetString("DownloadFailed"));
    }

    private void SetPhase(Phase phase, string status)
    {
        _phase = phase;
        Status = status;
        OnPropertyChanged(nameof(Busy));
        OnPropertyChanged(nameof(CanEdit));
        OnPropertyChanged(nameof(ShowOptions));
        OnPropertyChanged(nameof(CanDownload));
        OnPropertyChanged(nameof(ConfirmLabel));
        OnPropertyChanged(nameof(CloseLabel));
    }

    private static string QualityLabel(string quality) => quality switch
    {
        "original" => ToolUtils.GetString("DownloadOriginal"),
        "flac24bit" => "FLAC 24-bit",
        "flac" => "FLAC",
        "320k" => "320 kbps",
        "192k" => "192 kbps",
        "128k" => "128 kbps",
        _ => quality
    };
}
