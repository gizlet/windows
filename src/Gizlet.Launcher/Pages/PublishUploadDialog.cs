using System.Text;
using Gizlet.Core.Publish;
using Gizlet.Core.Store;
using Gizlet.Launcher.Services;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;

using static Gizlet.Launcher.Pages.Looks;

namespace Gizlet.Launcher.Pages;

/// <summary>
/// One invocation, one repository, one account. Closing cancels folder work only. A running
/// transfer belongs to Publishing so the same dialog can be opened again from the list.
/// </summary>
sealed class PublishUploadDialog(Publishing publishing, RepoKey key, string name, WindowId windowId)
{
    readonly long session = publishing.Session;
    readonly ContentDialog dialog = new() { CloseButtonText = S.Cancel, PrimaryButtonText = S.UploadDev, IsPrimaryButtonEnabled = false };
    readonly StackPanel body = Ui.Stack(12);
    readonly TextBlock progressText = Ui.Strong("");
    readonly ProgressBar progress = new() { Maximum = 1 };
    readonly Dictionary<string, ProgressBar> platforms = new(StringComparer.Ordinal);
    CancellationTokenSource? scanning;
    UploadPreview? preview;
    PublishJob? watching;
    bool closed;

    bool Current => !closed && session == publishing.Session && publishing.HasProject(key);

    public async Task ShowAsync(FrameworkElement owner)
    {
        if (!Current) return;
        dialog.XamlRoot = owner.XamlRoot;
        dialog.RequestedTheme = owner.ActualTheme;
        dialog.Title = Ui.Stack(3, Ui.Subtitle(name), Ui.Secondary(key.ToString()));
        AutomationProperties.SetAutomationId(dialog, "PublishUploadDialog");
        dialog.Content = Ui.Scroll(body);
        dialog.Opened += (_, _) =>
        {
            if (publishing.Job is { Kind: PublishJobKind.Upload } job && job.Key == key) Watch(job);
            else _ = PrepareAsync(publishing.Folder(key));
        };
        dialog.PrimaryButtonClick += (sender, args) =>
        {
            args.Cancel = true;
            if (!Current || preview is not { Ready: true } ready || publishing.Busy) return;
            if (publishing.StartUpload(key, ready)) return;
            dialog.IsPrimaryButtonEnabled = false;
            body.Children.Clear();
            body.Children.Add(Notice(S.WrongProject));
            Source(publishing.Folder(key));
        };
        publishing.Changed += OnChanged;
        publishing.Progressed += OnProgressed;
        try
        {
            await dialog.ShowAsync();
        }
        finally
        {
            closed = true;
            scanning?.Cancel();
            publishing.Changed -= OnChanged;
            publishing.Progressed -= OnProgressed;
        }
    }

    void OnChanged(object? sender, EventArgs args)
    {
        if (!Current)
        {
            scanning?.Cancel();
            dialog.Hide();
            return;
        }
        if (publishing.Job is { Kind: PublishJobKind.Upload } job && job.Key == key)
        {
            Watch(job);
            return;
        }
        if (watching is null) return;
        watching = null;
        if (publishing.Notice is { Failed: true } notice && notice.Key == key)
        {
            body.Children.Clear();
            body.Children.Add(Notice(notice.Text, Tone.Critical, "\uE783"));
            Source(publishing.Folder(key));
        }
        else dialog.Hide();
    }

    async Task PickAsync()
    {
        var picked = await new FolderPicker(windowId).PickSingleFolderAsync();
        if (Current && picked?.Path is { Length: > 0 } path) await PrepareAsync(path);
    }

