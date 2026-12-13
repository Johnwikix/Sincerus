using Microsoft.UI.Xaml.Controls;
using WinUIMusicPlayer.Utils;

namespace WinUIMusicPlayer.View.SubView;

public sealed partial class UpdateHistoryDialog : ContentDialog
{
    public UpdateHistoryDialog(string version, string releaseNotes, string githubUrl)
    {
        InitializeComponent();
        Title = $"{ToolUtils.GetString("AppMainTitle")} v{version}";
        ReleaseNotesText.Text = releaseNotes;
        RtssWarningTitle.Text = ToolUtils.GetString("RtssWarningTitle");
        RtssWarningBody.Text = ToolUtils.GetString("RtssWarningBody");
        GitHubLink.Content = "⭐ Star on GitHub";
        GitHubLink.NavigateUri = new System.Uri(githubUrl);
        GuideLink.NavigateUri = new System.Uri("https://johnwikix.github.io/sincerus-lightrhymes/guide/sincerus");
        FaqLink.NavigateUri = new System.Uri("https://johnwikix.github.io/sincerus-lightrhymes/faq/sincerus");
        CloseButtonText = ToolUtils.GetString("DialogClose");
    }
}
