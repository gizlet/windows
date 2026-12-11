using System.Diagnostics;
using System.Globalization;
using Gizlet.Core.Card;
using Gizlet.Launcher.Services;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.Windows.Storage.Pickers;
using Windows.ApplicationModel.DataTransfer;

namespace Gizlet.Launcher.Pages;

/// <summary>
/// Read-only TF card Boot Logs dialog: inspects mounted FAT/exFAT boot partitions without UAC,
/// reveals log and DTB files in File Explorer (mirroring <c>GuidPath</c>-only volumes to temp),
/// copies redacted summaries, exports <c>.zip</c> bundles, and toggles <c>GIZLETBOOT</c> diagnostic flags.
/// </summary>
sealed partial class CardPage
{
    bool bootLogsOpen;

    sealed record ForceOption(string Flag, string Label);

    static string BootLogClientApp()
    {
        var os = Environment.OSVersion.Version.Build >= 22000 ? "Win11" : "Win10";
        return $"Gizlet Windows {Services.Launcher.Version} ({os} {Services.Launcher.Architecture})";
    }

    async Task ShowBootLogsAsync(CardDisk disk)
    {
        if (bootLogsOpen || XamlRoot is null || running is not null || Launcher.Flash.Busy) return;
        bootLogsOpen = true;
        try
        {
            var clientApp = BootLogClientApp();
            BootLogReport report;
            try
            {
                report = await source.InspectBootLogsAsync(disk, clientApp);
            }
            catch (Exception e)
            {
                App.Log("Inspecting card boot logs failed", e);
                Show(InfoBarSeverity.Error, S.BootLogsInspectFailed(e.Message));
                return;
            }
            if (XamlRoot is null) return;
            await ShowBootLogsDialogAsync(disk, report, clientApp);
        }
        finally
        {
            bootLogsOpen = false;
        }
    }

