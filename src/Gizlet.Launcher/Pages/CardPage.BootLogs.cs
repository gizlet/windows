using System.Diagnostics;
using System.Globalization;
using Gizlet.Core.Card;
using Gizlet.Core.Flash;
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
/// copies redacted summaries, exports <c>.zip</c> bundles, and resets <c>GIZLETBOOT</c> clock overrides or clears old logs.
/// </summary>
sealed partial class CardPage
{
    bool bootLogsOpen;

    static string BootLogClientApp()
    {
        var os = Environment.OSVersion.Version.Build >= 22000 ? "Win11" : "Win10";
        return $"Gizlet Windows {Services.Launcher.Version} ({os} {Services.Launcher.Architecture})";
    }

    Task ShowBootLogsAsync(CardDisk disk) => ShowBootLogsCoreAsync(disk.Disk, writableCard: disk);

    Task ShowSkippedBootLogsAsync(SkippedCardDisk skippedDisk) => ShowBootLogsCoreAsync(skippedDisk.Disk, writableCard: null);

    async Task ShowBootLogsCoreAsync(DiskInfo disk, CardDisk? writableCard)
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
            await ShowBootLogsDialogAsync(disk, writableCard, report, clientApp);
        }
        finally
        {
            bootLogsOpen = false;
        }
    }

    async Task ShowBootLogsDialogAsync(DiskInfo disk, CardDisk? writableCard, BootLogReport initialReport, string clientApp)
    {
        var currentReport = initialReport;
        BootLogReveal? cachedReveal = null;
        var updatingControls = false;
        var diagnosticChanged = false;

        var stageBadgeHost = new ContentControl { VerticalAlignment = VerticalAlignment.Center, IsTabStop = false };
        var stageHint = Ui.Secondary("", "BodyTextBlockStyle");
        var dialogNotice = Ui.InfoBar();
        dialogNotice.Margin = new Thickness(0, 0, 0, 12);
        var fileListPanel = new StackPanel { Spacing = 0 };
        var filesLabel = Ui.Strong(S.BootLogsFilesHeader);
        filesLabel.VerticalAlignment = VerticalAlignment.Center;
        var charCountText = Ui.Secondary("", wrap: false);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(charCountText, "BootLogsCharCount");

        // Use a selectable TextBlock instead of a nested-scrolling TextBox so mouse-wheel scrolling
        // never gets trapped inside the preview while the dialog body scrolls as a single surface.
        var previewText = Ui.Themed<TextBlock>("TextBlock", "Foreground=\"{ThemeResource TextFillColorPrimaryBrush}\"");
        previewText.IsTextSelectionEnabled = true;
        previewText.FontFamily = new FontFamily("Cascadia Mono, Consolas");
        previewText.FontSize = 12;
        previewText.TextWrapping = TextWrapping.Wrap;
        Ui.AutomationName(previewText, S.BootLogsSummaryHeader);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(previewText, "BootLogsSummary");

        var previewBox = Ui.Themed<Border>("Border", "Background=\"{ThemeResource ControlFillColorDefaultBrush}\" BorderBrush=\"{ThemeResource CardStrokeColorDefaultBrush}\"");
        previewBox.BorderThickness = new Thickness(1);
        previewBox.CornerRadius = new CornerRadius(6);
        previewBox.Padding = new Thickness(10, 8, 10, 8);
        previewBox.MinHeight = 120;
        previewBox.Child = previewText;

        TextBlock? freqStatusText = null;
        Button? resetFreqButton = null;
        Button? clearLogsButton = null;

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
                    reveal.MirroredFiles.TryGetValue(file.Name, out openPath);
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
                var prefix = currentReport.IsGizletCard ? "gizlet-diagnostics" : "stock-card-dtb";
                var picker = new FileSavePicker(Window.AppWindow.Id)
                {
                    SuggestedStartLocation = PickerLocationId.Downloads,
                    SuggestedFileName = string.Create(CultureInfo.InvariantCulture, $"{prefix}-{DateTimeOffset.Now:yyyyMMdd-HHmmss}"),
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
                previewText.Text = currentReport.Summary;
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

                if (freqStatusText is not null)
                {
                    freqStatusText.Text = currentReport.Overrides.FreqSummary is { } summary
                        ? S.BootLogsFreqStatusCustom(summary)
                        : currentReport.Overrides.HasCustomFreq
                            ? S.BootLogsFreqStatusLegacy
                            : S.BootLogsFreqStatusDefault;
                }
                if (resetFreqButton is not null) resetFreqButton.IsEnabled = currentReport.Overrides.HasCustomFreq;
                if (clearLogsButton is not null) clearLogsButton.IsEnabled = currentReport.Files.Count > 0;
            }
            finally
            {
                updatingControls = false;
            }
        }

        async Task ApplyDiagnosticChangeAsync(Func<Task<string>> change)
        {
            if (updatingControls) return;
            if (resetFreqButton is not null) resetFreqButton.IsEnabled = false;
            if (clearLogsButton is not null) clearLogsButton.IsEnabled = false;
            try
            {
                var successMessage = await change();
                diagnosticChanged = true;
                cachedReveal = null;
                currentReport = await source.InspectBootLogsAsync(disk, clientApp);
                RenderReport();
                ShowNotice(InfoBarSeverity.Success, successMessage);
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
                if (resetFreqButton is not null) resetFreqButton.IsEnabled = currentReport.Overrides.HasCustomFreq;
                if (clearLogsButton is not null) clearLogsButton.IsEnabled = currentReport.Files.Count > 0;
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

        // Primary actions stay pinned below the scrollable body, right above Close.
        var exportButton = Ui.Button(S.ExportBundleEllipsis, () => _ = ExportZipAsync(), "\uEDE1");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(exportButton, "BootLogsExport");
        var copyButton = Ui.Button(S.CopySummary, CopySummary, "\uE8C8", accent: true);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(copyButton, "BootLogsCopy");
        var actionRow = new Grid { ColumnSpacing = 12 };
        actionRow.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        actionRow.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        actionRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        actionRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        actionRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        actionRow.Children.Add(exportButton);
        Grid.SetColumn(copyButton, 2);
        actionRow.Children.Add(copyButton);
        var actionRowStacked = false;
        actionRow.SizeChanged += (_, e) =>
        {
            var stacked = e.NewSize.Width > 0 && e.NewSize.Width < 430;
            if (stacked == actionRowStacked) return;
            actionRowStacked = stacked;
            actionRow.RowSpacing = stacked ? 8 : 0;
            Grid.SetRow(exportButton, 0);
            Grid.SetColumn(exportButton, 0);
            Grid.SetColumnSpan(exportButton, stacked ? 3 : 1);
            exportButton.HorizontalAlignment = stacked ? HorizontalAlignment.Stretch : HorizontalAlignment.Left;
            Grid.SetRow(copyButton, stacked ? 1 : 0);
            Grid.SetColumn(copyButton, stacked ? 0 : 2);
            Grid.SetColumnSpan(copyButton, stacked ? 3 : 1);
            copyButton.HorizontalAlignment = stacked ? HorizontalAlignment.Stretch : HorizontalAlignment.Right;
        };

        var bodyStack = new StackPanel { Spacing = 12, Padding = new Thickness(0, 0, 12, 0) };
        if (writableCard is null)
        {
            var readOnlyNotice = new InfoBar
            {
                Severity = InfoBarSeverity.Informational,
                Message = S.BootLogsReadOnlyNotice,
                IsOpen = true,
                IsClosable = false,
            };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(readOnlyNotice, "BootLogsReadOnlyNotice");
            bodyStack.Children.Add(readOnlyNotice);
        }
        bodyStack.Children.Add(stageHint);
        bodyStack.Children.Add(Ui.Stack(6, filesHeader, filesBox));

        // Diagnostic boot options (eligible Gizlet cards ONLY; never shown for stock/other cards or read-only skipped readers),
        // placed above the summary preview so they stay reachable without scrolling through full logs.
        if (currentReport.IsGizletCard && writableCard is not null)
        {
            freqStatusText = Ui.Secondary("", "BodyTextBlockStyle");

            resetFreqButton = Ui.Button(S.BootLogsResetFreq, () => _ = ApplyDiagnosticChangeAsync(async () =>
            {
                var removed = await source.ResetFreqConfigAsync(writableCard);
                return removed.Count > 0 ? S.BootLogsFreqResetDone : S.BootLogsFreqAlreadyDefault;
            }), "\uE777");
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(resetFreqButton, "BootLogsResetFreq");
            ToolTipService.SetToolTip(resetFreqButton, S.BootLogsResetFreqHelp);

            clearLogsButton = Ui.Button(S.BootLogsClearOldLogs, () => _ = ApplyDiagnosticChangeAsync(async () =>
            {
                await source.ClearOldLogsAsync(writableCard);
                return S.BootLogsCleared;
            }), "\uE74D");
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(clearLogsButton, "BootLogsClearLogs");

            var diagActions = Ui.Wrap(8, resetFreqButton, clearLogsButton);
            var diagContent = Ui.Stack(10, freqStatusText, diagActions);

            var expander = new Expander
            {
                Header = S.BootLogsDiagnosticOptions,
                IsExpanded = currentReport.Overrides.HasCustomFreq,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Content = diagContent,
            };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(expander, "BootLogsDiagnostics");
            bodyStack.Children.Add(expander);
        }

        bodyStack.Children.Add(Ui.Stack(6, summaryHeader, previewBox));

        RenderReport();

        var bodyScroll = new ScrollViewer
        {
            Content = bodyStack,
            HorizontalScrollMode = ScrollMode.Disabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollMode = ScrollMode.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(bodyScroll, "BootLogsScroll");

        var footerBorder = Ui.Themed<Border>("Border", "BorderBrush=\"{ThemeResource DividerStrokeColorDefaultBrush}\"");
        footerBorder.BorderThickness = new Thickness(0, 1, 0, 0);
        footerBorder.Padding = new Thickness(0, 12, 0, 0);
        footerBorder.Margin = new Thickness(0, 12, 0, 0);
        footerBorder.Child = actionRow;

        var dialogContent = new Grid { MinWidth = 360 };
        dialogContent.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        dialogContent.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        dialogContent.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        dialogContent.Children.Add(dialogNotice);
        Grid.SetRow(bodyScroll, 1);
        dialogContent.Children.Add(bodyScroll);
        Grid.SetRow(footerBorder, 2);
        dialogContent.Children.Add(footerBorder);

        var xamlRoot = XamlRoot;
        var dialog = new ContentDialog
        {
            XamlRoot = xamlRoot,
            RequestedTheme = ActualTheme,
            Title = titleGrid,
            Content = dialogContent,
            CloseButtonText = S.Close,
            DefaultButton = ContentDialogButton.Close,
        };
        dialog.Resources["ContentDialogMaxWidth"] = 720.0;
        void ApplyDialogSize()
        {
            var layout = CardBootLogs.ComputeDialogLayout(xamlRoot.Size.Height);
            dialog.Resources["ContentDialogMaxHeight"] = layout.DialogMaxHeight;
            dialogContent.MaxHeight = layout.ContentMaxHeight;
        }
        void OnXamlRootChanged(XamlRoot sender, XamlRootChangedEventArgs args) => ApplyDialogSize();
        ApplyDialogSize();
        xamlRoot.Changed += OnXamlRootChanged;
        try
        {
            await dialog.ShowAsync();
        }
        finally
        {
            xamlRoot.Changed -= OnXamlRootChanged;
        }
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
