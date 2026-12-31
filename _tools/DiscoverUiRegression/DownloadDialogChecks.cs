using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.View.SubView;
using WinUIMusicPlayer.ViewModel.Pages;

internal sealed partial class TestApp
{
    private async Task CheckDownloadDialogAsync(DiscoverItemViewModel row)
    {
        var type = typeof(MusicDownloadService);
        var backendType = type.Assembly.GetType("WinUIMusicPlayer.Services.MusicDownloadBackend", true)!;
        var backend = backendType.GetConstructors().Single().Invoke([Database, Host.GetService(typeof(WebDavLibraryService))]);
        var shutdown = new ShutdownCoordinator(State.Lifecycle, NullLogger<ShutdownCoordinator>.Instance);
        Host.Add((MusicDownloadService)type.GetConstructors(InstanceMembers).Single().Invoke([backend, State.Lifecycle, shutdown]));
        int before = Calls.Total;
        var operation = Model.DownloadCommand.ExecuteAsync(row);
        MusicDownloadDialog? dialog = null;
        await UntilAsync(() =>
        {
            dialog = VisualTreeHelper.GetOpenPopupsForXamlRoot(Root.XamlRoot)
                .Where(p => p.Child is not null).SelectMany(p => Visible(p.Child)).OfType<MusicDownloadDialog>()
                .FirstOrDefault(d => d.IsLoaded && d.ActualHeight > 0);
            return dialog is { ViewModel.CanEdit: true } || operation.IsCompleted;
        }, "download quality dialog");
        if (dialog is null) throw new InvalidOperationException("Missing download dialog.");
        try
        {
            var quality = Visible(dialog).OfType<ComboBox>().Single();
            Check(quality.Items.Count == 3 && quality.SelectedIndex == 0 && !dialog.IsPrimaryButtonEnabled,
                "download defaults to the highest permitted tier and requires a folder");
            quality.SelectedIndex = 1;
            await DrainAsync();
            Check(dialog.ViewModel.SelectedIndex == 1 && dialog.ViewModel.FallbackHint.Length > 0,
                "download selected tier binds with a fallback hint");
            quality.SelectedIndex = 2;
            await DrainAsync();
            Check(dialog.ViewModel.FallbackHint.Length == 0, "lowest download quality has no fallback");
        }
        finally { dialog.Hide(); }
        await operation.WaitAsync(TimeSpan.FromSeconds(5));
        Check(Calls.Total == before, "closing the picker never resolves or downloads audio");
    }
}
