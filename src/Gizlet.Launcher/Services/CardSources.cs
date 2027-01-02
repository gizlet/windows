using System.IO.Pipelines;
using System.Text;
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

/// <summary>A non-system disk filtered out by <see cref="DiskRules"/>, shown with its refusal reason and optional read-only diagnostic logs access.</summary>
sealed record SkippedCardDisk(DiskInfo Disk, DiskRefusalReason Reason, bool CanInspectBootLogs)
{
    public string Name => Disk.Reader is { Length: > 0 } reader ? reader : S.Disk(Disk.Number);

    public string Title => $"{Name} · {S.Size(Disk.Size)}";

    public bool SameEntry(SkippedCardDisk other) =>
        Reason == other.Reason
        && CanInspectBootLogs == other.CanInspectBootLogs
        && DiskIdentity.Of(Disk).SameAs(DiskIdentity.Of(other.Disk))
        && Disk.VolumeNames == other.Disk.VolumeNames;
}

/// <summary>Snapshot of eligible cards and user-visible skipped disks from one enumeration pass.</summary>
sealed record CardListSnapshot(IReadOnlyList<CardDisk> Cards, IReadOnlyList<SkippedCardDisk> Skipped);

/// <summary>An open card: gizlet-card's protocol through the helper, until disposed.</summary>
sealed class OpenCard(CardDisk disk, CardClient client, Action close) : IDisposable
{
    public CardDisk Disk { get; set; } = disk;
    public CardClient Client { get; } = client;
    /// <summary>The card's file operations, closing and ejecting, shared by every page that shows it.</summary>
    public CardSession Session { get; } = new(client) { Log = message => App.Log(message) };
    /// <summary>What <c>open</c> said about the data filesystem.</summary>
    public CardOpenState? State { get; set; }
    /// <summary>Snapshot of the mounted exFAT <c>GIZLETDATA</c> volume captured before the helper locked volumes on a 4-partition card.</summary>
    public UserDataSnapshot? UserData { get; set; }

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
    Task<CardListSnapshot> ListAsync();

    /// <summary>Opens a Gizlet OS card for its data partition; <paramref name="asking"/> runs just before Windows asks for permission.</summary>
    Task<OpenCard> OpenAsync(CardDisk disk, Action asking, CancellationToken cancellationToken);

    /// <summary>Inspects the card's mounted FAT/exFAT boot partition(s) for boot logs and DTBs without elevation.</summary>
    Task<BootLogReport> InspectBootLogsAsync(DiskInfo disk, string clientApp);

    /// <summary>Removes <c>freq.txt</c> and legacy frequency flags on <c>GIZLETBOOT</c>; refuses non-Gizlet cards.</summary>
    Task<IReadOnlyList<string>> ResetFreqConfigAsync(CardDisk disk);

    /// <summary>Writes <c>dtbs/selection.txt</c> on <c>GIZLETBOOT</c> without UAC; refuses non-Gizlet cards.</summary>
    Task SetBoardSelectionAsync(CardDisk disk, string selection);

    /// <summary>Clears old logs on <c>GIZLETBOOT</c>; refuses non-Gizlet cards.</summary>
    Task ClearOldLogsAsync(CardDisk disk);
}

/// <summary>The card readers of this PC, opened through the elevated helper.</summary>
sealed class ReaderCards : ICardSource
{
    /// <summary>Boot partitions read already, by volume, serial and media change count: the list is read every two seconds.</summary>
    readonly Dictionary<string, BootInfo> boots = new(StringComparer.OrdinalIgnoreCase);
    string? lastScanDiagnostic;

