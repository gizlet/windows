using System.Buffers.Binary;
using System.IO.Pipelines;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Gizlet.Core.Card;
using Gizlet.Core.Flash;

namespace Gizlet.Core.Tests;

/// <summary>A <see cref="CardClient"/> talking to a <see cref="MemoryCard"/> over in-memory pipes.</summary>
sealed class FakeCard : IDisposable
{
    readonly CancellationTokenSource stop = new();

    public FakeCard(MemoryCard? card = null)
    {
        Card = card ?? Sample();
        var toCard = new Pipe();
        var fromCard = new Pipe();
        _ = Task.Run(() => Card.ServeAsync(new StreamReader(toCard.Reader.AsStream()), new StreamWriter(fromCard.Writer.AsStream()) { AutoFlush = true }, stop.Token));
        Client = new CardClient(new StreamReader(fromCard.Reader.AsStream()), new StreamWriter(toCard.Writer.AsStream()) { AutoFlush = true });
    }

    public MemoryCard Card { get; }
    public CardClient Client { get; }

    public static MemoryCard Sample()
    {
        var card = new MemoryCard { Capacity = 4_000_000_000, Baseline = 1_000_000_000 };
        card.AddPackage("app", "io.gizlet.overeaten", "Overeaten", "1.4.2", "game", "github.com/gizlet/overeaten", 11);
        card.AddPackage("app", "io.gizlet.emulation-center", "Emulation Center", "0.3.1", "app", "github.com/gizlet/emulation-center", 12);
        card.AddPackage("service", "io.gizlet.tailscale", "Tailscale", "0.2.0-dev.14", null, "github.com/gizlet/tailscale", 13, "dev");
        card.AddPackage("app", "io.gizlet.hello", "hello", "0.1.0");
        card.Info = MemoryCard.Json("""{"schema":1,"model":"R36S V30","targets":["aarch64-unknown-linux-gnu","aarch64-unknown-linux-musl"],"tier":"lite","base":"v0.5.0","launcher":"v0.5.0","runtime":"v0.5.0","inbox":1}""");
        card.AddProfile("a1b2c3", "Ming");
        card.AddProfile("d4e5f6", "Hong");
        card.AddFile("a1b2c3", "Music/Sunny Day.mp3", new byte[5000], DateTimeOffset.FromUnixTimeSeconds(1764500000));
        card.AddFile("a1b2c3", "Music/Jay", null);
        return card;
    }

    public void Dispose()
    {
        stop.Cancel();
        Client.Dispose();
    }
}

public class CardTests
{
    static PlanChange Install(string id, string version, long size = 1000, bool favorite = false, string? repo = "github.com/gizlet/x", string kind = "app") => new()
    {
        Op = PlanChange.Install,
        File = PlanChange.PackageFile(id, version, HandheldTarget.Gnu, "lite"),
        Id = id,
        Version = version,
        Kind = kind,
        Size = size,
        Sha256 = new string('a', 64),
        Repo = repo,
        RepositoryId = repo is null ? null : 7,
        Channel = repo is null ? null : "stable",
        Favorite = favorite,
    };

    [Fact]
    public async Task ReadsWhatTheCardHolds()
    {
        using var fake = new FakeCard();
        var opened = await fake.Client.OpenAsync(TestContext.Current.CancellationToken);
        Assert.Equal(CardOpenState.Clean, opened.State);
        Assert.True(opened.Writable);
        var info = await fake.Client.InfoAsync(TestContext.Current.CancellationToken);
        Assert.Equal(4, info.Packages.Count);
        Assert.True(info.Packages.Single(p => p.Id == "io.gizlet.tailscale").IsService);
        Assert.Equal("dev", info.Origins["io.gizlet.tailscale"].Channel);
        Assert.False(info.Origins.ContainsKey("io.gizlet.hello"));
        Assert.Equal("R36S V30", info.Device?.Model);
        Assert.Equal(["Ming", "Hong"], info.Profiles.Select(p => p.Name));
        Assert.Equal(fake.Card.FreeBytes, info.FreeBytes);
        Assert.Equal(HandheldTarget.R36.Targets, HandheldTarget.Of(info.Device).Targets);
        Assert.Equal("lite", HandheldTarget.Of(info.Device).Tier);
        Assert.False(info.Device?.Unprivileged);
    }

    [Fact]
    public void ReadsWhetherTheSystemRunsServicesWithoutRoot()
    {
        static DeviceInfo? Device(string info) => CardInfo.Parse(JsonNode.Parse($$"""{"free_bytes": 1, "info": {{info}}}""")).Device;
        Assert.True(Device("""{"schema": 1, "unprivileged": true}""")?.Unprivileged);
        Assert.False(Device("""{"schema": 1, "unprivileged": false}""")?.Unprivileged);
        Assert.False(Device("""{"schema": 1}""")?.Unprivileged);
        Assert.False(Device("""{"schema": 1, "unprivileged": "yes"}""")?.Unprivileged);
    }

