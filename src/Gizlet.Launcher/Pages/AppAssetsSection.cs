using Gizlet.Core.Assets;
using Gizlet.Core.Library;
using Gizlet.Core.Packages;
using Gizlet.Core.Store;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;
using static Gizlet.Launcher.Pages.Looks;

namespace Gizlet.Launcher.Pages;

/// <summary>
/// Reusable Schema 5 "Assets &amp; Expansions" panel, modal dialog, and optional hosted DLC selector
/// shared by <see cref="StorePage"/>, <see cref="AppsPage"/>, <see cref="CardPage"/>, and
/// <see cref="HandheldPage"/>. All theme brushes flow through <see cref="Looks"/> / <see cref="Ui"/>.
/// </summary>
static class AppAssetsSection
{
    public static StackPanel BuildPanel(
        Services.Launcher launcher,
        InstalledApp app,
        WindowId windowId,
        XamlRoot xamlRoot,
        Action<InfoBarSeverity, string> notify,
        Action onChanged,
        bool inlineConfirm = false)
    {
        var list = new StackPanel { Spacing = 8 };
        var busySlots = new HashSet<string>(StringComparer.Ordinal);
        var pendingRemoveSlots = new HashSet<string>(StringComparer.Ordinal);
        var container = Ui.Stack(8, Ui.Subtitle(S.AssetsAndExpansions), list);

        void Render()
        {
            list.Children.Clear();
            var currentApp = launcher.Library.Find(app.Id) ?? app;
            var resolved = launcher.LocalAssets.ResolveSlots(currentApp);
            var running = launcher.Runner.IsRunning(currentApp.Id);

            foreach (var item in resolved)
            {
                var slot = item.Slot;
                var slotBusy = busySlots.Contains(slot.Name);
                var title = slot.TitleIn(S.Language);

                var (statusText, statusTone) = item.Status switch
                {
                    AssetSlotStatus.Hosted => (S.AssetStatusHosted, Tone.Success),
                    AssetSlotStatus.Manual => (S.AssetStatusManual, Tone.Accent),
                    AssetSlotStatus.Unpacked => (S.AssetStatusUnpacked, Tone.Accent),
                    AssetSlotStatus.Auto => (S.AssetStatusAuto, Tone.Success),
                    AssetSlotStatus.Offline => (S.AssetStatusOffline, Tone.Caution),
                    _ => (S.AssetStatusMissing, slot.Required ? Tone.Critical : Tone.Neutral),
                };

                var headerRow = Ui.InlineTitle(
                    Ui.Strong(title, wrap: false),
                    Pill(statusText, statusTone),
                    Pill(slot.Required ? S.AssetRequiredBadge : S.AssetOptionalBadge, Tone.Neutral));

                var detailParts = new List<string> { slot.Mount.Length > 0 ? slot.Mount : S.AssetMountRoot };
                if (slot.Download && slot.Size > 0) detailParts.Add(S.Size(slot.Size));
                if (item.Binding is { } b)
                {
                    var pathText = string.IsNullOrEmpty(b.ZipEntry) ? b.Path : $"{b.Path}!{b.ZipEntry}";
                    detailParts.Add(pathText);
                }
                var detailText = Ui.Secondary(string.Join(" · ", detailParts));
                detailText.TextWrapping = TextWrapping.Wrap;

                var actions = Ui.Wrap(8);
                var confirmingRemove = inlineConfirm
                    && !slotBusy
                    && !running
                    && slot.Download
                    && item.Status == AssetSlotStatus.Hosted
                    && !slot.Required
                    && pendingRemoveSlots.Contains(slot.Name);
                if (!confirmingRemove) pendingRemoveSlots.Remove(slot.Name);

                if (slotBusy)
                {
                    actions.Children.Add(new ProgressRing { IsActive = true, Width = 18, Height = 18 });
                }
                else if (confirmingRemove)
                {
                    var confirmBtn = Ui.Button(S.UninstallDlc, () =>
                    {
                        pendingRemoveSlots.Remove(slot.Name);
                        _ = RunSlotAsync(slot.Name, async () =>
                        {
                            await launcher.LocalAssets.RemoveDlcAsync(currentApp, slot.Name);
                        });
                    }, "\uE74D", accent: true);
                    AutomationProperties.SetAutomationId(confirmBtn, $"AssetConfirmRemoveDlc:{currentApp.Id}:{slot.Name}");
                    var cancelBtn = Ui.Button(S.Cancel, () =>
                    {
                        pendingRemoveSlots.Remove(slot.Name);
                        Render();
                    });
                    AutomationProperties.SetAutomationId(cancelBtn, $"AssetCancelRemoveDlc:{currentApp.Id}:{slot.Name}");
                    actions.Children.Add(confirmBtn);
                    actions.Children.Add(cancelBtn);
                }
                else
                {
                    if (slot.Download && item.Status != AssetSlotStatus.Hosted)
                    {
                        var dl = Ui.Button(S.DownloadDlc, () => _ = RunSlotAsync(slot.Name, async () =>
                        {
                            await launcher.LocalAssets.DownloadDlcAsync(currentApp, slot);
                            notify(InfoBarSeverity.Success, S.Installed(title));
                        }), "\uE896", accent: slot.Required);
                        dl.IsEnabled = !running && currentApp.Origin is not null;
                        AutomationProperties.SetAutomationId(dl, $"AssetDownload:{currentApp.Id}:{slot.Name}");
                        actions.Children.Add(dl);
                    }

                    if (slot.Download && item.Status == AssetSlotStatus.Hosted && !slot.Required)
                    {
                        var uninstallDlc = Ui.Button(S.UninstallDlc, () =>
                        {
                            if (inlineConfirm)
                            {
                                pendingRemoveSlots.Add(slot.Name);
                                Render();
                            }
                            else
                            {
                                _ = RemoveDlcAsync(currentApp, slot, title);
                            }
                        }, "\uE74D");
                        uninstallDlc.IsEnabled = !running;
                        AutomationProperties.SetAutomationId(uninstallDlc, $"AssetRemoveDlc:{currentApp.Id}:{slot.Name}");
                        actions.Children.Add(uninstallDlc);
                    }

                    if (slot.IsFile)
                    {
                        var pickFile = Ui.Button(S.PickFile, () => _ = PickFileAsync(currentApp, slot), "\uE8E5");
                        pickFile.IsEnabled = !running;
                        AutomationProperties.SetAutomationId(pickFile, $"AssetPickFile:{currentApp.Id}:{slot.Name}");
                        actions.Children.Add(pickFile);
                    }
                    else
                    {
                        var pickDir = Ui.Button(S.PickFolder, () => _ = PickFolderAsync(currentApp, slot), "\uE8DA");
                        pickDir.IsEnabled = !running;
                        AutomationProperties.SetAutomationId(pickDir, $"AssetPickFolder:{currentApp.Id}:{slot.Name}");
                        actions.Children.Add(pickDir);
                    }

                    var importBtn = Ui.Button(S.ImportArchive, () => _ = ImportArchiveAsync(currentApp, slot), "\uE8B7");
                    importBtn.IsEnabled = !running;
                    AutomationProperties.SetAutomationId(importBtn, $"AssetImport:{currentApp.Id}:{slot.Name}");
                    actions.Children.Add(importBtn);

                    if (item.Binding is not null)
                    {
                        var unbind = Ui.Button(S.UnbindAsset, () => RunSlotSync(slot.Name, () =>
                        {
                            launcher.LocalAssets.Unbind(currentApp, slot.Name);
                        }), "\uE711");
                        unbind.IsEnabled = !running;
                        AutomationProperties.SetAutomationId(unbind, $"AssetUnbind:{currentApp.Id}:{slot.Name}");
                        actions.Children.Add(unbind);
                    }
                }

                var cardBody = confirmingRemove
                    ? Ui.Stack(8, headerRow, detailText, Notice(S.ConfirmRemoveDlcBody, Tone.Caution, "\uE7BA"), actions)
                    : Ui.Stack(8, headerRow, detailText, actions);
                list.Children.Add(Ui.Card(cardBody, 12));
            }
        }

        void RunSlotSync(string slotName, Action work)
        {
            try
            {
                work();
                Render();
                onChanged();
            }
            catch (Exception e)
            {
                notify(InfoBarSeverity.Error, S.Error(e));
            }
        }

        async Task RunSlotAsync(string slotName, Func<Task> work)
        {
            if (!busySlots.Add(slotName)) return;
            Render();
            try
            {
                await work();
                onChanged();
            }
            catch (Exception e)
            {
                notify(InfoBarSeverity.Error, S.Error(e));
            }
            finally
            {
                busySlots.Remove(slotName);
                Render();
            }
        }

        async Task RemoveDlcAsync(InstalledApp currentApp, ManifestAsset slot, string title)
        {
            if (!await Ui.ConfirmAsync(xamlRoot, S.ConfirmRemoveDlcTitle(title), S.ConfirmRemoveDlcBody, S.UninstallDlc, destructive: true))
                return;
            await RunSlotAsync(slot.Name, async () =>
            {
                await launcher.LocalAssets.RemoveDlcAsync(currentApp, slot.Name);
            });
        }

        async Task PickFolderAsync(InstalledApp currentApp, ManifestAsset slot)
        {
            var picked = await new FolderPicker(windowId).PickSingleFolderAsync();
            if (picked?.Path is not { Length: > 0 } path) return;
            RunSlotSync(slot.Name, () => launcher.LocalAssets.BindManual(currentApp, slot, path));
        }

        async Task PickFileAsync(InstalledApp currentApp, ManifestAsset slot)
        {
            var picker = new FileOpenPicker(windowId);
            var addedExt = false;
            foreach (var rule in slot.Detect)
            {
                if (rule.Extensions is null) continue;
                foreach (var ext in rule.Extensions)
                {
                    if (!picker.FileTypeFilter.Contains(ext)) picker.FileTypeFilter.Add(ext);
                    addedExt = true;
                }
            }
            if (!picker.FileTypeFilter.Contains(".zip")) picker.FileTypeFilter.Add(".zip");
            if (!addedExt || !picker.FileTypeFilter.Contains("*")) picker.FileTypeFilter.Add("*");
            var file = await picker.PickSingleFileAsync();
            if (file?.Path is not { Length: > 0 } path) return;
            RunSlotSync(slot.Name, () => launcher.LocalAssets.BindManual(currentApp, slot, path));
        }

        async Task ImportArchiveAsync(InstalledApp currentApp, ManifestAsset slot)
        {
            var picker = new FileOpenPicker(windowId) { SuggestedStartLocation = PickerLocationId.Downloads };
            picker.FileTypeFilter.Add(".gzla");
            picker.FileTypeFilter.Add(".zip");
            if (slot.IsFile) picker.FileTypeFilter.Add("*");
            var file = await picker.PickSingleFileAsync();
            if (file?.Path is not { Length: > 0 } path) return;
            await RunSlotAsync(slot.Name, async () =>
            {
                await launcher.LocalAssets.ImportArchiveAsync(currentApp, slot, path);
            });
        }

        Render();
        return container;
    }