    public async Task<CardListSnapshot> ListAsync()
    {
        var scan = await FlashSession.ScanCardsAsync();
        var diagnostic = DiskRules.FormatScanDiagnostic(scan);
        var logChange = false;
        lock (boots)
        {
            if (!string.Equals(lastScanDiagnostic, diagnostic, StringComparison.Ordinal))
            {
                lastScanDiagnostic = diagnostic;
                logChange = true;
            }
        }
        if (logChange) App.Log(diagnostic);

        return await Task.Run(() =>
        {
            var cards = scan.Eligible.Select(disk =>
            {
                var boot = disk.Volumes.FirstOrDefault(v => string.Equals(v.Label, DiskInfo.GizletBootLabel, StringComparison.OrdinalIgnoreCase));
                if (boot is null) return new CardDisk(disk, BootInfo.Unknown);
                var key = $"{boot.GuidPath}|{boot.Serial}|{disk.MediaChangeCount}|{disk.ArrivedAt}";
                lock (boots)
                {
                    if (!boots.TryGetValue(key, out var info)) boots[key] = info = BootInfo.Read(boot.MountPoint ?? boot.GuidPath);
                    return new CardDisk(disk, info);
                }
            }).ToList();
            var skipped = scan.Skipped.Select(s => new SkippedCardDisk(s.Disk, s.Reason, s.CanInspectBootLogs)).ToList();
            return new CardListSnapshot(cards, skipped);
        });
    }

    public async Task<OpenCard> OpenAsync(CardDisk disk, Action asking, CancellationToken cancellationToken)
    {
        var dataMount = disk.Disk.GizletDataVolume?.MountPoint;
        var userData = dataMount is { Length: > 0 }
            ? await Task.Run(() => UserDataVolume.TryRead(dataMount), cancellationToken)
            : null;
        var open = await FlashSession.OpenCardAsync(disk, asking, cancellationToken);
        open.UserData = userData;
        return open;
    }

    public Task<BootLogReport> InspectBootLogsAsync(DiskInfo disk, string clientApp) =>
        Task.Run(() => CardBootLogs.Inspect(disk, clientApp));

    static readonly string[] ProtectedPaths = [AppContext.BaseDirectory, DataLayout.Default.Root];

    public Task<IReadOnlyList<string>> ResetFreqConfigAsync(CardDisk disk) =>
        Task.Run(() =>
        {
            var removed = BootVolumeWriter.ResetFreqConfig(disk.Disk, ProtectedPaths);
            lock (boots) boots.Clear();
            return removed;
        });

    public Task SetBoardSelectionAsync(CardDisk disk, string selection) =>
        Task.Run(() =>
        {
            BootVolumeWriter.SetBoardSelection(disk.Disk, selection, ProtectedPaths);
            lock (boots) boots.Clear();
        });

    public Task ClearOldLogsAsync(CardDisk disk)
    {
        return Task.Run(() =>
        {
            BootVolumeWriter.ClearOldLogs(disk.Disk, ProtectedPaths);
            lock (boots) boots.Clear();
        });
    }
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
    readonly Dictionary<int, DemoBootState> bootStates = [];
    readonly IReadOnlyList<CardDisk> disks;
    readonly IReadOnlyList<SkippedCardDisk> skipped;

    sealed class DemoBootState
    {
        public bool IsGizlet { get; init; }
        public string? UBootLog { get; set; }
        public string? LinuxLog { get; set; }
        public string? LateLog { get; set; }
        public string? EmmcBootTxt { get; set; }
        public string? StockBootIni { get; set; }
        public FdtSummary? DtbSummary { get; init; }
        public string? FreqTxt { get; set; }
        public string? BoardSelection { get; set; } = Core.Card.BoardSelection.Auto;
    }

