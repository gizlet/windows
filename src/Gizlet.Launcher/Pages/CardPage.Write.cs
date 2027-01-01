using Gizlet.Core;
using Gizlet.Core.Card;
using Gizlet.Core.Flash;
using Gizlet.Core.Store;
using Gizlet.Launcher.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;

namespace Gizlet.Launcher.Pages;

/// <summary>Writing: the steps shown while changes or an image go onto a card, and the result.</summary>
sealed partial class CardPage
{
    // Made new by each write (BeginSteps): an element has one parent, and nothing is carried over.
    StackPanel writingPanel = new() { Spacing = 16 };
    StackPanel stepList = new() { Spacing = 10 };
    ProgressBar stepBar = new() { Maximum = 100 };
    TextBlock stepDetail = Ui.Secondary("");
    TextBlock writingTitle = Ui.Strong("");
    List<string> steps = [];
    int stepAt;
    string doneTitle = "";
    string doneText = "";
    /// <summary>The card was written and checked but not ejected: why, shown in the done view.</summary>
    string? doneWarning;
    /// <summary>What the write did to each app, by ID, listed in the done view.</summary>
    List<(string Id, string Text)> doneApps = [];
    /// <summary>That card, kept open for Eject again while its helper can eject it.</summary>
    OpenCard? unejected;
    /// <summary>Services are being confirmed before a write.</summary>
    bool confirming;

    static string From => $"Gizlet Launcher for Windows {Services.Launcher.Version}";

    void BeginSteps(string title, List<string> names)
    {
        steps = names;
        stepAt = 0;
        writingPanel = new StackPanel { Spacing = 16 };
        stepList = new StackPanel { Spacing = 10 };
        stepBar = new ProgressBar { Maximum = 100, IsIndeterminate = true };
        stepDetail = Ui.Secondary("");
        writingTitle = Ui.Strong(title);
        var stop = Ui.Button(S.Stop, () =>
        {
            running?.Cancel();
            if (card is not null) _ = card.Client.AbortAsync();
        });
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(stop, "CardStop");
        writingPanel.Children.Add(Ui.Card(Ui.Stack(12, writingTitle, stepList, stepBar, stepDetail)));
        writingPanel.Children.Add(WithHint(stop, S.WritingHint));
        PaintSteps();
        status.IsOpen = false;
        view = View.Writing;
        Build();
    }

    /// <summary>A button with a note beside it that wraps.</summary>
    internal static Grid WithHint(FrameworkElement button, string hint)
    {
        var grid = new Grid { ColumnSpacing = 12 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        button.VerticalAlignment = VerticalAlignment.Center;
        grid.Children.Add(button);
        var text = Ui.Secondary(hint, "BodyTextBlockStyle");
        text.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);
        return grid;
    }

    void StepTo(int index)
    {
        stepAt = Math.Min(index, steps.Count);
        stepBar.IsIndeterminate = true;
        stepDetail.Text = "";
        PaintSteps();
    }

    void PaintSteps()
    {
        stepList.Children.Clear();
        for (var i = 0; i < steps.Count; i++)
        {
            FrameworkElement mark = i < stepAt
                ? Ui.Glyph("\uE73E", 16)
                : i == stepAt ? new ProgressRing { IsActive = true, Width = 16, Height = 16 } : Ui.Glyph("\uECCA", 16);
            var text = i == stepAt ? Ui.Strong(steps[i]) : i < stepAt ? Ui.Text(steps[i]) : Ui.Secondary(steps[i], "BodyTextBlockStyle");
            stepList.Children.Add(Ui.LeadingRow(10, mark, text));
        }
    }

    Progress<CardProgress> StepProgress(Action<CardProgress>? also = null) => new Progress<CardProgress>(p =>
    {
        also?.Invoke(p);
        if (p.Total > 0)
        {
            stepBar.IsIndeterminate = false;
            stepBar.Value = Math.Clamp((double)p.Done / p.Total * 100, 0, 100);
            stepDetail.Text = p.Name is { Length: > 0 } name && !name.Contains('/', StringComparison.Ordinal)
                ? $"{name} · {S.Size(p.Done)} / {S.Size(p.Total)}"
                : $"{S.Size(p.Done)} / {S.Size(p.Total)}";
        }
    });

