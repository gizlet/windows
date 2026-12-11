using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Gizlet.Core.Card;

namespace Gizlet.Core.Tests;

/// <summary>
/// Apps installed, updated and uninstalled on the card by this PC (gizlet-card's <c>install</c> and
/// <c>uninstall</c>), services and system updates still through the inbox, and the app changes an older
/// desktop left in the inbox made from there.
/// </summary>
public class DirectInstallTests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A card's boot features: Gizlet OS v0.5.0 and v0.5.1, and v0.5.2 and newer.</summary>
    static readonly IReadOnlySet<string> OlderSystem = new HashSet<string> { BootInfo.CardInbox };
    static readonly IReadOnlySet<string> NewerSystem = new HashSet<string> { BootInfo.CardInbox, BootInfo.CardInstall };

    /// <summary>A handheld package on this PC and the install change for it, as the Launcher builds it from its cache.</summary>
    static InstallSource Package(TempDirectory temp, string id, string version, string kind = "app", string? repo = "github.com/gizlet/x", long repositoryId = 7,
        bool favorite = false, string target = HandheldTarget.Gnu)
    {
        var path = new TestPackage { Id = id, Version = version, Kind = kind, Target = target, Tier = "lite", Entry = "bin/main" }.WriteTo(temp.Combine("packages"));
        var bytes = File.ReadAllBytes(path);
        var change = new PlanChange
        {
            Op = PlanChange.Install,
            File = PlanChange.PackageFile(id, version, HandheldTarget.Gnu, "lite"),
            Id = id,
            Version = version,
            Kind = kind,
            Size = bytes.Length,
            Sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes)),
            Repo = repo,
            RepositoryId = repo is null ? null : repositoryId,
            Channel = repo is null ? null : "stable",
            Favorite = favorite,
        };
        return new InstallSource(change, path, bytes.Length * 2, id);
    }

    static PlanChange InboxChange(string id, string version, long size, string kind = "app") => new()
    {
        Op = PlanChange.Install,
        File = PlanChange.PackageFile(id, version, HandheldTarget.Gnu, "lite"),
        Id = id,
        Version = version,
        Kind = kind,
        Size = size,
        Sha256 = new string('c', 64),
        Repo = "github.com/gizlet/" + id.Split('.')[^1],
        RepositoryId = 9,
        Channel = "stable",
    };

    [Fact]
    public async Task InstallsUpdatesAndUninstallsAnAppOnTheCard()
    {
        using var temp = new TempDirectory();
        using var fake = new FakeCard();
        var info = await fake.Client.InfoAsync(Ct);
        // The profile the handheld starts next: the first, without device/boot-profile.
        Assert.Equal("a1b2c3", info.BootProfile);
        var live = Package(temp, "io.gizlet.live", "0.9.1", favorite: true);
        var progress = new List<CardProgress>();
        var installed = await fake.Client.InstallAsync(InstallRequest.For(live), new SyncProgress(progress.Add), Ct);
        Assert.Equal(new CardInstall("io.gizlet.live", "0.9.1", 3, installed.Bytes, null, true), installed);
        Assert.NotEmpty(progress);
        Assert.Equal(["io.gizlet.live"], fake.Card.Stars["a1b2c3"]);
        info = await fake.Client.InfoAsync(Ct);
        var package = info.Packages.Single(p => p.Id == "io.gizlet.live");
        Assert.Equal("0.9.1", package.Version);
        Assert.Equal(installed.Bytes, package.Bytes);
        Assert.Equal(installed.Bytes, info.InstalledBytes("io.gizlet.live"));
        Assert.Equal("github.com/gizlet/x", info.Origins["io.gizlet.live"].Repo);

        // An update replaces it, from the same repository.
        var update = await fake.Client.InstallAsync(InstallRequest.For(Package(temp, "io.gizlet.live", "0.9.2")), cancellationToken: Ct);
        Assert.Equal("0.9.1", update.Replaced);
        Assert.False(update.Starred);
        // From another repository, or over an app installed from a file, it replaces it, and its origin the recorded one.
        await fake.Client.InstallAsync(InstallRequest.For(Package(temp, "io.gizlet.live", "0.9.3", repo: "github.com/other/live")), cancellationToken: Ct);
        Assert.Equal("github.com/other/live", (await fake.Client.InfoAsync(Ct)).Origins["io.gizlet.live"].Repo);
        await fake.Client.InstallAsync(InstallRequest.For(Package(temp, "io.gizlet.hello", "0.2.0")), cancellationToken: Ct);
        Assert.True((await fake.Client.InfoAsync(Ct)).Origins.ContainsKey("io.gizlet.hello"));
        // A local file over it is no such check: its origin goes.
        await fake.Client.InstallAsync(InstallRequest.For(Package(temp, "io.gizlet.hello", "0.2.0", repo: null)), cancellationToken: Ct);
        Assert.False((await fake.Client.InfoAsync(Ct)).Origins.ContainsKey("io.gizlet.hello"));

        // Uninstalled: the app and its origin go; not there is not an error.
        Assert.True((await fake.Client.UninstallAsync("io.gizlet.live", Ct)).Removed);
        info = await fake.Client.InfoAsync(Ct);
        Assert.DoesNotContain(info.Packages, p => p.Id == "io.gizlet.live");
        Assert.False(info.Origins.ContainsKey("io.gizlet.live"));
        Assert.False((await fake.Client.UninstallAsync("io.gizlet.live", Ct)).Removed);
    }

    [Fact]
    public async Task RefusesWhatTheHandheldWouldRefuse()
    {
        using var temp = new TempDirectory();
        using var fake = new FakeCard();
        async Task<string> Refused(InstallRequest request) => (await Assert.ThrowsAsync<CardToolException>(() => fake.Client.InstallAsync(request, cancellationToken: Ct))).Code;
        // A service goes through the inbox; an app over a service is not one.
        Assert.Equal(CardToolException.Unsupported, await Refused(InstallRequest.For(Package(temp, "io.gizlet.share", "1.0.0", "service"))));
        Assert.Equal(CardToolException.Invalid, await Refused(InstallRequest.For(Package(temp, "io.gizlet.tailscale", "0.3.0", repo: "github.com/gizlet/tailscale", repositoryId: 13))));
        Assert.Equal(CardToolException.Target, await Refused(InstallRequest.For(Package(temp, "io.gizlet.pc", "1.0.0", target: "x86_64-pc-windows-msvc"))));
        var changed = InstallRequest.For(Package(temp, "io.gizlet.live", "0.9.1"));
        Assert.Equal(CardToolException.Checksum, await Refused(changed with { Sha256 = new string('0', 64) }));
        Assert.Equal(CardToolException.Checksum, await Refused(changed with { Size = changed.Size + 1 }));
        Assert.Equal(CardToolException.NotFound, await Refused(changed with { Source = null, Inbox = "io.gizlet.live-0.9.1-aarch64-unknown-linux-gnu-lite.gzl" }));
        fake.Card.Capacity = fake.Card.Baseline + 100;
        var space = await Assert.ThrowsAsync<CardToolException>(() => fake.Client.InstallAsync(changed, cancellationToken: Ct));
        Assert.Equal(CardToolException.NoSpace, space.Code);
        Assert.NotNull(space.Needed);
        // A read-only card takes none of it.
        fake.Card.Writable = false;
        Assert.Equal(CardToolException.Forbidden, (await Assert.ThrowsAsync<CardToolException>(() => fake.Client.UninstallAsync("io.gizlet.hello", Ct))).Code);
        Assert.Contains(fake.Card.Packages, p => Nodes.Text(p.Manifest["id"]) == "io.gizlet.hello");
    }

    [Fact]
    public async Task AppsAreMadeOnTheCardAndServicesGoThroughTheInbox()
    {
        using var temp = new TempDirectory();
        using var fake = new FakeCard();
        var editor = new CardEditor(await fake.Client.InfoAsync(Ct));
        editor.Install(Package(temp, "io.gizlet.live", "0.9.1", favorite: true));
        editor.Uninstall("io.gizlet.hello");
        editor.Install(Package(temp, "io.gizlet.overeaten", "1.5.0", repo: "github.com/gizlet/overeaten", repositoryId: 11));
        editor.Install(Package(temp, "io.gizlet.share", "1.0.3", "service", favorite: true));
        editor.Uninstall("io.gizlet.tailscale");
        Assert.Equal(new ChangeSummary(2, 2, 1, false, 0, 0, 0), editor.Summary);
        // The handheld's: the service uninstall, then its install.
        var plan = editor.Plan("test", DateTimeOffset.UtcNow)!;
        Assert.Equal(["io.gizlet.tailscale", "io.gizlet.share"], plan.Changes.Select(c => c.Id));
        Assert.Equal(["io.gizlet.share-1.0.3-aarch64-unknown-linux-gnu-lite.gzl"], editor.Stage(plan).Files.Select(f => f.Name));
        // This PC's: every uninstall, then the installs and updates, in the order they were added.
        Assert.Equal([(Pending.Uninstall, "io.gizlet.hello"), (Pending.Install, "io.gizlet.live"), (Pending.Update, "io.gizlet.overeaten")], editor.Apps.Select(a => (a.Op, a.Id)));
        Assert.True(editor.InboxChanged);
        Assert.True(editor.Space().Fits);

        await fake.Client.StageAsync(editor.Stage(plan), cancellationToken: Ct);
        var starting = new List<string>();
        var done = await AppChanges.MakeAsync(fake.Client, editor.Apps, (_, change) => starting.Add(change.Id), cancellationToken: Ct);
        Assert.Equal(["io.gizlet.hello", "io.gizlet.live", "io.gizlet.overeaten"], starting);
        Assert.Equal([null, null, "1.4.2"], done.Select(d => d.Replaced));
        Assert.Equal([null, "0.9.1", "1.5.0"], done.Select(d => d.Version));
        Assert.Equal(["io.gizlet.live"], fake.Card.Stars["a1b2c3"]);
        Assert.Equal(["io.gizlet.share-1.0.3-aarch64-unknown-linux-gnu-lite.gzl"], fake.Card.Inbox.Keys);
        Assert.Equal(2, fake.Card.PlanRead!.Changes.Count);
        Assert.Equal(["info", "stage", "uninstall", "install", "install"], Ops(fake.Card));

        // Read again: the apps are installed at once; only the service changes wait on the card.
        var after = new CardEditor(await fake.Client.InfoAsync(Ct));
        Assert.True(after.IsInstalled("io.gizlet.live"));
        Assert.False(after.IsInstalled("io.gizlet.hello"));
        Assert.Equal("1.5.0", after.Card.Packages.Single(p => p.Id == "io.gizlet.overeaten").Version);
        Assert.False(after.Changed);
        Assert.Equal(new ChangeSummary(0, 0, 0, false, 2, 0, 0), after.Summary);
    }

    static List<string> Ops(MemoryCard card)
    {
        lock (card.Operations) return [.. card.Operations];
    }

    /// <summary>An app install an older desktop put in the inbox, with its package there.</summary>
    static PlanChange OlderInstall(MemoryCard card, string id, string name, string version, long size)
    {
        var change = InboxChange(id, version, size);
        card.Inbox[change.File!] = change.Size;
        card.InboxSha[change.File!] = change.Sha256!;
        card.InboxManifests[change.File!] = MemoryCard.Json($$"""{"schema":2,"kind":"app","id":"{{id}}","name":"{{name}}","version":"{{version}}"}""");
        return change;
    }

    /// <summary>
    /// A card an older desktop wrote: hello to uninstall, Live (starred) and, with <paramref name="bud"/>, Bud
    /// Office to install, and File Share, a service, to install; every package in its inbox.
    /// </summary>
    static MemoryCard OlderPlan(bool bud = false, bool hello = true)
    {
        var card = FakeCard.Sample();
        var live = OlderInstall(card, "io.gizlet.live", "Gizlet Live", "0.9.1", 41_000_000);
        var share = InboxChange("io.gizlet.share", "1.0.3", 13_000_000, "service");
        card.Inbox[share.File!] = share.Size;
        card.InboxSha[share.File!] = share.Sha256!;
        List<PlanChange> changes = hello ? [new PlanChange { Op = PlanChange.Uninstall, Id = "io.gizlet.hello", Kind = "app" }] : [];
        changes.Add(live with { Favorite = true });
        if (bud) changes.Add(OlderInstall(card, "io.gizlet.bud-office", "Bud Office", "1.2.0", 38_000_000));
        changes.Add(share);
        card.Plan = new InboxPlan { Id = "20261205T081500Z-9c4e", From = "Gizlet Launcher for Windows 0.2.3", Changes = changes }.ToJson();
        return card;
    }

    static string LiveFile => PlanChange.PackageFile("io.gizlet.live", "0.9.1", HandheldTarget.Gnu, "lite");
    static string BudFile => PlanChange.PackageFile("io.gizlet.bud-office", "1.2.0", HandheldTarget.Gnu, "lite");
    static string ShareFile => PlanChange.PackageFile("io.gizlet.share", "1.0.3", HandheldTarget.Gnu, "lite");

    [Fact]
    public async Task AppChangesAnOlderDesktopLeftInTheInboxAreMadeFromThere()
    {
        using var fake = new FakeCard(OlderPlan());
        var editor = new CardEditor(await fake.Client.InfoAsync(Ct));
        // Not "on the card" any more: the app changes wait for this PC to make them, the service for the handheld.
        Assert.True(editor.Waiting("io.gizlet.live"));
        Assert.True(editor.Waiting("io.gizlet.hello"));
        Assert.False(editor.OnCard("io.gizlet.live"));
        Assert.True(editor.OnCard("io.gizlet.share"));
        Assert.Equal(new ChangeSummary(0, 0, 0, false, 1, 0, 2), editor.Summary);
        Assert.True(editor.Summary.OnlyWaiting);
        // So writing is offered with nothing else changed. The plan the write keeps while it runs is the card's,
        // so it begins with the apps; once they are made, the plan keeps the service only.
        Assert.True(editor.Changed);
        Assert.False(editor.InboxChanged);
        Assert.True(editor.DropsWaiting);
        Assert.Equal(["io.gizlet.hello", "io.gizlet.live", "io.gizlet.share"], editor.WritingChanges.Select(c => c.Id));
        var plan = editor.Plan("test", DateTimeOffset.UtcNow)!;
        Assert.Equal(["io.gizlet.share"], plan.Changes.Select(c => c.Id));
        Assert.Equal([ShareFile], editor.Stage(plan).Files.Select(f => f.Name));
        Assert.All(editor.Stage(editor.WritingPlan("test", DateTimeOffset.UtcNow)).Files, f => Assert.True(f.Kept));
        var request = InstallRequest.For(editor.Apps[1].Install!);
        Assert.Null(request.Source);
        Assert.Equal(LiveFile, request.Inbox);
        Assert.True(request.Favorite);
        Assert.Equal(new InstallOrigin("github.com/gizlet/live", 9, "stable"), request.Origin);
        var json = request.ToJson();
        Assert.False(json.ContainsKey("src"));
        Assert.Equal(["app", "inbox", "size", "sha256", "origin", "favorite"], json.Select(p => p.Key));

        // While each app is made, the plan still holds it.
        var steps = new List<(CardWriteStep, int, int)>();
        var done = await CardWrite.RunAsync(fake.Client, editor, "test", (step, i) => steps.Add((step, i, fake.Card.PlanRead?.Changes.Count ?? 0)), cancellationToken: Ct);
        Assert.Equal([(CardWriteStep.App, 0, 3), (CardWriteStep.App, 1, 3), (CardWriteStep.Plan, 0, 3)], steps);
        Assert.Equal(2, done.Count);
        // Installed from the inbox, starred; then the plan keeps the service, and the app's package goes.
        var info = await fake.Client.InfoAsync(Ct);
        Assert.Equal("Gizlet Live", info.Packages.Single(p => p.Id == "io.gizlet.live").Name);
        Assert.DoesNotContain(info.Packages, p => p.Id == "io.gizlet.hello");
        Assert.Equal(["io.gizlet.live"], fake.Card.Stars["a1b2c3"]);
        Assert.Equal(["io.gizlet.share"], info.Plan!.Changes.Select(c => c.Id));
        Assert.Equal([ShareFile], fake.Card.Inbox.Keys);
        var after = new CardEditor(info);
        Assert.False(after.Changed);
        Assert.Equal(new ChangeSummary(0, 0, 0, false, 1, 0, 0), after.Summary);
    }

    [Fact]
    public async Task AWriteStoppedAfterTheFirstOfTwoOlderInstallsLeavesTheSecondInThePlan()
    {
        var card = OlderPlan(bud: true);
        using var fake = new FakeCard(card);
        var editor = new CardEditor(await fake.Client.InfoAsync(Ct));
        Assert.Equal([(Pending.Uninstall, "io.gizlet.hello"), (Pending.Install, "io.gizlet.live"), (Pending.Install, "io.gizlet.bud-office")], editor.Apps.Select(a => (a.Op, a.Id)));
        // Stopped as Bud Office begins: hello and Live are made.
        using var stop = new CancellationTokenSource();
        var state = new CardWriteState();
        var stopped = await Assert.ThrowsAsync<AppsStoppedException>(() => CardWrite.RunAsync(fake.Client, editor, "test", (step, i) =>
        {
            if (step == CardWriteStep.App && i == 2) stop.Cancel();
        }, state: state, cancellationToken: stop.Token));
        Assert.Equal(["io.gizlet.hello", "io.gizlet.live"], stopped.Done.Select(d => d.Change.Id));
        Assert.Equal(stopped.Done, state.Made);
        Assert.True(state.InboxWritten);
        Assert.Equal("io.gizlet.bud-office", stopped.Failed.Id);
        // The plan keeps only what was not made: Bud Office, beside the service; Live's package goes, Bud Office's stays.
        var plan = card.PlanRead!;
        Assert.Equal([(PlanChange.Install, "io.gizlet.bud-office"), (PlanChange.Install, "io.gizlet.share")], plan.Changes.Select(c => (c.Op, c.Id)));
        Assert.Equal(new HashSet<string> { BudFile, ShareFile }, card.Inbox.Keys.ToHashSet());
        var info = await fake.Client.InfoAsync(Ct);
        Assert.Contains(info.Packages, p => p.Id == "io.gizlet.live");
        Assert.DoesNotContain(info.Packages, p => p.Id is "io.gizlet.hello" or "io.gizlet.bud-office");

        // Read again as the page reads it: Bud Office still waits, and the next write makes it from the inbox.
        var again = CardEditor.AfterFailedWrite(editor, info, OlderSystem, state);
        Assert.Equal(stopped.NotMade.Select(c => (c.Op, c.Id)), again.Apps.Select(a => (a.Op, a.Id)));
        Assert.True(again.Waiting("io.gizlet.bud-office"));
        Assert.Equal(new ChangeSummary(0, 0, 0, false, 1, 0, 1), again.Summary);
        Assert.Equal(["io.gizlet.bud-office"], again.Apps.Select(a => a.Id));
        Assert.Single(await CardWrite.RunAsync(fake.Client, again, "test", cancellationToken: Ct));
        Assert.Equal(["io.gizlet.share"], card.PlanRead!.Changes.Select(c => c.Id));
        Assert.Contains((await fake.Client.InfoAsync(Ct)).Packages, p => p.Id == "io.gizlet.bud-office");
    }

    [Fact]
    public async Task AnOlderInstallThatFailsStaysInThePlan()
    {
        var card = OlderPlan(bud: true);
        card.InstallFails["io.gizlet.bud-office"] = CardToolException.Tier;
        using var fake = new FakeCard(card);
        var editor = new CardEditor(await fake.Client.InfoAsync(Ct));
        var stopped = await Assert.ThrowsAsync<AppsStoppedException>(() => CardWrite.RunAsync(fake.Client, editor, "test", cancellationToken: Ct));
        Assert.Equal(CardToolException.Tier, Assert.IsType<CardToolException>(stopped.InnerException).Code);
        Assert.Equal(["io.gizlet.bud-office", "io.gizlet.share"], card.PlanRead!.Changes.Select(c => c.Id));
        // Stopped before any older change was made: the plan is not written again.
        var none = OlderPlan(bud: true, hello: false);
        none.InstallFails["io.gizlet.live"] = CardToolException.Io;
        using var other = new FakeCard(none);
        var held = (await other.Client.InfoAsync(Ct)).Plan!.Id;
        var otherEditor = new CardEditor(await other.Client.InfoAsync(Ct));
        await Assert.ThrowsAsync<AppsStoppedException>(() => CardWrite.RunAsync(other.Client, otherEditor, "test", cancellationToken: Ct));
        Assert.Equal(held, none.PlanRead!.Id);
    }

    [Fact]
    public async Task UndoingAnAppChangeLeftInTheInboxTakesItOff()
    {
        using var fake = new FakeCard(OlderPlan());
        var editor = new CardEditor(await fake.Client.InfoAsync(Ct));
        editor.Undo("io.gizlet.live");
        editor.Undo("io.gizlet.hello");
        Assert.Equal(new ChangeSummary(0, 0, 0, false, 1, 2, 0), editor.Summary);
        Assert.False(editor.Summary.OnlyWaiting);
        Assert.True(editor.Changed);
        Assert.Empty(editor.Apps);
        await fake.Client.StageAsync(editor.Stage(editor.Plan("test", DateTimeOffset.UtcNow)), cancellationToken: Ct);
        Assert.Equal(["io.gizlet.share-1.0.3-aarch64-unknown-linux-gnu-lite.gzl"], fake.Card.Inbox.Keys);
        Assert.Contains(fake.Card.Packages, p => Nodes.Text(p.Manifest["id"]) == "io.gizlet.hello");
    }

    [Fact]
    public async Task AFirstStageThatFailsAfterChangingTheInboxKeepsEveryChange()
    {
        using var temp = new TempDirectory();
        var card = OlderPlan();
        card.StageFailsAt = 1;
        using var fake = new FakeCard(card);
        var editor = CardEditor.For(await fake.Client.InfoAsync(Ct), NewerSystem);
        // Chosen here: Overeaten updated and Emulation Center uninstalled on the card, a service from this PC, and
        // the older desktop's uninstall of hello taken off; its install of Live is made with them.
        editor.Install(Package(temp, "io.gizlet.overeaten", "1.5.0", repo: "github.com/gizlet/overeaten", repositoryId: 11));
        editor.Uninstall("io.gizlet.emulation-center");
        var vpn = Package(temp, "io.gizlet.vpn", "1.0.0", "service");
        editor.Install(vpn);
        editor.Undo("io.gizlet.hello");
        Assert.True(editor.InboxChanged);
        var chosen = editor.Apps.Select(a => (a.Op, a.Id)).ToList();
        Assert.Equal([(Pending.Uninstall, "io.gizlet.emulation-center"), (Pending.Install, "io.gizlet.live"), (Pending.Update, "io.gizlet.overeaten")], chosen);

        var state = new CardWriteState();
        var error = await Assert.ThrowsAsync<CardToolException>(() => CardWrite.RunAsync(fake.Client, editor, "test", state: state, cancellationToken: Ct));
        Assert.Equal(CardToolException.Io, error.Code);
        Assert.False(state.InboxWritten);
        Assert.Empty(state.Made);
        // The stage had changed the inbox: a new plan, the service's package copied, hello's uninstall taken off. No app was made.
        Assert.Equal(["io.gizlet.live", "io.gizlet.share", "io.gizlet.vpn"], card.PlanRead!.Changes.Select(c => c.Id));
        Assert.Contains(vpn.Change.File!, card.Inbox.Keys);
        Assert.DoesNotContain(Ops(card), op => op is "install" or "uninstall");

        // Read again as the page reads it: every change chosen is still pending, as it was chosen.
        var info = await fake.Client.InfoAsync(Ct);
        var again = CardEditor.AfterFailedWrite(editor, info, NewerSystem, state);
        Assert.Equal(chosen, again.Apps.Select(a => (a.Op, a.Id)));
        Assert.Equal(vpn.Path, again.InstallOf("io.gizlet.vpn")!.Path);
        Assert.Equal(Pending.None, again.PendingFor("io.gizlet.hello"));
        Assert.True(again.OnCard("io.gizlet.share"));
        Assert.True(again.Changed);

        // Written again, it all goes through.
        var done = await CardWrite.RunAsync(fake.Client, again, "test", cancellationToken: Ct);
        Assert.Equal(chosen, done.Select(d => (d.Change.Op, d.Change.Id)));
        Assert.Equal(["io.gizlet.share", "io.gizlet.vpn"], card.PlanRead!.Changes.Select(c => c.Id));
        info = await fake.Client.InfoAsync(Ct);
        Assert.Equal("1.5.0", info.Packages.Single(p => p.Id == "io.gizlet.overeaten").Version);
        Assert.Contains(info.Packages, p => p.Id is "io.gizlet.live");
        Assert.Contains(info.Packages, p => p.Id is "io.gizlet.hello");
        Assert.DoesNotContain(info.Packages, p => p.Id is "io.gizlet.emulation-center");
    }

    [Fact]
    public async Task ALastStageThatFailsLeavesWhatWasMadeMade()
    {
        // The older desktop's apps and an app from this PC are made; the stage that then drops the older ones from
        // the plan fails, once it has written it.
        using var temp = new TempDirectory();
        var card = OlderPlan();
        using var fake = new FakeCard(card);
        var editor = CardEditor.For(await fake.Client.InfoAsync(Ct), NewerSystem);
        editor.Install(Package(temp, "io.gizlet.bud-office", "1.2.0"));
        Assert.False(editor.InboxChanged);
        Assert.True(editor.DropsWaiting);
        card.StageFailsAt = 1;
        var state = new CardWriteState();
        await Assert.ThrowsAsync<CardToolException>(() => CardWrite.RunAsync(fake.Client, editor, "test", state: state, cancellationToken: Ct));
        Assert.True(state.InboxWritten);
        Assert.Equal(["io.gizlet.hello", "io.gizlet.live", "io.gizlet.bud-office"], state.Made.Select(d => d.Change.Id));

        // Read again as the page reads it: nothing made is pending again; the service still waits for the handheld.
        var info = await fake.Client.InfoAsync(Ct);
        var again = CardEditor.AfterFailedWrite(editor, info, NewerSystem, state);
        Assert.Empty(again.Apps);
        Assert.False(again.Changed);
        Assert.True(again.IsInstalled("io.gizlet.bud-office"));
        Assert.True(again.OnCard("io.gizlet.share"));
        // The editor as written, rebased on the card, would list the apps made as updates still to make.
        Assert.NotEmpty(CardEditor.Rebase(editor, info, NewerSystem).Apps);
    }

    [Fact]
    public async Task AFailedAppStopsTheRestAndWhatWasMadeStays()
    {
        using var temp = new TempDirectory();
        using var fake = new FakeCard();
        fake.Card.InstallFails["io.gizlet.b"] = CardToolException.Tier;
        var editor = new CardEditor(await fake.Client.InfoAsync(Ct));
        editor.Uninstall("io.gizlet.hello");
        foreach (var id in new[] { "io.gizlet.a", "io.gizlet.b", "io.gizlet.c" }) editor.Install(Package(temp, id, "1.0.0"));
        var stopped = await Assert.ThrowsAsync<AppsStoppedException>(() => AppChanges.MakeAsync(fake.Client, editor.Apps, cancellationToken: Ct));
        Assert.Equal(["io.gizlet.hello", "io.gizlet.a"], stopped.Done.Select(d => d.Change.Id));
        Assert.Equal("io.gizlet.b", stopped.Failed.Id);
        Assert.Equal(["io.gizlet.c"], stopped.Left.Select(c => c.Id));
        Assert.Equal(CardToolException.Tier, Assert.IsType<CardToolException>(stopped.InnerException).Code);
        var info = await fake.Client.InfoAsync(Ct);
        Assert.Contains(info.Packages, p => p.Id == "io.gizlet.a");
        Assert.DoesNotContain(info.Packages, p => p.Id is "io.gizlet.b" or "io.gizlet.c" or "io.gizlet.hello");

        // Opened as it is now, what was not made is pending again; what was made is not.
        var resumed = CardEditor.Resume(info, OlderSystem, stopped.NotMade);
        Assert.Equal(Pending.None, resumed.PendingFor("io.gizlet.a"));
        Assert.Equal(Pending.None, resumed.PendingFor("io.gizlet.hello"));
        Assert.Equal(Pending.Install, resumed.PendingFor("io.gizlet.b"));
        Assert.Equal(Pending.Install, resumed.PendingFor("io.gizlet.c"));
        Assert.Equal(new ChangeSummary(0, 2, 0, false, 0, 0, 0), resumed.Summary);
        // Written again without the one refused, the rest goes on.
        resumed.Undo("io.gizlet.b");
        await AppChanges.MakeAsync(fake.Client, resumed.Apps, cancellationToken: Ct);
        Assert.Contains((await fake.Client.InfoAsync(Ct)).Packages, p => p.Id == "io.gizlet.c");
    }

    [Fact]
    public async Task AStopBetweenAppsLeavesTheRestNotMade()
    {
        using var temp = new TempDirectory();
        using var fake = new FakeCard();
        var editor = new CardEditor(await fake.Client.InfoAsync(Ct));
        editor.Install(Package(temp, "io.gizlet.a", "1.0.0"));
        editor.Install(Package(temp, "io.gizlet.b", "1.0.0"));
        using var stop = new CancellationTokenSource();
        var stopped = await Assert.ThrowsAsync<AppsStoppedException>(() => AppChanges.MakeAsync(fake.Client, editor.Apps, (i, _) =>
        {
            if (i == 1) stop.Cancel();
        }, cancellationToken: stop.Token));
        Assert.Single(stopped.Done);
        Assert.Equal("io.gizlet.b", stopped.Failed.Id);
        Assert.IsAssignableFrom<OperationCanceledException>(stopped.InnerException);
        Assert.DoesNotContain((await fake.Client.InfoAsync(Ct)).Packages, p => p.Id == "io.gizlet.b");
    }

    /// <summary>A UI thread, as the Launcher's: everything posted to it runs on its one thread, in order.</summary>
    sealed class OneThread : SynchronizationContext, IDisposable
    {
        readonly System.Collections.Concurrent.BlockingCollection<(SendOrPostCallback Run, object? State)> queue = [];
        readonly Thread thread;

        public OneThread()
        {
            thread = new Thread(() =>
            {
                SetSynchronizationContext(this);
                foreach (var (run, state) in queue.GetConsumingEnumerable()) run(state);
            }) { IsBackground = true };
            thread.Start();
        }

        public int ThreadId => thread.ManagedThreadId;

        public override void Post(SendOrPostCallback d, object? state) => queue.Add((d, state));

        public void Dispose() => queue.CompleteAdding();
    }

    [Fact]
    public async Task EachAppIsAnnouncedOnTheCallersThread()
    {
        // The page moves its steps on: every change, not only the first, is announced on the UI thread.
        using var temp = new TempDirectory();
        using var fake = new FakeCard();
        using var ui = new OneThread();
        var editor = new CardEditor(await fake.Client.InfoAsync(Ct));
        editor.Uninstall("io.gizlet.hello");
        editor.Install(Package(temp, "io.gizlet.a", "1.0.0"));
        editor.Install(Package(temp, "io.gizlet.b", "1.0.0"));
        var threads = new List<int>();
        var finished = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task RunAsync()
        {
            try
            {
                await AppChanges.MakeAsync(fake.Client, editor.Apps, (_, _) => threads.Add(Environment.CurrentManagedThreadId), cancellationToken: Ct);
                finished.SetResult(Environment.CurrentManagedThreadId);
            }
            catch (Exception e)
            {
                finished.SetException(e);
            }
        }
        ui.Post(_ => _ = RunAsync(), null);
        var after = await finished.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        Assert.Equal(3, threads.Count);
        Assert.All(threads, thread => Assert.Equal(ui.ThreadId, thread));
        Assert.Equal(ui.ThreadId, after);
    }

    /// <summary>A card just written: no profile yet, nothing installed, an empty inbox.</summary>
    static MemoryCard NewCard()
    {
        var card = new MemoryCard { Capacity = 4_000_000_000, Baseline = 1_000_000_000 };
        card.Info = MemoryCard.Json("""{"schema":1,"targets":["aarch64-unknown-linux-gnu","aarch64-unknown-linux-musl"],"tier":"lite","inbox":1}""");
        return card;
    }

    [Fact]
    public async Task ANewCardsFavoritesAreInstalledAndStarredWhenItsSystemTakesTheStars()
    {
        using var temp = new TempDirectory();
        var card = NewCard();
        using var fake = new FakeCard(card);
        var info = await fake.Client.InfoAsync(Ct);
        Assert.Null(info.BootProfile);
        var editor = CardEditor.For(info, NewerSystem);
        Assert.False(editor.AppsThroughInbox);
        editor.Install(Package(temp, "io.gizlet.live", "0.9.1", favorite: true));
        editor.Install(Package(temp, "io.gizlet.share", "1.0.3", "service", favorite: true));
        var steps = new List<CardWriteStep>();
        var done = await CardWrite.RunAsync(fake.Client, editor, "test", (step, _) => steps.Add(step), cancellationToken: Ct);
        Assert.Equal([CardWriteStep.Inbox, CardWriteStep.App], steps);
        Assert.Equal("io.gizlet.live", Assert.Single(done).Change.Id);
        // No profile yet: the star waits on the device for the first one.
        Assert.Equal(["io.gizlet.live"], card.Stars["device"]);
        // The service is installed and starred by the handheld at its first start.
        Assert.Equal("io.gizlet.share", Assert.Single(card.PlanRead!.Changes).Id);
        Assert.True(card.PlanRead!.Changes[0].Favorite);
    }

    [Fact]
    public async Task ANewCardsFavoritesGoThroughTheInboxWhenItsSystemPredatesCardInstall()
    {
        // Gizlet OS v0.5.0 and v0.5.1 take the inbox but not device/inbox-stars: the apps go in the plan with
        // their favourite flag, as before, to be installed and starred at the first start.
        using var temp = new TempDirectory();
        var card = NewCard();
        using var fake = new FakeCard(card);
        var editor = CardEditor.For(await fake.Client.InfoAsync(Ct), OlderSystem);
        Assert.True(editor.AppsThroughInbox);
        var live = Package(temp, "io.gizlet.live", "0.9.1", favorite: true);
        editor.Install(live);
        editor.Install(Package(temp, "io.gizlet.share", "1.0.3", "service", favorite: true));
        Assert.Empty(editor.Apps);
        Assert.Equal(live.Change.Size + editor.InstallOf("io.gizlet.share")!.Change.Size, editor.InboxAdding);
        Assert.True(editor.Space().Fits);
        var steps = new List<CardWriteStep>();
        Assert.Empty(await CardWrite.RunAsync(fake.Client, editor, "test", (step, _) => steps.Add(step), cancellationToken: Ct));
        Assert.Equal([CardWriteStep.Inbox], steps);
        Assert.Equal([PlanChange.Install, PlanChange.Install], card.PlanRead!.Changes.Select(c => c.Op));
        Assert.Equal(["io.gizlet.live", "io.gizlet.share"], card.PlanRead!.Changes.Select(c => c.Id));
        Assert.All(card.PlanRead!.Changes, c => Assert.True(c.Favorite));
        Assert.Equal(new HashSet<string> { live.Change.File!, ShareFile }, card.Inbox.Keys.ToHashSet());
        Assert.DoesNotContain("install", Ops(card));
        Assert.Empty(card.Stars);
        Assert.DoesNotContain(card.Packages, p => Nodes.Text(p.Manifest["id"]) == "io.gizlet.live");
    }

    /// <summary>
    /// A card written with an older image and favourite apps, not started yet: no profile, Live (starred) to
    /// install from the inbox at its first start.
    /// </summary>
    static MemoryCard WrittenWithAnOlderImage()
    {
        var card = NewCard();
        var live = OlderInstall(card, "io.gizlet.live", "Gizlet Live", "0.9.1", 41_000_000);
        card.Plan = new InboxPlan { Id = "20261207T093012Z-7f3a", From = "Gizlet Launcher for Windows 0.2.4", Changes = [live with { Favorite = true }] }.ToJson();
        return card;
    }

    [Fact]
    public async Task ACardWithoutAProfileOnAnOlderSystemKeepsItsAppsInTheInbox()
    {
        using var temp = new TempDirectory();
        var card = WrittenWithAnOlderImage();
        using var fake = new FakeCard(card);
        var info = await fake.Client.InfoAsync(Ct);
        Assert.Null(info.BootProfile);
        // Opened: Live is on the card for the handheld, as a service would be; nothing to install now.
        var editor = CardEditor.For(info, OlderSystem);
        Assert.True(editor.AppsThroughInbox);
        Assert.True(editor.OnCard("io.gizlet.live"));
        Assert.False(editor.Waiting("io.gizlet.live"));
        Assert.Empty(editor.Apps);
        Assert.False(editor.Changed);
        Assert.Equal(new ChangeSummary(0, 0, 0, false, 1, 0, 0), editor.Summary);
        Assert.False(editor.Summary.OnlyWaiting);

        // A favourite added here, kept when the card is read again (rebase) or after a write that stopped (resume): through the inbox too.
        editor.Install(Package(temp, "io.gizlet.bud-office", "1.2.0", favorite: true));
        var rebased = CardEditor.Rebase(editor, info, OlderSystem);
        var resumed = CardEditor.Resume(info, OlderSystem, [new AppChange(Pending.Install, "io.gizlet.bud-office", "Bud Office", editor.InstallOf("io.gizlet.bud-office"))]);
        foreach (var again in new[] { editor, rebased, resumed })
        {
            Assert.True(again.AppsThroughInbox);
            Assert.True(again.OnCard("io.gizlet.live"));
            Assert.Equal(Pending.Install, again.PendingFor("io.gizlet.bud-office"));
            Assert.False(again.OnCard("io.gizlet.bud-office"));
            Assert.Empty(again.Apps);
            Assert.Equal(new ChangeSummary(0, 1, 0, false, 1, 0, 0), again.Summary);
        }

        // Written: both stay in the plan with their favourite flag, for the handheld to install and star; nothing is installed now.
        Assert.Empty(await CardWrite.RunAsync(fake.Client, rebased, "test", cancellationToken: Ct));
        Assert.Equal(["io.gizlet.live", "io.gizlet.bud-office"], card.PlanRead!.Changes.Select(c => c.Id));
        Assert.All(card.PlanRead!.Changes, c => Assert.True(c.Favorite));
        Assert.DoesNotContain("install", Ops(card));
        Assert.Empty(card.Stars);
        Assert.False(CardEditor.For(await fake.Client.InfoAsync(Ct), OlderSystem).Changed);

        // The same card on a system that takes the stars: its apps are installed by this PC, as from an older desktop.
        var newer = CardEditor.For(info, NewerSystem);
        Assert.False(newer.AppsThroughInbox);
        Assert.True(newer.Waiting("io.gizlet.live"));
        Assert.True(newer.Summary.OnlyWaiting);
    }

    [Fact]
    public async Task ACardWithAProfileTakesDirectInstallsOnAnOlderSystem()
    {
        // Its stars go to its profile's own inbox-stars, which Gizlet OS v0.5.0 reads.
        using var temp = new TempDirectory();
        var card = OlderPlan();
        using var fake = new FakeCard(card);
        var info = await fake.Client.InfoAsync(Ct);
        Assert.Equal("a1b2c3", info.BootProfile);
        var editor = CardEditor.For(info, OlderSystem);
        editor.Install(Package(temp, "io.gizlet.bud-office", "1.2.0", favorite: true));
        var rebased = CardEditor.Rebase(editor, info, OlderSystem);
        var resumed = CardEditor.Resume(info, OlderSystem, [new AppChange(Pending.Install, "io.gizlet.bud-office", "Bud Office", editor.InstallOf("io.gizlet.bud-office"))]);
        foreach (var again in new[] { editor, rebased, resumed })
        {
            Assert.False(again.AppsThroughInbox);
            Assert.True(again.Waiting("io.gizlet.live"));
            Assert.False(again.OnCard("io.gizlet.live"));
            Assert.True(again.OnCard("io.gizlet.share"));
            Assert.Equal([(Pending.Uninstall, "io.gizlet.hello"), (Pending.Install, "io.gizlet.live"), (Pending.Install, "io.gizlet.bud-office")], again.Apps.Select(a => (a.Op, a.Id)));
        }
        Assert.True(CardEditor.For(info, OlderSystem).Summary.OnlyWaiting);
        Assert.Equal(3, (await CardWrite.RunAsync(fake.Client, rebased, "test", cancellationToken: Ct)).Count);
        Assert.Equal(["io.gizlet.live", "io.gizlet.bud-office"], card.Stars["a1b2c3"]);
        Assert.Equal(["io.gizlet.share"], card.PlanRead!.Changes.Select(c => c.Id));
    }

    [Fact]
    public async Task TheLastStageKeepsWhatTheFirstPutInTheInbox()
    {
        // An older desktop's apps wait in the inbox and a new service goes in from this PC: the first stage copies
        // the service, and the last, once the apps are made, keeps it there without reading its file again.
        using var temp = new TempDirectory();
        var card = OlderPlan();
        Assert.True(card.VerifyHostFiles);
        using var fake = new FakeCard(card);
        var editor = new CardEditor(await fake.Client.InfoAsync(Ct));
        var vpn = Package(temp, "io.gizlet.vpn", "1.0.0", "service");
        editor.Install(vpn);
        Assert.True(editor.InboxChanged);
        Assert.True(editor.DropsWaiting);
        Assert.All(editor.StageKept(editor.Plan("test", DateTimeOffset.UtcNow)).Files, f => Assert.True(f.Kept));
        // The source is gone once the first stage has copied it.
        await CardWrite.RunAsync(fake.Client, editor, "test", (step, _) =>
        {
            if (step == CardWriteStep.App) File.Delete(vpn.Path!);
        }, cancellationToken: Ct);
        Assert.False(File.Exists(vpn.Path));
        Assert.Equal(["io.gizlet.share", "io.gizlet.vpn"], card.PlanRead!.Changes.Select(c => c.Id));
        Assert.Equal(new HashSet<string> { ShareFile, vpn.Change.File! }, card.Inbox.Keys.ToHashSet());
    }

    [Fact]
    public async Task TheStageAfterAStopKeepsWhatTheFirstPutInTheInbox()
    {
        using var temp = new TempDirectory();
        var card = OlderPlan(bud: true);
        using var fake = new FakeCard(card);
        var editor = new CardEditor(await fake.Client.InfoAsync(Ct));
        var vpn = Package(temp, "io.gizlet.vpn", "1.0.0", "service");
        editor.Install(vpn);
        using var stop = new CancellationTokenSource();
        await Assert.ThrowsAsync<AppsStoppedException>(() => CardWrite.RunAsync(fake.Client, editor, "test", (step, i) =>
        {
            if (step != CardWriteStep.App) return;
            if (i == 0) File.Delete(vpn.Path!);
            if (i == 2) stop.Cancel();
        }, cancellationToken: stop.Token));
        // Written again keeping only Bud Office of the older changes, with the service kept as staged.
        Assert.Equal(["io.gizlet.bud-office", "io.gizlet.share", "io.gizlet.vpn"], card.PlanRead!.Changes.Select(c => c.Id));
        Assert.Equal(new HashSet<string> { BudFile, ShareFile, vpn.Change.File! }, card.Inbox.Keys.ToHashSet());
    }

    [Fact]
    public void CountsUnpackedAppsAndWhatTheyFree()
    {
        var card = new CardInfo
        {
            FreeBytes = 100_000_000,
            Packages =
            [
                new CardPackage { Kind = "app", Id = "io.gizlet.big", Name = "Big", Version = "1.0.0", Bytes = 70_000_000 },
                new CardPackage { Kind = "app", Id = "io.gizlet.old", Name = "Old", Version = "1.0.0", Bytes = 50_000_000 },
                new CardPackage { Kind = "service", Id = "io.gizlet.svc", Name = "Svc", Version = "1.0.0", Bytes = 10_000_000 },
            ],
        };
        static InstallSource Source(string id, long size, long unpacked, string kind = "app") =>
            new(InboxChange(id, "2.0.0", size, kind), @"C:\p.gzl", unpacked, id);
        var editor = new CardEditor(card);
        // A new app takes its unpacked size, not its package's.
        editor.Install(Source("io.gizlet.new", 30_000_000, 95_000_000));
        Assert.Equal(95_000_000, editor.Adding);
        Assert.Equal(CardEditor.Margin - 5_000_000, editor.Space().Missing);
        // Uninstalling an app first frees its folder.
        editor.Uninstall("io.gizlet.big");
        Assert.True(editor.Space().Fits);
        // An update needs room beside the version it replaces, which is freed after.
        var update = new CardEditor(card);
        update.Install(Source("io.gizlet.old", 30_000_000, 90_000_000));
        Assert.False(update.Space().Fits);
        update.Undo("io.gizlet.old");
        update.Install(Source("io.gizlet.old", 30_000_000, 60_000_000));
        update.Install(Source("io.gizlet.new", 10_000_000, 50_000_000));
        // 100 - 60 + 50 = 90; then 90 - 50 = 40.
        Assert.True(update.Space().Fits);
        // A service is copied into the inbox first, then unpacked by the handheld after the apps.
        var service = new CardEditor(card);
        service.Install(Source("io.gizlet.svc", 40_000_000, 50_000_000, "service"));
        // 100 - 40 = 60 to copy; unpacked beside its package and its old version: 60 - 50 = 10.
        Assert.Equal(40_000_000, service.Adding);
        Assert.Equal(CardEditor.Margin - 10_000_000, service.Space().Missing);
        // Freed by this PC before the handheld unpacks it: 60 + 70 - 50 = 80.
        service.Uninstall("io.gizlet.big");
        Assert.True(service.Space().Fits);
    }

    [Fact]
    public void AnInboxAppsPackageIsFreedBeforeTheHandheldUnpacksItsServices()
    {
        // Codex's example: 150 MiB free, an app an older desktop left in the inbox (80 MiB, 100 MiB unpacked) and
        // a service queued for the handheld that unpacks to 100 MiB. The app is installed first (50 MiB left), the
        // stage after it deletes its package (130), then the handheld unpacks the service (30): it fits. Without
        // that package freed it would be 50 MiB short, and Install now disabled.
        const long MiB = 1 << 20;
        var app = InboxChange("io.gizlet.live", "0.9.1", 80 * MiB);
        var service = InboxChange("io.gizlet.share", "1.0.3", 10 * MiB, "service");
        CardInfo Card(params PlanChange[] changes) => new()
        {
            FreeBytes = 150 * MiB,
            Plan = new InboxPlan { Id = "20261205T081500Z-9c4e", Changes = changes },
            Inbox = [new InboxEntry(app.File!, 80 * MiB, 100 * MiB), new InboxEntry(service.File!, 10 * MiB, 100 * MiB), new InboxEntry("plan.json", 500)],
            BootProfile = "a1b2c3d4e5f6a7b8",
        };
        // Both on the card from an older desktop: nothing changed here, Install now.
        var editor = CardEditor.For(Card(app, service), NewerSystem);
        Assert.True(editor.Summary.OnlyWaiting);
        Assert.False(editor.InboxChanged);
        Assert.True(editor.DropsWaiting);
        var space = editor.Space();
        Assert.True(space.Fits, $"{space.Missing / MiB} MiB missing");
        // 30 MiB is left at the lowest: a service needing 15 MiB more leaves 15, 1 MiB under the 16 MiB margin.
        var tight = CardEditor.For(Card(app, service) with
        {
            Inbox = [new InboxEntry(app.File!, 80 * MiB, 100 * MiB), new InboxEntry(service.File!, 10 * MiB, 115 * MiB)],
        }, NewerSystem);
        Assert.Equal(CardEditor.Margin - 15 * MiB, tight.Space().Missing);

        // The service queued on this PC instead, with the app waiting on the card: its package is copied first
        // (140 left), the app installed (40), its package freed (120), the service unpacked (20).
        var queued = CardEditor.For(Card(app), NewerSystem);
        queued.Install(new InstallSource(service, @"C:\share.gzl", 100 * MiB, "File Share"));
        Assert.True(queued.InboxChanged);
        Assert.True(queued.DropsWaiting);
        space = queued.Space();
        Assert.True(space.Fits, $"{space.Missing / MiB} MiB missing");
    }

    [Fact]
    public void AnOlderInstallsPackageIsFreedOnlyWhenTheLastStageDropsIt()
    {
        // 100 MB free; an older desktop's install waits in the inbox (40 MB, 50 MB unpacked); a new service
        // (10 MB, 60 MB unpacked) goes in the inbox for the handheld.
        var older = InboxChange("io.gizlet.x", "1.0.0", 40_000_000);
        var card = new CardInfo
        {
            FreeBytes = 100_000_000,
            Plan = new InboxPlan { Id = "20261205T081500Z-9c4e", Changes = [older] },
            Inbox = [new InboxEntry(older.File!, 40_000_000, 50_000_000), new InboxEntry("plan.json", 500)],
        };
        var editor = new CardEditor(card);
        Assert.True(editor.Waiting("io.gizlet.x"));
        editor.Install(new InstallSource(InboxChange("io.gizlet.s", "1.0.0", 10_000_000, "service"), @"C:\s.gzl", 60_000_000, "S"));
        Assert.True(editor.InboxChanged);
        Assert.True(editor.DropsWaiting);
        // Staging copies 10 MB (90 left), x unpacks beside its package (40 left), the last stage deletes the
        // package (80), then the handheld unpacks the service (20 left): above the margin. Without that
        // package freed it would be 20 MB short.
        Assert.True(editor.Space().Fits);
        // Undone, its package goes with the first stage instead: 90 + 40 = 130, the service leaves 70.
        editor.Undo("io.gizlet.x");
        Assert.False(editor.DropsWaiting);
        Assert.True(editor.Space().Fits);
        // A service 25 MB larger does not fit beside x: 80 - 85 is 5 MB short, and the margin.
        var big = new CardEditor(card);
        big.Install(new InstallSource(InboxChange("io.gizlet.s", "1.0.0", 10_000_000, "service"), @"C:\s.gzl", 85_000_000, "S"));
        Assert.Equal(CardEditor.Margin + 5_000_000, big.Space().Missing);
    }

    [Fact]
    public void ReadsWhatGizletCard020Adds()
    {
        var info = CardInfo.Parse(JsonNode.Parse("""
            {"free_bytes":1,"boot_profile":"a1b2c3","profiles":[{"id":"a1b2c3","name":"Ming"}],
             "packages":[{"kind":"app","id":"io.gizlet.a","bytes":12345,"manifest":{"id":"io.gizlet.a","version":"1.0.0"}},{"kind":"app","id":"io.gizlet.b","manifest":{"id":"io.gizlet.b"}}]}
            """));
        Assert.Equal("a1b2c3", info.BootProfile);
        Assert.Equal(12345, info.Packages.Single(p => p.Id == "io.gizlet.a").Bytes);
        Assert.Null(info.Packages.Single(p => p.Id == "io.gizlet.b").Bytes);
        Assert.Equal(0, info.InstalledBytes("io.gizlet.b"));
        Assert.Equal(0, info.InstalledBytes("io.gizlet.none"));
        Assert.Null(CardInfo.Parse(JsonNode.Parse("""{"boot_profile":"../x"}""")).BootProfile);
        Assert.Null(CardInfo.Parse(JsonNode.Parse("""{"boot_profile":null}""")).BootProfile);
        var result = JsonNode.Parse("""{"id":"io.gizlet.a","version":"1.1.0","files":4,"bytes":9000,"replaced":"1.0.0","starred":true}""");
        Assert.Equal(new CardInstall("io.gizlet.a", "1.1.0", 4, 9000, "1.0.0", true), CardInstall.Parse("io.gizlet.a", result));
    }

    [Fact]
    public void AFileOfThisPcHasNoOrigin()
    {
        var local = new InstallSource(InboxChange("io.gizlet.a", "1.0.0", 10) with { Repo = null, RepositoryId = null, Channel = null }, @"C:\a.gzl", 10, "A");
        var request = InstallRequest.For(local);
        Assert.Equal(@"C:\a.gzl", request.Source);
        Assert.Null(request.Inbox);
        Assert.Null(request.Origin);
        var json = request.ToJson();
        Assert.Null(json["origin"]);
        Assert.True(json.ContainsKey("origin"));
        Assert.False(json["favorite"]!.GetValue<bool>());
    }

    [Fact]
    public void RelaysInstallAndUninstallWithOnlyTheirFields()
    {
        var sha = new string('A', 64);
        var install = CardRelay.Parse($$"""
            {"id":7,"op":"install","app":"io.gizlet.a","src":"C:\\Users\\me\\a.gzl","size":3,"sha256":"{{sha}}","x":1,"dest":"C:\\Windows",
             "origin":{"repo":"github.com/gizlet/a","repository_id":42,"channel":"dev","tag":"v1"},"favorite":true}
            """);
        Assert.Equal(7, install.Id);
        Assert.Equal(["id", "op", "app", "src", "size", "sha256", "origin", "favorite"], install.Body.Select(p => p.Key));
        Assert.Equal("io.gizlet.a", install.Text("app"));
        Assert.Equal(new string('a', 64), install.Text("sha256"));
        Assert.Equal(["repo", "repository_id", "channel"], install.Body["origin"]!.AsObject().Select(p => p.Key));
        var fromInbox = CardRelay.Parse(new JsonObject
        {
            ["id"] = 8, ["op"] = "install", ["app"] = "io.gizlet.a", ["inbox"] = "io.gizlet.a-1.0.0-aarch64-unknown-linux-gnu-lite.gzl", ["size"] = 3, ["sha256"] = sha, ["origin"] = null,
        }.ToJsonString());
        Assert.False(fromInbox.Body.ContainsKey("src"));
        Assert.Null(fromInbox.Body["origin"]);
        Assert.False(fromInbox.Body["favorite"]!.GetValue<bool>());
        var uninstall = CardRelay.Parse("""{"id":9,"op":"uninstall","app":"io.gizlet.a","path":"profiles/a/home"}""");
        Assert.Equal(["id", "op", "app"], uninstall.Body.Select(p => p.Key));
        // As the client sends them.
        var request = InstallRequest.For(new InstallSource(InboxChange("io.gizlet.a", "1.0.0", 3), @"C:\a.gzl", 3, "A")).ToJson();
        request["id"] = 10;
        request["op"] = "install";
        Assert.Equal("io.gizlet.a", CardRelay.Parse(request.ToJsonString()).Text("app"));
        JsonObject Install(Action<JsonObject> change)
        {
            var line = new JsonObject { ["id"] = 1, ["op"] = "install", ["app"] = "io.gizlet.a", ["src"] = @"C:\a.gzl", ["size"] = 3, ["sha256"] = sha };
            change(line);
            return line;
        }
        foreach (var bad in new[]
        {
            // Both sources, or none.
            Install(l => l["inbox"] = "a.gzl"),
            Install(l => l.Remove("src")),
            Install(l => l["size"] = 0),
            Install(l => l["sha256"] = "x"),
            Install(l => l["origin"] = "github.com/x"),
            Install(l => l["origin"] = new JsonObject { ["repo"] = "r", ["repository_id"] = 0, ["channel"] = "stable" }),
            Install(l => l["origin"] = new JsonObject { ["repo"] = "r", ["repository_id"] = 1, ["channel"] = "beta" }),
            Install(l => l["origin"] = new JsonObject { ["repo"] = "", ["repository_id"] = 1, ["channel"] = "dev" }),
            Install(l => l["favorite"] = "yes"),
            Install(l => l.Remove("app")),
        })
        {
            Assert.Throws<FormatException>(() => CardRelay.Parse(bad.ToJsonString()));
        }
    }

    [Fact]
    public void AnAppIdNamesOneFolderAndNothingElse()
    {
        foreach (var id in new[] { "../x", "io.gizlet.a/../../etc", "io", "IO.Gizlet.A", "", "io.gizlet.a\u0000", new string('a', 201) })
        {
            var install = new JsonObject { ["id"] = 1, ["op"] = "install", ["app"] = id, ["src"] = @"C:\a.gzl", ["size"] = 3, ["sha256"] = new string('a', 64) };
            Assert.Throws<FormatException>(() => CardRelay.Parse(install.ToJsonString()));
            Assert.Throws<FormatException>(() => CardRelay.Parse(new JsonObject { ["id"] = 1, ["op"] = "uninstall", ["app"] = id }.ToJsonString()));
        }
        foreach (var bad in new[] { "../plan.json", "con.gzl", ".hidden.gzl", "a\\b.gzl", "plan.json" })
        {
            var install = new JsonObject { ["id"] = 1, ["op"] = "install", ["app"] = "io.gizlet.a", ["inbox"] = bad, ["size"] = 3, ["sha256"] = new string('a', 64) };
            Assert.Throws<FormatException>(() => CardRelay.Parse(install.ToJsonString()));
        }
        foreach (var bad in new[] { @"\\server\share\a.gzl", @"C:\x\..\a.gzl", "relative.gzl", @"\\?\C:\a.gzl", @"C:\x\con" })
        {
            var install = new JsonObject { ["id"] = 1, ["op"] = "install", ["app"] = "io.gizlet.a", ["src"] = bad, ["size"] = 3, ["sha256"] = new string('a', 64) };
            Assert.Throws<FormatException>(() => CardRelay.Parse(install.ToJsonString()));
        }
    }

    [Fact]
    public void RelayAllowsNullableRepositoryIdAndUninstallKind()
    {
        var sha = new string('a', 64);
        var hosted = CardRelay.Parse(new JsonObject
        {
            ["id"] = 1,
            ["op"] = "install",
            ["app"] = "io.gizlet.retroarch",
            ["src"] = @"C:\rt.gzl",
            ["size"] = 3,
            ["sha256"] = sha,
            ["origin"] = new JsonObject { ["repo"] = "gizlet.io/idy/retroarch", ["repository_id"] = null, ["channel"] = "stable" },
        }.ToJsonString());
        Assert.Null(hosted.Body["origin"]!["repository_id"]);

        var uninstallRuntime = CardRelay.Parse("""{"id":2,"op":"uninstall","app":"io.gizlet.retroarch","kind":"runtime"}""");
        Assert.Equal("runtime", uninstallRuntime.Text("kind"));
        Assert.Throws<FormatException>(() => CardRelay.Parse("""{"id":3,"op":"uninstall","app":"io.gizlet.retroarch","kind":"widget"}"""));
    }

    [Fact]
    public async Task InstallsRuntimesRefusesReferencedRuntimeUninstallAndGcsOnAppUninstall()
    {
        using var temp = new TempDirectory();
        using var fake = new FakeCard();

        string BuildGzl(TestPackage pkg) => pkg.WriteTo(temp.Combine("pkg"));
        InstallSource SourceOf(string id, string path, string kind, string? repo, long? repoId = null)
        {
            var bytes = File.ReadAllBytes(path);
            return new InstallSource(new PlanChange
            {
                Op = PlanChange.Install,
                File = PlanChange.PackageFile(id, "1.0.0", HandheldTarget.Gnu, "lite"),
                Id = id,
                Version = "1.0.0",
                Kind = kind,
                Size = bytes.Length,
                Sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes)),
                Repo = repo,
                RepositoryId = repoId,
                Channel = repo is null ? null : "stable",
                Favorite = true,
            }, path, bytes.Length * 2, id);
        }

        var leafPath = BuildGzl(new TestPackage { Schema = 3, Kind = "runtime", Id = "io.gizlet.sdl2", Target = HandheldTarget.Gnu, Tier = "lite", Entry = null, Rootfs = "sdl2.sqfs", Machine = 0 });
        var rtPath = BuildGzl(new TestPackage { Schema = 3, Kind = "runtime", Id = "io.gizlet.retroarch", Target = HandheldTarget.Gnu, Tier = "lite", Entry = null, Rootfs = "ra.sqfs", Runtimes = ["io.gizlet.sdl2"], Machine = 0 });
        var appPath = BuildGzl(new TestPackage { Schema = 3, Kind = "app", Id = "io.gizlet.arcade", Target = HandheldTarget.Gnu, Tier = "lite", Entry = null, Runner = "gizlet.io/idy/retroarch", Payload = "game.sqfs", Machine = 0 });

        var editor = new CardEditor(await fake.Client.InfoAsync(Ct));
        editor.Install(
            SourceOf("io.gizlet.arcade", appPath, "app", "gizlet.io/idy/arcade"),
            [SourceOf("io.gizlet.sdl2", leafPath, "runtime", null), SourceOf("io.gizlet.retroarch", rtPath, "runtime", "gizlet.io/idy/retroarch")]);

        var done = await AppChanges.MakeAsync(fake.Client, editor.Apps, cancellationToken: Ct);
        Assert.Equal(["io.gizlet.sdl2", "io.gizlet.retroarch", "io.gizlet.arcade"], done.Select(d => d.Change.Id));

        var info = await fake.Client.InfoAsync(Ct);
        Assert.Single(info.UserPackages, p => p.Id == "io.gizlet.arcade");
        Assert.Equal(2, info.RuntimePackages.Count);
        Assert.Equal(["io.gizlet.arcade"], info.RuntimePackages.Single(r => r.Id == "io.gizlet.retroarch").Dependents);
        Assert.Equal(["io.gizlet.arcade"], info.RuntimePackages.Single(r => r.Id == "io.gizlet.sdl2").Dependents);
        Assert.False(info.Origins.ContainsKey("io.gizlet.retroarch"));
        Assert.Equal("gizlet.io/idy/retroarch", info.OriginFor("io.gizlet.retroarch")!.Repo);
        Assert.Equal(["io.gizlet.arcade"], fake.Card.Stars["a1b2c3"]);

        // Direct uninstall of a runtime that is depended on must be refused.
        Assert.Equal(CardToolException.Invalid,
            (await Assert.ThrowsAsync<CardToolException>(() => fake.Client.UninstallAsync("io.gizlet.retroarch", "runtime", Ct))).Code);

        // Uninstalling the dependent app removes both unreferenced runtimes and reports them in gc_runtimes.
        var result = await fake.Client.UninstallAsync("io.gizlet.arcade", "app", Ct);
        Assert.True(result.Removed);
        Assert.Equal(["io.gizlet.retroarch", "io.gizlet.sdl2"], result.GcRuntimes);
        Assert.Empty((await fake.Client.InfoAsync(Ct)).RuntimePackages);
    }

    sealed class SyncProgress(Action<CardProgress> report) : IProgress<CardProgress>
    {
        public void Report(CardProgress value) => report(value);
    }
}