    [Fact]
    public async Task StagesThePlanAndDropsWhatItNoLongerNames()
    {
        using var temp = new TempDirectory();
        using var fake = new FakeCard();
        fake.Card.VerifyHostFiles = false;
        fake.Card.Inbox["stale.gzl"] = 500;
        fake.Card.Inbox[".io.gizlet.x-1.gzl.part"] = 10;
        var info = await fake.Client.InfoAsync(TestContext.Current.CancellationToken);
        var editor = new CardEditor(info);
        // Services and the system go through the inbox, for the handheld.
        editor.Uninstall("io.gizlet.tailscale");
        editor.Install(new InstallSource(Install("io.gizlet.share", "1.0.3", favorite: true, kind: "service"), temp.Combine("share.gzl"), 3000, "File Share"));
        editor.Install(new InstallSource(Install("io.gizlet.sync", "0.3.2", kind: "service"), temp.Combine("sync.gzl"), 3000, "Sync"));
        editor.SetSystem(new SystemSource("v0.5.1", temp.Combine("system"), 72_000_000));
        Assert.Empty(editor.Apps);
        var plan = editor.Plan("Gizlet Launcher for Windows 0.2.0", new DateTimeOffset(2026, 12, 7, 9, 30, 12, TimeSpan.Zero))!;
        Assert.Matches(@"^20261207T093012Z-[0-9a-f]{4}$", plan.Id);
        Assert.Equal([PlanChange.Uninstall, PlanChange.Install, PlanChange.Install, PlanChange.System], plan.Changes.Select(c => c.Op));
        var progress = new List<CardProgress>();
        await fake.Client.StageAsync(editor.Stage(plan), new SyncProgress<CardProgress>(progress.Add), TestContext.Current.CancellationToken);
        var written = fake.Card.PlanRead!;
        Assert.Equal(plan.Id, written.Id);
        Assert.Equal("2026-12-07T09:30:12Z", written.Created);
        Assert.True(written.Changes[1].Favorite);
        Assert.Equal("system-v0.5.1", written.Changes[3].Dir);
        Assert.Equal(new HashSet<string> { "io.gizlet.share-1.0.3-aarch64-unknown-linux-gnu-lite.gzl", "io.gizlet.sync-0.3.2-aarch64-unknown-linux-gnu-lite.gzl", "system-v0.5.1" },
            fake.Card.Inbox.Keys.ToHashSet());
        Assert.NotEmpty(progress);

        // Read back: what is pending shows, and undoing everything removes the plan.
        var again = new CardEditor(await fake.Client.InfoAsync(TestContext.Current.CancellationToken));
        Assert.Equal(Pending.Uninstall, again.PendingFor("io.gizlet.tailscale"));
        Assert.Equal(Pending.Install, again.PendingFor("io.gizlet.sync"));
        Assert.Equal(Pending.Install, again.PendingFor("io.gizlet.share"));
        Assert.Equal("v0.5.1", again.System?.Tag);
        Assert.False(again.Changed);
        // Re-staged as they are: kept from the inbox, nothing copied.
        var restage = again.Stage(again.Plan("x", DateTimeOffset.UtcNow));
        Assert.Equal(2, restage.Files.Count);
        Assert.All(restage.Files, f => Assert.True(f.Kept));
        Assert.True(restage.Directories.Single().Kept);
        Assert.Equal(0, restage.Bytes);
        var json = restage.ToJson();
        Assert.All(json["files"]!.AsArray(), f => Assert.False(f!.AsObject().ContainsKey("src")));
        Assert.Equal(["name"], json["dirs"]![0]!.AsObject().Select(p => p.Key));
        // Another change on top: the pending ones are kept, the new one copied.
        again.Install(new InstallSource(Install("io.gizlet.vpn", "1.5.0", kind: "service"), temp.Combine("vpn.gzl"), 3000, "VPN"));
        var added = again.Stage(again.Plan("x", DateTimeOffset.UtcNow));
        Assert.Equal([true, true, false], added.Files.Select(f => f.Kept));
        await fake.Client.StageAsync(added, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(4, fake.Card.Inbox.Count);
        Assert.Equal(3, fake.Card.PlanRead!.Changes.Count(c => c.Op == PlanChange.Install));
        again = new CardEditor(await fake.Client.InfoAsync(TestContext.Current.CancellationToken));
        foreach (var id in new[] { "io.gizlet.tailscale", "io.gizlet.sync", "io.gizlet.share", "io.gizlet.vpn" }) again.Undo(id);
        again.SetSystem(null);
        Assert.True(again.Changed);
        Assert.Null(again.Plan("x", DateTimeOffset.UtcNow));
        await fake.Client.StageAsync(again.Stage(null), cancellationToken: TestContext.Current.CancellationToken);
        Assert.Null(fake.Card.Plan);
        Assert.Empty(fake.Card.Inbox);
    }

    [Fact]
    public async Task KeepingAnInboxFileNeedsItThereAsNamed()
    {
        using var fake = new FakeCard();
        var change = Install("io.gizlet.live", "0.9.1");
        var plan = new InboxPlan { Id = "20261207T093012Z-7f3a", Changes = [change] };
        var keep = new StageFile(change.File!, null, change.Size, change.Sha256!);
        var ct = TestContext.Current.CancellationToken;
        Assert.Equal(CardToolException.NotFound, (await Assert.ThrowsAsync<CardToolException>(() => fake.Client.StageAsync(new StageRequest(plan, [keep], []), cancellationToken: ct))).Code);
        fake.Card.Inbox[change.File!] = change.Size;
        fake.Card.InboxSha[change.File!] = new string('b', 64);
        Assert.Equal(CardToolException.Checksum, (await Assert.ThrowsAsync<CardToolException>(() => fake.Client.StageAsync(new StageRequest(plan, [keep], []), cancellationToken: ct))).Code);
        fake.Card.InboxSha[change.File!] = change.Sha256!;
        // A plan naming a package the request does not list is refused, as gizlet-card refuses it.
        Assert.Equal(CardToolException.Invalid, (await Assert.ThrowsAsync<CardToolException>(() => fake.Client.StageAsync(new StageRequest(plan, [], []), cancellationToken: ct))).Code);
        await fake.Client.StageAsync(new StageRequest(plan, [keep], []), cancellationToken: ct);
        Assert.Equal(plan.Id, fake.Card.PlanRead!.Id);
        Assert.Equal([change.File], fake.Card.Inbox.Keys);
    }

    [Fact]
    public async Task KeepsWhatAnotherDesktopWroteThatItDoesNotKnow()
    {
        using var fake = new FakeCard();
        fake.Card.Plan = MemoryCard.Json("""
            {"schema":1,"id":"20261207T093012Z-7f3a","from":"Gizlet for macOS 0.2.0","created":"2026-12-07T09:30:12Z","changes":[
              {"op":"install","file":"io.gizlet.share-0.9.1-aarch64-unknown-linux-gnu-lite.gzl","id":"io.gizlet.share","version":"0.9.1","kind":"service",
               "size":43201856,"sha256":"5c1e00000000000000000000000000000000000000000000000000000000b07a","repo":"github.com/gizlet/share","repository_id":901234567,"channel":"stable","favorite":true,"note":"kept"}]}
            """);
        fake.Card.Inbox["io.gizlet.share-0.9.1-aarch64-unknown-linux-gnu-lite.gzl"] = 43201856;
        var editor = new CardEditor(await fake.Client.InfoAsync(TestContext.Current.CancellationToken));
        Assert.Equal(Pending.Install, editor.PendingFor("io.gizlet.share"));
        Assert.True(editor.OnCard("io.gizlet.share"));
        editor.Uninstall("io.gizlet.tailscale");
        var plan = editor.Plan("Gizlet Launcher for Windows 0.2.0", DateTimeOffset.UtcNow)!;
        Assert.Equal("kept", plan.ToJson()["changes"]![1]!["note"]!.GetValue<string>());
        Assert.NotEqual("20261207T093012Z-7f3a", plan.Id);
    }

    [Fact]
    public void CountsSpaceAsTheHandheldUsesIt()
    {
        var card = new CardInfo
        {
            FreeBytes = 100_000_000,
            Packages = [new CardPackage { Kind = "app", Id = "io.gizlet.old", Name = "Old", Version = "1.0.0" }],
            Inbox = [new InboxEntry("leftover.gzl", 20_000_000), new InboxEntry("results.json", 1000), new InboxEntry("plan.json", 3000)],
        };
        var editor = new CardEditor(card);
        // A service: 50 MB in the inbox fits; unpacked to 60 MB while it is still there, it does not.
        editor.Install(new InstallSource(Install("io.gizlet.a", "1.0.0", 50_000_000, kind: "service"), @"C:\a.gzl", 60_000_000, "A"));
        var space = editor.Space();
        Assert.Equal(50_000_000, space.Adding);
        // 100 + 20 (leftover deleted) - 50 - 60 = 10 MB left, under the 16 MiB margin.
        Assert.False(space.Fits);
        Assert.Equal(CardEditor.Margin - 10_000_000, space.Missing);
        editor.Undo("io.gizlet.a");
        editor.Install(new InstallSource(Install("io.gizlet.a", "1.0.0", 30_000_000, kind: "service"), @"C:\a.gzl", 40_000_000, "A"));
        editor.Install(new InstallSource(Install("io.gizlet.b", "1.0.0", 20_000_000, kind: "service"), @"C:\b.gzl", 35_000_000, "B"));
        // 120 - 50 = 70; A: 70 - 40 = 30, +30 = 60; B: 60 - 35 = 25.
        Assert.True(editor.Space().Fits);
        editor.SetSystem(new SystemSource("v0.5.1", @"C:\sys", 20_000_000));
        // 120 - 70 = 50; A: 50 - 40 = 10, under the margin.
        Assert.False(editor.Space().Fits);
    }

    [Fact]
    public void AnInstallWaitingOnTheCardTakesItsUnpackedSizeFromGizletCard()
    {
        var file = PlanChange.PackageFile("io.gizlet.big", "1.0.0", HandheldTarget.Gnu, "lite");
        var plain = PlanChange.PackageFile("io.gizlet.small", "1.0.0", HandheldTarget.Gnu, "lite");
        string Card(string unpacked) => $$"""
            {"free_bytes":100000000,
             "plan":{"schema":1,"id":"20261206T120000Z-abcd","changes":[
               {"op":"install","file":"{{file}}","id":"io.gizlet.big","version":"1.0.0","kind":"app","size":10000000,"sha256":"{{new string('a', 64)}}"},
               {"op":"install","file":"{{plain}}","id":"io.gizlet.small","version":"1.0.0","kind":"app","size":1000000,"sha256":"{{new string('b', 64)}}"}]},
             "inbox":[{"name":"plan.json","bytes":900},{"name":"{{file}}","bytes":10000000{{unpacked}}},{"name":"{{plain}}","bytes":1000000}]}
            """;
        var card = CardInfo.Parse(JsonNode.Parse(Card(",\"unpacked_bytes\":95000000")));
        Assert.Equal(95_000_000, card.Inbox.Single(e => e.Name == file).UnpackedBytes);
        Assert.Null(card.Inbox.Single(e => e.Name == plain).UnpackedBytes);
        var editor = new CardEditor(card);
        Assert.Equal(95_000_000, editor.InstallOf("io.gizlet.big")!.UnpackedBytes);
        // Without it, the package's own size stands in.
        Assert.Equal(1_000_000, editor.InstallOf("io.gizlet.small")!.UnpackedBytes);
        // 100 MB free: unpacking 95 MB leaves 5 MB, and the small one 1 MB less (their packages stay in the
        // inbox while they are installed from it), under the margin.
        Assert.False(editor.Space().Fits);
        Assert.Equal(CardEditor.Margin - 4_000_000, editor.Space().Missing);
        // A gizlet-card that does not report it: the compressed size, and the estimate is low.
        var older = new CardEditor(CardInfo.Parse(JsonNode.Parse(Card(""))));
        Assert.Equal(10_000_000, older.InstallOf("io.gizlet.big")!.UnpackedBytes);
        Assert.True(older.Space().Fits);
    }

    [Fact]
    public void ASystemUpdateWaitingOnTheCardIsUndoneAndKeptWithoutItsImage()
    {
        var card = CardInfo.Parse(JsonNode.Parse("""
            {"free_bytes":100000000,
             "plan":{"schema":1,"id":"20261206T120000Z-abcd","changes":[{"op":"system","tag":"v0.5.1","dir":"system-v0.5.1"}]},
             "inbox":[{"name":"plan.json","bytes":300},{"name":"system-v0.5.1","bytes":30000000}]}
            """));
        var editor = new CardEditor(card);
        Assert.NotNull(editor.CardSystem);
        Assert.Equal(editor.CardSystem, editor.System);
        Assert.Equal(30_000_000, editor.CardSystem!.Bytes);
        Assert.Null(editor.CardSystem.Directory);
        Assert.False(editor.Changed);
        editor.SetSystem(null);
        Assert.True(editor.Changed);
        Assert.Empty(editor.Stage(editor.Plan("test", DateTimeOffset.UtcNow)).Directories);
        // Put back as it was: kept in the inbox, nothing copied, nothing to write.
        editor.SetSystem(editor.CardSystem);
        Assert.False(editor.Changed);
        var stage = editor.Stage(editor.Plan("test", DateTimeOffset.UtcNow));
        Assert.True(Assert.Single(stage.Directories).Kept);
        Assert.Equal("""{"name":"system-v0.5.1"}""", stage.Directories[0].ToJson().ToJsonString());
        Assert.Equal(0, editor.Adding);
        // A plan whose system folder is no longer in the inbox cannot be kept.
        var gone = new CardEditor(CardInfo.Parse(JsonNode.Parse("""
            {"free_bytes":100000000,"plan":{"schema":1,"id":"20261206T120000Z-abcd","changes":[{"op":"system","tag":"v0.5.1","dir":"system-v0.5.1"}]},"inbox":[]}
            """)));
        Assert.Null(gone.CardSystem);
    }

    [Fact]
    public void ADevSystemUpdateRoundTripsThroughCardInfoAndCardEditor()
    {
        var devCard = CardInfo.Parse(JsonNode.Parse("""
            {"free_bytes":100000000,
             "plan":{"schema":1,"id":"20270101T120000Z-dev1","changes":[{"op":"system","tag":"v0.43.6-dev.10","dir":"system-v0.43.6-dev.10"}]},
             "inbox":[{"name":"plan.json","bytes":300},{"name":"system-v0.43.6-dev.10","bytes":30000000}]}
            """));
        Assert.False(devCard.PlanUnreadable);
        Assert.NotNull(devCard.Plan);
        var editor = CardEditor.For(devCard, new HashSet<string> { BootInfo.CardInbox });
        Assert.False(editor.Blocked);
        Assert.NotNull(editor.CardSystem);
        Assert.Equal("v0.43.6-dev.10", editor.CardSystem!.Tag);
        Assert.Equal(editor.CardSystem, editor.System);
        Assert.False(editor.Changed);

        // Undo and restore the pending Dev system update cleanly.
        editor.SetSystem(null);
        Assert.True(editor.Changed);
        Assert.Empty(editor.Stage(editor.Plan("test", DateTimeOffset.UtcNow)).Directories);
        editor.SetSystem(editor.CardSystem);
        Assert.False(editor.Changed);
        var stage = editor.Stage(editor.Plan("test", DateTimeOffset.UtcNow));
        Assert.True(Assert.Single(stage.Directories).Kept);
        Assert.Equal("""{"name":"system-v0.43.6-dev.10"}""", stage.Directories[0].ToJson().ToJsonString());
    }

    [Fact]
    public void StagingNeedsItsNewFilesBeforeTheOldOnesGo()
    {
        // 100 MB free and a 500 MB package the plan no longer names: a new 200 MB package, 300 MB unpacked,
        // would fit once the old one is deleted, but stage copies it while the old one is still there.
        var card = new CardInfo { FreeBytes = 100_000_000, Inbox = [new InboxEntry("old.gzl", 500_000_000)] };
        var editor = new CardEditor(card);
        editor.Install(new InstallSource(Install("io.gizlet.a", "1.0.0", 200_000_000, kind: "service"), @"C:\a.gzl", 300_000_000, "A"));
        var space = editor.Space();
        Assert.False(space.Fits);
        Assert.Equal(CardEditor.Margin + 100_000_000, space.Missing);
        // Kept in the inbox, it adds nothing to copy.
        var kept = new CardEditor(new CardInfo { FreeBytes = 100_000_000, Inbox = [new InboxEntry("old.gzl", 500_000_000)] });
        kept.Install(new InstallSource(Install("io.gizlet.a", "1.0.0", 20_000_000, kind: "service"), @"C:\a.gzl", 30_000_000, "A"));
        Assert.True(kept.Space().Fits);
        // An app goes onto the card itself. A write that changes only apps does not stage, so what the inbox no
        // longer names stays until the handheld deletes it at its next start, and frees nothing now.
        var app = new CardEditor(new CardInfo { FreeBytes = 100_000_000, Inbox = [new InboxEntry("old.gzl", 500_000_000)] });
        app.Install(new InstallSource(Install("io.gizlet.a", "1.0.0", 200_000_000), @"C:\a.gzl", 300_000_000, "A"));
        Assert.False(app.InboxChanged);
        Assert.Equal(CardEditor.Margin + 200_000_000, app.Space().Missing);
        // With a system update the write stages first, which deletes it before the app is installed.
        app.SetSystem(new SystemSource("v0.5.1", @"C:\system", 10_000_000));
        Assert.True(app.Space().Fits);
    }

    [Fact]
    public void APlanThisVersionCannotReadIsNotWrittenOver()
    {
        var other = CardInfo.Parse(JsonNode.Parse("""{"free_bytes":1000000000,"plan":{"schema":4,"id":"20261206T120000Z-abcd","changes":[]}}"""));
        Assert.Null(other.Plan);
        Assert.True(other.PlanUnreadable);
        Assert.True(new CardEditor(other).Blocked);
        var unknown = CardInfo.Parse(JsonNode.Parse("""{"free_bytes":1000000000,"plan":{"schema":1,"id":"20261206T120000Z-abcd","changes":[{"op":"reboot"}]}}"""));
        Assert.Equal(1, unknown.Plan!.Unreadable);
        Assert.True(unknown.PlanUnreadable);
        var editor = new CardEditor(unknown);
        Assert.True(editor.Blocked);
        // Reading it is not a change to write.
        Assert.False(editor.Changed);
        var readable = CardInfo.Parse(JsonNode.Parse("""{"free_bytes":1000000000,"plan":{"schema":1,"id":"20261206T120000Z-abcd","changes":[]}}"""));
        Assert.False(readable.PlanUnreadable);
        Assert.False(new CardEditor(readable).Blocked);
        Assert.False(CardInfo.Parse(JsonNode.Parse("""{"free_bytes":1}""")).PlanUnreadable);
    }

    [Fact]
    public void AnOpenCardIsFollowedByItsReaderAndMedia()
    {
        var disk = new DiskInfo
        {
            Number = 3, DevicePath = @"\\?\usbstor#disk&ven_sandisk#1", Size = 32_000_000_000, Bus = DiskBus.Usb, Vendor = "SanDisk", Product = "SD Card",
            Serial = "1", MediaChangeCount = 4, ArrivedAt = 99,
            Volumes = [new DiskVolume { GuidPath = @"\\?\Volume{a}\", Label = "GIZLETBOOT", FileSystem = "FAT", Serial = 0x1234 }],
        };
        var open = DiskIdentity.Of(disk);
        // Its volumes locked by the helper, Windows tells no label or serial for them.
        var locked = DiskIdentity.Of(disk with { Volumes = [new DiskVolume { GuidPath = @"\\?\Volume{a}\" }] });
        Assert.False(open.SameAs(locked));
        Assert.True(open.SameMedia(locked));
        Assert.False(open.SameMedia(DiskIdentity.Of(disk with { MediaChangeCount = 5 })));
        Assert.False(open.SameMedia(DiskIdentity.Of(disk with { ArrivedAt = 100 })));
        Assert.False(open.SameMedia(DiskIdentity.Of(disk with { DevicePath = @"\\?\usbstor#disk&ven_sandisk#2" })));
        Assert.False(open.SameMedia(DiskIdentity.Of(disk with { Number = 4 })));
    }

    [Fact]
    public void GivesGizletCardTheHelpersOwnHandle()
    {
        Assert.Equal(["--handle", "1234", "--offset", "352321536", "serve"], CardTool.ServeArguments(1234, 688128L * 512));
        Assert.Throws<ArgumentOutOfRangeException>(() => CardTool.ServeArguments(0, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => CardTool.ServeArguments(-1, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => CardTool.ServeArguments(4, -512));
    }

    [Fact]
    public void AnAbortStopsWhatWasReadBeforeItOnly()
    {
        using var aborts = new AbortSignal();
        var running = aborts.Token;
        var waiting = aborts.Token;
        aborts.Abort();
        var after = aborts.Token;
        Assert.True(running.IsCancellationRequested);
        Assert.True(waiting.IsCancellationRequested);
        Assert.Throws<OperationCanceledException>(() => waiting.ThrowIfCancellationRequested());
        Assert.False(after.IsCancellationRequested);
        aborts.Abort();
        Assert.True(after.IsCancellationRequested);
        Assert.False(aborts.Token.IsCancellationRequested);
    }

    [Fact]
    public async Task EventsFromTheFirstLineReachTheirHandler()
    {
        // The helper's "ready" may be read before anyone could subscribe; given to the constructor, it is not lost.
        var seen = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var client = new CardClient(new StringReader("{\"event\":\"ready\"}\n"), TextWriter.Null, line => seen.TrySetResult(Nodes.Text(line["event"])!));
        Assert.Equal("ready", await seen.Task.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task AFailedEjectIsAnError()
    {
        using var fake = new FakeCard();
        fake.Card.EjectFails = true;
        Assert.Equal(CardToolException.NotEjected, (await Assert.ThrowsAsync<CardToolException>(() => fake.Client.EjectAsync())).Code);
        Assert.False(fake.Card.Ejected);
        Assert.False(fake.Client.IsClosed);
        fake.Card.EjectFails = false;
        await fake.Client.EjectAsync();
        Assert.True(fake.Card.Ejected);
    }

    [Fact]
    public async Task WritesTheSameCardAgainKeepingWhatIsPending()
    {
        using var temp = new TempDirectory();
        var card = FakeCard.Sample();
        card.VerifyHostFiles = false;
        var live = Install("io.gizlet.live", "0.9.1", 41_000_000, favorite: true);
        var share = Install("io.gizlet.share", "1.0.3", 13_000_000, favorite: true, kind: "service");
        using (var first = new FakeCard(card))
        {
            await first.Client.OpenAsync();
            var editor = new CardEditor(await first.Client.InfoAsync());
            editor.Install(new InstallSource(live, temp.Combine("live.gzl"), 50_000_000, "Live"));
            editor.Uninstall("io.gizlet.hello");
            editor.Install(new InstallSource(share, temp.Combine("share.gzl"), 20_000_000, "Share"));
            Assert.True((await first.Client.CheckAsync()).Ok);
            await first.Client.StageAsync(editor.Stage(editor.Plan("test", DateTimeOffset.UtcNow)));
            await AppChanges.MakeAsync(first.Client, editor.Apps);
            Assert.True((await first.Client.CloseAsync()).Ok);
            await first.Client.EjectAsync();
        }
        using var second = new FakeCard(card);
        await second.Client.OpenAsync();
        var again = new CardEditor(await second.Client.InfoAsync());
        Assert.Equal(Pending.None, again.PendingFor("io.gizlet.hello"));
        Assert.False(again.IsInstalled("io.gizlet.hello"));
        Assert.True(again.IsInstalled("io.gizlet.live"));
        Assert.Equal(Pending.Install, again.PendingFor("io.gizlet.share"));
        again.Uninstall("io.gizlet.tailscale");
        Assert.True(again.Changed);
        Assert.True(again.Space().Fits);
        Assert.True((await second.Client.CheckAsync()).Ok);
        await second.Client.StageAsync(again.Stage(again.Plan("test", DateTimeOffset.UtcNow)));
        Assert.True((await second.Client.CloseAsync()).Ok);
        await second.Client.EjectAsync();
        Assert.Equal(2, InboxPlan.Parse(card.Plan!)!.Changes.Count);
    }

    static int Count(MemoryCard card, string op)
    {
        lock (card.Operations) return card.Operations.Count(o => o == op);
    }

    [Fact]
    public async Task AFileOperationHoldsTheCardAndACloseFollowsIt()
    {
        using var fake = new FakeCard();
        var session = new CardSession(fake.Client);
        var changes = 0;
        session.BusyChanged += (_, _) => Interlocked.Increment(ref changes);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var copying = session.RunAsync(async () =>
        {
            await fake.Client.ListAsync("profiles/a1b2c3/home");
            await release.Task;
            await fake.Client.ListAsync("profiles/a1b2c3/home/Music");
        });
        Assert.True(session.Busy);
        // The page is left: the close waits for the copy.
        session.CloseWhenIdle();
        await Task.Delay(200);
        Assert.Equal(0, Count(fake.Card, "close"));
        release.SetResult();
        await copying;
        Assert.False(session.Busy);
        Assert.Equal(2, changes);
        // It follows the copy's end on its own, once.
        for (var i = 0; i < 200 && Count(fake.Card, "close") == 0; i++) await Task.Delay(25);
        await Task.Delay(100);
        Assert.Equal(1, Count(fake.Card, "close"));
        var ls = Count(fake.Card, "ls");
        Assert.Equal(2, ls);

        // Back on the page before the copy ends: the card stays open.
        var again = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = session.RunAsync(() => again.Task);
        session.CloseWhenIdle();
        session.KeepOpen();
        again.SetResult();
        await second;
        await Task.Delay(200);
        Assert.Equal(1, Count(fake.Card, "close"));
    }

    [Fact]
    public async Task ACloseOrEjectRunningIsAwaitedNotSentAgain()
    {
        var card = FakeCard.Sample();
        using var fake = new FakeCard(card);
        var session = new CardSession(fake.Client);
        var first = session.CloseAsync();
        var second = session.CloseAsync();
        Assert.Same(first, second);
        await first;
        Assert.Equal(1, Count(card, "close"));
        // Done: the next close is a new one.
        await session.CloseAsync();
        Assert.Equal(2, Count(card, "close"));
        var eject = session.EjectAsync();
        Assert.Same(eject, session.EjectAsync());
        await eject;
        Assert.True(card.Ejected);
        Assert.Equal(1, Count(card, "eject"));
    }

    [Fact]
    public void AChangeIsPendingForOneIdAtATime()
    {
        var card = new CardInfo { Packages = [new CardPackage { Kind = "service", Id = "io.gizlet.s", Name = "S", Version = "1.0.0" }] };
        var editor = new CardEditor(card);
        editor.Uninstall("io.gizlet.s");
        Assert.Equal(Pending.Uninstall, editor.PendingFor("io.gizlet.s"));
        Assert.Equal("service", editor.Uninstalls[0].Kind);
        editor.Install(new InstallSource(Install("io.gizlet.s", "1.1.0", kind: "service"), @"C:\s.gzl", 1000, "S"));
        Assert.Equal(Pending.Update, editor.PendingFor("io.gizlet.s"));
        Assert.Empty(editor.Uninstalls);
        Assert.Equal((0, 0, 1, false), editor.Counts);
        Assert.Throws<GizletException>(() => editor.Uninstall("io.gizlet.missing"));
    }

    [Fact]
    public void PlanChangesAreCheckedAsTheHandheldChecksThem()
    {
        Assert.True(Install("io.gizlet.a", "1.0.0").Valid);
        Assert.True(Install("io.gizlet.a", "1.0.0", repo: null).Valid);
        Assert.False((Install("io.gizlet.a", "1.0.0") with { Channel = null }).Valid);
        Assert.False((Install("io.gizlet.a", "1.0.0") with { File = "../x.gzl" }).Valid);
        Assert.False((Install("io.gizlet.a", "1.0.0") with { Sha256 = "x" }).Valid);
        Assert.False((Install("Bad", "1.0.0")).Valid);
        Assert.True(new SystemSource("v0.5.1", null, 0).Change.Valid);
        Assert.True(new SystemSource("v0.43.6-dev.10", null, 0).Change.Valid);
        Assert.True(new SystemSource("v0.43.6-dev.0", null, 0).Change.Valid);
        Assert.False(new SystemSource("v0.43.6-dev.01", null, 0).Change.Valid);
        Assert.False(new SystemSource("v0.43.6-alpha.1", null, 0).Change.Valid);
        Assert.False((new SystemSource("v0.5.1", null, 0).Change with { Dir = "system-v0.5.2" }).Valid);
        var json = Install("io.gizlet.a", "1.0.0", repo: null).ToJson();
        Assert.False(json.ContainsKey("repo"));
        Assert.False(json.ContainsKey("favorite"));
    }

    [Fact]
    public async Task BrowsesAndCopiesHomeFolders()
    {
        using var temp = new TempDirectory();
        using var fake = new FakeCard();
        var ct = TestContext.Current.CancellationToken;
        var home = CardPaths.Home("a1b2c3", ["Music"]);
        var entries = await fake.Client.ListAsync(home, ct);
        Assert.Equal(["Sunny Day.mp3", "Jay"], entries.Select(e => e.Name));
        Assert.True(entries[1].IsDirectory);
        Assert.Equal(5000, entries[0].Bytes);

        var song = temp.Combine("Song.mp3");
        File.WriteAllBytes(song, new byte[1234]);
        var put = await fake.Client.PutAsync(song, home, cancellationToken: ct);
        Assert.Equal(1, put.Files);
        await fake.Client.PutAsync(song, home, cancellationToken: ct);
        Assert.Contains("Song (2).mp3", (await fake.Client.ListAsync(home, ct)).Select(e => e.Name));

        var export = temp.Combine("out");
        Directory.CreateDirectory(export);
        var copy = await fake.Client.GetAsync(CardPaths.Home("a1b2c3", ["Music"]), Path.Combine(export, "Music"), cancellationToken: ct);
        Assert.Equal(3, copy.Files);
        Assert.True(File.Exists(Path.Combine(export, "Music", "Song (2).mp3")));
        var exists = await Assert.ThrowsAsync<CardToolException>(() => fake.Client.GetAsync(home, Path.Combine(export, "Music"), cancellationToken: ct));
        Assert.Equal(CardToolException.Exists, exists.Code);

        await fake.Client.RemoveAsync(CardPaths.Home("a1b2c3", ["Music", "Song.mp3"]), ct);
        Assert.DoesNotContain("Song.mp3", (await fake.Client.ListAsync(home, ct)).Select(e => e.Name));
        var forbidden = await Assert.ThrowsAsync<CardToolException>(() => fake.Client.RemoveAsync("profiles/a1b2c3/home", ct));
        Assert.Equal(CardToolException.Forbidden, forbidden.Code);
        var check = await fake.Client.CloseAsync(ct);
        Assert.True(check.Ok);
    }

    [Fact]
    public async Task ReportsWhatIsMissingWhenThereIsNoSpace()
    {
        using var temp = new TempDirectory();
        using var fake = new FakeCard();
        fake.Card.Capacity = fake.Card.Baseline + 1000;
        var big = temp.Combine("big.bin");
        File.WriteAllBytes(big, new byte[5000]);
        var error = await Assert.ThrowsAsync<CardToolException>(() => fake.Client.PutAsync(big, CardPaths.Home("a1b2c3", []), cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(CardToolException.NoSpace, error.Code);
        Assert.Equal(5000, error.Needed);
        Assert.True(error.Free < 1000);
    }

    [Fact]
    public async Task ProgressAndEventsReachTheirListeners()
    {
        var toClient = new Pipe();
        var fromClient = new Pipe();
        using var client = new CardClient(new StreamReader(toClient.Reader.AsStream()), new StreamWriter(fromClient.Writer.AsStream()) { AutoFlush = true });
        var events = new List<string>();
        client.Event += e => events.Add(Nodes.Text(e["event"]) ?? "");
        var server = new StreamWriter(toClient.Writer.AsStream()) { AutoFlush = true };
        var requests = new StreamReader(fromClient.Reader.AsStream());
        var progress = new List<CardProgress>();
        var pending = client.RequestAsync("check", progress: new SyncProgress<CardProgress>(progress.Add), cancellationToken: TestContext.Current.CancellationToken);
        var line = JsonNode.Parse((await requests.ReadLineAsync(TestContext.Current.CancellationToken))!)!;
        Assert.Equal("check", line["op"]!.GetValue<string>());
        var id = line["id"]!.GetValue<long>();
        await server.WriteLineAsync("""{"event":"ready"}""");
        await server.WriteLineAsync($$$"""{"id":{{{id}}},"progress":{"done":1,"total":2,"name":"x"}}""");
        await server.WriteLineAsync($$$"""{"id":{{{id}}},"ok":false,"error":{"code":"fs_errors","message":"bad bitmap"}}""");
        var error = await Assert.ThrowsAsync<CardToolException>(() => pending);
        Assert.Equal(CardToolException.FsErrors, error.Code);
        Assert.Equal([new CardProgress(1, 2, "x")], progress);
        Assert.Equal(["ready"], events);
        server.Close();
        await client.Ended.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal(CardToolException.Closed, (await Assert.ThrowsAsync<CardToolException>(() => client.CheckAsync(TestContext.Current.CancellationToken))).Code);
    }

    sealed class SyncProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }

    [Fact]
    public void ReadsTheHandheldsResults()
    {
        var results = CardResults.Parse(JsonNode.Parse("""
            {"schema":1,"plan":"20261207T093012Z-7f3a","from":"Gizlet for macOS 0.2.0","started":"2026-12-07T09:41:02Z","finished":"2026-12-07T09:42:31Z",
             "results":[{"op":"uninstall","id":"io.gizlet.hello","status":"done"},{"op":"install","id":"io.gizlet.live","version":"0.9.1","status":"done"},
                        {"op":"install","id":"io.gizlet.pixel","version":"0.2.0","status":"rejected","code":"tier"},
                        {"op":"system","tag":"v0.5.1","status":"deferred","code":"running"}]}
            """))!;
        Assert.Equal(2, results.DoneCount);
        Assert.Equal(1, results.RejectedCount);
        Assert.Equal(1, results.DeferredCount);
        Assert.Equal(new DateTimeOffset(2026, 12, 7, 9, 42, 31, TimeSpan.Zero), results.Finished);
        Assert.Equal("tier", results.Results[2].Code);
        Assert.Equal("v0.5.1", results.Results[3].Tag);
        Assert.Null(CardResults.Parse(null));
    }

    [Fact]
    public void RelaysOnlyWhatEachOperationTakes()
    {
        var put = CardRelay.Parse("""{"id":3,"op":"put","src":"C:\\Users\\me\\Music","path":"profiles/a1/home","extra":"x","dest":"C:\\Windows"}""");
        Assert.Equal(["id", "op", "src", "path"], put.Body.Select(p => p.Key));
        var get = CardRelay.Parse("""{"id":4,"op":"get","path":"profiles/a1/home/x","dest":"D:\\out\\x","names":"macos"}""");
        Assert.Equal("windows", get.Text("names"));
        var stage = CardRelay.Parse($$"""{"id":5,"op":"stage","plan":null,"files":[{"name":"a.gzl","src":"C:\\c\\a.gzl","size":3,"sha256":"{{new string('A', 64)}}","x":1}],"dirs":[{"name":"system-v0.5.1","src":"C:\\s"}]}""");
        Assert.Equal(new string('a', 64), Nodes.Text(stage.Body["files"]![0]!["sha256"]));
        Assert.False(stage.Body["files"]![0]!.AsObject().ContainsKey("x"));
        // The keep form: no src, so nothing on this PC is read.
        var keep = CardRelay.Parse($$"""{"id":6,"op":"stage","plan":null,"files":[{"name":"a.gzl","size":3,"sha256":"{{new string('a', 64)}}"},{"name":"b.gzl","src":null,"size":4,"sha256":"{{new string('b', 64)}}"}],"dirs":[{"name":"system-v0.5.1"}]}""");
        Assert.Equal(["name", "size", "sha256"], keep.Body["files"]![0]!.AsObject().Select(p => p.Key));
        Assert.False(keep.Body["files"]![1]!.AsObject().ContainsKey("src"));
        Assert.Equal(["name"], keep.Body["dirs"]![0]!.AsObject().Select(p => p.Key));
        Assert.Equal("abort", CardRelay.Parse("""{"op":"abort"}""").Op);
        foreach (var bad in new[]
        {
            """{"id":1,"op":"grow"}""",
            """{"id":1,"op":"shell"}""",
            """{"op":"info"}""",
            """{"id":-1,"op":"info"}""",
            """{"id":1,"op":"put","src":"\\\\server\\share\\x","path":"profiles/a/home"}""",
            """{"id":1,"op":"put","src":"C:\\x\\..\\Windows","path":"profiles/a/home"}""",
            """{"id":1,"op":"put","src":"relative","path":"profiles/a/home"}""",
            """{"id":1,"op":"get","path":"device/settings","dest":"C:\\x"}""",
            """{"id":1,"op":"stage","files":[{"name":"../plan.json","src":"C:\\a","size":1,"sha256":"00"}]}""",
            """{"id":1,"op":"stage","plan":"text"}""",
            """{"id":1,"op":"system","image_path":"C:\\a.img","image_size":0,"image_sha256":"x"}""",
            "not json",
        })
        {
            Assert.Throws<FormatException>(() => CardRelay.Parse(bad));
        }
        Assert.True(CardRelay.IsHostPath(@"C:\Users\me\file.txt"));
        Assert.False(CardRelay.IsHostPath(@"C:\Users\me\file.txt:stream"));
        Assert.False(CardRelay.IsHostPath(@"\\?\C:\x"));
    }

    static readonly string[] HostileNames =
    [
        "C:payload.gzl", "C:", "a:b", "con.gzl", "CON", "nul.txt", "Aux", "PRN.tar.gz", "COM1.txt", "com9", "LPT1", "COM¹.gzl", "CONIN$", "conout$.x", "con .txt",
        "a.gzl.", "a.gzl ", "..", ".", ".hidden", "plan.json", "plan.json.new", "results.json",
        "a\\b", "a/b", "\\x", "/x", "a\u0001b", "a\nb", "a\u007fb", "a*b", "a?b", "a|b", "a<b", "a>b", "a\"b", "",
        new string('a', 241), new string('é', 121),
    ];

    [Fact]
    public void RefusesHostileInboxNames()
    {
        foreach (var bad in HostileNames)
        {
            Assert.False(InboxNames.IsValid(bad), bad);
            Assert.False(PlanChange.IsPlainName(bad), bad);
            // A name from the pipe, for a file or a folder, staged or kept: refused before anything is copied.
            var file = new JsonObject { ["name"] = bad, ["src"] = @"C:\c\a.gzl", ["size"] = 1, ["sha256"] = new string('a', 64) };
            var kept = new JsonObject { ["name"] = bad, ["size"] = 1, ["sha256"] = new string('a', 64) };
            var dir = new JsonObject { ["name"] = bad, ["src"] = @"C:\s" };
            foreach (var (files, dirs) in new (JsonArray, JsonArray)[] { ([file], []), ([kept], []), ([], [dir]), ([], [new JsonObject { ["name"] = bad }]) })
            {
                var line = new JsonObject { ["id"] = 1, ["op"] = "stage", ["plan"] = null, ["files"] = files, ["dirs"] = dirs }.ToJsonString();
                Assert.Throws<FormatException>(() => CardRelay.Parse(line));
            }
        }
        foreach (var good in new[] { "a1b2c3-io.gizlet.demo-1.0.0.gzl", "system-v0.5.1", "console.gzl", "COM10.txt", "con-x", "a b.gzl", "录音.gzl", new string('a', 240), new string('é', 120) })
        {
            Assert.True(InboxNames.IsValid(good), good);
        }
        // A plain Windows name may start with a dot; an inbox name may not.
        Assert.True(InboxNames.IsWindowsName(".hidden"));
        Assert.False(InboxNames.IsWindowsName("C:payload.gzl"));
    }

    [Fact]
    public void RefusesHostilePathsOnThisPc()
    {
        foreach (var bad in new[]
        {
            @"C:payload.gzl", @"C:", @"C:\", @"C:\x\", @"C:\x\\y", @"C:\x\C:y", @"C:\x\con", @"C:\x\COM1.txt", @"C:\x\a.", @"C:\x\a ",
            @"C:\x\..\y", @"C:\x\.\y", "C:\\x\\a\u0001", @"C:/x", @"\\server\share\x", @"\\?\C:\x", @"\\.\PhysicalDrive0", @"1:\x", "C:\\x\\a\0b",
        })
        {
            Assert.False(CardRelay.IsHostPath(bad), bad);
            foreach (var line in new[]
            {
                new JsonObject { ["id"] = 1, ["op"] = "put", ["src"] = bad, ["path"] = "profiles/a1/home" },
                new JsonObject { ["id"] = 1, ["op"] = "get", ["path"] = "profiles/a1/home/x", ["dest"] = bad },
                new JsonObject { ["id"] = 1, ["op"] = "stage", ["plan"] = null, ["files"] = new JsonArray(new JsonObject { ["name"] = "a.gzl", ["src"] = bad, ["size"] = 1, ["sha256"] = new string('a', 64) }), ["dirs"] = new JsonArray() },
                new JsonObject { ["id"] = 1, ["op"] = "stage", ["plan"] = null, ["files"] = new JsonArray(), ["dirs"] = new JsonArray(new JsonObject { ["name"] = "system-v0.5.1", ["src"] = bad }) },
            })
            {
                Assert.Throws<FormatException>(() => CardRelay.Parse(line.ToJsonString()));
            }
        }
        Assert.True(CardRelay.IsHostPath(@"D:\Music\12_30 录音.mp3"));
        Assert.True(CardRelay.IsHostPath(@"C:\Users\me\.config"));
    }

    [Fact]
    public void CardRequestsRoundTripAndAreChecked()
    {
        var request = new CardHelperRequest { Disk = new DiskIdentity { Number = 3, DevicePath = @"\\?\usbstor#disk", Size = 32_000_000_000 }, Pipe = "gizlet-card-0123456789abcdef", Language = "zh-CN" };
        var decoded = CardHelperRequest.Decode(request.Encode());
        Assert.True(decoded.Disk.SameAs(request.Disk));
        Assert.Equal("zh-CN", decoded.Language);
        Assert.Throws<FormatException>(() => CardHelperRequest.Decode((request with { Pipe = "gizlet-flash-0123" }).Encode()));
        Assert.Throws<FormatException>(() => CardHelperRequest.Decode((request with { Schema = 2 }).Encode()));
    }

    [Fact]
    public void NamesFilesForWindows()
    {
        Assert.Equal("12_30 录音.mp3", HostNames.ForWindows("12:30 录音.mp3"));
        Assert.Equal("a_b_c_d_e_f_g_h_", HostNames.ForWindows("a\\b*c?d\"e<f>g|h\u0001"));
        Assert.Equal("name_", HostNames.ForWindows("name."));
        Assert.Equal("_CON.txt", HostNames.ForWindows("CON.txt"));
        // Every name Windows keeps for a device is renamed, by the rule the helper checks the name with, so
        // exporting it never fails there.
        foreach (var device in new[] { "CONIN$", "conout$.log", "COM¹.txt", "LPT³", "con .txt", "Aux  .tar.gz", "COM0", "nul" })
        {
            Assert.True(WindowsNames.IsDevice(device), device);
            Assert.False(InboxNames.IsWindowsName(device), device);
            Assert.Equal("_" + device, HostNames.ForWindows(device));
            Assert.True(InboxNames.IsWindowsName(HostNames.ForWindows(device)), device);
            Assert.False(Packages.PackagePath.IsValid("bin/" + device), device);
        }
        foreach (var name in new[] { "CON", "a:b", "name. ", "COM¹.txt", " con", "con-x.txt", "COM10", "\u0001", "." })
        {
            Assert.True(InboxNames.IsWindowsName(HostNames.ForWindows(name)), name);
        }
        Assert.Equal(" con", HostNames.ForWindows(" con"));
        Assert.Equal("COM10", HostNames.ForWindows("COM10"));
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Path.Combine("out", "a.txt"), Path.Combine("out", "a (2).txt") };
        Assert.Equal(Path.Combine("out", "A (3).txt"), HostNames.Unique("out", "A.txt", taken.Contains));
        Assert.Equal(Path.Combine("out", "b"), HostNames.Unique("out", "b", taken.Contains));
    }

    [Fact]
    public void HomePathsStayInAHome()
    {
        Assert.Equal("profiles/a1b2c3/home/Music/x.mp3", CardPaths.Home("a1b2c3", ["Music", "x.mp3"]));
        Assert.Throws<ArgumentException>(() => CardPaths.Home("a1b2c3", [".."]));
        Assert.Throws<ArgumentException>(() => CardPaths.Home("a1b2c3", ["a/b"]));
        Assert.Throws<ArgumentException>(() => CardPaths.Home("../x", []));
    }

    [Fact]
    public void ReadsTheBootPartition()
    {
        using var temp = new TempDirectory();
        File.WriteAllText(temp.Combine("gizlet.log"), "== Gizlet OS boot log\n[    0.000000] Booting Linux\n[    0.000000] Machine model: R36S V30\n");
        File.WriteAllText(temp.Combine("features"), "card-inbox\n# comment\nother\n");
        var boot = BootInfo.Read(temp.Path);
        Assert.Equal("R36S V30", boot.Model);
        Assert.Equal("R36S V30", boot.MachineModel);
        File.WriteAllText(temp.Combine("gizlet.log"), "[    0.000000] Machine model: Game Console R36S V30\n[    0.000000] Machine model: other\n");
        Assert.Equal("Game Console R36S V30", BootInfo.Read(temp.Path).MachineModel);
        Assert.Equal("R36S V30", BootInfo.Read(temp.Path).Model);
        Assert.Equal("R36MAX2 (1024x768)", BootInfo.Display("R36MAX2 (1024x768)"));
        Assert.True(boot.Manageable);
        Assert.NotNull(boot.LastBoot);
        File.Delete(temp.Combine("features"));
        Assert.False(BootInfo.Read(temp.Path).Manageable);
        Assert.Null(BootInfo.Read(temp.Combine("missing")).Model);
    }

    [Fact]
    public void BoardCatalogSupportsAutoAndResolvesDefaultSelection()
    {
        // Omitted supports_auto defaults to true (backwards compatibility with RK3326 boards.json).
        var legacy = BoardCatalog.TryParse("""{"schema_version":1,"default_dtb":"r36s-v30.dtb","boards":[{"id":"r36s","dtb":"r36s-v30.dtb","name":"R36S"}]}"""u8);
        Assert.NotNull(legacy);
        Assert.True(legacy.SupportsAuto);
        Assert.Equal(BoardSelection.Auto, legacy.DefaultSelection);
        Assert.Equal(BoardSelection.Auto, legacy.ResolveSelection(BoardSelection.Auto));
        Assert.Equal("r36s-v30.dtb", legacy.ResolveSelection("R36S-V30.DTB"));
        Assert.Equal(BoardSelection.Auto, legacy.ResolveSelection("missing.dtb"));

        // H700/A133 catalogs set supports_auto=false and resolve "auto" or unknown DTBs to default_dtb.
        var manual = BoardCatalog.TryParse("""{"schema_version":1,"default_dtb":"sun50i-h700-anbernic-rg35xx-plus.dtb","supports_auto":false,"boards":[{"id":"rg35xx-plus","dtb":"sun50i-h700-anbernic-rg35xx-plus.dtb","name":"Anbernic RG35XX Plus"},{"id":"rg40xx-h","dtb":"sun50i-h700-anbernic-rg40xx-h.dtb","name":"Anbernic RG40XX H"}]}"""u8);
        Assert.NotNull(manual);
        Assert.False(manual.SupportsAuto);
        Assert.Equal("sun50i-h700-anbernic-rg35xx-plus.dtb", manual.DefaultSelection);
        Assert.Equal("sun50i-h700-anbernic-rg35xx-plus.dtb", manual.ResolveSelection(BoardSelection.Auto));
        Assert.Equal("sun50i-h700-anbernic-rg35xx-plus.dtb", manual.ResolveSelection(null));
        Assert.Equal("sun50i-h700-anbernic-rg40xx-h.dtb", manual.ResolveSelection("sun50i-h700-anbernic-rg40xx-h.dtb"));
        Assert.Equal("sun50i-h700-anbernic-rg35xx-plus.dtb", manual.ResolveSelection("r36s-v30.dtb"));

        // Update System override resolution returns null unless an explicit valid override is set.
        Assert.Null(legacy.ResolveUpdateSelection(null));
        Assert.Null(legacy.ResolveUpdateSelection(""));
        Assert.Equal(BoardSelection.Auto, legacy.ResolveUpdateSelection(BoardSelection.Auto));
        Assert.Equal("r36s-v30.dtb", legacy.ResolveUpdateSelection("R36S-V30.DTB"));
        Assert.Null(legacy.ResolveUpdateSelection("sun50i-h700-anbernic-rg40xx-h.dtb"));
        Assert.Null(manual.ResolveUpdateSelection(null));
        Assert.Null(manual.ResolveUpdateSelection(BoardSelection.Auto));
        Assert.Equal("sun50i-h700-anbernic-rg40xx-h.dtb", manual.ResolveUpdateSelection("sun50i-h700-anbernic-rg40xx-h.dtb"));
        Assert.Null(manual.ResolveUpdateSelection("r36s-v30.dtb"));

        // Malformed boards.json with null boards is safely rejected without throwing.
        Assert.Null(BoardCatalog.TryParse("""{"supports_auto":false,"boards":null}"""u8));
        var normalized = BoardCatalog.TryParse("""{"supports_auto":false,"default_dtb":null,"boards":[null,{"id":null,"dtb":"sun50i-h700-anbernic-rg40xx-h.dtb","name":null,"hint":null,"root":null}]}"""u8);
        Assert.NotNull(normalized);
        Assert.False(normalized.SupportsAuto);
        Assert.Single(normalized.Boards);
        Assert.Equal("sun50i-h700-anbernic-rg40xx-h.dtb", normalized.DefaultSelection);

        // CardBootLogs.ReadBoardConfig defaults missing/empty selection.txt to catalog.DefaultSelection
        // and does not throw when a card carries a malformed boards.json.
        using var temp = new TempDirectory();
        var dtbs = Directory.CreateDirectory(temp.Combine("dtbs"));
        File.WriteAllText(Path.Combine(dtbs.FullName, "boards.json"), """{"supports_auto":false,"boards":null}""");
        File.WriteAllBytes(Path.Combine(dtbs.FullName, "sun50i-h700-anbernic-rg35xx-plus.dtb"), [0xd0, 0x0d, 0xfe, 0xed]);
        var malformedCfg = CardBootLogs.ReadBoardConfig(new BootLogVolume(temp.Path, null, CardBootLogs.GizletBootLabel));
        Assert.NotNull(malformedCfg);
        Assert.Null(malformedCfg.Catalog);
        Assert.Equal(BoardSelection.Auto, malformedCfg.Selection);

        File.WriteAllText(Path.Combine(dtbs.FullName, "boards.json"),
            """{"schema_version":1,"default_dtb":"sun50i-h700-anbernic-rg35xx-plus.dtb","supports_auto":false,"boards":[{"id":"rg35xx-plus","dtb":"sun50i-h700-anbernic-rg35xx-plus.dtb","name":"Anbernic RG35XX Plus"}]}""");
        var cfg = CardBootLogs.ReadBoardConfig(new BootLogVolume(temp.Path, null, CardBootLogs.GizletBootLabel));
        Assert.NotNull(cfg);
        Assert.Equal("sun50i-h700-anbernic-rg35xx-plus.dtb", cfg.Selection);
        Assert.Null(cfg.InvalidToken);

        File.WriteAllText(Path.Combine(dtbs.FullName, "selection.txt"), "bad/path\n");
        var badCfg = CardBootLogs.ReadBoardConfig(new BootLogVolume(temp.Path, null, CardBootLogs.GizletBootLabel));
        Assert.NotNull(badCfg);
        Assert.Equal("sun50i-h700-anbernic-rg35xx-plus.dtb", badCfg.Selection);
        Assert.Equal("bad/path", badCfg.InvalidToken);
    }

    [Fact]
    public void DetectsCardSoCAndH700MemoryVariantFromBootPartition()
    {
        // 1. dtbs/boards.json PARTUUID root distinguishes H700 LPDDR4 (48373030) vs LPDDR3 (48373033),
        //    A133 (41313333), RK3566 (33353636), and RK3326 (36335030, even with /dev/mmcblk1p2 mixed in).
        using (var lpddr3 = new TempDirectory())
        {
            var dtbs = Directory.CreateDirectory(lpddr3.Combine("dtbs"));
            File.WriteAllText(Path.Combine(dtbs.FullName, "boards.json"),
                """{"schema_version":1,"supports_auto":false,"default_dtb":"sun50i-h700-anbernic-rg35xx-plus.dtb","boards":[{"id":"rg35xx-pro","dtb":"sun50i-h700-anbernic-rg35xx-pro.dtb","name":"Anbernic RG35XX Pro","root":"PARTUUID=48373033-02"}]}""");
            File.WriteAllText(Path.Combine(dtbs.FullName, "selection.txt"), "sun50i-h700-anbernic-rg35xx-pro.dtb\n");
            File.WriteAllBytes(Path.Combine(dtbs.FullName, "sun50i-h700-anbernic-rg35xx-pro.dtb"), [0]);
            var boot = BootInfo.Read(lpddr3.Path);
            Assert.Equal(OsImages.H700Lpddr3, boot.Board);
            Assert.Equal(OsImages.H700Lpddr3, boot.BoardConfig?.Catalog?.DetectedBoard);

            // MatchingCardSelection preserves H700 DTBs across LPDDR4 <-> LPDDR3, but returns null cross-SoC.
            var lpddr4Catalog = BoardCatalog.TryParse("""{"schema_version":1,"supports_auto":false,"default_dtb":"sun50i-h700-anbernic-rg35xx-plus.dtb","boards":[{"id":"rg35xx-plus","dtb":"sun50i-h700-anbernic-rg35xx-plus.dtb","name":"Anbernic RG35XX Plus","root":"PARTUUID=48373030-02"},{"id":"rg35xx-pro","dtb":"sun50i-h700-anbernic-rg35xx-pro.dtb","name":"Anbernic RG35XX Pro","root":"PARTUUID=48373030-02"}]}"""u8)!;
            var rkCatalog = BoardCatalog.TryParse("""{"schema_version":1,"supports_auto":true,"default_dtb":"r36s-v30.dtb","boards":[{"id":"r36s-v30","dtb":"r36s-v30.dtb","name":"R36S V30","root":"PARTUUID=36335030-02"}]}"""u8)!;
            Assert.Equal("sun50i-h700-anbernic-rg35xx-pro.dtb", lpddr4Catalog.MatchingCardSelection(boot.BoardConfig, boot.Board));
            Assert.Null(rkCatalog.MatchingCardSelection(boot.BoardConfig, boot.Board));
        }

        var rkCatalogMixed = BoardCatalog.TryParse("""{"schema_version":1,"supports_auto":true,"default_dtb":"r36s-v30.dtb","boards":[{"id":"r36max2","dtb":"r36max-1024.dtb","name":"R36MAX2","root":"/dev/mmcblk1p2"},{"id":"r36s-v30","dtb":"r36s-v30.dtb","name":"R36S V30","root":"PARTUUID=36335030-02"}]}"""u8)!;
        Assert.Equal(OsImages.Rk3326, rkCatalogMixed.DetectedBoard);

        var rk3566Catalog = BoardCatalog.TryParse("""{"schema_version":1,"supports_auto":false,"default_dtb":"rg353v.dtb","boards":[{"id":"rg353v","dtb":"rg353v.dtb","name":"Anbernic RG353V","root":"PARTUUID=33353636-02"}]}"""u8)!;
        Assert.Equal(OsImages.Rk3566, rk3566Catalog.DetectedBoard);

        // 2. Binary U-Boot header + ASCII PARTUUID in boot.scr.
        using (var scrDir = new TempDirectory())
        {
            byte[] header = [0x27, 0x05, 0x19, 0x56, 0xFF, 0xFE, 0x00, 0x80];
            File.WriteAllBytes(scrDir.Combine("boot.scr"), [.. header, .. Encoding.UTF8.GetBytes("setenv gizlet_root PARTUUID=48373033-02\n")]);
            Assert.Equal(OsImages.H700Lpddr3, BootInfo.Read(scrDir.Path).Board);

            File.WriteAllBytes(scrDir.Combine("boot.scr"), [.. header, .. Encoding.UTF8.GetBytes("setenv gizlet_root PARTUUID=48373030-02\n")]);
            Assert.Equal(OsImages.H700, BootInfo.Read(scrDir.Path).Board);
        }

        // 2b. Rootless H700 boards.json must not shadow an explicit LPDDR3 PARTUUID in boot.scr.
        using (var rootlessDir = new TempDirectory())
        {
            var dtbs = Directory.CreateDirectory(rootlessDir.Combine("dtbs"));
            File.WriteAllText(Path.Combine(dtbs.FullName, "boards.json"),
                """{"schema_version":1,"supports_auto":false,"default_dtb":"sun50i-h700-anbernic-rg35xx-plus.dtb","boards":[{"id":"rg35xx-pro","dtb":"sun50i-h700-anbernic-rg35xx-pro.dtb","name":"Anbernic RG35XX Pro"}]}""");
            File.WriteAllBytes(Path.Combine(dtbs.FullName, "sun50i-h700-anbernic-rg35xx-pro.dtb"), [0]);
            byte[] header = [0x27, 0x05, 0x19, 0x56, 0xFF, 0xFE, 0x00, 0x80];
            File.WriteAllBytes(rootlessDir.Combine("boot.scr"), [.. header, .. Encoding.UTF8.GetBytes("setenv gizlet_root PARTUUID=48373033-02\n")]);
            var boot = BootInfo.Read(rootlessDir.Path);
            Assert.Null(boot.BoardConfig?.Catalog?.DetectedPartUuidBoard);
            Assert.Equal(OsImages.H700Lpddr3, boot.Board);
        }

        // 3. DTB filenames: dtbs/ takes precedence over root, conflicting SoCs yield null.
        using (var dtbDir = new TempDirectory())
        {
            var nested = Directory.CreateDirectory(dtbDir.Combine("dtbs"));
            File.WriteAllBytes(Path.Combine(nested.FullName, "sun50i-a133-trimui-brick-pro.dtb"), [0]);
            File.WriteAllBytes(dtbDir.Combine("rk3326-r35s-linux.dtb"), [0]);
            Assert.Equal(OsImages.A133, BootInfo.Read(dtbDir.Path).Board);
        }
        Assert.Null(BootInfo.BoardFromDtbNames(["sun50i-a133-trimui-brick-pro.dtb", "sun50i-h700-anbernic-rg35xx-plus.dtb"]));

        // 4. Machine model fallback from gizlet.log.
        using (var logDir = new TempDirectory())
        {
            File.WriteAllText(logDir.Combine("gizlet.log"), "[    0.000000] Machine model: TRIMUI Brick Pro\n");
            Assert.Equal(OsImages.A133, BootInfo.Read(logDir.Path).Board);
        }
        Assert.Equal(OsImages.H700, BootInfo.BoardFromMachineModel("Anbernic RG35XX Plus"));
        Assert.Equal(OsImages.Rk3566, BootInfo.BoardFromMachineModel("Anbernic RG353V"));
        Assert.Equal(OsImages.Rk3326, BootInfo.BoardFromMachineModel("Game Console R36S V30"));
    }

    /// <summary>An image whose FAT16 boot partition holds <c>features</c>, two clusters long.</summary>
    static byte[] ImageWithFeatures(string? features)
    {
        const int start = 64, reserved = 1, fatSectors = 1, rootEntries = 16, perCluster = 1;
        var image = new byte[1 << 20];
        image[510] = 0x55;
        image[511] = 0xAA;
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(446 + 8), start);
        var boot = image.AsSpan(start * 512);
        BinaryPrimitives.WriteUInt16LittleEndian(boot[11..], 512);
        boot[13] = perCluster;
        BinaryPrimitives.WriteUInt16LittleEndian(boot[14..], reserved);
        boot[16] = 2;
        BinaryPrimitives.WriteUInt16LittleEndian(boot[17..], rootEntries);
        BinaryPrimitives.WriteUInt16LittleEndian(boot[22..], fatSectors);
        if (features is null) return image;
        var fat = (start + reserved) * 512;
        var root = fat + 2 * fatSectors * 512;
        var data = root + rootEntries * 32;
        var bytes = Encoding.UTF8.GetBytes(features);
        var entry = image.AsSpan(root + 32);
        "GIZLET  LOG"u8.CopyTo(image.AsSpan(root));
        "FEATURES   "u8.CopyTo(entry);
        BinaryPrimitives.WriteUInt16LittleEndian(entry[26..], 5);
        BinaryPrimitives.WriteUInt32LittleEndian(entry[28..], (uint)bytes.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(fat + 5 * 2), 9);
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(fat + 9 * 2), 0xFFFF);
        bytes.AsSpan(0, Math.Min(512, bytes.Length)).CopyTo(image.AsSpan(data + 3 * 512));
        if (bytes.Length > 512) bytes.AsSpan(512).CopyTo(image.AsSpan(data + 7 * 512));
        return image;
    }

    [Fact]
    public void ReadsAnImagesFeatures()
    {
        var long_ = "card-inbox\n" + new string('#', 600) + "\nsecond\n";
        Assert.Equal(new HashSet<string> { "card-inbox", "second" }, BootInfo.ImageFeatures(new MemoryStream(ImageWithFeatures(long_))));
        Assert.Empty(BootInfo.ImageFeatures(new MemoryStream(ImageWithFeatures(null))));
        Assert.Empty(BootInfo.ImageFeatures(new MemoryStream(new byte[4096])));
    }

    [Fact]
    public void SeparatesRuntimesReadsDependentsAndOrdersChanges()
    {
        var card = CardInfo.Parse(JsonNode.Parse("""
            {"free_bytes":500000000,
             "packages":[
               {"kind":"app","id":"io.gizlet.arcade","bytes":1000,"manifest":{"schema":3,"kind":"app","id":"io.gizlet.arcade","name":"Arcade","version":"1.0.0","runner":"github.com/gizlet/retroarch"}},
               {"kind":"runtime","id":"io.gizlet.retroarch","bytes":5000,"origin":{"repo":"github.com/gizlet/retroarch","repository_id":null,"tag":"v1.2.0","channel":"dev"},"dependents":["io.gizlet.arcade"],"manifest":{"schema":3,"kind":"runtime","id":"io.gizlet.retroarch","name":"RetroArch","version":"1.2.0","rootfs":"rootfs.squashfs"}}],
             "origins":{"io.gizlet.arcade":{"repo":"gizlet.io/idy/arcade","repository_id":null,"tag":"v1.0.0","channel":"stable"}}}
            """));

        Assert.Single(card.UserPackages);
        Assert.Equal("io.gizlet.arcade", card.UserPackages[0].Id);
        var rt = Assert.Single(card.RuntimePackages);
        Assert.True(rt.IsRuntime);
        Assert.Equal(["io.gizlet.arcade"], rt.Dependents);
        Assert.Equal("github.com/gizlet/retroarch", card.OriginFor("io.gizlet.retroarch")!.Repo);
        Assert.Null(card.OriginFor("io.gizlet.retroarch")!.RepositoryId);
        Assert.Equal(Gizlet.Core.Store.ReleaseChannel.Dev, card.OriginFor("io.gizlet.retroarch")!.UpdateChannel);
        Assert.NotNull(card.FindRuntime("github.com/gizlet/retroarch", "1.2.0"));
        Assert.Null(card.FindRuntime("github.com/gizlet/retroarch", "1.3.0"));

        // Orders non-runtime uninstalls -> runtime uninstalls -> runtime installs -> other installs -> system.
        var editor = new CardEditor(card) { AppsThroughInbox = false };
        var rt2 = new InstallSource(Install("io.gizlet.sdl2", "2.0.0", 500, kind: "runtime") with { Repo = "github.com/gizlet/sdl2", RepositoryId = null }, @"C:\sdl2.gzl", 1000, "SDL2");
        var app2 = new InstallSource(Install("io.gizlet.game2", "1.0.0", 500, kind: "app") with { Repo = "gizlet.io/idy/game2", RepositoryId = null }, @"C:\g2.gzl", 1000, "Game2");
        Assert.True(rt2.Change.Valid);
        Assert.True(app2.Change.Valid);
        editor.Uninstall("io.gizlet.retroarch");
        editor.Uninstall("io.gizlet.arcade");
        editor.Install(app2, [rt2]);
        editor.SetSystem(new SystemSource("v0.5.2", @"C:\sys", 1000));

        Assert.Equal(
            ["io.gizlet.arcade", "io.gizlet.retroarch", "io.gizlet.sdl2", "io.gizlet.game2"],
            editor.Apps.Select(a => a.Id));

        // Same order in inbox plans (when AppsThroughInbox is true).
        var inboxEditor = new CardEditor(card) { AppsThroughInbox = true };
        inboxEditor.Uninstall("io.gizlet.retroarch");
        inboxEditor.Uninstall("io.gizlet.arcade");
        inboxEditor.Install(app2, [rt2]);
        inboxEditor.SetSystem(new SystemSource("v0.5.2", @"C:\sys", 1000));
        var plan = inboxEditor.Plan("win", DateTimeOffset.UtcNow)!;
        Assert.Equal(
            ["io.gizlet.arcade", "io.gizlet.retroarch", "io.gizlet.sdl2", "io.gizlet.game2", null],
            plan.Changes.Select(c => c.Id));
    }

    [Fact]
    public async Task AutoStagedRuntimesRefcountConsumersCascadeUndoAndResolveTransitively()
    {
        using var temp = new TempDirectory();
        var cache = new HandheldCache(new DataLayout(temp.Path));

        CachedPackage WriteCachedRuntime(string id, string repo, string version, params string[] subDeps)
        {
            var pkg = new TestPackage
            {
                Schema = 3,
                Kind = "runtime",
                Id = id,
                Version = version,
                Target = HandheldTarget.Gnu,
                Tier = "lite",
                Entry = null,
                Rootfs = "rootfs.squashfs",
                Runtimes = subDeps.Length > 0 ? subDeps : null,
                Machine = 0,
            };
            var part = cache.Download(id);
            var bytes = pkg.Build();
            File.WriteAllBytes(part, bytes);
            return cache.Add(part, new CachedPackage
            {
                Id = id,
                Version = version,
                Kind = "runtime",
                Size = bytes.Length,
                Sha256 = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes)),
                Repo = repo,
                RepositoryId = null,
                Channel = "stable",
                File = PlanChange.PackageFile(id, version, HandheldTarget.Gnu, "lite"),
                Target = HandheldTarget.Gnu,
                Tier = "lite",
                UnpackedBytes = bytes.Length * 2,
                Name = id,
                RuntimeDeps = [.. subDeps],
            });
        }

        // Leaf runtime r2 is already cached; parent runtime r1 requires r2 and is fetched dynamically.
        WriteCachedRuntime("io.gizlet.r2", "github.com/gizlet/r2", "1.0.0");
        var fetched = new List<string>();
        var resolved = await RuntimeResolver.ResolveAsync(
            ["github.com/gizlet/r1"],
            [new Gizlet.Core.Store.StoreRuntimePackage { Id = "io.gizlet.r1", Repo = "github.com/gizlet/r1", Version = "2.0.0" }],
            cache,
            HandheldTarget.R36,
            onCard: null,
            staged: null,
            fetch: (spec, offer, _, _) =>
            {
                fetched.Add(spec);
                return Task.FromResult(WriteCachedRuntime("io.gizlet.r1", "github.com/gizlet/r1", "2.0.0", "io.gizlet.r2"));
            },
            language: "en",
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(["io.gizlet.r2", "io.gizlet.r1"], resolved.Select(r => r.Id));
        Assert.Single(fetched);

        // Two apps sharing r1+r2; undoing app1 keeps runtimes for app2; undoing app2 drops both runtimes.
        var editor = new CardEditor(new CardInfo { FreeBytes = 500_000_000 });
        var app1 = new InstallSource(Install("io.gizlet.app1", "1.0.0", 100), @"C:\a1.gzl", 200, "App 1");
        var app2 = new InstallSource(Install("io.gizlet.app2", "1.0.0", 100), @"C:\a2.gzl", 200, "App 2");
        editor.Install(app1, resolved);
        editor.Install(app2, resolved);
        Assert.Equal(["io.gizlet.r2", "io.gizlet.r1", "io.gizlet.app1", "io.gizlet.app2"], editor.Apps.Select(a => a.Id));

        editor.UpdateChange("io.gizlet.app1", app1.Change with { Kind = "service" });
        Assert.Contains(editor.InboxChanges, c => c.Id == "io.gizlet.app1");
        editor.Undo("io.gizlet.app1");
        Assert.Equal(["io.gizlet.r2", "io.gizlet.r1", "io.gizlet.app2"], editor.Apps.Select(a => a.Id));
        editor.Undo("io.gizlet.app2");
        Assert.Empty(editor.Apps);
    }
}
