using System.Globalization;
using System.IO.Compression;
using System.Text;
using Gizlet.Core.Card;

namespace Gizlet.Core.Tests;

public class CardBootLogsTests
{
    const string ClientApp = "Gizlet Windows 0.3.3 (Win11 x64)";

    const string SampleUBootV2 = """
        # GIZLET UBOOT LOG v2
        gizlet_stage=booti
        hwrev=rg351v
        dtb_name=rk3326-anbernic-rg351v.dtb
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
        """;

    const string SampleUBootV1 = """
        gizlet_stage=booti
        hwrev=rg351v
        dtb_name=rk3326-anbernic-rg351v.dtb
        gizlet_emmc=no
        gizlet_lcd_rst=b7
        gizlet_selection=r36s-v20
        gizlet_dtb=r36s-v20.dtb
        gizlet_diag=adc0=508 adc2=1019 emmc_rc=-95 lcd_rst=LF
        bootargs=console=ttyS2,1500000n8 root=/dev/mmcblk0p2 ro
        """;

    [Fact]
    public void ClassifiesStage0NoBootLog()
    {
        using var temp = new TempDirectory();
        var vol = new BootLogVolume(temp.Path, temp.Path, CardBootLogs.GizletBootLabel);

        var report = CardBootLogs.Inspect([vol], ClientApp);

        Assert.True(report.IsGizletCard);
        Assert.Equal(BootLogStage.NoBootLog, report.Stage);
        Assert.Equal("STAGE_0_NO_BOOT_LOG", report.StageCode);
        Assert.Empty(report.Files);
        Assert.Contains("stage=STAGE_0_NO_BOOT_LOG", report.Summary, StringComparison.Ordinal);
        Assert.Contains("uboot.log=MISSING", report.Summary, StringComparison.Ordinal);
        Assert.StartsWith(CardBootLogs.SummaryStart, report.Summary, StringComparison.Ordinal);
        Assert.EndsWith(CardBootLogs.SummaryEnd, report.Summary, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("low-battery")]
    [InlineData("load-failed")]
    [InlineData("booti-returned")]
    public void ClassifiesStage1UBootHalt(string haltStage)
    {
        using var temp = new TempDirectory();
        var log = $"""
            # GIZLET UBOOT LOG v2
            gizlet_stage={haltStage}
            hwrev=rg351v
            gizlet_emmc=no
            gizlet_lcd_rst=b7

            [pmic]
            pmic_id=8090 on_src=0x40 off_src=0x04 vbat_mv=3412 dc_det=0
            """;
        File.WriteAllText(temp.Combine("uboot.log"), log);
        var vol = new BootLogVolume(temp.Path, temp.Path, CardBootLogs.GizletBootLabel);

        var report = CardBootLogs.Inspect([vol], ClientApp);

        Assert.Equal(BootLogStage.UBootHalt, report.Stage);
        Assert.Equal("STAGE_1_UBOOT_HALT", report.StageCode);
        Assert.Single(report.Files);
        Assert.Contains($"gizlet_stage={haltStage}", report.Summary, StringComparison.Ordinal);
        Assert.Contains("vbat_mv=3412", report.Summary, StringComparison.Ordinal);
        Assert.Contains($"halted in U-Boot: {haltStage}", report.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public void ClassifiesStage1UBootOnlyWithEmmcDtbAndV2Sections()
    {
        using var temp = new TempDirectory();
        File.WriteAllText(temp.Combine("uboot.log"), SampleUBootV2);
        File.WriteAllBytes(temp.Combine("emmc-0.dtb"), FdtBuilder.BuildSampleR36Dtb());
        File.WriteAllText(temp.Combine("emmc-boot.txt"), "load mmc 0:1 0x01f00000 rk3326-r36s-linux.dtb\n");
        var vol = new BootLogVolume(temp.Path, temp.Path, CardBootLogs.GizletBootLabel);

        var report = CardBootLogs.Inspect([vol], ClientApp);

        Assert.Equal(BootLogStage.UBootOnly, report.Stage);
        Assert.Equal("STAGE_1_UBOOT_ONLY", report.StageCode);
        Assert.NotNull(report.UBoot);
        Assert.Equal(2, report.UBoot.FormatVersion);
        Assert.Equal(3, report.Files.Count);
        Assert.Single(report.Dtbs);
        Assert.Contains("soc=px30", report.Summary, StringComparison.Ordinal);
        Assert.Contains("pmic_id=8170", report.Summary, StringComparison.Ordinal);
        Assert.Contains("adc0=510 adc1=502 adc2=1020", report.Summary, StringComparison.Ordinal);
        Assert.Contains("emmc=yes rc=0 mb=7456", report.Summary, StringComparison.Ordinal);
        Assert.Contains("gpio3_map=FFFLFFLF", report.Summary, StringComparison.Ordinal);
        Assert.Contains("emmc_dtb[0]=emmc-0.dtb", report.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public void SupportsLegacyUBootV1AndStage2LinuxBooted()
    {
        using var temp = new TempDirectory();
        File.WriteAllText(temp.Combine("uboot.log"), SampleUBootV1);
        File.WriteAllText(temp.Combine("gizlet.log"), """
            == Gizlet OS boot log
            Linux gizlet 7.1.0 #1 SMP aarch64 GNU/Linux
            == Gizlet OS services
            data mounts ready
            == display and input
            /sys/class/drm/card0-DSI-1/status: connected
            /sys/class/drm/card0-DSI-1/enabled: enabled
            /sys/class/backlight/backlight/brightness: 200
            == dmesg
            [    0.000000] Machine model: Game Console R36S V20
            [    1.842100] panel-generic-dsi ff450000.dsi.0: display ID fe 52 02 (04=3 da..dc=0), using default profile
            [    2.118000] rockchip-drm display-subsystem: bound ff450000.dsi
            """);
        File.WriteAllText(temp.Combine("gizlet-late.log"), """
            == Gizlet OS state 15 s after boot
            == sound cards
             0 [R36SV20        ]: simple-card - R36S-V20
            == usb devices
            1-1: 0bda:8179 speed=480 Realtek 802.11n NIC
            1-0: 1d6b:0002 speed=480 Linux Foundation 2.0 root hub
            == failed units
            """);
        var vol = new BootLogVolume(temp.Path, temp.Path, CardBootLogs.GizletBootLabel);

        var report = CardBootLogs.Inspect([vol], ClientApp);

        Assert.Equal(BootLogStage.LinuxBooted, report.Stage);
        Assert.Equal("STAGE_2_LINUX_BOOTED", report.StageCode);
        Assert.NotNull(report.UBoot);
        Assert.Equal(1, report.UBoot.FormatVersion);
        Assert.True(report.HasLateLog);
        Assert.Equal(3, report.Files.Count);
        Assert.NotNull(report.Linux);
        Assert.Equal("Game Console R36S V20", report.Linux.MachineModel);
        Assert.Contains("gizlet_diag=adc0=508", report.Summary, StringComparison.Ordinal);
        Assert.Contains("drm=DSI-1:connected(enabled) backlight=200", report.Summary, StringComparison.Ordinal);
        Assert.Contains("audio=card0:R36SV20 usb=0bda:8179", report.Summary, StringComparison.Ordinal);
        Assert.Contains("panel-generic-dsi", report.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public void InspectsStockCardReadOnlyAndParsesDtbsAndBootIni()
    {
        using var temp = new TempDirectory();
        var dtbDir = temp.Combine("dtb");
        Directory.CreateDirectory(dtbDir);
        File.WriteAllBytes(temp.Combine("rk3326-r36s-linux.dtb"), FdtBuilder.BuildSampleR36Dtb(withExtAmp: false));
        File.WriteAllBytes(Path.Combine(dtbDir, "extra-panel.dtb"), FdtBuilder.BuildSampleR36Dtb(withExtAmp: true, pmicCompatible: "rockchip,rk809"));
        File.WriteAllText(temp.Combine("boot.ini"), "odroidgoa-uboot-config\nload mmc 1:1 ${fdt_addr_r} rk3326-r36s-linux.dtb\n");
        var vol = new BootLogVolume(temp.Path, temp.Path, "BOOT");

        var report = CardBootLogs.Inspect([vol], ClientApp);

        Assert.False(report.IsGizletCard);
        Assert.Equal(BootLogStage.StockCard, report.Stage);
        Assert.Equal("STOCK_CARD", report.StageCode);
        Assert.Equal(3, report.Files.Count);
        Assert.Equal(2, report.Dtbs.Count);
        Assert.Equal("rk3326-r36s-linux.dtb", report.Dtbs[0].FileName);
        Assert.Equal("boot.ini -> dtb=rk3326-r36s-linux.dtb", report.StockBootConfigSummary);
        Assert.Contains("[stock_dtb]", report.Summary, StringComparison.Ordinal);
        Assert.Contains("boot_cfg=boot.ini -> dtb=rk3326-r36s-linux.dtb", report.Summary, StringComparison.Ordinal);
        Assert.Contains("power_supply=&vcc18_lcd0(GPIO3_PA3 HIGH)", report.Summary, StringComparison.Ordinal);
        Assert.Contains("ldo8=3300mV", report.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public void StockCardAlwaysIncludesAndPrioritizesConfiguredDtbBeyondDiscoveryLimit()
    {
        using var temp = new TempDirectory();
        var filler = FdtBuilder.BuildSampleR36Dtb(withExtAmp: false, pmicCompatible: "rockchip,rk809");
        for (var i = 0; i < 20; i++)
        {
            var name = string.Create(CultureInfo.InvariantCulture, $"a{i:D2}-filler.dtb");
            File.WriteAllBytes(temp.Combine(name), filler);
        }

        // Configured DTB sorts alphabetically well past the 16-file discovery cap.
        var selectedDtb = new FdtBuilder()
            .BeginNode("")
                .PropString("model", "Z-Board Configured Panel 9")
                .BeginNode("i2c@ff180000")
                    .BeginNode("pmic@20")
                        .PropString("compatible", "rockchip,rk817")
                    .EndNode()
                .EndNode()
            .EndNode()
            .Build();
        File.WriteAllBytes(temp.Combine("z-configured-board.dtb"), selectedDtb);
        File.WriteAllText(temp.Combine("boot.ini"), "odroidgoa-uboot-config\nload mmc 1:1 ${fdt_addr_r} /z-configured-board.dtb\n");

        var vol = new BootLogVolume(temp.Path, temp.Path, "BOOT");
        var report = CardBootLogs.Inspect([vol], ClientApp);

        Assert.Equal(BootLogStage.StockCard, report.Stage);
        Assert.NotEmpty(report.Dtbs);
        Assert.Equal("z-configured-board.dtb", report.Dtbs[0].FileName);
        Assert.Equal("Z-Board Configured Panel 9", report.Dtbs[0].Model);
        Assert.Contains("Z-Board Configured Panel 9", report.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public void RedactsSecretsNetworkIdentifiersAndUserPathsWhileKeepingHardwareSignals()
    {
        var raw = """
            inet 192.168.1.42/24 brd 192.168.1.255 gw 10.0.0.1 corp 172.16.0.5 ll 169.254.1.2 dns 127.0.0.53 lan 100.64.0.1 bind 0.0.0.0:22
            public 203.0.113.5/32 dns2 8.8.8.8 out 172.32.0.1 cgnat_out 100.128.0.1
            inet6 fe80::1a2b:3c4d:5e6f:7890/64 scope link
            inet6 2001:0db8:0000:0000:0000:ff00:0042:8329/128
            inet6 ::1/128
            link/ether aa:bb:cc:dd:ee:ff brd 11-22-33-44-55-66
            wpa --passphrase MyWifiPassword123
            gizlet ssh-password TopSecretRoot
            psk="AnotherSecret" ssid="MyHomeSSID_5G"
                        Connected network     My Home Mesh 5G
            Connected network: OfficeCorp
            path=C:\Users\alice\Documents\log.txt alt=C:/Users/bob/Downloads/a.zip mac=/Users/charlie/Desktop/x
            keep: [    1.842] 13:14:02 v0.5.12 0xff630004 cid=15:AJTD4R:07 usb=0bda:8179 GPIO3_PD3(LOW)
            """;

        var redacted = CardBootLogs.Redact(raw);

        // Private / local IPv4 addresses are preserved for LAN/Mesh debugging.
        Assert.Contains("192.168.1.42/24", redacted, StringComparison.Ordinal);
        Assert.Contains("192.168.1.255", redacted, StringComparison.Ordinal);
        Assert.Contains("10.0.0.1", redacted, StringComparison.Ordinal);
        Assert.Contains("172.16.0.5", redacted, StringComparison.Ordinal);
        Assert.Contains("169.254.1.2", redacted, StringComparison.Ordinal);
        Assert.Contains("127.0.0.53", redacted, StringComparison.Ordinal);
        Assert.Contains("100.64.0.1", redacted, StringComparison.Ordinal);
        Assert.Contains("0.0.0.0:22", redacted, StringComparison.Ordinal);

        // Public IPv4, IPv6, MACs, secrets, SSIDs, and user paths are redacted.
        Assert.DoesNotContain("203.0.113.5", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("8.8.8.8", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("172.32.0.1", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("100.128.0.1", redacted, StringComparison.Ordinal);
        Assert.Contains("[IPv4]", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("fe80::1a2b", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("2001:0db8", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("::1/128", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("aa:bb:cc:dd:ee:ff", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("11-22-33-44-55-66", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("MyWifiPassword123", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("TopSecretRoot", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("AnotherSecret", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("MyHomeSSID_5G", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("My Home Mesh 5G", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("OfficeCorp", redacted, StringComparison.Ordinal);
        Assert.Contains("Connected network     [REDACTED]", redacted, StringComparison.Ordinal);
        Assert.Contains("Connected network: [REDACTED]", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("alice", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("bob", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("charlie", redacted, StringComparison.Ordinal);

        // Hardware diagnostics and timestamps must survive intact.
        Assert.Contains("[    1.842]", redacted, StringComparison.Ordinal);
        Assert.Contains("13:14:02", redacted, StringComparison.Ordinal);
        Assert.Contains("v0.5.12", redacted, StringComparison.Ordinal);
        Assert.Contains("0xff630004", redacted, StringComparison.Ordinal);
        Assert.Contains("cid=15:AJTD4R:07", redacted, StringComparison.Ordinal);
        Assert.Contains("usb=0bda:8179", redacted, StringComparison.Ordinal);
        Assert.Contains("GPIO3_PD3(LOW)", redacted, StringComparison.Ordinal);

        // Redaction is idempotent.
        Assert.Equal(redacted, CardBootLogs.Redact(redacted));
    }

    [Fact]
    public void RedactsMultiwordPassphrasesSsidsAndSshPasswords()
    {
        var raw = """
            iwctl --passphrase Correct Horse Battery Staple station wlan0 connect My Home Network
            keep_after_passphrase=ok
            iwctl --passphrase [hidden] station wlan0 connect My Home Network
            keep_after_hidden=ok
            iwctl station wlan0 connect Coffee Shop Guest 5G
            keep_after_iwctl=ok
            gizlet ssh-password My Secret Pass --extra
            keep_after_ssh=ok
            ssh-password=Another Multi Word Pass
            iwctl --passphrase  Two Space Secret
            iwctl station wlan0 connect  Two Space SSID
            """;

        var redacted = CardBootLogs.Redact(raw);

        Assert.DoesNotContain("Correct", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("Horse", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("Battery", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("Staple", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("My Home Network", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("Home", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("Network", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("Coffee", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("Guest", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("Secret", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("Pass", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("Another", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("Two Space", redacted, StringComparison.Ordinal);

        // Next lines and [hidden] marker stay intact.
        Assert.Contains("iwctl --passphrase [REDACTED]", redacted, StringComparison.Ordinal);
        Assert.Contains("iwctl --passphrase [hidden] station wlan0 connect [REDACTED]", redacted, StringComparison.Ordinal);
        Assert.Contains("iwctl station wlan0 connect [REDACTED]", redacted, StringComparison.Ordinal);
        Assert.Contains("gizlet ssh-password [REDACTED]", redacted, StringComparison.Ordinal);
        Assert.Contains("ssh-password=[REDACTED]", redacted, StringComparison.Ordinal);
        Assert.Contains("keep_after_passphrase=ok", redacted, StringComparison.Ordinal);
        Assert.Contains("keep_after_hidden=ok", redacted, StringComparison.Ordinal);
        Assert.Contains("keep_after_iwctl=ok", redacted, StringComparison.Ordinal);
        Assert.Contains("keep_after_ssh=ok", redacted, StringComparison.Ordinal);

        // Redaction remains strictly idempotent (including multiple spaces).
        Assert.Equal(redacted, CardBootLogs.Redact(redacted));
    }

    [Fact]
    public void Enforces4000CharacterCapWhilePreservingDelimiters()
    {
        using var temp = new TempDirectory();
        File.WriteAllText(temp.Combine("uboot.log"), SampleUBootV2);
        var bigLinux = new StringBuilder();
        bigLinux.AppendLine("== Gizlet OS diag summary");
        for (var i = 0; i < 30; i++)
        {
            bigLinux.AppendLine(string.Create(CultureInfo.InvariantCulture, $"extra_{i}={new string('x', 120)}"));
        }
        bigLinux.AppendLine("== dmesg");
        for (var i = 0; i < 40; i++)
        {
            bigLinux.AppendLine(string.Create(CultureInfo.InvariantCulture, $"[    {i}.000] panel-generic-dsi error line {i} {new string('y', 160)}"));
        }
        File.WriteAllText(temp.Combine("gizlet.log"), bigLinux.ToString());
        var vol = new BootLogVolume(temp.Path, temp.Path, CardBootLogs.GizletBootLabel);

        var report = CardBootLogs.Inspect([vol], ClientApp);

        Assert.True(report.Summary.Length <= CardBootLogs.MaxSummaryLength, string.Create(CultureInfo.InvariantCulture, $"Summary was {report.Summary.Length} chars."));
        Assert.StartsWith(CardBootLogs.SummaryStart, report.Summary, StringComparison.Ordinal);
        Assert.EndsWith(CardBootLogs.SummaryEnd, report.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public void PrepareRevealDirectoryUsesMountPointDirectlyAndMirrorsGuidOnlyVolumesWithRedaction()
    {
        using var cardTemp = new TempDirectory();
        using var revealTemp = new TempDirectory();
        File.WriteAllText(cardTemp.Combine("uboot.log"), SampleUBootV2);
        File.WriteAllBytes(cardTemp.Combine("emmc-0.dtb"), FdtBuilder.BuildSampleR36Dtb());
        File.WriteAllText(cardTemp.Combine("gizlet.log"), "== dmesg\n[    1.0] Machine model: Game Console G80C\npsk=TopSecret999 inet 10.20.30.40 wan 203.0.113.40\n");

        // 1. Volume with normal drive MountPoint -> direct path, no temporary mirror.
        var mountedVol = new BootLogVolume(cardTemp.Path, cardTemp.Path, CardBootLogs.GizletBootLabel);
        var mountedReport = CardBootLogs.Inspect([mountedVol], ClientApp);
        var direct = CardBootLogs.PrepareRevealDirectory(mountedReport, tempBaseDirectory: revealTemp.Path);

        Assert.False(direct.IsTemporaryMirror);
        Assert.Equal(cardTemp.Path, direct.DirectoryPath);
        Assert.Equal(cardTemp.Combine("uboot.log"), direct.SelectFilePath);

        // 2. Volume with MountPoint == null (GuidPath-only) -> mirrors into temp with gizlet.log redacted.
        var guidOnlyVol = new BootLogVolume(cardTemp.Path, MountPoint: null, CardBootLogs.GizletBootLabel);
        var guidReport = CardBootLogs.Inspect([guidOnlyVol], ClientApp);
        var mirrored = CardBootLogs.PrepareRevealDirectory(guidReport, tempBaseDirectory: revealTemp.Path);

        Assert.True(mirrored.IsTemporaryMirror);
        Assert.True(Directory.Exists(mirrored.DirectoryPath));
        Assert.StartsWith(Path.Combine(revealTemp.Path, "GizletBootLogs"), mirrored.DirectoryPath, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(mirrored.DirectoryPath, "summary.txt")));
        Assert.True(File.Exists(Path.Combine(mirrored.DirectoryPath, "uboot.log")));
        Assert.True(File.Exists(Path.Combine(mirrored.DirectoryPath, "emmc-0.dtb")));
        Assert.True(mirrored.MirroredFiles.TryGetValue("gizlet.log", out var mirroredLinux));
        var mirroredText = File.ReadAllText(mirroredLinux);
        Assert.DoesNotContain("TopSecret999", mirroredText, StringComparison.Ordinal);
        Assert.Contains("10.20.30.40", mirroredText, StringComparison.Ordinal);
        Assert.DoesNotContain("203.0.113.40", mirroredText, StringComparison.Ordinal);
        Assert.Contains("[REDACTED]", mirroredText, StringComparison.Ordinal);
    }

    [Fact]
    public void ExportZipBundlePackagesSummaryDtbsAndRedactedLogs()
    {
        using var cardTemp = new TempDirectory();
        using var outTemp = new TempDirectory();
        File.WriteAllText(cardTemp.Combine("uboot.log"), SampleUBootV2);
        var dtbBytes = FdtBuilder.BuildSampleR36Dtb();
        File.WriteAllBytes(cardTemp.Combine("emmc-0.dtb"), dtbBytes);
        File.WriteAllText(cardTemp.Combine("gizlet.log"), "== dmesg\n[    1.0] Machine model: Game Console G80C\n--passphrase SecretZipPass\nlan 192.168.50.9 wan 198.51.100.9\n");

        var vol = new BootLogVolume(cardTemp.Path, cardTemp.Path, CardBootLogs.GizletBootLabel);
        var report = CardBootLogs.Inspect([vol], ClientApp);
        var zipPath = outTemp.Combine("bundle.zip");

        CardBootLogs.ExportZipBundle(report, zipPath);

        Assert.True(File.Exists(zipPath));
        using var archive = ZipFile.OpenRead(zipPath);
        var names = archive.Entries.Select(e => e.FullName).ToHashSet(StringComparer.Ordinal);
        Assert.Contains("summary.txt", names);
        Assert.Contains("uboot.log", names);
        Assert.Contains("emmc-0.dtb", names);
        Assert.Contains("gizlet.log", names);

        using (var reader = new StreamReader(archive.GetEntry("gizlet.log")!.Open(), Encoding.UTF8))
        {
            var text = reader.ReadToEnd();
            Assert.DoesNotContain("SecretZipPass", text, StringComparison.Ordinal);
            Assert.Contains("192.168.50.9", text, StringComparison.Ordinal);
            Assert.DoesNotContain("198.51.100.9", text, StringComparison.Ordinal);
        }

        using (var dtbStream = archive.GetEntry("emmc-0.dtb")!.Open())
        using (var ms = new MemoryStream())
        {
            dtbStream.CopyTo(ms);
            Assert.Equal(dtbBytes, ms.ToArray());
        }
    }

    [Fact]
    public void ExportZipBundleRedactsSensitiveEnvVarsInUBootLog()
    {
        using var cardTemp = new TempDirectory();
        using var outTemp = new TempDirectory();
        using var revealTemp = new TempDirectory();
        var ubootWithSecrets = SampleUBootV2 + """

            ethaddr=aa:bb:cc:dd:ee:ff
            ipaddr=192.168.1.50
            serverip=203.0.113.40
            token=SuperSecretBootToken
            password=BootEnvPassword
            """;
        File.WriteAllText(cardTemp.Combine("uboot.log"), ubootWithSecrets);

        var vol = new BootLogVolume(cardTemp.Path, MountPoint: null, CardBootLogs.GizletBootLabel);
        var report = CardBootLogs.Inspect([vol], ClientApp);
        var zipPath = outTemp.Combine("uboot-redacted.zip");
        CardBootLogs.ExportZipBundle(report, zipPath);

        using (var archive = ZipFile.OpenRead(zipPath))
        using (var reader = new StreamReader(archive.GetEntry("uboot.log")!.Open(), Encoding.UTF8))
        {
            var text = reader.ReadToEnd();
            Assert.DoesNotContain("aa:bb:cc:dd:ee:ff", text, StringComparison.Ordinal);
            Assert.DoesNotContain("203.0.113.40", text, StringComparison.Ordinal);
            Assert.DoesNotContain("SuperSecretBootToken", text, StringComparison.Ordinal);
            Assert.DoesNotContain("BootEnvPassword", text, StringComparison.Ordinal);
            Assert.Contains("ethaddr=[MAC]", text, StringComparison.Ordinal);
            Assert.Contains("ipaddr=192.168.1.50", text, StringComparison.Ordinal);
            Assert.Contains("serverip=[IPv4]", text, StringComparison.Ordinal);
            Assert.Contains("token=[REDACTED]", text, StringComparison.Ordinal);
            Assert.Contains("password=[REDACTED]", text, StringComparison.Ordinal);
            Assert.Contains("gizlet_stage=booti", text, StringComparison.Ordinal);
            Assert.Contains("pmic_id=8170", text, StringComparison.Ordinal);
            Assert.Contains("cid=15:AJTD4R:07", text, StringComparison.Ordinal);
        }

        // GuidPath-only reveal mirror also redacts uboot.log.
        var mirrored = CardBootLogs.PrepareRevealDirectory(report, tempBaseDirectory: revealTemp.Path);
        Assert.True(mirrored.MirroredFiles.TryGetValue("uboot.log", out var mirroredUBoot));
        var mirroredText = File.ReadAllText(mirroredUBoot);
        Assert.DoesNotContain("aa:bb:cc:dd:ee:ff", mirroredText, StringComparison.Ordinal);
        Assert.DoesNotContain("SuperSecretBootToken", mirroredText, StringComparison.Ordinal);
    }

    [Fact]
    public void DiagnosticFlagHelpersWorkOnGizletBootAndRefuseStockCards()
    {
        using var gizletTemp = new TempDirectory();
        var gizletVol = new BootLogVolume(gizletTemp.Path, gizletTemp.Path, CardBootLogs.GizletBootLabel);
        File.WriteAllText(gizletTemp.Combine("uboot.log"), SampleUBootV2);
        File.WriteAllText(gizletTemp.Combine("gizlet.log"), "== dmesg\n[    1.0] Machine model: Game Console G80C\n");
        File.WriteAllBytes(gizletTemp.Combine("emmc-0.dtb"), FdtBuilder.BuildSampleR36Dtb());
        File.WriteAllText(gizletTemp.Combine("features"), "card-inbox\n");
        var dtbsDir = gizletTemp.Combine("dtbs");
        Directory.CreateDirectory(dtbsDir);
        File.WriteAllText(Path.Combine(dtbsDir, "selection.txt"), "auto\n");
        File.WriteAllText(Path.Combine(dtbsDir, "g80c.dtb"), "dtb");
        File.WriteAllText(Path.Combine(dtbsDir, "r36s-v20.dtb"), "dtb");

        // Write freq.txt + legacy flag and verify override reporting & exclusion from log list.
        File.WriteAllText(gizletTemp.Combine("freq.txt"), "cpu_min=816\ncpu_max=1296\ngpu_min=200\ngpu_max=560\n");
        File.WriteAllBytes(gizletTemp.Combine("overclock-cpu"), []);
        var opts = CardBootLogs.ReadOverrides(gizletVol);
        Assert.True(opts.HasCustomFreq);
        Assert.Equal("cpu=816-1296, gpu=200-560", opts.FreqSummary);
        Assert.Equal<string>(["freq.txt(cpu=816-1296,gpu=200-560)", "overclock-cpu"], opts.AllFlags);

        // Set dtbs/selection.txt and switch it cleanly.
        CardBootLogs.SetBoardSelection(gizletVol, "g80c.dtb");
        Assert.Equal("g80c.dtb\n", File.ReadAllText(Path.Combine(dtbsDir, "selection.txt")));
        var reportWithFlags = CardBootLogs.Inspect([gizletVol], ClientApp);
        Assert.DoesNotContain(reportWithFlags.Files, f => string.Equals(f.Name, "freq.txt", StringComparison.OrdinalIgnoreCase));
        Assert.Contains("overrides=freq.txt(cpu=816-1296,gpu=200-560),overclock-cpu", reportWithFlags.Summary, StringComparison.Ordinal);
        Assert.Contains("board_selection=g80c.dtb", reportWithFlags.Summary, StringComparison.Ordinal);

        CardBootLogs.SetBoardSelection(gizletVol, "r36s-v20.dtb");
        Assert.Equal("r36s-v20.dtb\n", File.ReadAllText(Path.Combine(dtbsDir, "selection.txt")));
        Assert.Equal("r36s-v20.dtb", CardBootLogs.ReadOverrides(gizletVol).BoardSelection);

        // Reject invalid selection names.
        Assert.Throws<ArgumentException>(() => CardBootLogs.SetBoardSelection(gizletVol, "../evil.dtb"));
        Assert.Throws<ArgumentException>(() => CardBootLogs.SetBoardSelection(gizletVol, "not-a-dtb.txt"));

        // Clear old logs removes logs and emmc dumps, but preserves features, dtbs/, freq.txt, and legacy flags.
        CardBootLogs.ClearOldLogs(gizletVol);
        Assert.False(File.Exists(gizletTemp.Combine("uboot.log")));
        Assert.False(File.Exists(gizletTemp.Combine("gizlet.log")));
        Assert.False(File.Exists(gizletTemp.Combine("emmc-0.dtb")));
        Assert.True(File.Exists(gizletTemp.Combine("features")));
        Assert.True(File.Exists(gizletTemp.Combine("freq.txt")));
        Assert.True(File.Exists(gizletTemp.Combine("overclock-cpu")));
        Assert.True(File.Exists(Path.Combine(dtbsDir, "selection.txt")));
        Assert.Equal(BootLogStage.NoBootLog, CardBootLogs.Inspect([gizletVol], ClientApp).Stage);

        // Reset selection to auto & restore default clocks (removing freq.txt + legacy flags idempotently).
        CardBootLogs.SetBoardSelection(gizletVol, BoardSelection.Auto);
        var resetRemoved = CardBootLogs.ResetFreqConfig(gizletVol);
        Assert.Equal<string>(["freq.txt", "overclock-cpu"], resetRemoved);
        Assert.Empty(CardBootLogs.ResetFreqConfig(gizletVol));
        Assert.Equal("auto\n", File.ReadAllText(Path.Combine(dtbsDir, "selection.txt")));
        Assert.False(File.Exists(gizletTemp.Combine("freq.txt")));
        Assert.False(File.Exists(gizletTemp.Combine("overclock-cpu")));
        Assert.False(CardBootLogs.ReadOverrides(gizletVol).HasCustomFreq);

        // Stock card MUST refuse every write operation and touch zero files.
        using var stockTemp = new TempDirectory();
        File.WriteAllText(stockTemp.Combine("uboot.log"), "keep-me");
        File.WriteAllText(stockTemp.Combine("freq.txt"), "cpu_min=600\ncpu_max=1416\n");
        var stockVol = new BootLogVolume(stockTemp.Path, stockTemp.Path, "BOOT");
        Assert.Throws<InvalidOperationException>(() => CardBootLogs.ResetFreqConfig(stockVol));
        Assert.Throws<InvalidOperationException>(() => CardBootLogs.SetBoardSelection(stockVol, "g80c.dtb"));
        Assert.Throws<InvalidOperationException>(() => CardBootLogs.ClearOldLogs(stockVol));
        Assert.True(File.Exists(stockTemp.Combine("freq.txt")));
        Assert.False(Directory.Exists(stockTemp.Combine("dtbs")));
        Assert.True(File.Exists(stockTemp.Combine("uboot.log")));
    }

    [Fact]
    public void ParsesFreqTxtSummaryEdgeCases()
    {
        Assert.Equal("cpu=816-1296", CardBootLogs.TryParseFreqSummary("\uFEFF# comment\r\nCPU_MIN = 816\r\ncpu_max = 1296\r\n"));
        Assert.Equal("cpu=1008-1008, gpu=480-480", CardBootLogs.TryParseFreqSummary("cpu_min=1008\ncpu_max=1008\ngpu_min=480\ngpu_max=480\n"));
        Assert.Null(CardBootLogs.TryParseFreqSummary("cpu_min=1296\ncpu_max=816\ngpu_min=200\ngpu_max=480\ngpu_max=bad\n"));
        Assert.Null(CardBootLogs.TryParseFreqSummary("# empty\n"));
    }

    [Fact]
    public void RejectsTraversalPathsOutsideVolumeRoot()
    {
        using var temp = new TempDirectory();
        Assert.False(CardBootLogs.TryResolveSafePath(temp.Path, "../outside.txt", out _));
        Assert.False(CardBootLogs.TryResolveSafePath(temp.Path, "sub/../../outside.txt", out _));
        Assert.False(CardBootLogs.TryResolveSafePath(temp.Path, Path.GetTempPath(), out _));
        Assert.False(CardBootLogs.TryResolveSafePath(temp.Path, "bad:name.txt", out _));
        Assert.True(CardBootLogs.TryResolveSafePath(temp.Path, "dtb/board.dtb", out var resolved));
        Assert.StartsWith(temp.Path, resolved, StringComparison.OrdinalIgnoreCase);

        // If the OS permits creating a symlink without elevation, verify CardBootLogs refuses to follow it.
        using var outside = new TempDirectory();
        var secret = outside.Combine("secret.txt");
        File.WriteAllText(secret, "do-not-read");
        var link = temp.Combine("uboot.log");
        var created = false;
        try
        {
            File.CreateSymbolicLink(link, secret);
            created = true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
        }
        if (created)
        {
            Assert.False(CardBootLogs.TryResolveSafeFile(temp.Path, "uboot.log", out _));
            var vol = new BootLogVolume(temp.Path, temp.Path, CardBootLogs.GizletBootLabel);
            var report = CardBootLogs.Inspect([vol], ClientApp);
            Assert.Empty(report.Files);

            File.CreateSymbolicLink(temp.Combine("freq.txt"), secret);
            Assert.Throws<IOException>(() => CardBootLogs.ResetFreqConfig(vol));
            Assert.Equal("do-not-read", File.ReadAllText(secret));
        }
    }

    [Fact]
    public void DiscoversRulesAndDiagnosticsDirectoryWhileExcludingSensitiveAndBinaryFiles()
    {
        using var cardTemp = new TempDirectory();
        using var outTemp = new TempDirectory();
        using var revealTemp = new TempDirectory();
        var diagDir = cardTemp.Combine("diagnostics");
        var nestedDir = Path.Combine(diagDir, "nested");
        Directory.CreateDirectory(nestedDir);

        // Included files across P0..P3
        File.WriteAllText(cardTemp.Combine("uboot.log"), SampleUBootV2);
        File.WriteAllText(cardTemp.Combine("gizlet.log"), "== dmesg\n[    0.0] Machine model: Game Console R36S V30\n");
        File.WriteAllText(cardTemp.Combine("gizlet-late.log"), "== usb devices\n3-1: 0bda:0179 speed=480 Realtek 802.11n NIC\n");
        File.WriteAllText(cardTemp.Combine("emmc-boot.txt"), "setenv bootargs console=ttyS2 token=EmmcSecret\n");
        File.WriteAllBytes(cardTemp.Combine("emmc-0.dtb"), FdtBuilder.BuildSampleR36Dtb());
        File.WriteAllBytes(cardTemp.Combine("emmc-4.dtb"), FdtBuilder.BuildSampleR36Dtb());
        File.WriteAllText(cardTemp.Combine("gizlet-diag.log"), "diag psk=DiagSecret99 inet 10.9.8.7 wan 198.51.100.7\n");
        File.WriteAllText(cardTemp.Combine("extra-notes.txt"), "notes ssid=MyRootSSID\n");
        File.WriteAllText(Path.Combine(diagDir, "wifi.log"), "wifi --passphrase SnapWifiPass mac=11:22:33:44:55:66\n");
        File.WriteAllText(Path.Combine(diagDir, "audio.json"), """{"passphrase": "Json\"WifiPass", "password": "prefix\"LeakedSecret99", "ssid": "Json\"HomeNet", "ip": "192.168.5.6", "channel": 6}""");
        File.WriteAllText(Path.Combine(diagDir, "metrics.csv"), "ssid,password,mac,channel\nHomeNetwork,SecretCsvPass,aa:bb:cc:dd:ee:ff,6\n");
        File.WriteAllText(Path.Combine(diagDir, "probe.ini"), @"user_path=C:\Users\alice\test" + "\n");

        // Excluded files in root and diagnostics/
        File.WriteAllText(cardTemp.Combine("setup.ini"), "wifi_passphrase=NeverExportMe\nssh_password=NeverExportSSH\n");
        File.WriteAllText(cardTemp.Combine("authorized_keys"), "ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIFakeKey alice@host\n");
        File.WriteAllText(cardTemp.Combine("secret.key"), "PRIVATE_KEY_DATA");
        File.WriteAllText(cardTemp.Combine("cert.pem"), "PEM_CERT_DATA");
        File.WriteAllText(cardTemp.Combine("Image"), "KERNEL_IMAGE");
        File.WriteAllText(cardTemp.Combine("boot.scr"), "BOOT_SCR");
        File.WriteAllBytes(cardTemp.Combine("r36s.dtb"), FdtBuilder.BuildSampleR36Dtb());
        File.WriteAllText(cardTemp.Combine("._gizlet.log"), "appledouble");
        File.WriteAllText(cardTemp.Combine(".DS_Store"), "dsstore");
        File.WriteAllText(cardTemp.Combine("features"), "card-inbox\n");
        File.WriteAllText(Path.Combine(diagDir, "setup.ini"), "wifi_passphrase=NestedSetupSecret\n");
        File.WriteAllText(Path.Combine(diagDir, "private.key"), "KEY_IN_DIAG");
        File.WriteAllText(Path.Combine(diagDir, "._wifi.log"), "DOT_IN_DIAG");
        File.WriteAllText(Path.Combine(nestedDir, "sub.log"), "DEEP_FILE");
        File.WriteAllText(Path.Combine(diagDir, "dump.bin"), "BIN_IN_DIAG");

        var vol = new BootLogVolume(cardTemp.Path, MountPoint: null, CardBootLogs.GizletBootLabel);
        var report = CardBootLogs.Inspect([vol], ClientApp);
        var names = report.Files.Select(f => f.Name).ToHashSet(StringComparer.Ordinal);

        Assert.Equal(
            new HashSet<string>(StringComparer.Ordinal)
            {
                "uboot.log", "gizlet.log", "gizlet-late.log", "emmc-boot.txt",
                "emmc-0.dtb", "emmc-4.dtb",
                "gizlet-diag.log", "extra-notes.txt",
                "diagnostics/wifi.log", "diagnostics/audio.json", "diagnostics/metrics.csv", "diagnostics/probe.ini",
            },
            names);

        Assert.Equal(BootLogFileKind.OtherLog, report.Files.First(f => f.Name == "gizlet-diag.log").Kind);
        Assert.Equal(BootLogFileKind.DiagnosticSnapshot, report.Files.First(f => f.Name == "diagnostics/wifi.log").Kind);

        // Priority order: P0 -> P1 -> P2 -> P3
        var idxLate = report.Files.ToList().FindIndex(f => f.Name == "gizlet-late.log");
        var idxDtb = report.Files.ToList().FindIndex(f => f.Name == "emmc-0.dtb");
        var idxOther = report.Files.ToList().FindIndex(f => f.Name == "gizlet-diag.log");
        var idxDiag = report.Files.ToList().FindIndex(f => f.Name == "diagnostics/wifi.log");
        Assert.True(idxLate < idxDtb && idxDtb < idxOther && idxOther < idxDiag);

        // Export .zip and verify redaction + exclusions
        var zipPath = outTemp.Combine("rules.zip");
        CardBootLogs.ExportZipBundle(report, zipPath);
        using (var archive = ZipFile.OpenRead(zipPath))
        {
            var zipNames = archive.Entries.Select(e => e.FullName).ToHashSet(StringComparer.Ordinal);
            foreach (var banned in new[]
            {
                "setup.ini", "authorized_keys", "secret.key", "cert.pem", "Image", "boot.scr", "r36s.dtb",
                "._gizlet.log", ".DS_Store", "features", "diagnostics/setup.ini", "diagnostics/private.key",
                "diagnostics/._wifi.log", "diagnostics/nested/sub.log", "diagnostics/dump.bin",
            })
            {
                Assert.DoesNotContain(banned, zipNames);
            }

            string ReadEntry(string entryName)
            {
                using var reader = new StreamReader(archive.GetEntry(entryName)!.Open(), Encoding.UTF8);
                return reader.ReadToEnd();
            }

            Assert.DoesNotContain("EmmcSecret", ReadEntry("emmc-boot.txt"), StringComparison.Ordinal);
            var diagText = ReadEntry("gizlet-diag.log");
            Assert.DoesNotContain("DiagSecret99", diagText, StringComparison.Ordinal);
            Assert.Contains("10.9.8.7", diagText, StringComparison.Ordinal);
            Assert.DoesNotContain("198.51.100.7", diagText, StringComparison.Ordinal);

            var wifiText = ReadEntry("diagnostics/wifi.log");
            Assert.DoesNotContain("SnapWifiPass", wifiText, StringComparison.Ordinal);
            Assert.DoesNotContain("11:22:33:44:55:66", wifiText, StringComparison.Ordinal);

            var jsonText = ReadEntry("diagnostics/audio.json");
            Assert.DoesNotContain("Json", jsonText, StringComparison.Ordinal);
            Assert.DoesNotContain("WifiPass", jsonText, StringComparison.Ordinal);
            Assert.DoesNotContain("LeakedSecret99", jsonText, StringComparison.Ordinal);
            Assert.DoesNotContain("HomeNet", jsonText, StringComparison.Ordinal);
            Assert.Contains("192.168.5.6", jsonText, StringComparison.Ordinal);
            Assert.Contains("\"channel\": 6", jsonText, StringComparison.Ordinal);
            Assert.Equal(jsonText, CardBootLogs.Redact(jsonText));

            var csvText = ReadEntry("diagnostics/metrics.csv");
            Assert.DoesNotContain("HomeNetwork", csvText, StringComparison.Ordinal);
            Assert.DoesNotContain("SecretCsvPass", csvText, StringComparison.Ordinal);
            Assert.DoesNotContain("aa:bb:cc:dd:ee:ff", csvText, StringComparison.Ordinal);
            Assert.Contains(",6", csvText, StringComparison.Ordinal);

            Assert.DoesNotContain("alice", ReadEntry("diagnostics/probe.ini"), StringComparison.Ordinal);
        }

        // GuidPath-only temporary mirror also redacts diagnostics/ files
        var mirror = CardBootLogs.PrepareRevealDirectory(report, tempBaseDirectory: revealTemp.Path);
        Assert.True(mirror.IsTemporaryMirror);
        Assert.True(mirror.MirroredFiles.TryGetValue("diagnostics/wifi.log", out var mirroredWifi));
        var mirroredWifiText = File.ReadAllText(mirroredWifi);
        Assert.DoesNotContain("SnapWifiPass", mirroredWifiText, StringComparison.Ordinal);
        Assert.DoesNotContain("11:22:33:44:55:66", mirroredWifiText, StringComparison.Ordinal);
    }

    [Fact]
    public void CapsDiagnosticsDirectoryTo32NewestFiles()
    {
        using var temp = new TempDirectory();
        var diagDir = temp.Combine("diagnostics");
        Directory.CreateDirectory(diagDir);

        var baseTime = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        for (var i = 0; i < 40; i++)
        {
            var path = Path.Combine(diagDir, string.Create(CultureInfo.InvariantCulture, $"snap-{i:D2}.log"));
            File.WriteAllText(path, string.Create(CultureInfo.InvariantCulture, $"snap {i}\n"));
            File.SetLastWriteTimeUtc(path, baseTime.AddMinutes(i));
        }

        var vol = new BootLogVolume(temp.Path, temp.Path, CardBootLogs.GizletBootLabel);
        var report = CardBootLogs.Inspect([vol], ClientApp);
        var diagFiles = report.Files.Where(f => f.Kind == BootLogFileKind.DiagnosticSnapshot).ToList();

        Assert.Equal(CardBootLogs.MaxDiagnosticsFiles, diagFiles.Count);
        Assert.Equal("diagnostics/snap-39.log", diagFiles[0].Name);
        Assert.Equal("diagnostics/snap-08.log", diagFiles[^1].Name);
    }

    [Fact]
    public void TailTruncatesOversizedTextAndEnforces10MiBTotalBundleBudget()
    {
        using var cardTemp = new TempDirectory();
        using var outTemp = new TempDirectory();
        var diagDir = cardTemp.Combine("diagnostics");
        Directory.CreateDirectory(diagDir);

        File.WriteAllText(cardTemp.Combine("uboot.log"), SampleUBootV2);

        // Oversized UTF-8 text file (> 2 MiB) with distinct head & tail markers and multi-byte UTF-8 chars
        var sb = new StringBuilder();
        sb.Append("HEAD_SHOULD_BE_DROPPED\n");
        const string fillerUnit = "质子WiFi日志行0123456789\n";
        while (Encoding.UTF8.GetByteCount(sb.ToString()) < CardBootLogs.MaxBundleFileBytes + 8192)
        {
            sb.Append(fillerUnit);
        }
        sb.Append("\nTAIL_MUST_SURVIVE_UTF8_中文\n");
        File.WriteAllText(cardTemp.Combine("gizlet.log"), sb.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        // Six 1.9 MiB diagnostics snapshots -> combined uncompressed total exceeds 10 MiB
        var chunk = new byte[1_900_000];
        Array.Fill(chunk, (byte)'A');
        var baseTime = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        for (var i = 0; i < 6; i++)
        {
            var path = Path.Combine(diagDir, string.Create(CultureInfo.InvariantCulture, $"bulk-{i}.log"));
            File.WriteAllBytes(path, chunk);
            File.SetLastWriteTimeUtc(path, baseTime.AddMinutes(10 - i));
        }

        var vol = new BootLogVolume(cardTemp.Path, cardTemp.Path, CardBootLogs.GizletBootLabel);
        var report = CardBootLogs.Inspect([vol], ClientApp);
        var zipPath = outTemp.Combine("budget.zip");
        CardBootLogs.ExportZipBundle(report, zipPath);

        using var archive = ZipFile.OpenRead(zipPath);
        var totalUncompressed = archive.Entries.Sum(e => e.Length);
        Assert.True(totalUncompressed <= CardBootLogs.MaxBundleTotalBytes, string.Create(CultureInfo.InvariantCulture, $"Total uncompressed was {totalUncompressed} bytes."));

        Assert.NotNull(archive.GetEntry("uboot.log"));
        var gizletEntry = archive.GetEntry("gizlet.log");
        Assert.NotNull(gizletEntry);
        Assert.True(gizletEntry.Length <= CardBootLogs.MaxBundleFileBytes);
        using (var reader = new StreamReader(gizletEntry.Open(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true)))
        {
            var gizletText = reader.ReadToEnd();
            Assert.DoesNotContain("HEAD_SHOULD_BE_DROPPED", gizletText, StringComparison.Ordinal);
            Assert.Contains("TAIL_MUST_SURVIVE_UTF8_中文", gizletText, StringComparison.Ordinal);
        }

        Assert.NotNull(archive.GetEntry("diagnostics/bulk-0.log"));
        Assert.Null(archive.GetEntry("diagnostics/bulk-5.log"));
        using (var reader = new StreamReader(archive.GetEntry("summary.txt")!.Open(), Encoding.UTF8))
        {
            var summaryText = reader.ReadToEnd();
            Assert.Contains("bundle_skipped=", summaryText, StringComparison.Ordinal);
            Assert.Contains("diagnostics/bulk-5.log", summaryText, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void MergesLateLogDmesgUsbWifiPowerAndIwdErrorsOverEarlyNoneValues()
    {
        using var temp = new TempDirectory();
        File.WriteAllText(temp.Combine("gizlet.log"), """
            == Gizlet OS diag summary
            os_version=Gizlet OS v0.6.4
            machine_model=Game Console R36S V30
            usb=none
            wifi=none(iwd:inactive)
            failed_units=none
            == dmesg
            [    0.000000] Machine model: Game Console R36S V30
            [    1.842100] panel-generic-dsi ff450000.dsi.0: display ID fe 52 02
            """);
        File.WriteAllText(temp.Combine("gizlet-late.log"), """
            == Gizlet OS state 15 s after boot
            == usb devices
            usb1: 1d6b:0002 speed=480 Linux Foundation 2.0 root hub
            3-1: 0bda:0179 speed=480 Realtek 802.11n NIC
            == regulators
            vcc_sd: state=enabled uV=3300000 users=2
            vcc_wifi: state=enabled uV=3300000 users=1
            otg_switch: state=enabled uV=5000000 users=1
            vcc_host: state=disabled uV=5000000 users=0
            == failed units
            iwd.service loaded failed failed Wireless service
            == unit logs
            [   16.100000] gizlet iwd[412]: Wireless daemon version 3.4
            [   16.250000] gizlet iwd[412]: Failed to open rfkill device: Permission denied
            == dmesg
            [    0.000000] Machine model: Game Console R36S V30
            [   18.412004] usb 3-1: new high-speed USB device number 2 using dwc2
            [   18.690211] rtl8xxxu 3-1:1.0: Firmware revision 11.1 (signature 0x88e1)
            """);

        var vol = new BootLogVolume(temp.Path, temp.Path, CardBootLogs.GizletBootLabel);
        var report = CardBootLogs.Inspect([vol], ClientApp);

        Assert.NotNull(report.Linux);
        Assert.Equal("0bda:0179(Realtek 802.11n NIC)", report.Linux.Usb);
        Assert.Equal<string>(
            ["vcc_wifi:enabled(3300mV)", "otg_switch:enabled(5000mV)", "vcc_host:disabled(5000mV)"],
            report.Linux.WifiPower);
        Assert.Single(report.Linux.IwdErrors);

        Assert.Contains("usb=0bda:0179(Realtek 802.11n NIC)", report.Summary, StringComparison.Ordinal);
        Assert.DoesNotContain("usb=none", report.Summary, StringComparison.Ordinal);
        Assert.Contains("wifi_power=vcc_wifi:enabled(3300mV),otg_switch:enabled(5000mV),vcc_host:disabled(5000mV)", report.Summary, StringComparison.Ordinal);
        Assert.Contains("iwd_err=", report.Summary, StringComparison.Ordinal);
        Assert.Contains("Failed to open rfkill device", report.Summary, StringComparison.Ordinal);
        Assert.Contains("rtl8xxxu 3-1:1.0: Firmware revision 11.1", report.Summary, StringComparison.Ordinal);
        Assert.Contains("failed_units=iwd.service", report.Summary, StringComparison.Ordinal);

        // Non-empty early failed_units must merge with additional late failures (not drop the late one).
        var earlyWithFailure = File.ReadAllText(temp.Combine("gizlet.log")).Replace("failed_units=none", "failed_units=early.service", StringComparison.Ordinal);
        File.WriteAllText(temp.Combine("gizlet.log"), earlyWithFailure);
        var mergedReport = CardBootLogs.Inspect([vol], ClientApp);
        Assert.Contains("failed_units=early.service,iwd.service", mergedReport.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public void AbbreviatesLongFileInventorySoDiagnosticSectionsSurvive4000CharBudget()
    {
        using var temp = new TempDirectory();
        var diagDir = temp.Combine("diagnostics");
        Directory.CreateDirectory(diagDir);

        File.WriteAllText(temp.Combine("uboot.log"), SampleUBootV2);
        File.WriteAllText(temp.Combine("gizlet.log"), """
            == Gizlet OS diag summary
            machine_model=Game Console G80C
            == dmesg
            [    0.000000] Machine model: Game Console G80C
            [    1.842100] panel-generic-dsi ff450000.dsi.0: display ID fe 52 02
            """);
        for (var i = 0; i < 40; i++)
        {
            var longName = string.Create(CultureInfo.InvariantCulture, $"very-long-extra-diagnostic-log-filename-{i:D2}-abcdef.log");
            File.WriteAllText(temp.Combine(longName), "x\n");
        }
        for (var i = 0; i < 25; i++)
        {
            var longSnap = string.Create(CultureInfo.InvariantCulture, $"very-long-hardware-snapshot-filename-{i:D2}-123456.log");
            File.WriteAllText(Path.Combine(diagDir, longSnap), "y\n");
        }

        var vol = new BootLogVolume(temp.Path, temp.Path, CardBootLogs.GizletBootLabel);
        var report = CardBootLogs.Inspect([vol], ClientApp);

        Assert.True(report.Summary.Length <= CardBootLogs.MaxSummaryLength);
        Assert.Contains("more", report.Summary, StringComparison.Ordinal);
        Assert.Contains("[uboot]", report.Summary, StringComparison.Ordinal);
        Assert.Contains("[linux]", report.Summary, StringComparison.Ordinal);
        Assert.Contains("Game Console G80C", report.Summary, StringComparison.Ordinal);
        Assert.Contains("[dmesg_key]", report.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public void RedactsOversizedCsvPreservingHeaderMetadataInZipAndMirror()
    {
        using var cardTemp = new TempDirectory();
        using var outTemp = new TempDirectory();
        using var revealTemp = new TempDirectory();
        var diagDir = cardTemp.Combine("diagnostics");
        Directory.CreateDirectory(diagDir);

        var sb = new StringBuilder();
        sb.Append("ssid,password,mac,channel\n");
        const string row = "HomeNetwork,Q7j9v2b4,aa:bb:cc:dd:ee:ff,6\n";
        while (Encoding.UTF8.GetByteCount(sb.ToString()) < CardBootLogs.MaxBundleFileBytes + 128 * 1024)
        {
            sb.Append(row);
        }
        sb.Append("TailWifiSSID,TailSecret999,11:22:33:44:55:66,11\n");
        File.WriteAllText(Path.Combine(diagDir, "wifi.csv"), sb.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        var vol = new BootLogVolume(cardTemp.Path, MountPoint: null, CardBootLogs.GizletBootLabel);
        var report = CardBootLogs.Inspect([vol], ClientApp);

        var zipPath = outTemp.Combine("oversized-csv.zip");
        CardBootLogs.ExportZipBundle(report, zipPath);
        using (var archive = ZipFile.OpenRead(zipPath))
        {
            var entry = archive.GetEntry("diagnostics/wifi.csv");
            Assert.NotNull(entry);
            Assert.True(entry.Length <= CardBootLogs.MaxBundleFileBytes);
            using var reader = new StreamReader(entry.Open(), Encoding.UTF8);
            var text = reader.ReadToEnd();
            Assert.StartsWith("ssid,password,mac,channel\n", text, StringComparison.Ordinal);
            Assert.DoesNotContain("HomeNetwork", text, StringComparison.Ordinal);
            Assert.DoesNotContain("Q7j9v2b4", text, StringComparison.Ordinal);
            Assert.DoesNotContain("TailWifiSSID", text, StringComparison.Ordinal);
            Assert.DoesNotContain("TailSecret999", text, StringComparison.Ordinal);
            Assert.DoesNotContain("aa:bb:cc:dd:ee:ff", text, StringComparison.Ordinal);
            Assert.DoesNotContain("11:22:33:44:55:66", text, StringComparison.Ordinal);
            Assert.Contains("[REDACTED],[REDACTED],[MAC],11", text, StringComparison.Ordinal);
        }

        var mirror = CardBootLogs.PrepareRevealDirectory(report, tempBaseDirectory: revealTemp.Path);
        Assert.True(mirror.MirroredFiles.TryGetValue("diagnostics/wifi.csv", out var mirroredCsv));
        var mirroredText = File.ReadAllText(mirroredCsv);
        Assert.StartsWith("ssid,password,mac,channel\n", mirroredText, StringComparison.Ordinal);
        Assert.DoesNotContain("HomeNetwork", mirroredText, StringComparison.Ordinal);
        Assert.DoesNotContain("Q7j9v2b4", mirroredText, StringComparison.Ordinal);
        Assert.DoesNotContain("TailWifiSSID", mirroredText, StringComparison.Ordinal);
        Assert.DoesNotContain("TailSecret999", mirroredText, StringComparison.Ordinal);
    }

    [Fact]
    public void ClearOldLogsCleansExtraLogsAndDiagnosticsWhilePreservingProtectedFilesAndSymlinks()
    {
        using var temp = new TempDirectory();
        using var outside = new TempDirectory();
        var diagDir = temp.Combine("diagnostics");
        Directory.CreateDirectory(diagDir);

        foreach (var name in new[] { "uboot.log", "gizlet.log", "gizlet-late.log", "gizlet-shutdown.log", "gizlet-diag.log", "emmc-0.dtb", "emmc-5.dtb", "emmc-boot.txt" })
        {
            File.WriteAllText(temp.Combine(name), "old");
        }
        File.WriteAllText(Path.Combine(diagDir, "wifi.log"), "wifi");
        File.WriteAllText(Path.Combine(diagDir, "usb.json"), "{}");

        var keepNames = new[] { "setup.ini", "authorized_keys", "secret.key", "features", "freq.txt", "diag-safe", "force-r36s", "Image", "boot.scr", "r36s.dtb", "user-note.txt" };
        foreach (var keep in keepNames)
        {
            File.WriteAllText(temp.Combine(keep), "keep");
        }

        // Best-effort symlink check (works on macOS/Linux and elevated/dev-mode Windows)
        var victim = outside.Combine("victim.log");
        File.WriteAllText(victim, "DO_NOT_DELETE");
        var symlinkCreated = false;
        try
        {
            File.CreateSymbolicLink(Path.Combine(diagDir, "escape.log"), victim);
            symlinkCreated = true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
        }

        var vol = new BootLogVolume(temp.Path, temp.Path, CardBootLogs.GizletBootLabel);
        CardBootLogs.ClearOldLogs(vol);

        foreach (var deleted in new[] { "uboot.log", "gizlet.log", "gizlet-late.log", "gizlet-shutdown.log", "gizlet-diag.log", "emmc-0.dtb", "emmc-5.dtb", "emmc-boot.txt" })
        {
            Assert.False(File.Exists(temp.Combine(deleted)), $"{deleted} should have been deleted");
        }
        Assert.False(File.Exists(Path.Combine(diagDir, "wifi.log")));
        Assert.False(File.Exists(Path.Combine(diagDir, "usb.json")));
        foreach (var keep in keepNames)
        {
            Assert.True(File.Exists(temp.Combine(keep)), $"{keep} must be preserved");
        }
        Assert.Equal("DO_NOT_DELETE", File.ReadAllText(victim));

        if (symlinkCreated)
        {
            File.Delete(Path.Combine(diagDir, "escape.log"));
            File.WriteAllText(Path.Combine(diagDir, "temp.log"), "x");
            CardBootLogs.ClearOldLogs(vol);
        }
        Assert.False(Directory.Exists(diagDir));
    }

    [Fact]
    public void DiscoversMergesAndExportsShutdownDiagnosticLog()
    {
        using var cardTemp = new TempDirectory();
        using var outTemp = new TempDirectory();
        File.WriteAllText(cardTemp.Combine("uboot.log"), SampleUBootV2);
        File.WriteAllText(cardTemp.Combine("gizlet.log"), """
            == Gizlet OS diag summary
            os_version=Gizlet OS v0.6.4
            machine_model=Game Console R36S V30
            failed_units=none
            == dmesg
            [    0.000000] Machine model: Game Console R36S V30
            """);
        File.WriteAllText(cardTemp.Combine("gizlet-late.log"), "== usb devices\n3-1: 0bda:0179 speed=480 Realtek 802.11n NIC\n");
        File.WriteAllText(cardTemp.Combine("gizlet-shutdown.log"), """
            == Gizlet OS shutdown diagnostic log
            == network
            2: wlan0: <BROADCAST,MULTICAST,UP,LOWER_UP>
                link/ether aa:bb:cc:dd:ee:ff brd ff:ff:ff:ff:ff:ff
                inet 192.168.10.25/24 brd 192.168.10.255 scope global wlan0
            -- routes
            default via 192.168.10.1 dev wlan0 src 192.168.10.25
            -- listening sockets
            LISTEN 0 128 0.0.0.0:22 0.0.0.0:*
            -- iwctl station wlan0
                        Connected network     My Mesh WiFi
                        ConnectedBss          11:22:33:44:55:66
            == failed units
            ssh.service loaded failed failed OpenBSD Secure Shell server
            == unit logs
            [  412.100000] gizlet iwd[412]: Roaming failed timeout on 203.0.113.88
            """);

        var vol = new BootLogVolume(cardTemp.Path, cardTemp.Path, CardBootLogs.GizletBootLabel);
        var report = CardBootLogs.Inspect([vol], ClientApp);

        Assert.Equal<string>(
            ["uboot.log", "gizlet.log", "gizlet-late.log", "gizlet-shutdown.log"],
            report.Files.Select(f => f.Name));
        Assert.Equal(BootLogFileKind.LinuxShutdownLog, report.Files[3].Kind);
        Assert.Contains("failed_units=ssh.service", report.Summary, StringComparison.Ordinal);
        Assert.Contains("iwd_err=", report.Summary, StringComparison.Ordinal);
        Assert.Contains("Roaming failed timeout", report.Summary, StringComparison.Ordinal);
        Assert.DoesNotContain("203.0.113.88", report.Summary, StringComparison.Ordinal);

        var zipPath = outTemp.Combine("gizlet-diagnostics.zip");
        CardBootLogs.ExportZipBundle(report, zipPath);
        using var archive = ZipFile.OpenRead(zipPath);
        using var reader = new StreamReader(archive.GetEntry("gizlet-shutdown.log")!.Open(), Encoding.UTF8);
        var shutText = reader.ReadToEnd();
        Assert.Contains("192.168.10.25/24", shutText, StringComparison.Ordinal);
        Assert.Contains("0.0.0.0:22", shutText, StringComparison.Ordinal);
        Assert.Contains("Connected network     [REDACTED]", shutText, StringComparison.Ordinal);
        Assert.Contains("[IPv4]", shutText, StringComparison.Ordinal);
        Assert.DoesNotContain("My Mesh WiFi", shutText, StringComparison.Ordinal);
        Assert.DoesNotContain("11:22:33:44:55:66", shutText, StringComparison.Ordinal);
        Assert.DoesNotContain("203.0.113.88", shutText, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(double.NaN, 672, 472)]
    [InlineData(0, 672, 472)]
    [InlineData(-100, 672, 472)]
    [InlineData(double.PositiveInfinity, 672, 472)]
    [InlineData(320, 320, 120)]
    [InlineData(520, 496, 296)]
    [InlineData(672, 648, 448)]
    [InlineData(720, 672, 472)]
    [InlineData(1080, 820, 620)]
    public void ComputesBoundedBootLogsDialogLayoutForViewportHeights(double viewportHeight, double expectedDialogMax, double expectedContentMax)
    {
        var layout = CardBootLogs.ComputeDialogLayout(viewportHeight);

        Assert.Equal(expectedDialogMax, layout.DialogMaxHeight);
        Assert.Equal(expectedContentMax, layout.ContentMaxHeight);
        Assert.True(layout.ContentMaxHeight < layout.DialogMaxHeight);
        Assert.True(layout.ContentMaxHeight >= 120);
        if (double.IsFinite(viewportHeight) && viewportHeight >= 344)
        {
            Assert.True(layout.DialogMaxHeight < viewportHeight);
        }
    }
}
