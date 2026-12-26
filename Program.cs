using Microsoft.Extensions.Hosting;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using WinUIMusicPlayer.Helper;
using WinUIMusicPlayer.Services;
using WinUIMusicPlayer.Services.Automation;

namespace WinUIMusicPlayer;

internal static class Program
{
    internal static ControlSession? Session { get; private set; }
    internal static bool BackgroundStartup { get; private set; }

    [STAThread]
    private static int Main()
    {
        WinRT.ComWrappersSupport.InitializeComWrappers();
        if (Environment.GetCommandLineArgs() is [_, "--automation-task", var taskId])
            return HeadlessAutomation.RunAsync(taskId).GetAwaiter().GetResult();
#if LIBRARY_MSIX_TEST
        using var fixtureMarker = Session = ControlSession.Open();
        return LibraryMsixHost.RunAsync().GetAwaiter().GetResult();
#else
        try
        {
            // 沿用旧互斥量名称，首实例判断先于 App/Host 和音频进程创建。
            using var endpoint = new SingleInstanceEndpoint("WinUIMusicPlayer_SingleInstanceMutex");
            var arguments = Environment.GetCommandLineArgs();
            BackgroundStartup = arguments is [_, ControlSession.Background];
            if (!endpoint.IsPrimary)
            {
                // A concurrent user launch won the race. Automation must not show or toggle its window.
                if (BackgroundStartup || arguments is [_, ControlSession.Foreground]) return 0;
                if (endpoint.SignalAsync(ActivationFileResolver.CapturePath()).GetAwaiter().GetResult()) return 0;
                throw new IOException("Existing instance did not acknowledge the activation request.");
            }

            using var marker = Session = ControlSession.Open();
            endpoint.Listen();
            using var audio = new AudioProcessService();
            _ = audio.StartAsync();
            // Host 构建只配置日志和容器。解析服务及启动 Host 仍在 WinUI 的 STA 上执行。
            var hostInitialization = Task.Run(() => ApplicationHost.Build(audio));

            void ExitInitializationFailure(Exception ex)
            {
                // 在 WinUI 回调里处理初始化失败，避免异常穿过原生调度边界。
                try { audio.Dispose(); }
                catch { }
                DisposeStartupHost(hostInitialization);
                RecordStartupFailure(ex);
                try { endpoint.Dispose(); }
                catch { }
                // App 的启动回调尚未完成，使用进程出口收尾。
                Environment.Exit(1);
            }

            try
            {
                Application.Start(initialization =>
                {
                    try
                    {
                        SynchronizationContext.SetSynchronizationContext(
                            new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread()));
                        _ = new App(endpoint, hostInitialization, ExitInitializationFailure);
                    }
                    catch (Exception ex)
                    {
                        ExitInitializationFailure(ex);
                    }
                });
            }
            finally
            {
                // 消息循环可能在 App 取得 Host 前结束，仍须观察任务并释放已建的容器。
                DisposeStartupHost(hostInitialization);
            }
            return 0;
        }
        catch (Exception ex)
        {
            RecordStartupFailure(ex);
            return 1;
        }
#endif
    }

    private static void DisposeStartupHost(Task<IHost> hostInitialization)
    {
        try { hostInitialization.GetAwaiter().GetResult().Dispose(); }
        catch { }
    }

    private static void RecordStartupFailure(Exception ex)
    {
        // Host 尚未创建时也保留诊断；转发失败不能退回启动第二套播放进程。
        try
        {
            string directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OriginalSoundPlayer");
            Directory.CreateDirectory(directory);
            File.AppendAllText(Path.Combine(directory, "activation-errors.log"), $"{DateTimeOffset.Now:O} {ex}\r\n");
        }
        catch { }
    }
}
