using System;
using System.Globalization;
using System.IO;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;
using WinUIMusicPlayer.Utils;

namespace WinUIMusicPlayer.ViewModel;

public sealed partial class LibraryAccessViewModel
{
    public bool CliAliasReady
    {
        get;
        private set
        {
            if (SetProperty(ref field, value))
            {
                OnPropertyChanged(nameof(CliAliasMissing));
                OnPropertyChanged(nameof(CliAliasStatusText));
            }
        }
    }

    public bool CliAliasMissing => !CliAliasReady;

    public string CliAliasStatusText =>
        ToolUtils.GetString(CliAliasReady ? "LibraryCliAliasReady" : "LibraryCliAliasMissing");

    public bool HasAgentMessage => AgentMessage.Length > 0;

    public string AgentMessage
    {
        get;
        private set
        {
            if (SetProperty(ref field, value))
                OnPropertyChanged(nameof(HasAgentMessage));
        }
    } = "";

    public string McpAccessName => _access >= 2 ? "write" : "read";

    public string McpCommandText => $"sincerus-cli.exe mcp --access {McpAccessName}";

    public string McpConfigJson =>
        $$"""
        {
          "mcpServers": {
            "sincerus-library": {
              "command": "sincerus-cli.exe",
              "args": ["mcp", "--access", "{{McpAccessName}}"]
            }
          }
        }
        """.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\n", "\r\n", StringComparison.Ordinal);

    internal static string BundledSkillDirectory =>
        Path.Combine(AppContext.BaseDirectory, "skills", "sincerus-library");

    internal static string CliAliasPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Microsoft", "WindowsApps", "sincerus-cli.exe");

    public void InitializeOnboarding() => RefreshOnboardingStatus();

    public void RefreshOnboardingStatus()
    {
        CliAliasReady = File.Exists(CliAliasPath);
        NotifyMcpChanged();
    }

    private void NotifyMcpChanged()
    {
        OnPropertyChanged(nameof(McpAccessName));
        OnPropertyChanged(nameof(McpCommandText));
        OnPropertyChanged(nameof(McpConfigJson));
    }

    internal async Task OpenBundledSkillFolderAsync()
    {
        try
        {
            if (Directory.Exists(BundledSkillDirectory))
                await Launcher.LaunchFolderPathAsync(BundledSkillDirectory);
            else
                AgentMessage = ToolUtils.GetString("LibrarySkillMissingSource");
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "打开随包 Skill 目录失败");
        }
    }

    internal async Task OpenExecutionAliasesSettingsAsync()
    {
        try
        {
            await Launcher.LaunchUriAsync(new Uri("ms-settings:appsfeatures-app"));
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "打开系统应用执行别名设置失败");
        }
    }

    public void CopyInstallSkillPrompt()
    {
        string prompt = string.Format(
            CultureInfo.CurrentCulture,
            ToolUtils.GetString("LibraryPromptInstallSkill"),
            BundledSkillDirectory,
            McpAccessName);
        CopyToClipboard(prompt, ToolUtils.GetString("LibraryCopiedInstallPrompt"));
    }

    public void CopyMcpConfig() =>
        CopyToClipboard(McpConfigJson, ToolUtils.GetString("LibraryCopiedMcp"));

    public void CopyPrompt(string resourceKey) =>
        CopyToClipboard(ToolUtils.GetString(resourceKey), ToolUtils.GetString("LibraryCopiedPrompt"));

    private void CopyToClipboard(string content, string successMessage)
    {
        try
        {
            var data = new DataPackage();
            data.SetText(content);
            Clipboard.SetContent(data);
            Clipboard.Flush();
            AgentMessage = successMessage;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "复制曲库 CLI 内容到剪贴板失败");
        }
    }
}