    public DemoCards()
    {
        var lastBoot = new DateTimeOffset(2026, 12, 6, 13, 14, 0, TimeSpan.Zero);
        var withInbox = new HashSet<string> { BootInfo.CardInbox };
        disks =
        [
            Disk(4, "SanDisk", "SD Card", 31_914_983_424, "GIZLETBOOT", new BootInfo("R36S V30", lastBoot, withInbox) { MachineModel = "Game Console R36S V30", Board = OsImages.Rk3326 }),
            Disk(5, "Kingston", "SD Card", 15_931_539_456, "GIZLETBOOT", new BootInfo("R36S V30", lastBoot.AddDays(-12), new HashSet<string>()) { MachineModel = "Game Console R36S V30", Board = OsImages.Rk3326 }),
            Disk(6, "Lexar", "SD Card", 63_864_569_856, "GIZLETBOOT", new BootInfo("R36MAX2", lastBoot.AddDays(-2), withInbox) { MachineModel = "R36MAX2 (1024x768)", Board = OsImages.Rk3326 }),
            Disk(7, "Generic", "SD Card", 63_864_569_856, "NO NAME", BootInfo.Unknown),
            Disk(8, "Transcend", "SD Card", 31_914_983_424, "GIZLETBOOT", new BootInfo("R36S V30", lastBoot.AddDays(-1), withInbox) { MachineModel = "Game Console R36S V30", Board = OsImages.Rk3326 }),
        ];
        var fixedReaderDisk = new DiskInfo
        {
            Number = 9,
            DevicePath = @"\\?\usbstor#disk&ven_generic&prod_fixed_reader#demo9",
            Size = 31_914_983_424,
            Bus = DiskBus.Usb,
            RemovableMedia = false,
            Vendor = "Generic",
            Product = "Fixed Card Reader",
            Serial = "DEMO9",
            MediaChangeCount = 1,
            ArrivedAt = 1,
            Volumes = [new DiskVolume { GuidPath = @"\\?\Volume{demo-9}\", Label = DiskInfo.GizletBootLabel, FileSystem = "FAT", Serial = 9 }],
        };
        skipped =
        [
            new SkippedCardDisk(fixedReaderDisk, DiskRefusalReason.FixedDisk, DiskRules.CanInspectBootLogsReadOnly(fixedReaderDisk)),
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

    public Task<CardListSnapshot> ListAsync() => Task.FromResult(new CardListSnapshot(disks, skipped));

    public Task<BootLogReport> InspectBootLogsAsync(DiskInfo disk, string clientApp)
    {
        var state = BootStateFor(disk.Number);
        return Task.FromResult(BuildDemoReport(disk, state, clientApp));
    }

    public Task<IReadOnlyList<string>> ResetFreqConfigAsync(CardDisk disk)
    {
        var state = BootStateFor(disk.Disk.Number);
        if (!state.IsGizlet) throw new InvalidOperationException("Stock cards are strictly read-only.");
        if (state.FreqTxt is null) return Task.FromResult<IReadOnlyList<string>>([]);
        state.FreqTxt = null;
        return Task.FromResult<IReadOnlyList<string>>([CardBootLogs.FreqConfigFileName]);
    }

    public Task SetBoardSelectionAsync(CardDisk disk, string selection)
    {
        var state = BootStateFor(disk.Disk.Number);
        if (!state.IsGizlet) throw new InvalidOperationException("Stock cards are strictly read-only.");
        if (!Core.Card.BoardSelection.TryParse(selection, out var normalized)) throw new ArgumentException($"Invalid board selection: {selection}", nameof(selection));
        state.BoardSelection = normalized;
        return Task.CompletedTask;
    }

    public Task ClearOldLogsAsync(CardDisk disk)
    {
        var state = BootStateFor(disk.Disk.Number);
        if (!state.IsGizlet) throw new InvalidOperationException("Stock cards are strictly read-only.");
        state.UBootLog = null;
        state.LinuxLog = null;
        state.LateLog = null;
        state.EmmcBootTxt = null;
        return Task.CompletedTask;
    }

    DemoBootState BootStateFor(int number)
    {
        if (bootStates.TryGetValue(number, out var existing)) return existing;
        var created = number switch
        {
            4 => new DemoBootState
            {
                IsGizlet = true,
                UBootLog = """
                    # GIZLET UBOOT LOG v2
                    gizlet_stage=booti
                    hwrev=rg351v
                    gizlet_emmc=no
                    gizlet_lcd_rst=d3
                    gizlet_selection=g80c
                    gizlet_dtb=g80c.dtb

                    [soc]
                    soc=px30 ddr_grf_con1=0x00000000
                    ram_mb=1024 ddr_os2=0x30200106 ddr_os3=0x00000000

                    [pmic]
                    pmic_id=8170 on_src=0x40 off_src=0x00 vbat_mv=4018 dc_det=0
                    i2c0_addrs=0x20

                    [adc]
                    adc0=509 adc1=498 adc2=1020

                    [emmc]
                    present=no rc=init:-95 mb=0

                    [gpio]
                    rst=FLFF pwr=FLFF amux=LFLL audio=FF misc=FFLF
                    gpio3_map=FFFLFFLF FFFFFFFF FFFFFFFF FFFLFFFF
                    """,
                LinuxLog = """
                    == Gizlet OS diag summary
                    os_version=Gizlet OS v0.5.12
                    machine_model=Game Console G80C
                    dsi_probe=display ID fe 52 02 (04=3 da..dc=0), using default profile
                    drm=DSI-1:connected(enabled)
                    backlight=200/255
                    audio=card0:G80C(rk817)
                    usb=none
                    failed_units=none
                    == dmesg
                    [    1.842] panel-generic-dsi ff450000.dsi.0: display ID fe 52 02 (04=3 da..dc=0), using default profile
                    [    2.118] rockchip-drm display-subsystem: bound ff450000.dsi
                    [    4.305] input: r36s_Gamepad as /devices/platform/joypad/input/input1
                    """,
                LateLog = "== Gizlet OS state 15 s after boot\n== sound cards\n 0 [G80C           ]: simple-card - G80C\n== usb devices\n",
            },
            5 => new DemoBootState
            {
                IsGizlet = true,
                UBootLog = """
                    # GIZLET UBOOT LOG v2
                    gizlet_stage=booti
                    hwrev=rg351v
                    gizlet_emmc=yes
                    gizlet_lcd_rst=d3
                    gizlet_selection=r36max-1024
                    gizlet_dtb=r36max-1024.dtb

                    [soc]
                    soc=px30 ddr_grf_con1=0x00000000
                    ram_mb=1024 ddr_os2=0x30200106 ddr_os3=0x00000000

                    [pmic]
                    pmic_id=8170 on_src=0x40 off_src=0x08 vbat_mv=3942 dc_det=0
                    i2c0_addrs=0x20

                    [adc]
                    adc0=510 adc1=502 adc2=1020

                    [emmc]
                    present=yes rc=0 mb=7456 cid=15:AJTD4R:07
                    parts=p1:fat:128M,p2:ext4:3200M,p3:fat:4100M
                    dtbs_found=1 saved=emmc-0.dtb

                    [gpio]
                    rst=FLFF pwr=FLF- amux=LFLL audio=FF misc=FFLF
                    gpio0_safe=A2:F B5:F B7:F C1:F
                    gpio2_map=FFFFFFFF FFFLF-LF FFFFFLFF
                    gpio3_map=FFFLFFLF FFFFFFFL FFFFFFFF FFFLFFFF

                    [emmc_dtb]
                    src=p1:/rk3326-r36s-linux.dtb size=91479 crc32=a41c920b
                    model=R36S V12 Clone 8GB eMCP Panel 5
                    """,
                EmmcBootTxt = "load mmc 0:1 ${fdt_addr_r} rk3326-r36s-linux.dtb\n",
                DtbSummary = new FdtSummary
                {
                    FileName = "emmc-0.dtb",
                    Size = 91479,
                    Sha256 = "a41c920b1234567890abcdef1234567890abcdef1234567890abcdef12345678",
                    Model = "R36S V12 Clone 8GB eMCP Panel 5",
                    PanelResetGpio = new FdtGpio(3, 27, true, 1),
                    PanelPowerSupply = new FdtRegulatorRef("power-supply", "vcc18-lcd0", "vcc18_lcd0", new FdtGpio(3, 3, false, 1), 1800, 1800),
                    PanelInitSequence = new FdtPanelSequence(370, 24, "b9f11283", "34cf191188f50000000000000000000000000000000000000000000000000000"),
                    DisplayTiming = new FdtDisplayTiming(640, 480, 30000, 150, 40, 135, 20, 6, 12),
                    PmicCompatible = "rockchip,rk817",
                    LdoReg8 = new FdtVoltageRange(3300, 3300),
                    JoypadAmuxEnGpio = new FdtGpio(2, 11, true, 2),
                    JoypadChannelMapping = [2, 3, 1, 0],
                    HasExternalAmplifier = false,
                },
            },
            6 => new DemoBootState
            {
                IsGizlet = true,
                UBootLog = """
                    # GIZLET UBOOT LOG v2
                    gizlet_stage=low-battery
                    hwrev=rg351v
                    gizlet_emmc=no
                    gizlet_lcd_rst=b7

                    [soc]
                    soc=px30s ddr_grf_con1=0x0000c000
                    ram_mb=512 ddr_os2=0x30100105 ddr_os3=0x00000000

                    [pmic]
                    pmic_id=8090 on_src=0x40 off_src=0x04 vbat_mv=3412 dc_det=0
                    i2c0_addrs=0x20

                    [adc]
                    adc0=507 adc1=504 adc2=1018

                    [emmc]
                    present=no rc=init:-95 mb=0

                    [gpio]
                    rst=LFFF pwr=LFFF amux=FLLL audio=FF misc=FFLF
                    """,
            },
            7 => new DemoBootState
            {
                IsGizlet = false,
                StockBootIni = "odroidgoa-uboot-config\nload mmc 1:1 ${fdt_addr_r} rk3326-r36s-linux.dtb\n",
                DtbSummary = new FdtSummary
                {
                    FileName = "rk3326-r36s-linux.dtb",
                    Size = 91479,
                    Sha256 = "5fbba0469fc81234567890abcdef1234567890abcdef1234567890abcdef1234",
                    Model = "G80CA-MB V1.3-20251212 Panel 8",
                    PanelResetGpio = new FdtGpio(3, 27, true, 1),
                    PanelPowerSupply = new FdtRegulatorRef("power-supply", "vcc18-lcd0", "vcc18_lcd0", new FdtGpio(3, 3, false, 1), 1800, 1800),
                    PanelInitSequence = new FdtPanelSequence(370, 24, "b9f11283", "34cf191188f50000000000000000000000000000000000000000000000000000"),
                    DisplayTiming = new FdtDisplayTiming(640, 480, 30000, 150, 40, 135, 20, 6, 12),
                    PmicCompatible = "rockchip,rk817",
                    LdoReg8 = new FdtVoltageRange(3300, 3300),
                    JoypadAmuxEnGpio = new FdtGpio(2, 11, true, 2),
                    JoypadChannelMapping = [2, 3, 1, 0],
                    HasExternalAmplifier = false,
                },
            },
            9 => new DemoBootState
            {
                IsGizlet = true,
                UBootLog = """
                    # GIZLET UBOOT LOG v2
                    gizlet_stage=booti
                    hwrev=rg351v
                    gizlet_emmc=no
                    gizlet_lcd_rst=d3
                    gizlet_selection=r36s-v20
                    gizlet_dtb=r36s-v20.dtb

                    [soc]
                    soc=px30 ddr_grf_con1=0x00000000
                    ram_mb=1024 ddr_os2=0x30200106 ddr_os3=0x00000000
                    """,
            },
            _ => new DemoBootState { IsGizlet = true },
        };
        bootStates[number] = created;
        return created;
    }

    static BootLogReport BuildDemoReport(DiskInfo disk, DemoBootState state, string clientApp)
    {
        var vol = disk.Volumes.Count > 0 ? BootLogVolume.From(disk.Volumes[0]) : new BootLogVolume("", null, state.IsGizlet ? CardBootLogs.GizletBootLabel : "BOOT");
        var files = new List<BootLogFile>();
        var virtualFiles = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);

        void AddText(string name, string? text, BootLogFileKind kind, bool needsRedaction)
        {
            if (text is null) return;
            var bytes = Encoding.UTF8.GetBytes(text);
            virtualFiles[name] = bytes;
            files.Add(new BootLogFile(name, "", vol.RootPath, null, bytes.Length, kind, Openable: true, NeedsRedaction: needsRedaction));
        }

        if (state.IsGizlet)
        {
            AddText("uboot.log", state.UBootLog, BootLogFileKind.UBootLog, needsRedaction: true);
            if (state.DtbSummary is { } emmcDtb)
            {
                var stub = Encoding.ASCII.GetBytes("DEMO-DTB");
                virtualFiles[emmcDtb.FileName] = stub;
                files.Add(new BootLogFile(emmcDtb.FileName, "", vol.RootPath, null, emmcDtb.Size, BootLogFileKind.EmmcDtb, Openable: false, NeedsRedaction: false));
            }
            AddText("emmc-boot.txt", state.EmmcBootTxt, BootLogFileKind.EmmcBootConfig, needsRedaction: true);
            AddText("gizlet.log", state.LinuxLog, BootLogFileKind.LinuxLog, needsRedaction: true);
            AddText("gizlet-late.log", state.LateLog, BootLogFileKind.LinuxLateLog, needsRedaction: true);
        }
        else
        {
            if (state.DtbSummary is { } stockDtb)
            {
                var stub = Encoding.ASCII.GetBytes("DEMO-DTB");
                virtualFiles[stockDtb.FileName] = stub;
                files.Add(new BootLogFile(stockDtb.FileName, "", vol.RootPath, null, stockDtb.Size, BootLogFileKind.StockDtb, Openable: false, NeedsRedaction: false));
            }
            AddText("boot.ini", state.StockBootIni, BootLogFileKind.StockBootConfig, needsRedaction: true);
        }

        var uboot = state.UBootLog is not null ? CardBootLogs.ParseUBootLog(state.UBootLog) : null;
        var linux = state.LinuxLog is not null ? CardBootLogs.ParseLinuxLog(state.LinuxLog, state.LateLog) : null;
        var stage = CardBootLogs.ClassifyStage(state.IsGizlet, state.UBootLog is not null, uboot, state.LinuxLog is not null);
        var flags = new List<string>();
        string? freqSummary = null;
        if (state.IsGizlet && state.FreqTxt is not null)
        {
            freqSummary = CardBootLogs.TryParseFreqSummary(state.FreqTxt);
            flags.Add(freqSummary is not null
                ? $"{CardBootLogs.FreqConfigFileName}({freqSummary.Replace(", ", ",", StringComparison.Ordinal)})"
                : CardBootLogs.FreqConfigFileName);
        }
        var overrides = new BootLogOverrides(flags.Count > 0, freqSummary, state.IsGizlet ? state.BoardSelection : null, flags);
        IReadOnlyList<FdtSummary> dtbs = state.DtbSummary is not null ? [state.DtbSummary] : [];
        var stockCfg = !state.IsGizlet && state.StockBootIni is not null ? "boot.ini -> dtb=rk3326-r36s-linux.dtb" : null;

        var summary = CardBootLogs.FormatSummary(
            clientApp: clientApp,
            isGizletCard: state.IsGizlet,
            stage: stage,
            overrides: overrides,
            uboot: uboot,
            linux: linux,
            hasLateLog: state.LateLog is not null,
            dtbs: dtbs,
            stockBootConfigSummary: stockCfg,
            files: files);

        return new BootLogReport
        {
            IsGizletCard = state.IsGizlet,
            Stage = stage,
            BootVolume = vol,
            Volumes = [vol],
            Files = files,
            UBoot = uboot,
            Linux = linux,
            HasLateLog = state.LateLog is not null,
            Dtbs = dtbs,
            StockBootConfigSummary = stockCfg,
            Overrides = overrides,
            Summary = summary,
            IsDemo = true,
            VirtualFiles = virtualFiles,
        };
    }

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
