using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;

namespace Gizlet.Launcher.Pages;

sealed class LogsPage : LauncherPage
{
    readonly TextBox log = new()
    {
        IsReadOnly = true,
        AcceptsReturn = true,
        FontFamily = new FontFamily("Consolas"),
        TextWrapping = TextWrapping.Wrap,
        Height = 360,
    };
    readonly TextBlock status = Ui.Secondary("");
    readonly Button copy;

    public LogsPage(Services.Launcher launcher) : base(launcher)
    {
        ScrollViewer.SetVerticalScrollBarVisibility(log, ScrollBarVisibility.Auto);
        Ui.AutomationName(log, S.Logs);
        copy = Ui.Button(S.CopyLogs, Copy);
        var issue = new HyperlinkButton
        {
            Content = S.OpenGitHubIssue,
            NavigateUri = new Uri("https://github.com/gizlet/windows/issues/new"),
        };
        Content = Ui.Page(Ui.Stack(12, Ui.Title(S.Logs), Ui.Secondary(S.LogsIntro, "BodyTextBlockStyle"),
            Ui.Row(8, Ui.Button(S.Refresh, Refresh), copy, issue), log, status));
    }

    public override void Shown() => Refresh();

    public override void Refresh()
    {
        try
        {
            log.Text = App.ReadLog();
            status.Text = log.Text.Length == 0 ? S.NoLogs : "";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            log.Text = "";
            status.Text = S.LogReadFailed;
        }
        copy.IsEnabled = log.Text.Length > 0;
    }

    void Copy()
    {
        var data = new DataPackage();
        data.SetText(log.Text);
        Clipboard.SetContent(data);
        Clipboard.Flush();
        status.Text = S.LogsCopied;
    }
}