    public static async Task ShowDialogAsync(
        Services.Launcher launcher,
        InstalledApp app,
        WindowId windowId,
        XamlRoot xamlRoot)
    {
        var statusBar = Ui.InfoBar();
        var panel = BuildPanel(launcher, app, windowId, xamlRoot, (severity, message) =>
        {
            statusBar.Severity = severity;
            statusBar.Message = message;
            statusBar.IsOpen = true;
        }, onChanged: () => { }, inlineConfirm: true);

        var dialog = new ContentDialog
        {
            XamlRoot = xamlRoot,
            RequestedTheme = Ui.ThemeOf(xamlRoot),
            Title = $"{app.Manifest.NameIn(S.Language)} — {S.AssetsAndExpansions}",
            Content = Ui.Stack(12, statusBar, panel),
            CloseButtonText = S.Close,
            DefaultButton = ContentDialogButton.Close,
        };
        dialog.Resources["ContentDialogMaxWidth"] = 640.0;
        AutomationProperties.SetAutomationId(dialog, $"AppAssetsDialog:{app.Id}");
        await dialog.ShowAsync();
    }

    /// <summary>
    /// Prompts the user to select which hosted optional DLCs to include in a card write or LAN install.
    /// Never includes <c>download = false</c> local disk directories; returns null if the user cancels.
    /// </summary>
    public static async Task<HashSet<string>?> SelectOptionalDlcsAsync(
        XamlRoot xamlRoot,
        string appName,
        IReadOnlyList<StoreAsset> optionalHosted,
        bool hasLocalAssets,
        IReadOnlySet<string>? preselected = null)
    {
        if (optionalHosted.Count == 0) return [];
        var stack = Ui.Stack(10, Ui.Text(S.SelectOptionalDlcsBody));
        var boxes = new List<(string Name, CheckBox Box)>(optionalHosted.Count);
        foreach (var dlc in optionalHosted)
        {
            var label = dlc.Size > 0
                ? $"{dlc.TitleIn(S.Language)} ({S.Size(dlc.Size)})"
                : dlc.TitleIn(S.Language);
            var box = new CheckBox
            {
                Content = label,
                IsChecked = preselected?.Contains(dlc.Name) == true,
            };
            AutomationProperties.SetAutomationId(box, $"OptionalDlcCheck:{dlc.Name}");
            boxes.Add((dlc.Name, box));
            stack.Children.Add(box);
        }
        if (hasLocalAssets)
        {
            stack.Children.Add(Notice(S.LocalAssetsNotCopiedNote, Tone.Neutral, "\uE946"));
        }

        var dialog = new ContentDialog
        {
            XamlRoot = xamlRoot,
            RequestedTheme = Ui.ThemeOf(xamlRoot),
            Title = S.SelectOptionalDlcsTitle(appName),
            Content = stack,
            PrimaryButtonText = S.Continue,
            CloseButtonText = S.Cancel,
            DefaultButton = ContentDialogButton.Primary,
        };
        AutomationProperties.SetAutomationId(dialog, "OptionalDlcsDialog");
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return null;

        var selected = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (name, box) in boxes)
        {
            if (box.IsChecked == true) selected.Add(name);
        }
        return selected;
    }
}
