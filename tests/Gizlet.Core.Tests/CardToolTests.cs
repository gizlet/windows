using System.Diagnostics;
using System.IO.Compression;
using System.IO.Pipelines;
using System.Security.Cryptography;
using System.Text;
using Gizlet.Core.Card;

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
/// <c>device/info.json</c> and the profile <c>a1b2c3d4e5f6</c> ("Ming") whose home holds
/// <c>notes.txt</c> and <c>Music/</c>.
/// </para>
/// </summary>
public sealed class CardToolTests : IDisposable
{
    const string Profile = "a1b2c3d4e5f6";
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
    CardClient Serve(string tool, string image)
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
        foreach (var argument in new[] { "--device", image, "--offset", "0", "serve" }) start.ArgumentList.Add(argument);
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

        // A plan: uninstall, install a local package, and a system update folder.
        var live = Package("live.gzl", 300_000);
        var system = temp.Combine("system-v0.5.1");
        Directory.CreateDirectory(Path.Combine(system, "runtime"));
        Directory.CreateDirectory(Path.Combine(system, "launcher"));
        File.WriteAllText(Path.Combine(system, "manifest.json"), """{"schema_version":1,"tag":"v0.5.1"}""");
        File.WriteAllText(Path.Combine(system, "manifest.json.sig"), "-----BEGIN SSH SIGNATURE-----\n");
        File.WriteAllBytes(Path.Combine(system, "runtime", "gizlet-runtime-1.sqfs"), RandomNumberGenerator.GetBytes(150_000));
        File.WriteAllBytes(Path.Combine(system, "launcher", "gizlet-launcher-0.5.1.gizlet"), RandomNumberGenerator.GetBytes(50_000));
        var editor = new CardEditor(info);
        editor.Uninstall("io.gizlet.hello");
        editor.Install(new InstallSource(Install("io.gizlet.live", "0.9.1", live), live, 600_000, "Gizlet Live"));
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
        Assert.Equal(Pending.Uninstall, pending.PendingFor("io.gizlet.hello"));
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
        foreach (var id in new[] { "io.gizlet.hello", "io.gizlet.live", "io.gizlet.share" }) undo.Undo(id);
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