    async Task ShowBootLogsDialogAsync(CardDisk disk, BootLogReport initialReport, string clientApp)
    {
        var currentReport = initialReport;
        BootLogReveal? cachedReveal = null;
        var updatingControls = false;
        var diagnosticChanged = false;

        var stageBadgeHost = new ContentControl { VerticalAlignment = VerticalAlignment.Center, IsTabStop = false };
        var stageHint = Ui.Secondary("", "BodyTextBlockStyle");
        var dialogNotice = new InfoBar { IsClosable = true, IsOpen = false };
        var fileListPanel = new StackPanel { Spacing = 0 };
        var filesLabel = Ui.Strong(S.BootLogsFilesHeader);
        filesLabel.VerticalAlignment = VerticalAlignment.Center;
        var charCountText = Ui.Secondary("", wrap: false);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(charCountText, "BootLogsCharCount");

        var previewBox = new TextBox
        {
            IsReadOnly = true,
            AcceptsReturn = true,
            FontFamily = new FontFamily("Cascadia Mono, Consolas"),
            FontSize = 12,
            TextWrapping = TextWrapping.NoWrap,
            Height = 200,
        };
        ScrollViewer.SetVerticalScrollBarVisibility(previewBox, ScrollBarVisibility.Auto);
        ScrollViewer.SetHorizontalScrollBarVisibility(previewBox, ScrollBarVisibility.Auto);
        Ui.AutomationName(previewBox, S.BootLogsSummaryHeader);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(previewBox, "BootLogsSummary");

        CheckBox? diagSafeBox = null;
        ComboBox? forceCombo = null;
        Button? clearLogsButton = null;
        List<ForceOption> forceOptions = [];

        void ShowNotice(InfoBarSeverity severity, string message)
        {
            dialogNotice.Severity = severity;
            dialogNotice.Message = message;
            dialogNotice.IsOpen = true;
        }

        async Task<BootLogReveal> EnsureRevealAsync(BootLogFile? focusFile)
        {
            if (cachedReveal is { IsTemporaryMirror: true } existing && Directory.Exists(existing.DirectoryPath))
            {
                string? selectPath = existing.SelectFilePath;
                if (focusFile is not null && existing.MirroredFiles.TryGetValue(focusFile.Name, out var mirrored))
                {
                    selectPath = mirrored;
                }
                return existing with { SelectFilePath = selectPath };
            }
            var reportSnapshot = currentReport;
            var reveal = await Task.Run(() => CardBootLogs.PrepareRevealDirectory(reportSnapshot, focusFile));
            if (reveal.IsTemporaryMirror) cachedReveal = reveal;
            return reveal;
        }

        async Task RevealInExplorerAsync(BootLogFile? focusFile)
        {
            try
            {
                var reveal = await EnsureRevealAsync(focusFile);
                if (reveal.DirectoryPath.Contains('"') || (reveal.SelectFilePath?.Contains('"') ?? false))
                {
                    ShowNotice(InfoBarSeverity.Error, S.BootLogsOpenFailed(reveal.DirectoryPath));
                    return;
                }
                var args = reveal.SelectFilePath is { Length: > 0 } selectPath
                    ? $"/select,\"{selectPath}\""
                    : $"\"{reveal.DirectoryPath}\"";
                Process.Start(new ProcessStartInfo("explorer.exe", args) { UseShellExecute = false });
                if (reveal.IsTemporaryMirror) ShowNotice(InfoBarSeverity.Informational, S.BootLogsMirroredNotice);
            }
            catch (Exception e)
            {
                App.Log("Revealing boot logs in Explorer failed", e);
                ShowNotice(InfoBarSeverity.Error, S.BootLogsOpenFailed(e.Message));
            }
        }

        async Task OpenFileAsync(BootLogFile file)
        {
            if (!file.Openable) return;
            try
            {
                string? openPath = null;
                if (!currentReport.IsDemo
                    && file.VolumeMountPoint is { Length: > 0 } mount
                    && !mount.StartsWith(@"\\?\", StringComparison.Ordinal)
                    && File.Exists(file.FullPath))
                {
                    openPath = file.FullPath;
                }
                else
                {
                    var reveal = await EnsureRevealAsync(file);
                    if (reveal.MirroredFiles.TryGetValue(file.Name, out var mirrored)) openPath = mirrored;
                    else openPath = reveal.SelectFilePath;
                }
                if (string.IsNullOrWhiteSpace(openPath) || !File.Exists(openPath))
                {
                    ShowNotice(InfoBarSeverity.Warning, S.BootLogsOpenFailed(file.Name));
                    return;
                }
                var storageFile = await global::Windows.Storage.StorageFile.GetFileFromPathAsync(openPath);
                var launched = await global::Windows.System.Launcher.LaunchFileAsync(storageFile);
                if (!launched && IsSafeTextExtension(openPath))
                {
                    Process.Start(new ProcessStartInfo(openPath) { UseShellExecute = true });
                }
            }
            catch (Exception e)
            {
                App.Log($"Opening boot log file {file.Name} failed", e);
                ShowNotice(InfoBarSeverity.Error, S.BootLogsOpenFailed(e.Message));
            }
        }

        async Task ExportZipAsync()
        {
            try
            {
                var picker = new FileSavePicker(Window.AppWindow.Id)
                {
                    SuggestedStartLocation = PickerLocationId.Downloads,
                    SuggestedFileName = string.Create(CultureInfo.InvariantCulture, $"gizlet-boot-logs-{DateTimeOffset.Now:yyyyMMdd-HHmmss}"),
                };
                picker.FileTypeChoices.Add(S.ZipArchiveFilter, new List<string> { ".zip" });
                var picked = await picker.PickSaveFileAsync();
                if (picked?.Path is not { Length: > 0 } path) return;
                var reportSnapshot = currentReport;
                await Task.Run(() => CardBootLogs.ExportZipBundle(reportSnapshot, path));
                ShowNotice(InfoBarSeverity.Success, S.ExportBundleDone(Path.GetFileName(path)));
            }
            catch (Exception e)
            {
                App.Log("Exporting boot log zip failed", e);
                ShowNotice(InfoBarSeverity.Error, S.ExportBundleFailed(e.Message));
            }
        }

        void CopySummary()
        {
            var data = new DataPackage();
            data.SetText(currentReport.Summary);
            Clipboard.SetContent(data);
            Clipboard.Flush();
            ShowNotice(InfoBarSeverity.Success, S.CopiedToClipboard);
        }

        void RenderReport()
        {
            updatingControls = true;
            try
            {
                stageBadgeHost.Content = BootLogStagePill(currentReport.Stage);
                stageHint.Text = S.BootLogStageHint(currentReport.Stage);
                previewBox.Text = currentReport.Summary;
                charCountText.Text = S.BootLogsCharCount(currentReport.Summary.Length, CardBootLogs.MaxSummaryLength);
                if (currentReport.Files.Count > 0)
                {
                    var totalBytes = currentReport.Files.Sum(f => f.Size);
                    filesLabel.Text = S.BootLogsFilesHeaderWithCount(currentReport.Files.Count, S.FileSize(totalBytes));
                }
                else
                {
                    filesLabel.Text = S.BootLogsFilesHeader;
                }

                fileListPanel.Children.Clear();
                if (currentReport.Files.Count == 0)
                {
                    var empty = Ui.Secondary(S.BootLogsNoFiles, "BodyTextBlockStyle");
                    empty.Margin = new Thickness(12, 10, 12, 10);
                    fileListPanel.Children.Add(empty);
                }
                else
                {
                    for (var i = 0; i < currentReport.Files.Count; i++)
                    {
                        if (i > 0) fileListPanel.Children.Add(BootLogDivider());
                        var file = currentReport.Files[i];
                        fileListPanel.Children.Add(BuildBootLogFileRow(file, () => _ = OpenFileAsync(file), () => _ = RevealInExplorerAsync(file)));
                    }
                }

                if (diagSafeBox is not null) diagSafeBox.IsChecked = currentReport.Overrides.DiagSafe;
                if (forceCombo is not null)
                {
                    var activeFlag = currentReport.Overrides.ForceDtb ?? "";
                    if (activeFlag.Length > 0 && !forceOptions.Any(o => string.Equals(o.Flag, activeFlag, StringComparison.OrdinalIgnoreCase)))
                    {
                        forceOptions.Add(new ForceOption(activeFlag, S.BootLogsForceOptionLabel(activeFlag)));
                        forceCombo.ItemsSource = null;
                        forceCombo.ItemsSource = forceOptions;
                    }
                    forceCombo.SelectedItem = forceOptions.FirstOrDefault(o => string.Equals(o.Flag, activeFlag, StringComparison.OrdinalIgnoreCase))
                        ?? forceOptions[0];
                }
            }
            finally
            {
                updatingControls = false;
            }
        }

        async Task ApplyDiagnosticChangeAsync(Func<Task> change, string? successMessage = null)
        {
            if (updatingControls) return;
            if (diagSafeBox is not null) diagSafeBox.IsEnabled = false;
            if (forceCombo is not null) forceCombo.IsEnabled = false;
            if (clearLogsButton is not null) clearLogsButton.IsEnabled = false;
            try
            {
                await change();
                diagnosticChanged = true;
                cachedReveal = null;
                currentReport = await source.InspectBootLogsAsync(disk, clientApp);
                RenderReport();
                if (successMessage is not null) ShowNotice(InfoBarSeverity.Success, successMessage);
            }
            catch (Exception e)
            {
                App.Log("Updating GIZLETBOOT diagnostic options failed", e);
                ShowNotice(InfoBarSeverity.Error, S.BootLogsWriteFailed(e.Message));
                try
                {
                    currentReport = await source.InspectBootLogsAsync(disk, clientApp);
                    RenderReport();
                }
                catch (Exception reloadEx)
                {
                    App.Log("Reloading boot logs after failed write", reloadEx);
                }
            }
            finally
            {
                if (diagSafeBox is not null) diagSafeBox.IsEnabled = true;
                if (forceCombo is not null) forceCombo.IsEnabled = true;
                if (clearLogsButton is not null) clearLogsButton.IsEnabled = true;
            }
        }

        // Title bar: "Boot Logs" + stage pill
        var titleGrid = new Grid { ColumnSpacing = 12 };
        titleGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        titleGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var titleText = Ui.Subtitle(S.BootLogsTitle);
        titleText.VerticalAlignment = VerticalAlignment.Center;
        titleGrid.Children.Add(titleText);
        Grid.SetColumn(stageBadgeHost, 1);
        titleGrid.Children.Add(stageBadgeHost);

        // Files header: title + Show in Explorer button
        var revealButton = Ui.Button(S.ShowInExplorer, () => _ = RevealInExplorerAsync(null), "\uE8B7");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(revealButton, "BootLogsReveal");
        var filesHeader = new Grid { ColumnSpacing = 12 };
        filesHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        filesHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        filesHeader.Children.Add(filesLabel);
        Grid.SetColumn(revealButton, 1);
        filesHeader.Children.Add(revealButton);

        var filesBox = Ui.Themed<Border>("Border", "Background=\"{ThemeResource SubtleFillColorTertiaryBrush}\" BorderBrush=\"{ThemeResource CardStrokeColorDefaultBrush}\"");
        filesBox.BorderThickness = new Thickness(1);
        filesBox.CornerRadius = new CornerRadius(6);
        filesBox.Child = fileListPanel;

        // Summary header: title + char count
        var summaryHeader = new Grid { ColumnSpacing = 12 };
        summaryHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        summaryHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var summaryLabel = Ui.Strong(S.BootLogsSummaryHeader);
        summaryLabel.VerticalAlignment = VerticalAlignment.Center;
        summaryHeader.Children.Add(summaryLabel);
        charCountText.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(charCountText, 1);
        summaryHeader.Children.Add(charCountText);

        // Primary actions: Export Bundle (.zip)… on left, Copy Summary on right
        var exportButton = Ui.Button(S.ExportBundleEllipsis, () => _ = ExportZipAsync(), "\uEDE1");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(exportButton, "BootLogsExport");
        var copyButton = Ui.Button(S.CopySummary, CopySummary, "\uE8C8", accent: true);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(copyButton, "BootLogsCopy");
        var actionRow = new Grid { ColumnSpacing = 12 };
        actionRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        actionRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        actionRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        actionRow.Children.Add(exportButton);
        Grid.SetColumn(copyButton, 2);
        actionRow.Children.Add(copyButton);

        var bodyStack = new StackPanel { Spacing = 12, MinWidth = 500 };
        bodyStack.Children.Add(stageHint);
        bodyStack.Children.Add(dialogNotice);
        bodyStack.Children.Add(Ui.Stack(6, filesHeader, filesBox));
        bodyStack.Children.Add(Ui.Stack(6, summaryHeader, previewBox));
        bodyStack.Children.Add(actionRow);

        // Diagnostic boot options (Gizlet cards ONLY; never shown for stock/other cards).
        if (currentReport.IsGizletCard)
        {
            diagSafeBox = new CheckBox { Content = S.BootLogsDiagSafe };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(diagSafeBox, "BootLogsDiagSafe");
            diagSafeBox.Checked += (_, _) => _ = ApplyDiagnosticChangeAsync(() => source.SetDiagSafeAsync(disk, true));
            diagSafeBox.Unchecked += (_, _) => _ = ApplyDiagnosticChangeAsync(() => source.SetDiagSafeAsync(disk, false));

            forceOptions = [new ForceOption("", S.BootLogsForceAuto)];
            foreach (var flag in CardBootLogs.KnownForceFlags)
            {
                forceOptions.Add(new ForceOption(flag, S.BootLogsForceOptionLabel(flag)));
            }
            forceCombo = new ComboBox
            {
                ItemsSource = forceOptions,
                DisplayMemberPath = "Label",
                MinWidth = 220,
            };
            Ui.AutomationName(forceCombo, S.BootLogsForceBoard);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(forceCombo, "BootLogsForceBoard");
            forceCombo.SelectionChanged += (_, _) =>
            {
                if (updatingControls || forceCombo.SelectedItem is not ForceOption chosen) return;
                var flag = chosen.Flag.Length > 0 ? chosen.Flag : null;
                _ = ApplyDiagnosticChangeAsync(() => source.SetForceFlagAsync(disk, flag));
            };

            clearLogsButton = Ui.Button(S.BootLogsClearOldLogs, () => _ = ApplyDiagnosticChangeAsync(() => source.ClearOldLogsAsync(disk), S.BootLogsCleared), "\uE74D");
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(clearLogsButton, "BootLogsClearLogs");

            var forceRow = new Grid { ColumnSpacing = 8 };
            forceRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            forceRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            forceRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var forceLabel = Ui.Text(S.BootLogsForceBoard, wrap: false);
            forceLabel.VerticalAlignment = VerticalAlignment.Center;
            forceRow.Children.Add(forceLabel);
            forceCombo.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(forceCombo, 1);
            forceRow.Children.Add(forceCombo);
            clearLogsButton.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(clearLogsButton, 2);
            forceRow.Children.Add(clearLogsButton);

            var expander = new Expander
            {
                Header = S.BootLogsDiagnosticOptions,
                IsExpanded = false,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Content = Ui.Stack(10, diagSafeBox, forceRow),
            };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(expander, "BootLogsDiagnostics");
            bodyStack.Children.Add(expander);
        }

        RenderReport();

        var scroller = new ScrollViewer
        {
            Content = bodyStack,
            MaxHeight = 520,
            HorizontalScrollMode = ScrollMode.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = titleGrid,
            Content = scroller,
            CloseButtonText = S.Close,
            DefaultButton = ContentDialogButton.Close,
        };
        dialog.Resources["ContentDialogMaxWidth"] = 720.0;
        await dialog.ShowAsync();
        if (diagnosticChanged) _ = ListAsync(force: true);
    }

    static Grid BuildBootLogFileRow(BootLogFile file, Action openClick, Action locateClick)
    {
        var row = new Grid { ColumnSpacing = 10, Padding = new Thickness(12, 8, 12, 8) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var nameText = new TextBlock
        {
            Text = file.Name,
            FontFamily = new FontFamily("Cascadia Mono, Consolas"),
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        var metaText = Ui.Secondary($"{S.FileSize(file.Size)} · {S.BootLogFileKindLabel(file.Kind)}", wrap: false);
        var left = Ui.Stack(2, nameText, metaText);
        left.VerticalAlignment = VerticalAlignment.Center;
        row.Children.Add(left);

        var actions = Ui.Row(6);
        actions.VerticalAlignment = VerticalAlignment.Center;
        if (file.Openable)
        {
            var openBtn = Ui.Button(S.Open, openClick);
            openBtn.Padding = new Thickness(10, 4, 10, 4);
            actions.Children.Add(openBtn);
        }
        var locateBtn = Ui.Button(S.LocateFile, locateClick);
        locateBtn.Padding = new Thickness(10, 4, 10, 4);
        actions.Children.Add(locateBtn);
        Grid.SetColumn(actions, 1);
        row.Children.Add(actions);
        return row;
    }

    static Border BootLogStagePill(BootLogStage stage)
    {
        var (fill, foreground) = stage switch
        {
            BootLogStage.LinuxBooted => ("SystemFillColorSuccessBackgroundBrush", "SystemFillColorSuccessBrush"),
            BootLogStage.UBootOnly => ("SystemFillColorCautionBackgroundBrush", "SystemFillColorCautionBrush"),
            BootLogStage.StockCard => ("SubtleFillColorSecondaryBrush", "AccentTextFillColorPrimaryBrush"),
            _ => ("SystemFillColorCriticalBackgroundBrush", "SystemFillColorCriticalBrush"),
        };
        var label = Ui.Themed<TextBlock>("TextBlock", $"Foreground=\"{{ThemeResource {foreground}}}\"");
        label.Text = CardBootLogs.StageCode(stage);
        label.FontFamily = new FontFamily("Cascadia Mono, Consolas");
        label.FontSize = 11.5;
        label.FontWeight = FontWeights.SemiBold;
        var pill = Ui.Themed<Border>("Border", $"Background=\"{{ThemeResource {fill}}}\"");
        pill.Child = label;
        pill.Padding = new Thickness(9, 2, 9, 3);
        pill.CornerRadius = new CornerRadius(10);
        pill.VerticalAlignment = VerticalAlignment.Center;
        return pill;
    }

    static bool IsSafeTextExtension(string path) => Path.GetExtension(path).ToUpperInvariant() switch
    {
        ".LOG" or ".TXT" or ".JSON" or ".INI" or ".CSV" or ".CONF" => true,
        _ => false,
    };

    static Border BootLogDivider()
    {
        var line = Ui.Themed<Border>("Border", "Background=\"{ThemeResource DividerStrokeColorDefaultBrush}\"");
        line.Height = 1;
        return line;
    }
}