    void Source(string? folder)
    {
        if (folder is null)
        {
            var choose = Ui.Button(S.ChooseProjectFolder, () => _ = PickAsync(), "\uE8DA", accent: true);
            AutomationProperties.SetAutomationId(choose, "PublishChooseFolder");
            body.Children.Add(Ui.Text(S.ChooseFolderHelp));
            body.Children.Add(choose);
            return;
        }
        var path = Ui.Text(folder);
        path.TextWrapping = TextWrapping.Wrap;
        path.IsTextSelectionEnabled = true;
        var again = Ui.Button(S.Rescan, () => _ = PrepareAsync(folder), "\uE72C");
        AutomationProperties.SetAutomationId(again, "PublishRescan");
        var change = Ui.Button(S.ChangeFolder, () => _ = PickAsync(), "\uE8DA");
        AutomationProperties.SetAutomationId(change, "PublishChangeFolder");
        body.Children.Add(Ui.Stack(4, Ui.Secondary(S.ProjectFolderLabel), path));
        body.Children.Add(Ui.Row(8, again, change));
    }

    async Task PrepareAsync(string? folder)
    {
        if (!Current || publishing.Busy) return;
        scanning?.Cancel();
        using var cancel = new CancellationTokenSource();
        scanning = cancel;
        preview = null;
        dialog.IsPrimaryButtonEnabled = false;
        dialog.PrimaryButtonText = S.UploadDev;
        dialog.CloseButtonText = S.Cancel;
        body.Children.Clear();
        body.Children.Add(Ui.Row(10, new ProgressRing { Width = 20, Height = 20, IsActive = true }, Ui.Text(folder is null ? S.Loading : S.Scanning)));
        bool Active() => Current && !cancel.IsCancellationRequested && scanning == cancel;
        try
        {
            var state = await publishing.ReadStateAsync(key, refresh: publishing.ErrorFor(key) is not null || publishing.Details(key)?.CanManage == false);
            if (!Active()) return;
            if (state is not { CanManage: true } || publishing.ErrorFor(key) is not null)
            {
                body.Children.Clear();
                body.Children.Add(Notice(publishing.ErrorFor(key) ?? S.WrongProject));
                body.Children.Add(Ui.Button(S.Retry, () => _ = PrepareAsync(folder), "\uE72C"));
                return;
            }
            var result = folder is null ? null : await publishing.ScanAsync(key, state, folder, cancel.Token);
            if (!Active()) return;
            if (result is null)
            {
                body.Children.Clear();
                Source(folder);
                return;
            }
            RenderPreview(result);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        catch (Exception e) when (e is PublishException or IOException or UnauthorizedAccessException or InvalidDataException or DecoderFallbackException or ArgumentException)
        {
            if (!Active()) return;
            body.Children.Clear();
            Source(folder);
            body.Children.Add(Notice(e switch
            {
                DirectoryNotFoundException or FileNotFoundException => S.NoToml(folder ?? ""),
                PublishException { Code: PublishErrors.BadToml } invalid => S.BadToml(invalid.Detail),
                PublishException error => S.PublishError(error, host: publishing.Host),
                _ => S.FolderUnreadable(e.Message),
            }));
        }
        finally
        {
            if (scanning == cancel) scanning = null;
        }
    }

    void RenderPreview(UploadPreview result)
    {
        preview = result;
        body.Children.Clear();
        Source(result.Scan.Folder);
        body.Children.Add(Divider());
        ShowPreview(result);
        dialog.IsPrimaryButtonEnabled = result.Ready;
    }

    void ToggleAssetReuse(string assetName, bool reuse)
    {
        if (!Current || preview is not { } current || publishing.Busy) return;
        publishing.SetAssetReuse(key, assetName, reuse);
        RenderPreview(current with { Scan = current.Scan.WithAssetReuse(assetName, reuse) });
    }

    void ShowPreview(UploadPreview result)
    {
        var scan = result.Scan;
        if (result.WrongId || result.WrongRepo)
        {
            body.Children.Add(Notice(result.WrongId ? S.IdMismatch(scan.Toml.Id, name, result.Project.Id) : S.RepoMismatch(scan.Toml.Hosted!, key.ToString())));
            return;
        }
        if (result.Unchanged && result.Uploaded is { } last)
        {
            var failed = result.Project.Builds.Any(b => b.Status == HostedBuild.Failed
                && (last.Tag is { } tag ? b.Tag == tag : b.Channel == "dev" && b.Build == last.Build));
            body.Children.Add(failed ? Notice(S.SameAsFailedBuild(last.Build)) : Notice(S.SameAsBuild(last.Build), Tone.Neutral, "\uE73E"));
        }
        else if (result.Ready)
        {
            var version = Ui.Subtitle(result.EstimatedTag ?? S.AssignedOnUpload);
            version.IsTextSelectionEnabled = true;
            AutomationProperties.SetAutomationId(version, "PublishPreviewTag");
            body.Children.Add(Ui.Stack(2, Ui.Secondary(S.EstimatedTag), version, Ui.Secondary(S.StableUnchanged)));
            body.Children.Add(Ui.Strong(string.Join(", ", scan.Packages.Select(p => S.Platform(p.Platform)).Distinct())));
            body.Children.Add(Ui.Text(S.UploadWhat(scan.Packages.Count, scan.Files.Count, scan.ReusedFiles.Count, S.PublishSize(scan.Bytes))));
            var hostedAssets = scan.Assets.Where(a => a.Download).ToList();
            if (hostedAssets.Count > 0)
            {
                var reusedAssets = hostedAssets.Count(a => a.Reused);
                var localAssets = hostedAssets.Count - reusedAssets;
                body.Children.Add(Ui.Secondary(S.UploadAssetsSummary(localAssets, reusedAssets), "BodyTextBlockStyle"));
            }
        }
        else
        {
            if (scan.Toml.Packages.Count == 0) body.Children.Add(Notice(S.NoDeclaredPackages));
            if (scan.MissingPackages.Count > 0)
            {
                var missing = string.Join(", ", scan.MissingPackages.Select(p => S.Platform(p.Platform)).Distinct());
                var warning = Notice(S.MissingPackage(missing));
                AutomationProperties.SetAutomationId(warning, "PublishMissingPackage");
                body.Children.Add(warning);
            }
            if (scan.MissingAssets.Count > 0)
            {
                var missing = string.Join(", ", scan.MissingAssets.Select(a => a.File.Length > 0 ? a.File : a.Name));
                var warning = Notice(S.MissingAssetPack(missing));
                AutomationProperties.SetAutomationId(warning, "PublishMissingAsset");
                body.Children.Add(warning);
            }
            foreach (var file in scan.MissingFiles) body.Children.Add(Notice(S.MissingStoreFile(file)));
        }
        if (scan.Assets.Count > 0 || scan.MissingAssets.Count > 0)
        {
            var assetRows = Ui.Stack(8);
            foreach (var asset in scan.Assets)
            {
                var mountLabel = asset.Mount.Length > 0 ? asset.Mount : S.AssetMountRoot;
                if (!asset.Download)
                {
                    var localRow = Ui.Stack(2,
                        Ui.Strong($"{asset.Name} · {S.AssetLocalNotUploaded}"),
                        Ui.Secondary(mountLabel));
                    AutomationProperties.SetAutomationId(localRow, $"PublishAssetLocal:{asset.Name}");
                    assetRows.Children.Add(localRow);
                    continue;
                }
                var row = Ui.Stack(2,
                    Ui.Strong($"{asset.Name} · {(asset.Reused ? S.ReuseAsset : S.PublishSize(asset.LocalSize))}"),
                    Ui.Secondary($"{asset.File} ({mountLabel})"));
                if (asset.CanReuse && asset.HasLocal)
                {
                    var box = new CheckBox { IsChecked = asset.Reused, Content = S.ReuseAssetCheck };
                    AutomationProperties.SetAutomationId(box, $"PublishAssetReuse:{asset.Name}");
                    box.Click += (_, _) => ToggleAssetReuse(asset.Name, box.IsChecked == true);
                    row.Children.Add(box);
                }
                else if (asset.HasLocal && !asset.Reused)
                {
                    row.Children.Add(Ui.Text(Path.GetRelativePath(scan.Folder, asset.LocalPath!)));
                }
                assetRows.Children.Add(row);
            }
            foreach (var missing in scan.MissingAssets)
            {
                var fileName = missing.File.Length > 0 ? missing.File : missing.Name;
                assetRows.Children.Add(Ui.Text($"{fileName} · {S.PackageNotFound}"));
            }
            body.Children.Add(Ui.Stack(6, Ui.Strong(S.SharedAssetsLabel), assetRows));
        }
        var details = Ui.Stack(10);
        foreach (var p in scan.Packages)
        {
            var file = Path.GetRelativePath(scan.Folder, p.FullPath);
            details.Children.Add(Ui.Stack(1, Ui.Strong($"{S.Platform(p.Platform)} · {S.PublishSize(p.Size)}"), Ui.Secondary($"{p.Target} / {p.Tier}"), Ui.Text(file)));
        }
        foreach (var p in scan.MissingPackages) details.Children.Add(Ui.Text($"{p.Target} / {p.Tier} · {S.PackageNotFound}"));
        foreach (var file in scan.Files) details.Children.Add(Ui.Text($"{file.Path} · {S.PublishSize(file.Size)}"));
        foreach (var file in scan.ReusedFiles) details.Children.Add(Ui.Text($"{file} · {S.ReuseFile}"));
        if (details.Children.Count == 0) return;
        var files = new Expander { Header = S.TargetsAndFiles, Content = details, HorizontalAlignment = HorizontalAlignment.Stretch };
        AutomationProperties.SetAutomationId(files, "PublishFiles");
        body.Children.Add(files);
    }

    void Watch(PublishJob job)
    {
        watching = job;
        preview = null;
        dialog.PrimaryButtonText = "";
        dialog.IsPrimaryButtonEnabled = false;
        dialog.CloseButtonText = S.Close;
        body.Children.Clear();
        body.Children.Add(progressText);
        body.Children.Add(progress);
        platforms.Clear();
        if (job.Progress is { Stage: UploadStage.Uploading or UploadStage.Interrupted } transfer && transfer.Platforms.Count > 0)
        {
            var details = Ui.Stack(8);
            foreach (var platform in transfer.Platforms.Keys)
            {
                var bar = new ProgressBar { Maximum = 1 };
                platforms[platform] = bar;
                details.Children.Add(Ui.Stack(4, Ui.Secondary(S.Platform(platform)), bar));
            }
            body.Children.Add(new Expander { Header = S.PlatformProgress, Content = details, HorizontalAlignment = HorizontalAlignment.Stretch });
        }
        if (job.Progress?.Stage == UploadStage.Interrupted)
        {
            body.Children.Add(Notice(S.UploadInterrupted));
            body.Children.Add(Ui.Button(S.ContinueUpload, () => job.Uploader?.ResumeNow(), "\uE72C", accent: true));
        }
        if (!job.Checking) body.Children.Add(Ui.Button(S.StopUpload, () => { if (publishing.Job == job) job.Cancellation.Cancel(); }, "\uE711"));
        body.Children.Add(Ui.Secondary(S.KeepsUploading));
        OnProgressed(this, EventArgs.Empty);
    }

    void OnProgressed(object? sender, EventArgs args)
    {
        if (watching is not { } job || job != publishing.Job) return;
        var value = job.Progress;
        progressText.Text = value?.Stage switch
        {
            UploadStage.Patching when job.Build is { } n => S.PatchingBuild(n),
            UploadStage.Submitting when job.Build is { } n => S.SubmittingBuild(n),
            UploadStage.Checking => S.TrayChecking(name, job.Tag ?? ""),
            _ => S.UploadingBuild(job.Build, S.PublishSize(value?.Sent ?? 0), S.PublishSize(value?.Total ?? 0)),
        };
        progress.IsIndeterminate = value?.Stage is not (UploadStage.Uploading or UploadStage.Interrupted);
        progress.Value = value?.Fraction ?? 0;
        foreach (var (platform, bar) in platforms)
        {
            if (value?.Platforms.TryGetValue(platform, out var part) == true) bar.Value = UploadProgress.PlatformFraction(part);
        }
    }
}
