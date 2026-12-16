using System.Diagnostics;
using System.IO.Compression;
using System.IO.Pipelines;
using System.Security.Cryptography;
using System.Text;
using Gizlet.Core.Card;
using Gizlet.Core.Packages;

namespace Gizlet.Core.Tests;

/// <summary>
/// The real gizlet-card (gizlet/card-tool), driven through <see cref="CardClient"/> on a card's data
/// filesystem in an image file, every request passing <see cref="CardRelay"/>'s checks as it does in
/// the helper. On Windows the build fetches the pinned <c>gizlet-card.exe</c> beside these tests and CI
/// requires it; elsewhere <c>GIZLET_CARD</c> names a gizlet-card to use (the macOS release asset).
/// <para>
/// <c>Fixtures/card-data.img.gz</c> is <c>ext4-data-seed</c> (gizlet/os's 128 MiB data filesystem)
/// with, written by debugfs and checked clean by <c>e2fsck -fn</c>: <c>device/packages/apps/io.gizlet.hello</c>,
/// <c>device/packages/services/io.gizlet.share</c> (a Store install in <c>device/store/origins.json</c>),
/// <c>device/info.json</c> and the profile <c>a1b2c3d4e5f6a7b8</c> ("Ming", a 16-hex ID as the handheld makes them, so
/// gizlet-card names it the boot profile) whose home holds
/// <c>notes.txt</c> and <c>Music/</c>.
/// </para>
/// </summary>
public sealed class CardToolTests : IDisposable
{
    const string Profile = "a1b2c3d4e5f6a7b8";
    readonly TempDirectory temp = new();
    readonly List<Process> processes = [];

    static string? Tool()
    {
        if (Environment.GetEnvironmentVariable("GIZLET_CARD") is { Length: > 0 } named && File.Exists(named)) return named;
        var shipped = Path.Combine(AppContext.BaseDirectory, CardTool.FileName);
        return OperatingSystem.IsWindows() && File.Exists(shipped) ? shipped : null;
    }

