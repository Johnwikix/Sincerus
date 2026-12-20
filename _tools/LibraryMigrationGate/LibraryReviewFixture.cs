#if LIBRARY_MSIX_TEST
using System;
using System.IO;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Services.Automation;
using WinUIMusicPlayer.Services.Lyrics;
using WinUIMusicPlayer.Utils;
using WinUIMusicPlayer.View.SubView.Settings;
using WinUIMusicPlayer.ViewModel;

namespace WinUIMusicPlayer;

// 仅在隔离测试包内运行真实 XAML 和编译绑定。不会创建正式播放器、连接用户曲库或执行审批。
public partial class App
{
    private readonly bool _reviewFixture;
    private readonly IDisposable? _fixtureServices;
    internal static int ReviewExitCode { get; private set; } = 1;
    internal static void LogReview(string stage) =>
        File.AppendAllText(Path.Combine(AutomationIdentity.Local, "review.log"), stage + Environment.NewLine);

    internal static void StartReviewFixture()
    {
        LogReview("starting");
        try { _ = new App(); }
        catch (Exception ex) { LogReview(ex.ToString()); throw; }
    }

    internal static IDisposable UseFixtureServices()
    {
        AudioMetadataTags.ConfigureTitleReading();
        var provider = new ServiceCollection().AddSingleton<ILogger<ToolUtils>>(NullLogger<ToolUtils>.Instance).BuildServiceProvider();
        Services = provider;
        return provider;
    }

    private App()
    {
        _reviewFixture = true;
        UnhandledException += (_, error) => LogReview(error.Message + Environment.NewLine + error.Exception);
        LogReview("constructor");
        _activation = null!;
        _hostInitialization = null!;
        _exitInitializationFailure = null!;
        _fixtureServices = UseFixtureServices();
        InitializeComponent();
        LogReview("resources");
    }

    private async Task RunReviewFixtureAsync()
    {
        LogReview("launched");
        var session = new PlayerLibrarySession();
        var window = new Window { Title = "Sincerus Library Review Test" };
        try
        {
            var service = new MusicDatabaseService(NullLogger<MusicDatabaseService>.Instance, new LyricsParser(), null!, null!);
            var db = await session.OpenAsync(LibraryLocation.ForUser(AutomationIdentity.Local),
                service.InitializeFixtureSchemaAsync, _ => { }, _ => { }, _ => { }, default);
            LogReview("database");
            var review = await LibraryApprovalService.ReadAsync(db, "multi", false);
            var viewModel = new LibraryReviewViewModel(review);
            LogReview("view model");
            var root = new Grid();
            var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            root.Loaded += (_, _) => loaded.TrySetResult();
            window.Content = root;
            window.AppWindow.MoveAndResize(new Windows.Graphics.RectInt32(-16000, -16000, 900, 780));
            window.AppWindow.Show(false);
            await loaded.Task.WaitAsync(TimeSpan.FromSeconds(10));
            LogReview("opening dialog");
            var dialog = new LibraryReviewDialog(viewModel) { XamlRoot = root.XamlRoot };
            var initialText = (TextBlock)((ScrollViewer)((Border)((Grid)dialog.Content).Children[1]).Child).Content;
            if (dialog.IsPrimaryButtonEnabled || dialog.IsSecondaryButtonEnabled ||
                !initialText.Text.Contains("edit16.mp3") || !initialText.Text.Contains("Pop"))
                throw new InvalidDataException("Review guards or details are not bound before ShowAsync");
            var opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            dialog.Opened += (_, _) => opened.TrySetResult();
            LogReview("constructed");
            var showing = dialog.ShowAsync();
            await opened.Task.WaitAsync(TimeSpan.FromSeconds(10));
            LogReview("opened");
            var content = (Grid)dialog.Content;
            var box = (CheckBox)content.Children[3];
            var text = (TextBlock)((ScrollViewer)((Border)content.Children[1]).Child).Content;
            var next = (Button)((StackPanel)content.Children[2]).Children[2];
            if (dialog.IsPrimaryButtonEnabled || string.IsNullOrWhiteSpace(dialog.PrimaryButtonText) ||
                string.IsNullOrWhiteSpace(dialog.CloseButtonText) || box.Visibility != Visibility.Visible ||
                !viewModel.Summary.Contains("multi") || viewModel.Summary.Contains("LibraryApplyScope") ||
                viewModel.Summary.Contains("until no expiry") || !text.Text.Contains("edit16.mp3") ||
                !text.Text.Contains("Pop") || text.Text.Contains("LibraryReviewFile") || !next.IsEnabled)
                throw new InvalidDataException($"Missing localized content, unsafe default or wrong first page. " +
                    $"Enabled {dialog.IsPrimaryButtonEnabled}, buttons {dialog.PrimaryButtonText}/{dialog.CloseButtonText}, " +
                    $"box {box.Visibility}, next {next.IsEnabled}, summary {viewModel.Summary}, body {text.Text}");
            next.Command.Execute(null);
            await Task.Yield();
            if (dialog.IsPrimaryButtonEnabled || !text.Text.Contains("edit17.flac") || next.IsEnabled)
                throw new InvalidDataException("Page bindings lost");
            box.IsChecked = true;
            await Task.Yield();
            if (!viewModel.ConfirmFiles || !dialog.IsPrimaryButtonEnabled)
                throw new InvalidDataException("Checkbox or approval guard did not update");
            dialog.Hide();
            if (await showing != ContentDialogResult.None) throw new InvalidDataException("Unexpected approval");
            ReviewExitCode = 0;
        }
        catch (Exception ex) { LogReview(ex.ToString()); Console.Error.WriteLine(ex); }
        finally
        {
            LogReview("closing");
            try { await session.CloseAsync(true); }
            finally
            {
                window.Close();
                _fixtureServices?.Dispose();
            }
        }
    }
}
#endif
