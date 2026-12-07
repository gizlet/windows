using System.IO.Pipelines;
using Gizlet.Core;
using Gizlet.Core.Card;
using Gizlet.Core.Flash;
using Gizlet.Windows;

namespace Gizlet.Launcher.Services;

/// <summary>A card in a reader, with what its boot partition tells without administrator rights.</summary>
sealed record CardDisk(DiskInfo Disk, BootInfo Boot)
{
    public bool IsGizlet => Disk.HasGizletOs;

    /// <summary>The name the page shows: the reader's vendor and product, or the disk number.</summary>
    public string Name => Disk.Reader is { Length: > 0 } reader ? reader : S.Disk(Disk.Number);

    public string Title => $"{Name} · {S.Size(Disk.Size)}";

    public bool SameCard(CardDisk other) => DiskIdentity.Of(Disk).SameAs(DiskIdentity.Of(other.Disk));

    /// <summary>The same reader and card, whatever Windows tells of its volumes now (<see cref="DiskIdentity.SameMedia"/>).</summary>
    public bool SameMedia(CardDisk other) => DiskIdentity.Of(Disk).SameMedia(DiskIdentity.Of(other.Disk));
}

/// <summary>An open card: gizlet-card's protocol through the helper, until disposed.</summary>
sealed class OpenCard(CardDisk disk, CardClient client, Action close) : IDisposable
{
    public CardDisk Disk { get; set; } = disk;
    public CardClient Client { get; } = client;
    /// <summary>The card's file operations, closing and ejecting, shared by every page that shows it.</summary>
    public CardSession Session { get; } = new(client) { Log = message => App.Log(message) };
    /// <summary>What <c>open</c> said about the data filesystem.</summary>
    public CardOpenState? State { get; set; }

    /// <summary>The helper said the card was taken out, put back or swapped.</summary>
    public event EventHandler? DiskChanged;

    internal void RaiseDiskChanged() => DiskChanged?.Invoke(this, EventArgs.Empty);

    public void Dispose()
    {
        Client.Dispose();
        close();
    }
}

/// <summary>Where the TF card page finds cards and opens them.</summary>
interface ICardSource
{
    Task<IReadOnlyList<CardDisk>> ListAsync();

    /// <summary>Opens a Gizlet OS card for its data partition; <paramref name="asking"/> runs just before Windows asks for permission.</summary>
    Task<OpenCard> OpenAsync(CardDisk disk, Action asking, CancellationToken cancellationToken);
}

/// <summary>The card readers of this PC, opened through the elevated helper.</summary>
sealed class ReaderCards : ICardSource
{
    /// <summary>Boot partitions read already, by volume, serial and media change count: the list is read every two seconds.</summary>
    readonly Dictionary<string, BootInfo> boots = new(StringComparer.OrdinalIgnoreCase);

    public async Task<IReadOnlyList<CardDisk>> ListAsync()
    {
        var disks = await FlashSession.CardsAsync();
        return await Task.Run<IReadOnlyList<CardDisk>>(() => disks.Select(disk =>
        {
            var boot = disk.Volumes.FirstOrDefault(v => string.Equals(v.Label, "GIZLETBOOT", StringComparison.OrdinalIgnoreCase));
            if (boot is null) return new CardDisk(disk, BootInfo.Unknown);
            var key = $"{boot.GuidPath}|{boot.Serial}|{disk.MediaChangeCount}|{disk.ArrivedAt}";
            lock (boots)
            {
                if (!boots.TryGetValue(key, out var info)) boots[key] = info = BootInfo.Read(boot.MountPoint ?? boot.GuidPath);
                return new CardDisk(disk, info);
            }
        }).ToList());
    }

    public Task<OpenCard> OpenAsync(CardDisk disk, Action asking, CancellationToken cancellationToken) =>
        FlashSession.OpenCardAsync(disk, asking, cancellationToken);
}

/// <summary>
/// Cards that live in memory (<c>GIZLET_DEMO_CARDS=1</c>), for the UI check on a machine without a
/// card reader: a Gizlet OS card with apps, pending results and two profiles' files, one whose
/// system is older, one whose last desktop write was cut short, another card, and one with app changes
/// an older desktop left in its inbox.
/// </summary>
sealed class DemoCards : ICardSource
{
    public static bool Enabled => Environment.GetEnvironmentVariable("GIZLET_DEMO_CARDS") == "1";

    static readonly Lazy<DemoCards> shared = new(() => new DemoCards());

    /// <summary>
    /// The demo cards for as long as the Launcher runs, as real cards outlive a TF card page built again for
    /// another language, theme or profile: a card written by the page before is the same card here.
    /// </summary>
    public static DemoCards Shared => shared.Value;