    StackPanel BuildDone()
    {
        var finish = Ui.Button(S.Finish, FinishDone, accent: true);
        finish.IsEnabled = running is null;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(finish, "CardFinish");
        var icon = Ui.Glyph("\uE930", 40);
        icon.HorizontalAlignment = HorizontalAlignment.Center;
        var title = Ui.Text(doneTitle, "SubtitleTextBlockStyle");
        title.HorizontalAlignment = HorizontalAlignment.Center;
        title.TextAlignment = TextAlignment.Center;
        var text = Ui.Secondary(doneText, "BodyTextBlockStyle");
        text.HorizontalAlignment = HorizontalAlignment.Center;
        text.TextAlignment = TextAlignment.Center;
        var panel = Ui.Stack(12, icon, title, text);
        if (doneApps.Count > 0)
        {
            var apps = new StackPanel { Spacing = 6, HorizontalAlignment = HorizontalAlignment.Center };
            foreach (var (id, line) in doneApps)
            {
                var said = Ui.Text(line);
                // On the text, which UI Automation lists; a panel it may not.
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(said, $"CardDoneApp:{id}");
                apps.Children.Add(Ui.LeadingRow(8, Ui.Glyph("\uE73E", 14), said));
            }
            panel.Children.Add(apps);
        }
        panel.Padding = new Thickness(0, 24, 0, 24);
        var buttons = Ui.Row(8, finish);
        var done = Ui.Stack(16, Ui.Card(panel), buttons);
        // Written and checked, not ejected: said, with Eject again while the card is still open.
        if (doneWarning is not null)
        {
            var warning = new InfoBar { Severity = InfoBarSeverity.Warning, Message = doneWarning, IsOpen = true, IsClosable = false };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(warning, "CardDoneWarning");
            done.Children.Insert(1, warning);
        }
        if (unejected is not null)
        {
            var again = Ui.Button(S.EjectAgain, () => _ = EjectAgainAsync(), "\uF847");
            again.IsEnabled = running is null;
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(again, "CardEjectAgain");
            buttons.Children.Add(again);
        }
        return done;
    }

    /// <summary>The name of an app as the steps and the done view say it: as it was added here, or as the card or the Store names it.</summary>
    string AppName(AppChange change) => change.Install is { InInbox: false } install ? install.Name : NameOf(change.Id);

    string StepName(AppChange change) => change.Op switch
    {
        Pending.Uninstall => S.StepUninstallApp(AppName(change)),
        Pending.Update => S.StepUpdateApp(AppName(change), change.Version ?? ""),
        _ => S.StepInstallApp(AppName(change), change.Version ?? ""),
    };

    string AppLine(AppDone done) => done.Change.Install is null ? S.AppUninstalled(AppName(done.Change))
        : done.Replaced is not null ? S.AppUpdated(AppName(done.Change), done.Version ?? "")
        : S.AppInstalled(AppName(done.Change), done.Version ?? "");

    /// <summary>The steps <see cref="CardWrite.RunAsync"/> takes for <paramref name="edit"/>: the inbox, each app, and the plan without an older desktop's app changes.</summary>
    List<string> WriteSteps(CardEditor edit)
    {
        var names = new List<string>();
        if (edit.InboxChanged) names.Add(S.StepInbox);
        names.AddRange(edit.Apps.Select(StepName));
        if (edit.DropsWaiting) names.Add(S.StepPlan);
        return names;
    }

    /// <summary>Where <paramref name="step"/> is among <see cref="WriteSteps"/>.</summary>
    static int WriteStepAt(CardEditor edit, CardWriteStep step, int index)
    {
        var inbox = edit.InboxChanged ? 1 : 0;
        return step switch
        {
            CardWriteStep.Inbox => 0,
            CardWriteStep.App => inbox + index,
            _ => inbox + edit.Apps.Count,
        };
    }