    static string RequireTool()
    {
        var tool = Tool();
        if (tool is null)
        {
            // CI on Windows always has the pinned build: its absence is a failure, not a skip.
            Assert.False(OperatingSystem.IsWindows() && Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true", "gizlet-card.exe was not fetched beside the tests");
            Assert.Skip("no gizlet-card: set GIZLET_CARD to run it");
        }
        if (OperatingSystem.IsWindows() && Environment.GetEnvironmentVariable("GIZLET_CARD") is not { Length: > 0 })
        {
            using var file = File.OpenRead(tool!);
            Assert.True(CardTool.Allows(Convert.ToHexStringLower(SHA256.HashData(file))), "the fetched gizlet-card.exe is not the pinned build");
        }
        return tool!;
    }

    string Image()
    {
        var path = temp.Combine("card.img");
        using var input = new GZipStream(File.OpenRead(Fixtures.Path("card-data.img.gz")), CompressionMode.Decompress);
        using var output = File.Create(path);
        input.CopyTo(output);
        return path;
    }

    /// <summary>gizlet-card serving the image, behind the helper's relay rules.</summary>
    CardClient Serve(string tool, string image) => Serve(tool, ["--device", image, "--offset", "0", "serve"]);

    CardClient Serve(string tool, IEnumerable<string> arguments)
    {
        var start = new ProcessStartInfo(tool)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false),
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        var process = Process.Start(start)!;
        processes.Add(process);
        process.StandardInput.NewLine = "\n";
        process.StandardInput.AutoFlush = true;
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is not null) TestContext.Current.SendDiagnosticMessage($"gizlet-card: {e.Data}");
        };
        process.BeginErrorReadLine();
        var fromClient = new Pipe();
        _ = Task.Run(async () =>
        {
            using var lines = new StreamReader(fromClient.Reader.AsStream());
            while (await lines.ReadLineAsync() is { } line)
            {
                var request = CardRelay.Parse(line, windowsPaths: OperatingSystem.IsWindows());
                if (request.Op == "abort") continue;
                await process.StandardInput.WriteLineAsync(request.Body.ToJsonString());
            }
            process.StandardInput.Close();
        });
        return new CardClient(process.StandardOutput, new StreamWriter(fromClient.Writer.AsStream()) { AutoFlush = true });
    }

    static string Sha(string path)
    {
        using var file = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(file));
    }

    string Package(string name, int bytes)
    {
        var path = temp.Combine(name);
        File.WriteAllBytes(path, RandomNumberGenerator.GetBytes(bytes));
        return path;
    }

    static PlanChange Install(string id, string version, string path, string kind = "app", string? repo = null) => new()
    {
        Op = PlanChange.Install,
        File = PlanChange.PackageFile(id, version, HandheldTarget.Gnu, "lite"),
        Id = id,
        Version = version,
        Kind = kind,
        Size = new FileInfo(path).Length,
        Sha256 = Sha(path),
        Repo = repo,
        RepositoryId = repo is null ? null : 42,
        Channel = repo is null ? null : "stable",
    };

    /// <summary>
    /// As the helper serves a card: gizlet-card is given a handle it inherits (<see cref="CardTool.ServeArguments"/>),
    /// never the disk's path. The image is opened here once, the way the helper opens the disk, synchronous and
    /// read/write, and only the handle reaches gizlet-card.
    /// </summary>
    [Fact]
    public async Task ServesACardThroughAnInheritedHandle()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "inherited handles are gizlet-card's on Windows");
        var tool = RequireTool();
        var image = Image();
        var ct = TestContext.Current.CancellationToken;
        CardClient client;
        using (var handle = File.OpenHandle(image, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Inheritable))
        {
            client = Serve(tool, CardTool.ServeArguments(handle.DangerousGetHandle(), 0));
        }
        using (client)
        {
            var opened = await client.OpenAsync(ct);
            Assert.Equal(CardOpenState.Clean, opened.State);
            Assert.True(opened.Writable);
            var info = await client.InfoAsync(ct);
            Assert.Equal(["io.gizlet.hello", "io.gizlet.share"], info.Packages.Select(p => p.Id).Order());
            var put = Package("hello.txt", 5_000);
            Assert.Equal(1, (await client.PutAsync(put, CardPaths.Home(Profile, []), cancellationToken: ct)).Files);
            Assert.True((await client.CloseAsync(ct)).Ok);
        }
        // Written through the handle into the image file.
        using var again = Serve(tool, image);
        await again.OpenAsync(ct);
        Assert.Contains(await again.ListAsync(CardPaths.Home(Profile, []), ct), e => e.Name == "hello.txt");
    }

    /// <summary>
    /// A package waiting in the inbox reports what its files take unpacked (the sum of its zip entries'
    /// sizes, from gizlet-card 0.1.1), which the space check counts instead of its compressed size.
    /// </summary>
    [Fact]
    public async Task APackageWaitingOnTheCardReportsItsUnpackedSize()
    {
        var tool = RequireTool();
        var image = Image();
        var ct = TestContext.Current.CancellationToken;
        using var client = Serve(tool, image);
        await client.OpenAsync(ct);
        var path = temp.Combine("demo.gzl");
        long unpacked = 0;
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            zip.CreateEntry("data/");
            foreach (var (name, bytes) in new[] { ("manifest.json", new byte[300]), ("bin/demo", RandomNumberGenerator.GetBytes(50_000)), ("data/zeros.bin", new byte[2_000_000]) })
            {
                using var entry = zip.CreateEntry(name, CompressionLevel.SmallestSize).Open();
                entry.Write(bytes);
                unpacked += bytes.Length;
            }
        }
        var change = Install("io.gizlet.demo", "1.0.0", path, "service");
        Assert.True(change.Size < unpacked / 10);
        var editor = new CardEditor(await client.InfoAsync(ct));
        editor.Install(new InstallSource(change, path, unpacked, "Demo"));
        await client.StageAsync(editor.Stage(editor.Plan("test", DateTimeOffset.UtcNow)), cancellationToken: ct);
        var info = await client.InfoAsync(ct);
        Assert.Equal(unpacked, info.Inbox.Single(e => e.Name == change.File).UnpackedBytes);
        Assert.Null(info.Inbox.Single(e => e.Name == "plan.json").UnpackedBytes);
        Assert.Equal(unpacked, new CardEditor(info).InstallOf("io.gizlet.demo")!.UnpackedBytes);
        Assert.True((await client.CloseAsync(ct)).Ok);
    }

    [Fact]
    public async Task OpensReadsStagesAndClosesARealCard()
    {
        var tool = RequireTool();
        var image = Image();
        var ct = TestContext.Current.CancellationToken;
        using var client = Serve(tool, image);

        var opened = await client.OpenAsync(ct);
        Assert.Equal(CardOpenState.Clean, opened.State);
        Assert.True(opened.Writable);
        Assert.Equal("cef58f4f-a7a3-40ac-9cb3-bd8d89aab65f", opened.Uuid);

        var info = await client.InfoAsync(ct);
        Assert.Equal(["io.gizlet.hello", "io.gizlet.share"], info.Packages.Select(p => p.Id).Order());
        Assert.True(info.Packages.Single(p => p.Id == "io.gizlet.share").IsService);
        Assert.Equal("github.com/gizlet/share", info.Origins["io.gizlet.share"].Repo);
        Assert.Equal("R36S V30", info.Device?.Model);
        Assert.Equal(HandheldTarget.R36.Targets, HandheldTarget.Of(info.Device).Targets);
        Assert.Equal([new CardProfile(Profile, "Ming")], info.Profiles);
        Assert.Null(info.Plan);
        Assert.Empty(info.Staged);
        Assert.True((await client.CheckAsync(ct)).Ok);

        // A plan for the handheld: uninstall a service, install another from a local package, and a system update folder.
        var live = Package("live.gzl", 300_000);
        var system = temp.Combine("system-v0.5.1");
        Directory.CreateDirectory(Path.Combine(system, "runtime"));
        Directory.CreateDirectory(Path.Combine(system, "launcher"));
        File.WriteAllText(Path.Combine(system, "manifest.json"), """{"schema_version":1,"tag":"v0.5.1"}""");
        File.WriteAllText(Path.Combine(system, "manifest.json.sig"), "-----BEGIN SSH SIGNATURE-----\n");
        File.WriteAllBytes(Path.Combine(system, "runtime", "gizlet-runtime-1.sqfs"), RandomNumberGenerator.GetBytes(150_000));
        File.WriteAllBytes(Path.Combine(system, "launcher", "gizlet-launcher-0.5.1.gizlet"), RandomNumberGenerator.GetBytes(50_000));
        var editor = new CardEditor(info);
        editor.Uninstall("io.gizlet.share");
        editor.Install(new InstallSource(Install("io.gizlet.live", "0.9.1", live, "service"), live, 600_000, "Gizlet Live"));
        editor.SetSystem(new SystemSource("v0.5.1", system, 200_000 + 60));
        Assert.True(editor.Space().Fits);
        var plan = editor.Plan("Gizlet Launcher for Windows 0.2.0", DateTimeOffset.UtcNow)!;
        var progress = new List<CardProgress>();
        await client.StageAsync(editor.Stage(plan), new SyncProgress(progress.Add), ct);
        Assert.NotEmpty(progress);
        Assert.All(progress, p => Assert.True(p.Done <= p.Total));

        // Read back: the card's pending changes, as the page shows them.
        info = await client.InfoAsync(ct);
        Assert.Equal(plan.Id, info.Plan?.Id);
        Assert.Equal("Gizlet Launcher for Windows 0.2.0", info.Plan?.From);
        Assert.Equal(new[] { plan.Changes[1].File!, "system-v0.5.1" }.Order(), info.Staged.Select(e => e.Name).Order());
        Assert.Contains(info.Inbox, e => e.Name == "plan.json");
        Assert.Equal(300_000, info.Inbox.Single(e => e.Name == plan.Changes[1].File).Bytes);
        var pending = new CardEditor(info);
        Assert.Equal(Pending.Uninstall, pending.PendingFor("io.gizlet.share"));
        Assert.Equal(Pending.Install, pending.PendingFor("io.gizlet.live"));
        Assert.True(pending.InstallOf("io.gizlet.live")!.InInbox);
        Assert.Equal("v0.5.1", pending.System?.Tag);
        Assert.False(pending.Changed);

        // One more change on top: what waits on the card is kept (no src), the new package copied.
        var share = Package("share.gzl", 120_000);
        pending.Install(new InstallSource(Install("io.gizlet.share", "1.0.3", share, "service", "github.com/gizlet/share"), share, 240_000, "File Share"));
        var again = pending.Stage(pending.Plan("Gizlet Launcher for Windows 0.2.0", DateTimeOffset.UtcNow));
        Assert.Equal([true, false], again.Files.Select(f => f.Kept));
        Assert.True(again.Directories.Single().Kept);
        await client.StageAsync(again, cancellationToken: ct);
        info = await client.InfoAsync(ct);
        Assert.Equal(3, info.Staged.Count());
        Assert.Equal(["io.gizlet.live", "io.gizlet.share"], info.Plan!.Changes.Where(c => c.Op == PlanChange.Install).Select(c => c.Id));
        Assert.Equal(Pending.Update, new CardEditor(info).PendingFor("io.gizlet.share"));

        // A kept file that is not what the inbox holds is refused, and nothing changes.
        var wrong = new StageRequest(info.Plan, [again.Files[0] with { Sha256 = new string('0', 64) }], again.Directories);
        Assert.Contains((await Assert.ThrowsAsync<CardToolException>(() => client.StageAsync(wrong, cancellationToken: ct))).Code, new[] { CardToolException.Checksum, CardToolException.Invalid });
        Assert.Equal(3, (await client.InfoAsync(ct)).Staged.Count());

        // Everything undone: the plan and every package go.
        var undo = new CardEditor(await client.InfoAsync(ct));
        foreach (var id in new[] { "io.gizlet.live", "io.gizlet.share" }) undo.Undo(id);
        undo.SetSystem(null);
        Assert.Null(undo.Plan("x", DateTimeOffset.UtcNow));
        await client.StageAsync(undo.Stage(null), cancellationToken: ct);
        info = await client.InfoAsync(ct);
        Assert.Null(info.Plan);
        Assert.Empty(info.Staged);

        // The home folder: add, a name taken, export, delete; nothing else of the card.
        var home = CardPaths.Home(Profile, []);
        Assert.Equal(["Music", "notes.txt"], (await client.ListAsync(home, ct)).Select(e => e.Name).Order());
        var song = temp.Combine("song.mp3");
        File.WriteAllBytes(song, RandomNumberGenerator.GetBytes(20_000));
        var put = await client.PutAsync(song, CardPaths.Home(Profile, ["Music"]), cancellationToken: ct);
        Assert.Equal(1, put.Files);
        Assert.Empty(put.Skipped);
        await client.PutAsync(song, CardPaths.Home(Profile, ["Music"]), cancellationToken: ct);
        var music = await client.ListAsync(CardPaths.Home(Profile, ["Music"]), ct);
        Assert.Equal(["song (2).mp3", "song.mp3"], music.Select(e => e.Name).Order(StringComparer.Ordinal));
        Assert.All(music, e => Assert.Equal(20_000, e.Bytes));
        Directory.CreateDirectory(temp.Combine("out"));
        var got = await client.GetAsync(CardPaths.Home(Profile, ["notes.txt"]), temp.Combine("out", "notes.txt"), cancellationToken: ct);
        Assert.Equal(1, got.Files);
        Assert.Equal("hello from the handheld\n", File.ReadAllText(temp.Combine("out", "notes.txt")));
        Assert.Equal(CardToolException.Exists, (await Assert.ThrowsAsync<CardToolException>(() => client.GetAsync(CardPaths.Home(Profile, ["notes.txt"]), temp.Combine("out", "notes.txt"), cancellationToken: ct))).Code);
        var folder = await client.GetAsync(CardPaths.Home(Profile, ["Music"]), temp.Combine("out", "Music"), cancellationToken: ct);
        Assert.Equal(2, folder.Files);
        await client.RemoveAsync(CardPaths.Home(Profile, ["Music", "song (2).mp3"]), ct);
        Assert.Single(await client.ListAsync(CardPaths.Home(Profile, ["Music"]), ct));
        Assert.Equal(CardToolException.Forbidden, (await Assert.ThrowsAsync<CardToolException>(() => client.ListAsync($"profiles/{Profile}", ct))).Code);
        Assert.Equal(CardToolException.Forbidden, (await Assert.ThrowsAsync<CardToolException>(() => client.RemoveAsync(home, ct))).Code);

        // Closing marks the filesystem valid again after a passing check, and gizlet-card exits.
        var closed = await client.CloseAsync(ct);
        Assert.True(closed.Ok, string.Join("; ", closed.Problems));
        await processes[^1].WaitForExitAsync(ct).WaitAsync(TimeSpan.FromSeconds(30), ct);
        Assert.Equal(0, processes[^1].ExitCode);

        // Opened again: clean, with the file browser's changes and no inbox.
        using var reopened = Serve(tool, image);
        Assert.Equal(CardOpenState.Clean, (await reopened.OpenAsync(ct)).State);
        Assert.Empty((await reopened.InfoAsync(ct)).Staged);
        Assert.Equal(["song.mp3"], (await reopened.ListAsync(CardPaths.Home(Profile, ["Music"]), ct)).Select(e => e.Name));
        Assert.True((await reopened.CloseAsync(ct)).Ok);
    }

    /// <summary>The version a gizlet-card reports (<c>--version</c>).</summary>
    static string ToolVersion(string tool)
    {
        using var process = Process.Start(new ProcessStartInfo(tool, "--version") { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true })!;
        var text = process.StandardOutput.ReadToEnd().Trim();
        process.WaitForExit();
        return text.StartsWith("gizlet-card ", StringComparison.Ordinal) ? text["gizlet-card ".Length..] : "0.0.0";
    }

    /// <summary>
    /// gizlet-card 0.2.0 installs apps; an older one skips these tests, but the pinned build on Windows CI
    /// must have them once it is 0.2.0 or newer.
    /// </summary>
    static void RequireDirectInstalls(string tool)
    {
        if (GizletVersion.Compare(ToolVersion(tool), "0.2.0") >= 0) return;
        var pinned = GizletVersion.Compare(CardTool.Version.TrimStart('v'), "0.2.0") >= 0;
        Assert.False(pinned && OperatingSystem.IsWindows() && Environment.GetEnvironmentVariable("GIZLET_CARD") is not { Length: > 0 }, "the pinned gizlet-card does not install apps");
        Assert.Skip("this gizlet-card predates install (0.2.0)");
    }

    /// <summary>What gizlet-card 0.2.0 adds to <c>info</c>: the profile a favourite is starred in, and each package's installed size.</summary>
    [Fact]
    public async Task InfoTellsTheBootProfileAndWhatEachPackageTakes()
    {
        var tool = RequireTool();
        RequireDirectInstalls(tool);
        var ct = TestContext.Current.CancellationToken;
        using var client = Serve(tool, Image());
        await client.OpenAsync(ct);
        var info = await client.InfoAsync(ct);
        Assert.Equal(Profile, info.BootProfile);
        Assert.All(info.Packages, p => Assert.True(p.Bytes > 0, p.Id));
        // An app installed takes at least its files: the space check counts it freed when it is replaced or uninstalled.
        var (path, change) = HandheldPackage("io.gizlet.live", "1.0.0");
        await client.InstallAsync(InstallRequest.For(new InstallSource(change, path, 1, "")), cancellationToken: ct);
        Assert.True((await client.InfoAsync(ct)).InstalledBytes("io.gizlet.live") >= 240_000);
        Assert.True((await client.CloseAsync(ct)).Ok);
    }

    /// <summary>A handheld package as the Store builds one: an R36 target, lite, its entry and CHECKSUMS.</summary>
    (string Path, PlanChange Change) HandheldPackage(string id, string version, string? repo = null, bool favorite = false, string kind = "app")
    {
        var package = new TestPackage { Id = id, Version = version, Kind = kind, Target = HandheldTarget.Gnu, Tier = "lite", Entry = "bin/main" };
        package.Files["bin/main"] = RandomNumberGenerator.GetBytes(40_000);
        package.Files["data/level.bin"] = new byte[200_000];
        package.UnixModes["bin/main"] = 0x81ED;
        var path = package.WriteTo(temp.Combine("handheld"));
        return (path, Install(id, version, path, kind, repo) with { Favorite = favorite });
    }

    (string Path, InstallSource Source) Schema3Package(string id, string version, string kind, string? repo = null, long? repoId = null,
        string? runner = null, IReadOnlyList<string>? runtimes = null, string? rootfs = null, string? payload = null, bool favorite = false)
    {
        var package = new TestPackage
        {
            Schema = 3,
            Id = id,
            Version = version,
            Kind = kind,
            Target = HandheldTarget.Gnu,
            Tier = "lite",
            Entry = null,
            Runner = runner,
            Runtimes = runtimes,
            Rootfs = rootfs,
            Payload = payload,
            Machine = 0,
        };
        var path = package.WriteTo(temp.Combine("handheld"));
        var info = new FileInfo(path);
        var sha = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));
        var change = new PlanChange
        {
            Op = PlanChange.Install,
            File = PlanChange.PackageFile(id, version, HandheldTarget.Gnu, "lite"),
            Id = id,
            Version = version,
            Kind = kind,
            Size = info.Length,
            Sha256 = sha,
            Repo = repo,
            RepositoryId = repoId,
            Channel = repo is null ? null : "stable",
            Favorite = favorite,
        };
        return (path, new InstallSource(change, path, info.Length * 2, id));
    }

    [Fact]
    public async Task InstallsDependsOnAndGarbageCollectsSharedRuntimesOnARealCard()
    {
        var tool = RequireTool();
        var pinned = GizletVersion.Compare(CardTool.Version.TrimStart('v'), "0.4.0") >= 0;
        if (!pinned) Assert.Skip("this gizlet-card predates runtime support (0.4.0)");

        var image = Image();
        var ct = TestContext.Current.CancellationToken;
        using var client = Serve(tool, image);
        await client.OpenAsync(ct);
        var info = await client.InfoAsync(ct);

        var (_, rt) = Schema3Package("io.gizlet.retroarch", "1.2.0", "runtime", repo: "gizlet.io/idy/retroarch", repoId: null, rootfs: "rootfs.squashfs", favorite: true);
        var (_, app) = Schema3Package("io.gizlet.arcade", "1.0.0", "app", repo: "gizlet.io/idy/arcade", repoId: null, runner: "gizlet.io/idy/retroarch", payload: "game.squashfs", favorite: true);

        var editor = new CardEditor(info);
        editor.Install(app, [rt]);
        var made = await AppChanges.MakeAsync(client, editor.Apps, cancellationToken: ct);
        Assert.Equal(["io.gizlet.retroarch", "io.gizlet.arcade"], made.Select(d => d.Change.Id));

        info = await client.InfoAsync(ct);
        var installedRt = Assert.Single(info.RuntimePackages);
        Assert.Equal("io.gizlet.retroarch", installedRt.Id);
        Assert.Equal(["io.gizlet.arcade"], installedRt.Dependents);
        Assert.Equal("gizlet.io/idy/retroarch", installedRt.Origin!.Repo);
        Assert.Null(installedRt.Origin.RepositoryId);
        Assert.False(info.Origins.ContainsKey("io.gizlet.retroarch"));
        Assert.Equal("gizlet.io/idy/arcade", info.Origins["io.gizlet.arcade"].Repo);
        Assert.Null(info.Origins["io.gizlet.arcade"].RepositoryId);

        Assert.Equal(CardToolException.Invalid,
            (await Assert.ThrowsAsync<CardToolException>(() => client.UninstallAsync("io.gizlet.retroarch", "runtime", ct))).Code);

        var uninstalled = await client.UninstallAsync("io.gizlet.arcade", "app", ct);
        Assert.True(uninstalled.Removed);
        Assert.Equal(["io.gizlet.retroarch"], uninstalled.GcRuntimes);
        Assert.Empty((await client.InfoAsync(ct)).RuntimePackages);
        Assert.True((await client.CloseAsync(ct)).Ok);
    }

    [Fact]
    public async Task InstallsUpdatesAndUninstallsAppsOnARealCard()
    {
        var tool = RequireTool();
        var image = Image();
        var ct = TestContext.Current.CancellationToken;
        using var client = Serve(tool, image);
        RequireDirectInstalls(tool);
        await client.OpenAsync(ct);
        var info = await client.InfoAsync(ct);

        // Written as the page writes it: hello uninstalled, Live installed and starred, nothing for the handheld.
        var (v1, live) = HandheldPackage("io.gizlet.live", "1.0.0", "github.com/gizlet/live", favorite: true);
        var editor = new CardEditor(info);
        editor.Uninstall("io.gizlet.hello");
        editor.Install(new InstallSource(live, v1, 500_000, "Gizlet Live"));
        Assert.Empty(editor.InboxChanges);
        Assert.False(editor.InboxChanged);
        Assert.True(editor.Space().Fits);
        Assert.True((await client.CheckAsync(ct)).Ok);
        var progress = new List<CardProgress>();
        var done = await AppChanges.MakeAsync(client, editor.Apps, progress: new SyncProgress(progress.Add), cancellationToken: ct);
        Assert.Equal([null, "1.0.0"], done.Select(d => d.Version));
        Assert.All(done, d => Assert.Null(d.Replaced));
        Assert.NotEmpty(progress);
        info = await client.InfoAsync(ct);
        var installed = info.Packages.Single(p => p.Id == "io.gizlet.live");
        Assert.Equal("1.0.0", installed.Version);
        Assert.Equal("github.com/gizlet/live", info.Origins["io.gizlet.live"].Repo);
        Assert.Equal(42, info.Origins["io.gizlet.live"].RepositoryId);
        Assert.DoesNotContain(info.Packages, p => p.Id == "io.gizlet.hello");
        Assert.True(new CardEditor(info).Space().Fits);

        // An update from the inbox: a package stage keeps without the plan naming it, installed from there.
        var (v2, update) = HandheldPackage("io.gizlet.live", "1.1.0", "github.com/gizlet/live");
        await client.StageAsync(new StageRequest(null, [new StageFile(update.File!, v2, update.Size, update.Sha256!)], []), cancellationToken: ct);
        var updated = await client.InstallAsync(new InstallRequest("io.gizlet.live", null, update.File, update.Size, update.Sha256!, new InstallOrigin("github.com/gizlet/live", 42, "stable"), Favorite: true), cancellationToken: ct);
        Assert.Equal(("1.1.0", "1.0.0"), (updated.Version, updated.Replaced));
        Assert.Contains((await client.InfoAsync(ct)).Inbox, e => e.Name == update.File);

        // Refused before anything is written: a damaged package, a service. Another repository's package replaces it.
        var (v3, other) = HandheldPackage("io.gizlet.live", "1.2.0", "github.com/other/live");
        Assert.Equal(CardToolException.Checksum, (await Assert.ThrowsAsync<CardToolException>(() =>
            client.InstallAsync(InstallRequest.For(new InstallSource(other with { Sha256 = new string('0', 64), Repo = null, RepositoryId = null, Channel = null }, v3, 1, "")), cancellationToken: ct))).Code);
        var (v4, service) = HandheldPackage("io.gizlet.vpn", "1.0.0", kind: "service");
        Assert.Equal(CardToolException.Unsupported, (await Assert.ThrowsAsync<CardToolException>(() => client.InstallAsync(InstallRequest.For(new InstallSource(service, v4, 1, "")), cancellationToken: ct))).Code);
        Assert.Equal(CardToolException.Unsupported, (await Assert.ThrowsAsync<CardToolException>(() => client.UninstallAsync("io.gizlet.share", ct))).Code);
        Assert.Equal("1.1.0", (await client.InfoAsync(ct)).Packages.Single(p => p.Id == "io.gizlet.live").Version);
        var replaced = await client.InstallAsync(InstallRequest.For(new InstallSource(other, v3, 1, "")), cancellationToken: ct);
        Assert.Equal(("1.2.0", "1.1.0"), (replaced.Version, replaced.Replaced));
        Assert.Equal("github.com/other/live", (await client.InfoAsync(ct)).Origins["io.gizlet.live"].Repo);

        // Uninstalled, then not there.
        Assert.True((await client.UninstallAsync("io.gizlet.live", ct)).Removed);
        Assert.False((await client.UninstallAsync("io.gizlet.live", ct)).Removed);
        info = await client.InfoAsync(ct);
        Assert.DoesNotContain(info.Packages, p => p.Id == "io.gizlet.live");
        Assert.False(info.Origins.ContainsKey("io.gizlet.live"));
        Assert.True((await client.CloseAsync(ct)).Ok);
        using var reopened = Serve(tool, image);
        Assert.Equal(CardOpenState.Clean, (await reopened.OpenAsync(ct)).State);
        Assert.True((await reopened.CloseAsync(ct)).Ok);
    }

    /// <summary>
    /// An older desktop's plan that installs two apps at the next start: the next write installs them from the
    /// inbox, and each leaves the plan only once made, so a write stopped between them keeps the second.
    /// </summary>
    [Fact]
    public async Task MakesAnAppChangeAnOlderDesktopLeftInTheInbox()
    {
        var tool = RequireTool();
        var image = Image();
        var ct = TestContext.Current.CancellationToken;
        using var client = Serve(tool, image);
        RequireDirectInstalls(tool);
        await client.OpenAsync(ct);
        var (livePath, live) = HandheldPackage("io.gizlet.live", "1.0.0", "github.com/gizlet/live", favorite: true);
        var (budPath, bud) = HandheldPackage("io.gizlet.bud-office", "1.2.0", "github.com/gizlet/bud-office");
        var older = new InboxPlan
        {
            Id = "20261205T081500Z-9c4e",
            From = "Gizlet Launcher for Windows 0.2.3",
            Changes = [new PlanChange { Op = PlanChange.Uninstall, Id = "io.gizlet.share", Kind = "service" }, live, bud],
        };
        await client.StageAsync(new StageRequest(older, [new StageFile(live.File!, livePath, live.Size, live.Sha256!), new StageFile(bud.File!, budPath, bud.Size, bud.Sha256!)], []), cancellationToken: ct);

        var editor = new CardEditor(await client.InfoAsync(ct));
        Assert.True(editor.Waiting("io.gizlet.live"));
        Assert.True(editor.OnCard("io.gizlet.share"));
        Assert.Equal(new ChangeSummary(0, 0, 0, false, 1, 0, 2), editor.Summary);
        Assert.True(editor.Summary.OnlyWaiting);
        // Stopped once Live is made, before Bud Office: the plan keeps Bud Office and its package, Live's goes.
        using var stop = new CancellationTokenSource();
        var stopped = await Assert.ThrowsAsync<AppsStoppedException>(() => CardWrite.RunAsync(client, editor, "Gizlet Launcher for Windows 0.2.4", (step, i) =>
        {
            if (step == CardWriteStep.App && i == 1) stop.Cancel();
        }, cancellationToken: stop.Token));
        Assert.Equal("1.0.0", Assert.Single(stopped.Done).Version);
        var info = await client.InfoAsync(ct);
        Assert.Equal("1.0.0", info.Packages.Single(p => p.Id == "io.gizlet.live").Version);
        Assert.Equal(["io.gizlet.share", "io.gizlet.bud-office"], info.Plan!.Changes.Select(c => c.Id));
        Assert.Equal([bud.File], info.Staged.Select(e => e.Name));

        // The next write makes Bud Office from the inbox; then the plan keeps the service only, and no package is left.
        var again = CardEditor.Resume(info, new HashSet<string> { BootInfo.CardInbox }, stopped.NotMade);
        Assert.Equal(new ChangeSummary(0, 0, 0, false, 1, 0, 1), again.Summary);
        Assert.Equal("1.2.0", Assert.Single(await CardWrite.RunAsync(client, again, "Gizlet Launcher for Windows 0.2.4", cancellationToken: ct)).Version);
        info = await client.InfoAsync(ct);
        Assert.Equal("1.2.0", info.Packages.Single(p => p.Id == "io.gizlet.bud-office").Version);
        Assert.Equal(["io.gizlet.share"], info.Plan!.Changes.Select(c => c.Id));
        Assert.Empty(info.Staged);
        var after = new CardEditor(info);
        Assert.False(after.Changed);
        Assert.Equal(new ChangeSummary(0, 0, 0, false, 1, 0, 0), after.Summary);
        Assert.True((await client.CloseAsync(ct)).Ok);
    }

    [Fact]
    public async Task AWriteCutShortLeavesTheCardReadOnly()
    {
        var tool = RequireTool();
        var image = Image();
        var ct = TestContext.Current.CancellationToken;
        using (var client = Serve(tool, image))
        {
            var song = temp.Combine("song.mp3");
            File.WriteAllBytes(song, RandomNumberGenerator.GetBytes(10_000));
            await client.PutAsync(song, CardPaths.Home(Profile, []), cancellationToken: ct);
            // Stopped as the helper stops it when the card goes: no close, so the valid flag stays cleared.
            processes[^1].Kill();
            await processes[^1].WaitForExitAsync(ct);
        }
        using var reopened = Serve(tool, image);
        var state = await reopened.OpenAsync(ct);
        Assert.Equal(CardOpenState.Interrupted, state.State);
        Assert.False(state.Writable);
        var refused = await Assert.ThrowsAsync<CardToolException>(() => reopened.PutAsync(temp.Combine("song.mp3"), CardPaths.Home(Profile, []), cancellationToken: ct));
        Assert.Contains(refused.Code, new[] { CardToolException.Interrupted, CardToolException.Forbidden });
    }

    static void RequireSplitAssets(string tool)
    {
        if (GizletVersion.Compare(ToolVersion(tool), "0.5.0") >= 0) return;
        var pinned = GizletVersion.Compare(CardTool.Version.TrimStart('v'), "0.5.0") >= 0;
        Assert.False(pinned && OperatingSystem.IsWindows() && Environment.GetEnvironmentVariable("GIZLET_CARD") is not { Length: > 0 }, "the pinned gizlet-card does not support split assets (0.5.0)");
        Assert.Skip("this gizlet-card predates split assets (0.5.0)");
    }

    /// <summary>
    /// End-to-end against real gizlet-card v0.5.0: installs a Schema 4 split app with a companion .gzla,
    /// verifies origins.json and manifest.json assets are persisted, updates code-only with reuse: true
    /// (without passing src), and confirms the filesystem checks clean.
    /// </summary>
    [Fact]
    public async Task InstallsAndReusesSplitAssetPackageOnARealCard()
    {
        var tool = RequireTool();
        RequireSplitAssets(tool);
        var image = Image();
        var ct = TestContext.Current.CancellationToken;
        var dir = temp.Combine("split-card");

        var assetPack = new TestAssetPack { Id = "io.gizlet.splitapp", Name = "data", Mount = "assets" };
        assetPack.Files["level1.bin"] = RandomNumberGenerator.GetBytes(120_000);
        var (assetPath, declaredAsset) = assetPack.WriteTo(dir);

        var codeV1 = new TestPackage
        {
            Schema = 4,
            Id = "io.gizlet.splitapp",
            Version = "1.0.0",
            Kind = "app",
            Target = HandheldTarget.Gnu,
            Tier = "lite",
            Entry = "bin/main",
            Assets = [declaredAsset],
        };
        codeV1.Files["bin/main"] = RandomNumberGenerator.GetBytes(30_000);
        codeV1.UnixModes["bin/main"] = 0x81ED;
        var v1Path = codeV1.WriteTo(dir);

        var codeV2 = new TestPackage
        {
            Schema = 4,
            Id = "io.gizlet.splitapp",
            Version = "1.1.0",
            Kind = "app",
            Target = HandheldTarget.Gnu,
            Tier = "lite",
            Entry = "bin/main",
            Assets = [declaredAsset],
        };
        codeV2.Files["bin/main"] = RandomNumberGenerator.GetBytes(32_000);
        codeV2.UnixModes["bin/main"] = 0x81ED;
        var v2Path = codeV2.WriteTo(dir);

        using var client = Serve(tool, image);
        Assert.Equal(CardOpenState.Clean, (await client.OpenAsync(ct)).State);

        var installV1 = new InstallRequest(
            "io.gizlet.splitapp",
            v1Path,
            null,
            new FileInfo(v1Path).Length,
            Sha(v1Path),
            new InstallOrigin("github.com/gizlet/splitapp", 99, "stable"),
            Favorite: true)
        {
            Assets = [new InstallAsset(declaredAsset.Name, declaredAsset.Mount, declaredAsset.Size, declaredAsset.Sha256, Source: assetPath)],
        };
        var installed1 = await client.InstallAsync(installV1, cancellationToken: ct);
        Assert.Equal("1.0.0", installed1.Version);

        var info = await client.InfoAsync(ct);
        var installedPkg = info.Packages.Single(p => p.Id == "io.gizlet.splitapp");
        Assert.Single(installedPkg.Assets);
        Assert.True(info.CanReuseAsset("io.gizlet.splitapp", declaredAsset));
        Assert.Single(info.OriginFor("io.gizlet.splitapp")!.Assets!);

        // Code-only update to 1.1.0 reusing the on-card asset pack (no src for .gzla).
        var installV2 = new InstallRequest(
            "io.gizlet.splitapp",
            v2Path,
            null,
            new FileInfo(v2Path).Length,
            Sha(v2Path),
            new InstallOrigin("github.com/gizlet/splitapp", 99, "stable"),
            Favorite: true)
        {
            Assets = [new InstallAsset(declaredAsset.Name, declaredAsset.Mount, declaredAsset.Size, declaredAsset.Sha256, Source: null, Inbox: null, Reuse: true)],
        };
        var installed2 = await client.InstallAsync(installV2, cancellationToken: ct);
        Assert.Equal("1.1.0", installed2.Version);
        Assert.Equal("1.0.0", installed2.Replaced);

        var closed = await client.CloseAsync(ct);
        Assert.True(closed.Ok, string.Join("; ", closed.Problems));
    }

    static void RequireSchema5Assets(string tool)
    {
        if (GizletVersion.Compare(ToolVersion(tool), "0.6.0") >= 0) return;
        var pinned = GizletVersion.Compare(CardTool.Version.TrimStart('v'), "0.6.0") >= 0;
        Assert.False(pinned && OperatingSystem.IsWindows() && Environment.GetEnvironmentVariable("GIZLET_CARD") is not { Length: > 0 }, "the pinned gizlet-card does not support Schema 5 assets (0.6.0)");
        Assert.Skip("this gizlet-card predates Schema 5 assets (0.6.0)");
    }

    /// <summary>
    /// End-to-end against real gizlet-card v0.6.0: installs a Schema 5 app (skipping optional hosted
    /// DLC and download=false local slot), verifies info reports installed_assets, adds optional DLC via
    /// asset_add, confirms asset_remove refuses required slots with asset_required and removes optional
    /// DLC cleanly, and stages + reads back an Inbox Schema 3 plan.
    /// </summary>
    [Fact]
    public async Task ManagesSchema5AssetSlotsAndInboxV3OnARealCard()
    {
        var tool = RequireTool();
        RequireSchema5Assets(tool);
        var image = Image();
        var ct = TestContext.Current.CancellationToken;
        var dir = temp.Combine("s5-card");

        var basePack = new TestAssetPack { Id = "io.gizlet.s5card", Name = "base", Mount = "base" };
        basePack.Files["core.bin"] = RandomNumberGenerator.GetBytes(64_000);
        var (basePath, baseRaw) = basePack.WriteTo(dir);
        var baseAsset = baseRaw with { Download = true, Required = true };

        var zhPack = new TestAssetPack { Id = "io.gizlet.s5card", Name = "zh-patch", Mount = "patches/zh" };
        zhPack.Files["zh.pak"] = RandomNumberGenerator.GetBytes(32_000);
        var (zhPath, zhRaw) = zhPack.WriteTo(dir);
        var zhAsset = zhRaw with { Download = true, Required = false };

        var localAsset = new ManifestAsset("gamedata", "gamedata", 0, "") { Kind = AssetKind.Dir, Download = false, Required = false };

        var code = new TestPackage
        {
            Schema = 5,
            Id = "io.gizlet.s5card",
            Version = "1.0.0",
            Kind = "app",
            Target = HandheldTarget.Gnu,
            Tier = "lite",
            Entry = "bin/main",
            Assets = [baseAsset, zhAsset, localAsset],
        };
        code.Files["bin/main"] = RandomNumberGenerator.GetBytes(20_000);
        code.UnixModes["bin/main"] = 0x81ED;
        var codePath = code.WriteTo(dir);

        using var client = Serve(tool, image);
        Assert.Equal(CardOpenState.Clean, (await client.OpenAsync(ct)).State);

        // Install Schema 5 app passing ONLY the required hosted pack (omitting optional zh-patch & local gamedata).
        var install = new InstallRequest(
            "io.gizlet.s5card",
            codePath,
            null,
            new FileInfo(codePath).Length,
            Sha(codePath),
            new InstallOrigin("github.com/gizlet/s5card", 105, "stable"),
            Favorite: false)
        {
            Assets = [new InstallAsset(baseAsset.Name, baseAsset.Mount, baseAsset.Size, baseAsset.Sha256, Source: basePath)],
        };
        var installed = await client.InstallAsync(install, cancellationToken: ct);
        Assert.Equal("1.0.0", installed.Version);

        var info = await client.InfoAsync(ct);
        var pkg = info.Packages.Single(p => p.Id == "io.gizlet.s5card");
        Assert.Equal(5, pkg.Schema);
        Assert.Equal(["base"], pkg.InstalledAssets);
        Assert.True(info.CanReuseAsset("io.gizlet.s5card", baseAsset));
        Assert.False(info.CanReuseAsset("io.gizlet.s5card", zhAsset));
        Assert.False(info.CanReuseAsset("io.gizlet.s5card", localAsset));

        // Add optional DLC via asset_add and verify installed_assets updates.
        var added = await client.AssetAddAsync(
            new AssetAddRequest("io.gizlet.s5card", zhAsset.Name, zhAsset.Mount, zhAsset.Size, zhAsset.Sha256, Source: zhPath),
            cancellationToken: ct);
        Assert.Equal("zh-patch", added.Name);
        Assert.False(added.Replaced);
        info = await client.InfoAsync(ct);
        Assert.Equal(["base", "zh-patch"], info.Packages.Single(p => p.Id == "io.gizlet.s5card").InstalledAssets);
        Assert.True(info.CanReuseAsset("io.gizlet.s5card", zhAsset));

        // Refuses removing required slot with asset_required.
        var reqErr = await Assert.ThrowsAsync<CardToolException>(() => client.AssetRemoveAsync("io.gizlet.s5card", "base", ct));
        Assert.Equal(CardToolException.AssetRequired, reqErr.Code);

        // Removes optional slot cleanly and updates installed_assets.
        var removed = await client.AssetRemoveAsync("io.gizlet.s5card", "zh-patch", ct);
        Assert.True(removed.Removed);
        info = await client.InfoAsync(ct);
        Assert.Equal(["base"], info.Packages.Single(p => p.Id == "io.gizlet.s5card").InstalledAssets);

        // Stage and read back an Inbox Schema 3 plan containing asset_add and asset_remove.
        var zhInboxName = PackageManifest.AssetFileName("io.gizlet.s5card", "zh-patch");
        var v3Plan = new InboxPlan
        {
            Id = InboxPlan.NewId(DateTimeOffset.UtcNow),
            From = "Gizlet Launcher Test",
            Created = "2026-12-16T00:00:00Z",
            Changes =
            [
                new PlanChange
                {
                    Op = PlanChange.AssetAdd,
                    Id = "io.gizlet.s5card",
                    AssetName = zhAsset.Name,
                    AssetMount = zhAsset.Mount,
                    File = zhInboxName,
                    Size = zhAsset.Size,
                    Sha256 = zhAsset.Sha256,
                },
                new PlanChange
                {
                    Op = PlanChange.AssetRemove,
                    Id = "io.gizlet.s5card",
                    AssetName = zhAsset.Name,
                },
            ],
        };
        Assert.Equal(InboxPlan.AssetOpsSchema, v3Plan.EffectiveSchema);
        await client.StageAsync(
            new StageRequest(v3Plan, [new StageFile(zhInboxName, zhPath, zhAsset.Size, zhAsset.Sha256)], []),
            cancellationToken: ct);
        info = await client.InfoAsync(ct);
        Assert.False(info.PlanUnreadable);
        Assert.NotNull(info.Plan);
        Assert.Equal(InboxPlan.AssetOpsSchema, info.Plan.EffectiveSchema);
        Assert.Equal(2, info.Plan.Changes.Count);
        Assert.Contains(info.Staged, e => e.Name == zhInboxName);

        var closed = await client.CloseAsync(ct);
        Assert.True(closed.Ok, string.Join("; ", closed.Problems));
    }

    sealed class SyncProgress(Action<CardProgress> report) : IProgress<CardProgress>
    {
        public void Report(CardProgress value) => report(value);
    }

    public void Dispose()
    {
        foreach (var process in processes)
        {
            try
            {
                if (!process.HasExited) process.Kill();
            }
            catch (InvalidOperationException)
            {
            }
            process.Dispose();
        }
        temp.Dispose();
    }
}