    readonly Dictionary<int, MemoryCard> cards = [];
    readonly IReadOnlyList<CardDisk> disks;

    public DemoCards()
    {
        var lastBoot = new DateTimeOffset(2026, 12, 6, 13, 14, 0, TimeSpan.Zero);
        var withInbox = new HashSet<string> { BootInfo.CardInbox };
        disks =
        [
            Disk(4, "SanDisk", "SD Card", 31_914_983_424, "GIZLETBOOT", new BootInfo("R36S V30", lastBoot, withInbox) { MachineModel = "Game Console R36S V30" }),
            Disk(5, "Kingston", "SD Card", 15_931_539_456, "GIZLETBOOT", new BootInfo("R36S V30", lastBoot.AddDays(-12), new HashSet<string>()) { MachineModel = "Game Console R36S V30" }),
            Disk(6, "Lexar", "SD Card", 63_864_569_856, "GIZLETBOOT", new BootInfo("R36MAX2", lastBoot.AddDays(-2), withInbox) { MachineModel = "R36MAX2 (1024x768)" }),
            Disk(7, "Generic", "SD Card", 63_864_569_856, "NO NAME", BootInfo.Unknown),
            Disk(8, "Transcend", "SD Card", 31_914_983_424, "GIZLETBOOT", new BootInfo("R36S V30", lastBoot.AddDays(-1), withInbox) { MachineModel = "Game Console R36S V30" }),
        ];
    }