    /// <summary>
    /// Why a write failed, for the page: with app changes made before the failure (or a stop among the apps),
    /// the step it stopped at, why, and the apps made, which stay made; otherwise <paramref name="otherwise"/>.
    /// </summary>
    /// <param name="listed">The card is still open, with what was not made pending on it again.</param>
    string WriteFailed(Exception e, CardWriteState state, bool listed, Func<string, string> otherwise)
    {
        var stopped = e as AppsStoppedException;
        var why = S.CardError(stopped?.InnerException ?? e);
        if (stopped is null && state.Made.Count == 0) return otherwise(why);
        var at = stopped is not null ? StepName(stopped.Failed) : steps.Count > 0 ? steps[Math.Clamp(stepAt, 0, steps.Count - 1)] : "";
        return S.AppsStopped(at, why, state.Made.Select(AppLine).ToList(), listed);
    }

    /// <summary>What the done view says is left for the handheld: the services and the system update in its inbox, or that the card is ready.</summary>
    static string HandheldText(IReadOnlyList<PlanChange> inbox) => inbox.Count == 0 ? S.CardReady
        : S.ChangesWill(inbox.Count(c => c.Op == PlanChange.Uninstall), inbox.Count(c => c.Op == PlanChange.Install), inbox.Any(c => c.Op == PlanChange.System));

