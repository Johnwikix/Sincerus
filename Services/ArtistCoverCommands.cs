using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using System;
using System.Threading.Tasks;
using WinUIMusicPlayer.Utils;
using WinUIMusicPlayer.ViewModel;

namespace WinUIMusicPlayer.Services;

// Grid and detail capture the same artist name when the picker opens, even if a tile is recycled.
public sealed class ArtistCoverCommands
{
    private readonly ApplicationTasks _tasks;
    private readonly ArtistImageService _images;
    private readonly AppViewModel _app;
    private readonly ILogger<ArtistCoverCommands> _logger;
    private bool _busy;

    public IAsyncRelayCommand<string> Choose { get; }
    public IAsyncRelayCommand<string> Reset { get; }

    public ArtistCoverCommands(ApplicationTasks tasks, ArtistImageService images, AppViewModel app,
        ILogger<ArtistCoverCommands> logger)
    {
        _tasks = tasks;
        _images = images;
        _app = app;
        _logger = logger;
        Choose = new AsyncRelayCommand<string>(name => ChangeAsync(name, false), CanChange);
        Reset = new AsyncRelayCommand<string>(name => ChangeAsync(name, true), CanChange);
    }

    private bool CanChange(string? name) => !_busy && ArtistImageService.CanCustomize(name);

    private async Task ChangeAsync(string? name, bool reset)
    {
        if (name is null || !CanChange(name)) return;
        SetBusy(true);
        try
        {
            await _tasks.RunAsync(async token =>
            {
                byte[]? bytes = reset ? null : await MusicDetailsEditorFactory.PickCoverAsync(token);
                if (!reset && bytes is null) return;
                await _images.SetManualAsync(name, bytes, token);
            });
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "设置艺术家图片失败");
            if (!_app.CanPublishState) return;
            _app.InfoBarTitle = ToolUtils.GetString("Error");
            _app.InfoBarMessage = ToolUtils.GetString("FailedObtainCover");
            _app.InfoBarIsOpen = true;
        }
        finally { SetBusy(false); }
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        Choose.NotifyCanExecuteChanged();
        Reset.NotifyCanExecuteChanged();
    }
}