    static CardDisk Disk(int number, string vendor, string product, long size, string label, BootInfo boot) => new(new DiskInfo
    {
        Number = number,
        DevicePath = $@"\\?\usbstor#disk&ven_{vendor.ToLowerInvariant()}#demo{number}",
        Size = size,
        Bus = DiskBus.Usb,
        RemovableMedia = true,
        Vendor = vendor,
        Product = product,
        Serial = $"DEMO{number}",
        MediaChangeCount = 1,
        ArrivedAt = 1,
        Volumes = [new DiskVolume { GuidPath = $@"\\?\Volume{{demo-{number}}}\", Label = label, FileSystem = "FAT", Serial = (uint)number }],
    }, boot);

    public Task<IReadOnlyList<CardDisk>> ListAsync() => Task.FromResult(disks);

    public Task<OpenCard> OpenAsync(CardDisk disk, Action asking, CancellationToken cancellationToken)
    {
        if (!cards.TryGetValue(disk.Disk.Number, out var card)) cards[disk.Disk.Number] = card = Fill(disk.Disk.Number);
        var toCard = new Pipe();
        var fromCard = new Pipe();
        var stop = new CancellationTokenSource();
        _ = Task.Run(() => card.ServeAsync(new StreamReader(toCard.Reader.AsStream()), new StreamWriter(fromCard.Writer.AsStream()) { AutoFlush = true }, stop.Token), CancellationToken.None);
        var client = new CardClient(new StreamReader(fromCard.Reader.AsStream()), new StreamWriter(toCard.Writer.AsStream()) { AutoFlush = true });
        return Task.FromResult(new OpenCard(disk, client, () =>
        {
            stop.Cancel();
            toCard.Writer.Complete();
        }));
    }

    static MemoryCard Fill(int number)
    {
        var card = new MemoryCard { Capacity = 31_000_000_000, Baseline = 12_800_000_000, Step = TimeSpan.FromMilliseconds(1500), VerifyHostFiles = false };
        var info = """{"schema":1,"model":"R36S V30","targets":["aarch64-unknown-linux-gnu","aarch64-unknown-linux-musl"],"tier":"lite","base":"v0.5.0","launcher":"v0.5.0","runtime":"v0.5.0","inbox":1}""";
        switch (number)
        {
            case 4:
                // Busy once, as a reader can be for a moment: the first eject is tried again.
                card.EjectFailures = 1;
                card.AddPackage("app", "io.gizlet.overeaten", "Overeaten", "1.4.2", "game", "github.com/gizlet/overeaten", 11, bytes: 182_000_000);
                card.Packages[^1].Manifest["names"] = new System.Text.Json.Nodes.JsonObject { ["zh-CN"] = "吃吃吃", ["zh-TW"] = "吃吃吃" };
                card.AddPackage("app", "io.gizlet.emulation-center", "Emulation Center", "0.3.1", "app", "github.com/gizlet/emulation-center", 12, bytes: 64_000_000);
                card.Packages[^1].Manifest["names"] = new System.Text.Json.Nodes.JsonObject { ["zh-CN"] = "模拟器中心", ["zh-TW"] = "模擬器中心", ["ja"] = "エミュレーションセンター" };
                card.AddPackage("service", "io.gizlet.tailscale", "Tailscale", "0.2.0-dev.14", null, "github.com/gizlet/tailscale", 13, "dev", bytes: 31_000_000);
                card.AddPackage("app", "io.gizlet.hello", "hello", "0.1.0", bytes: 2_000_000);
                card.Info = MemoryCard.Json(info);
                card.Results = MemoryCard.Json("""
                    {"schema":1,"plan":"20261206T121000Z-1a2b","from":"Gizlet Launcher for Windows 0.2.0","started":"2026-12-06T13:14:02Z","finished":"2026-12-06T13:15:31Z",
                     "results":[{"op":"install","id":"io.gizlet.overeaten","version":"1.4.2","status":"done"},{"op":"install","id":"io.gizlet.tailscale","version":"0.2.0-dev.14","status":"done"},
                                {"op":"install","id":"io.gizlet.pixel-garden","version":"0.2.0","status":"rejected","code":"tier","message":"needs a full-tier device"}]}
                    """);
                card.AddProfile("a1b2c3d4e5f6", "Ming");
                card.AddProfile("0f1e2d3c4b5a", "Hong");
                var day = new DateTimeOffset(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);
                card.AddFile("a1b2c3d4e5f6", "Music/Jay", null, day.AddDays(1));
                card.AddFile("a1b2c3d4e5f6", "Music/Sunny Day.mp3", new byte[5_200_000], day);
                card.AddFile("a1b2c3d4e5f6", "Music/Rice Field.flac", new byte[28_400_000], day);
                card.AddFile("a1b2c3d4e5f6", "Music/Playlist.m3u", new byte[2_000], day.AddDays(6));
                card.AddFile("a1b2c3d4e5f6", "Photos", null, day.AddDays(-3));
                card.AddFile("0f1e2d3c4b5a", "Notes.txt", new byte[1_200], day);
                break;
            case 5:
                card.Baseline = 3_800_000_000;
                card.Capacity = 15_900_000_000;
                card.AddPackage("app", "io.gizlet.overeaten", "Overeaten", "1.3.0", "game", "github.com/gizlet/overeaten", 11);
                card.AddPackage("app", "io.gizlet.emulation-center", "Emulation Center", "0.2.9", "app", "github.com/gizlet/emulation-center", 12);
                card.AddProfile("a1b2c3d4e5f6", "Ming");
                break;
            case 8:
                // An older desktop's write: install Bud Office and uninstall hello at the next start, from the inbox.
                card.AddPackage("app", "io.gizlet.overeaten", "Overeaten", "1.4.2", "game", "github.com/gizlet/overeaten", 11, bytes: 182_000_000);
                card.AddPackage("app", "io.gizlet.hello", "hello", "0.1.0", bytes: 2_000_000);
                card.Info = MemoryCard.Json(info);
                card.AddProfile("a1b2c3d4e5f6", "Ming");
                const string bud = "io.gizlet.bud-office-1.2.0-aarch64-unknown-linux-gnu-lite.gzl";
                const string budSha = "5c1e7a0d9b3f4e2a8c6d1f0b7e9a3c5d2f4b6e8a0c1d3f5b7e9a2c4d6f8b0e1a";
                card.Inbox[bud] = 38_500_000;
                card.InboxSha[bud] = budSha;
                card.InboxManifests[bud] = MemoryCard.Json("""{"schema":2,"kind":"app","id":"io.gizlet.bud-office","name":"Bud Office","names":{"zh-CN":"牛马办公室","zh-TW":"牛馬辦公室"},"version":"1.2.0","category":"game","color":"#C78B2C","target":"aarch64-unknown-linux-gnu","tier":"lite"}""");
                card.Plan = MemoryCard.Json($$"""
                    {"schema":1,"id":"20261205T081500Z-9c4e","from":"Gizlet Launcher for Windows 0.2.3","created":"2026-12-05T08:15:00Z","changes":[
                      {"op":"uninstall","id":"io.gizlet.hello","kind":"app"},
                      {"op":"install","file":"{{bud}}","id":"io.gizlet.bud-office","version":"1.2.0","kind":"app","size":38500000,"sha256":"{{budSha}}",
                       "repo":"github.com/gizlet/ui-check-bud","repository_id":1,"channel":"stable","favorite":true}]}
                    """);
                break;
            case 6:
                card.State = CardOpenState.Interrupted;
                card.Writable = false;
                card.AddPackage("app", "io.gizlet.overeaten", "Overeaten", "1.4.2", "game", "github.com/gizlet/overeaten", 11);
                card.Info = MemoryCard.Json(info.Replace("R36S V30", "R36MAX2", StringComparison.Ordinal));
                card.AddProfile("a1b2c3d4e5f6", "Ming");
                break;
        }
        return card;
    }
}