    /// <summary>
    /// Writes the changes: a system update asked for this time first (the existing card update over the
    /// boot and system areas, from the image of the same release as the update files staged with it),
    /// then a full check of the data partition, the services and the plan into the inbox, each app
    /// uninstalled, installed or updated on the card one at a time, a check again with the filesystem
    /// marked valid, and the card ejected. A system update already on the card was written then and is
    /// only kept. A failed check writes nothing; an app that fails stops the rest, and those made stay.
    /// </summary>
    async Task WriteAsync()
    {
        if (card is not { } open || Editor is not { } edit) return;
        // Each reason the changes cannot be written now is said, not passed over.
        if (running is not null || confirming || open.Session.Busy)
        {
            Show(InfoBarSeverity.Informational, S.CardInUse);
            return;
        }
        if (!Manageable)
        {
            Show(InfoBarSeverity.Warning, !open.Disk.Boot.Manageable ? S.OldCard : openState?.State == CardOpenState.Interrupted ? S.Interrupted : openState?.State == CardOpenState.Errors ? S.FsErrors : S.WriteProtected);
            return;
        }
        if (edit.Blocked)
        {
            Show(InfoBarSeverity.Warning, S.PlanUnreadable);
            return;
        }
        if (edit.NeedsInboxUpgrade)
        {
            Show(InfoBarSeverity.Warning, S.CardInboxUpgradeRequired);
            return;
        }
        if (edit.Space() is { Fits: false } space)
        {
            Show(InfoBarSeverity.Warning, S.SpaceShort(space.Missing));
            return;
        }
        // Read again from their own files right before writing: an install whose package became a service
        // after it was added (and is not one on the card already) is confirmed now, or undone; and each goes
        // the way its own manifest says, an app onto the card, a service into the inbox.
        confirming = true;
        try
        {
            var installs = edit.Installs.Where(i => i.Path is not null).ToList();
            var read = await ConsentAsync(installs, i => i.Path!, Target, Unprivileged, i => edit.Undo(i.Id), CancellationToken.None,
                onCard: i => edit.Card.Packages.Any(p => p.Id == i.Id && p.IsService));
            foreach (var (source, package) in read)
            {
                if (source.Change.Kind != package.Kind && edit.InstallOf(source.Id) == source) edit.UpdateChange(source.Id, source.Change with { Kind = package.Kind });
            }
        }
        catch (Exception e)
        {
            App.Log("Reading the packages again before writing failed", e);
            Show(InfoBarSeverity.Error, S.ChangesNotWritten(S.Error(e)));
            Build();
            return;
        }
        finally
        {
            confirming = false;
        }
        if (card != open || Editor != edit || running is not null || open.Session.Busy || !edit.Changed || !edit.Space().Fits)
        {
            Build();
            return;
        }
        if (edit.NeedsInboxUpgrade)
        {
            Show(InfoBarSeverity.Warning, S.CardInboxUpgradeRequired);
            Build();
            return;
        }
        var (uninstall, install, update, system) = edit.Counts;
        CardImage? image = null;
        string? boardSelection = null;
        if (edit.System is { Directory: not null } requested)
        {
            var staged = Launcher.Flash.StagedSystemImage ?? Launcher.Flash.ActiveImage();
            var targetKey = staged?.Key ?? ImageKey();
            // The newest still coming is waited for; the image must be the release staged with it.
            if (Launcher.Flash.CardImages.Work(targetKey) is { } work)
            {
                Show(InfoBarSeverity.Informational, S.UpdateWaits(work));
                return;
            }
            var currentImage = targetKey is { } tk ? Launcher.Flash.CachedEntryFor(tk) : null;
            if (currentImage is not { } found || found.Image.Tag != requested.Tag)
            {
                Show(InfoBarSeverity.Warning, S.SystemImageChanged);
                return;
            }
            image = found.Image;
            boardSelection = Launcher.Flash.StagedSystemBoardSelection;
        }
        var apps = edit.Apps;
        var stage = edit.InboxChanged;
        var names = new List<string>();
        if (image is not null) names.Add(S.StepSystem);
        names.Add(S.StepCheck);
        names.AddRange(WriteSteps(edit));
        names.AddRange([S.StepCheckAgain, S.StepEject]);
        running = new CancellationTokenSource();
        var token = running.Token;
        Launcher.Flash.CardWriting = true;
        var state = new CardWriteState();
        CardWriteState? failed = null;
        var at = 0;
        try
        {
            BeginSteps(S.WritingCard(open.Disk.Name), names);
            App.Log($"Card: writing changes (uninstall {uninstall}, install {install}, update {update}, system {system}, image {image?.Tag ?? "kept"}, board {boardSelection ?? "default"}; {apps.Count} on the card, inbox {(stage ? "written" : "kept")}).");
            if (image is not null)
            {
                var restored = await open.Client.UpdateSystemAsync(image, StepProgress(), boardSelection, token);
                if (restored.Count > 0) App.Log($"Card: restored and verified {string.Join(", ", restored)} on GIZLETBOOT.");
                StepTo(++at);
            }
            token.ThrowIfCancellationRequested();
            var check = await open.Client.CheckAsync(token);
            if (!check.Ok) throw new CardToolException(CardToolException.FsErrors, string.Join("; ", check.Problems));
            StepTo(++at);
            // The services and the system for the handheld first, then the apps; an older desktop's app changes
            // leave the plan only once they are made.
            var handheld = edit.InboxChanges;
            var first = at;
            var made = await CardWrite.RunAsync(open.Client, edit, From, (step, i) => StepTo(first + WriteStepAt(edit, step, i)),
                StepProgress(), state, (installSource, _, ct) => RecoverCardReuseAsync(installSource, ct), token);
            foreach (var gc in made.Where(d => d.GcRuntimes is { Count: > 0 }))
            {
                App.Log($"Card: removed unused runtimes after uninstalling {gc.Change.Id}: {string.Join(", ", gc.GcRuntimes!)}");
            }
            at = first + WriteSteps(edit).Count;
            StepTo(at);
            // Said by name while the card's info is still here.
            doneApps = made.Select(d => (d.Change.Id, AppLine(d))).ToList();
            var closed = await open.Session.CloseAsync();
            if (!closed.Ok)
            {
                App.Log($"Card: the data partition did not check clean after writing: {string.Join("; ", closed.Problems)}");
                throw new CardToolException(CardToolException.FsErrors, string.Join("; ", closed.Problems));
            }
            StepTo(++at);
            // Written and checked: whatever the eject does now, the write ends as written.
            card = null;
            var ejected = await EjectAfterWriteAsync(open);
            App.Log($"Card: changes written ({handheld.Count} for the handheld, {made.Count} apps changed), checked{(ejected ? " and ejected" : ", not ejected")}.");
            doneTitle = S.ChangesWritten(open.Disk.Name);
            doneText = HandheldText(handheld);
            view = View.Done;
        }
        catch (Exception e)
        {
            // At whatever step: what was made stays made and is said; while the card is open, it is read again
            // with everything not made still pending (CardEditor.AfterFailedWrite).
            App.Log(e is AppsStoppedException stopped
                ? $"Writing the card's apps stopped at {stopped.Failed.Id}, after {stopped.Done.Count}"
                : $"Writing the card's changes failed, after {state.Made.Count} app changes{(state.InboxWritten ? " and the inbox" : "")}", e);
            doneApps = [];
            view = View.Manage;
            var alive = !open.Client.IsClosed;
            var why = e is AppsStoppedException { InnerException: { } inner } ? inner : e;
            Show(why is OperationCanceledException or CardToolException { Code: CardToolException.Interrupted } ? InfoBarSeverity.Warning : InfoBarSeverity.Error,
                WriteFailed(e, state, alive, S.ChangesNotWritten));
            if (alive) failed = state;
            else
            {
                card = null;
                CloseOpen(open);
            }
        }
        finally
        {
            Launcher.Flash.CardWriting = false;
            running.Dispose();
            running = null;
            if (view == View.Manage && card is not null) await ReloadAsync(failed is null ? null : (edit, failed));
            if (card is null && view == View.Manage) view = View.Pick;
            Build();
        }
    }

    /// <summary>
    /// Fallback when <c>gizlet-card</c> rejects an asset marked <c>reuse: true</c> with <c>reuse_invalid</c>:
    /// resolves any local fallback or cached <c>.gzla</c>, or downloads missing <c>.gzla</c> pack(s) from the
    /// Store into the content-addressed handheld cache, and returns an updated <see cref="InstallSource"/> with
    /// concrete <c>src</c> paths for a single retry.
    /// </summary>
    async Task<InstallSource?> RecoverCardReuseAsync(InstallSource install, CancellationToken token)
    {
        var storeAssetsByName = install.StoreAssets.ToDictionary(a => a.Name, StringComparer.Ordinal);
        var nextAssets = new List<InstallAsset>(install.Assets.Count);
        foreach (var asset in install.Assets)
        {
            if (!asset.Reuse)
            {
                nextAssets.Add(asset);
                continue;
            }
            var localFallback = install.LocalAssetFallbacks.FirstOrDefault(f =>
                string.Equals(f.Name, asset.Name, StringComparison.Ordinal)
                && f.Source is { Length: > 0 } src
                && File.Exists(src));
            if (localFallback is not null)
            {
                nextAssets.Add(asset with { Source = localFallback.Source, Inbox = null, Reuse = false });
                continue;
            }
            if (Launcher.Handhelds.Cache.FindAsset(asset.Sha256, asset.Size) is { } cachedPath)
            {
                nextAssets.Add(asset with { Source = cachedPath, Inbox = null, Reuse = false });
                continue;
            }
            if (!storeAssetsByName.TryGetValue(asset.Name, out var storeAsset) && install.Change.Repo is { Length: > 0 } repo)
            {
                var fresh = await Launcher.Store.HandheldInstallAsync(repo, Core.Store.ReleaseChannels.Parse(install.Change.Channel), token);
                foreach (var offered in fresh.Package?.Assets ?? []) storeAssetsByName[offered.Name] = offered;
                storeAssetsByName.TryGetValue(asset.Name, out storeAsset);
            }
            if (storeAsset is null || storeAsset.Url is null
                || storeAsset.Size != asset.Size
                || !string.Equals(storeAsset.Sha256, asset.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }
            App.Log($"Card: reuse_invalid for {install.Id} asset `{asset.Name}`; downloading .gzla for fresh install.");
            var folder = Path.Combine(Launcher.Layout.Downloads, "card");
            var downloaded = await Launcher.Store.DownloadAssetAsync(storeAsset, folder, cancellationToken: token);
            var storedPath = Launcher.Handhelds.Cache.AddAsset(downloaded, asset.Sha256, asset.Size);
            nextAssets.Add(asset with { Source = storedPath, Inbox = null, Reuse = false });
        }
        return install with { Assets = nextAssets };
    }

    /// <summary>
    /// After an update's confirmation, right before writing: why <paramref name="chosen"/>, the image it was
    /// confirmed with, is not written (the newest is still coming, or another is ready now); null when it is
    /// still the one.
    /// </summary>
    string? UpdateImageChange(OsImageKey key, CardImage chosen)
    {
        var work = Launcher.Flash.CardImages.Work(key);
        var now = key == ImageKey() ? Launcher.Flash.CachedImageFor(key)?.Tag : null;
        return CardImagePlan.AfterConfirmation(chosen.Tag, now, work) switch
        {
            CardImageChange.Coming => S.UpdateWaits(work!),
            CardImageChange.Changed => S.UpdateImageChanged(now),
            _ => null,
        };
    }

    /// <summary>
    /// An older system: updates it at once and puts the same release's Runtime and Launcher in the
    /// inbox, after which, its image having card-inbox, the card's apps can be changed in this same
    /// opening.
    /// </summary>
    async Task UpdateOldCardAsync()
    {
        if (card is not { } open) return;
        App.Log($"Card: Update system requested for the open disk {open.Disk.Disk.Number}.");
        if (SystemRefusal(opened: true, needsSystemFiles: false) is { } refusal)
        {
            Refuse(refusal, open.Disk);
            return;
        }
        var activeKey = ImageKey();
        var found = Launcher.Flash.ActiveImage()!.Value;
        var targetKey = activeKey ?? found.Key;
        // An image that takes app changes puts its release's Runtime and Launcher in the card's inbox: they are
        // downloaded first, and without them nothing is written.
        var takesInbox = await Task.Run(() =>
        {
            using var image = File.OpenRead(found.Image.Path);
            return BootInfo.ImageFeatures(image).Contains(BootInfo.CardInbox);
        });
        var systemDir = Launcher.Flash.Images.CachedSystem(found.Key.Board, found.Key.Channel, found.Image.Tag!);
        if (takesInbox && systemDir is null)
        {
            await Launcher.Flash.DownloadSystemAsync(found.Key);
            systemDir = Launcher.Flash.Images.CachedSystem(found.Key.Board, found.Key.Channel, found.Image.Tag!);
            if (systemDir is null)
            {
                Refuse(SystemUpdateRefusal.NoSystemFiles, open.Disk);
                return;
            }
        }
        var catalog = await ResolveCatalogForImageAsync(found.Image.Path, CancellationToken.None);
        if (card != open) return;
        var selection = catalog?.ResolveUpdateSelection(UpdateSelectedDtb);
        var confirmBody = S.UpdateCardBodyWithTarget(DescribeTargetImage(targetKey.Board, targetKey.Channel, found.Image.Tag!, catalog, selection));
        if (CardCurrentChannel(info?.Device) is { } fromCh && ReleaseChannels.Of(found.Image.Tag!) is var toCh && toCh != fromCh)
        {
            confirmBody += "\n\n" + S.UpdateChannelSwitchNote(fromCh, toCh);
        }
        if (open.Disk.Boot.Board is { } cardBoard && OsImages.IsMemoryVariantMismatch(cardBoard, targetKey.Board))
        {
            confirmBody += "\n\n" + S.MemoryVariantMismatchWarning(S.BoardModelName(cardBoard), S.BoardModelName(targetKey.Board));
        }
        if (!await Ui.ConfirmAsync(XamlRoot, S.UpdateCard, confirmBody, S.Update)) return;
        // Asked again: the card may have gone, a write started or a newer image come while the dialog was up.
        if (card != open) return;
        if (SystemRefusal(opened: true, needsSystemFiles: false) is { } late)
        {
            Refuse(late, open.Disk);
            return;
        }
        if (UpdateImageChange(targetKey, found.Image) is { } changed)
        {
            App.Log($"Card: the update of disk {open.Disk.Disk.Number} is not written: the image changed while it was confirmed.");
            Show(InfoBarSeverity.Warning, changed);
            return;
        }
        running = new CancellationTokenSource();
        var token = running.Token;
        Launcher.Flash.CardWriting = true;
        var state = new CardWriteState();
        CardEditor? fresh = null;
        var reload = false;
        try
        {
            BeginSteps(S.WritingCard(open.Disk.Name), [S.StepSystem, S.StepCheck, S.StepInbox, S.StepCheckAgain]);
            var restored = await open.Client.UpdateSystemAsync(found.Image, StepProgress(), selection, token);
            if (restored.Count > 0) App.Log($"Card: restored and verified {string.Join(", ", restored)} on GIZLETBOOT.");
            var features = await Task.Run(() =>
            {
                using var image = File.OpenRead(found.Image.Path);
                return BootInfo.ImageFeatures(image);
            }, CancellationToken.None);
            open.Disk = open.Disk with { Boot = open.Disk.Boot with { Features = features, Board = targetKey.Board } };
            StepTo(1);
            var rawFreshInfo = open.Disk.Boot.Manageable && systemDir is not null ? await open.Client.InfoAsync(CancellationToken.None) : null;
            var freshInfo = rawFreshInfo is not null && open.UserData is { } userData ? rawFreshInfo.WithUserData(userData) : rawFreshInfo;
            fresh = freshInfo is not null ? CardEditor.For(freshInfo, open.Disk.Boot.Features) : null;
            // A plan this version cannot read whole is left for the handheld.
            if (fresh is { Blocked: false })
            {
                var check = await open.Client.CheckAsync(CancellationToken.None);
                if (!check.Ok) throw new CardToolException(CardToolException.FsErrors, string.Join("; ", check.Problems));
                StepTo(2);
                fresh.SetSystem(new SystemSource(found.Image.Tag!, systemDir, OsImages.FolderBytes(systemDir!)));
                // App changes its plan held from an earlier write are made on the card now, as any write makes them.
                var written = WriteSteps(fresh);
                steps.RemoveAt(2);
                steps.InsertRange(2, written);
                PaintSteps();
                await CardWrite.RunAsync(open.Client, fresh, From, (step, i) => StepTo(2 + WriteStepAt(fresh, step, i)), StepProgress(), state, CancellationToken.None);
                StepTo(2 + written.Count);
                var closed = await open.Session.CloseAsync();
                if (!closed.Ok) throw new CardToolException(CardToolException.FsErrors, string.Join("; ", closed.Problems));
            }
            App.Log($"Card: system updated to {found.Key} {found.Image.Tag} (board={selection ?? "default"}).");
            await LoadAsync(open);
            Show(InfoBarSeverity.Success, S.CardUpdated);
        }
        catch (Exception e)
        {
            App.Log("Updating the card's system failed", e);
            var alive = !open.Client.IsClosed;
            Show(InfoBarSeverity.Error, WriteFailed(e, state, alive, S.CardUpdateFailed));
            if (alive) reload = true;
            else
            {
                card = null;
                CloseOpen(open);
            }
        }
        finally
        {
            Launcher.Flash.CardWriting = false;
            running.Dispose();
            running = null;
            view = card is null ? View.Pick : View.Manage;
            // Its system may be written by now: read again, with what the inbox did not get still pending.
            if (reload && card == open) await ReloadAsync(fresh is null ? null : (fresh, state));
            Build();
        }
    }

    /// <summary>
    /// "Update system…" on a card not opened yet: opened (one UAC), then updated with the chosen OS image
    /// track and Start board. Whatever keeps it from starting is said before Windows asks for permission when
    /// it can be told then: the newest image still being looked for or downloaded, or none here yet.
    /// </summary>
    async Task UpdateFromPickAsync(CardDisk disk)
    {
        App.Log($"Card: Update system requested for disk {disk.Disk.Number}.");
        if (Launcher.Flash.CardImages.Work(ImageKey()) is not null)
        {
            Refuse(SystemUpdateRefusal.ImageComing, disk);
            return;
        }
        if (Launcher.Flash.ActiveImage() is null)
        {
            Refuse(SystemUpdateRefusal.NoImage, disk);
            return;
        }
        // Keep the OS image and channel the user saw on the Pick view across the UAC open step.
        var cardKey = CardKey(disk);
        Launcher.Flash.BoardDefaults.OnUserSelectedBoard(cardKey);
        Launcher.Flash.BoardDefaults.OnUserSelectedChannel(cardKey);
        await OpenAsync(disk, applyDefaults: false, then: async () =>
        {
            // Opening said why when it failed.
            if (card is not { } open || Editor is not { } edit) return;
            if (!open.Disk.Boot.Manageable)
            {
                await UpdateOldCardAsync();
                return;
            }
            var refusal = SystemRefusal(opened: true, needsSystemFiles: true);
            if (refusal == SystemUpdateRefusal.NoSystemFiles && Launcher.Flash.ActiveImage() is { } missing)
            {
                await Launcher.Flash.DownloadSystemAsync(missing.Key);
                refusal = SystemRefusal(opened: true, needsSystemFiles: true);
            }
            if (refusal is not null)
            {
                Refuse(refusal.Value, open.Disk);
                return;
            }
            var activeKey = ImageKey();
            var found = Launcher.Flash.ActiveImage()!.Value;
            var targetKey = activeKey ?? found.Key;
            var dir = Launcher.Flash.Images.CachedSystem(found.Key.Board, found.Key.Channel, found.Image.Tag!)!;
            var catalog = await ResolveCatalogForImageAsync(found.Image.Path, CancellationToken.None);
            if (Editor != edit || card != open) return;
            var selection = catalog?.ResolveUpdateSelection(UpdateSelectedDtb);
            var confirmBody = S.UpdateCardBodyWithTarget(DescribeTargetImage(targetKey.Board, targetKey.Channel, found.Image.Tag!, catalog, selection));
            if (CardCurrentChannel(info?.Device) is { } fromCh && ReleaseChannels.Of(found.Image.Tag!) is var toCh && toCh != fromCh)
            {
                confirmBody += "\n\n" + S.UpdateChannelSwitchNote(fromCh, toCh);
            }
            if (open.Disk.Boot.Board is { } cardBoard && OsImages.IsMemoryVariantMismatch(cardBoard, targetKey.Board))
            {
                confirmBody += "\n\n" + S.MemoryVariantMismatchWarning(S.BoardModelName(cardBoard), S.BoardModelName(targetKey.Board));
            }
            if (!await Ui.ConfirmAsync(XamlRoot, S.UpdateCard, confirmBody, S.Update) || Editor != edit || card != open) return;
            // Right before writing: a newer image may have come, or started coming, while the dialog was up.
            if (UpdateImageChange(targetKey, found.Image) is { } changed)
            {
                App.Log($"Card: the update of disk {open.Disk.Disk.Number} is not written: the image changed while it was confirmed.");
                Show(InfoBarSeverity.Warning, changed);
                return;
            }
            Launcher.Flash.StagedSystemImage = (targetKey, found.Image);
            Launcher.Flash.StagedSystemBoardSelection = selection;
            edit.SetSystem(new SystemSource(found.Image.Tag!, dir, OsImages.FolderBytes(dir)));
            await WriteAsync();
        });
    }
}
