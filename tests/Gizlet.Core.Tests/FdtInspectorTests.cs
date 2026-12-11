using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Gizlet.Core.Card;

namespace Gizlet.Core.Tests;

/// <summary>Minimal Flattened Device Tree (FDT v17) encoder for unit tests.</summary>
sealed class FdtBuilder
{
    const uint TokenBeginNode = 1;
    const uint TokenEndNode = 2;
    const uint TokenProp = 3;
    const uint TokenEnd = 9;

    readonly List<byte> structBlock = [];
    readonly List<byte> stringsBlock = [];
    readonly Dictionary<string, uint> stringOffsets = new(StringComparer.Ordinal);

    public FdtBuilder BeginNode(string name)
    {
        WriteUInt32(structBlock, TokenBeginNode);
        structBlock.AddRange(Encoding.UTF8.GetBytes(name));
        structBlock.Add(0);
        Pad4(structBlock);
        return this;
    }

    public FdtBuilder EndNode()
    {
        WriteUInt32(structBlock, TokenEndNode);
        return this;
    }

    public FdtBuilder PropBytes(string name, ReadOnlySpan<byte> value)
    {
        var nameOff = InternString(name);
        WriteUInt32(structBlock, TokenProp);
        WriteUInt32(structBlock, (uint)value.Length);
        WriteUInt32(structBlock, nameOff);
        foreach (var b in value) structBlock.Add(b);
        Pad4(structBlock);
        return this;
    }

    public FdtBuilder PropEmpty(string name) => PropBytes(name, []);

    public FdtBuilder PropString(string name, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        var withNull = new byte[bytes.Length + 1];
        bytes.CopyTo(withNull, 0);
        return PropBytes(name, withNull);
    }

    public FdtBuilder PropStringList(string name, params string[] values)
    {
        var buf = new List<byte>();
        foreach (var value in values)
        {
            buf.AddRange(Encoding.UTF8.GetBytes(value));
            buf.Add(0);
        }
        return PropBytes(name, buf.ToArray());
    }

    public FdtBuilder PropUInt32(string name, params uint[] cells)
    {
        var buf = new byte[cells.Length * 4];
        for (var i = 0; i < cells.Length; i++)
        {
            BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(i * 4, 4), cells[i]);
        }
        return PropBytes(name, buf);
    }

    public byte[] Build()
    {
        var structBytes = new byte[structBlock.Count + 4];
        structBlock.CopyTo(structBytes, 0);
        BinaryPrimitives.WriteUInt32BigEndian(structBytes.AsSpan(structBlock.Count, 4), TokenEnd);

        var strBytes = stringsBlock.ToArray();
        const uint headerSize = 40;
        const uint rsvSize = 16; // Empty memory reservation map terminator (16 zero bytes).
        var offMemRsv = headerSize;
        var offStruct = offMemRsv + rsvSize;
        var offStrings = offStruct + (uint)structBytes.Length;
        var totalSize = offStrings + (uint)strBytes.Length;

        var blob = new byte[totalSize];
        BinaryPrimitives.WriteUInt32BigEndian(blob.AsSpan(0, 4), FdtInspector.Magic);
        BinaryPrimitives.WriteUInt32BigEndian(blob.AsSpan(4, 4), totalSize);
        BinaryPrimitives.WriteUInt32BigEndian(blob.AsSpan(8, 4), offStruct);
        BinaryPrimitives.WriteUInt32BigEndian(blob.AsSpan(12, 4), offStrings);
        BinaryPrimitives.WriteUInt32BigEndian(blob.AsSpan(16, 4), offMemRsv);
        BinaryPrimitives.WriteUInt32BigEndian(blob.AsSpan(20, 4), 17);
        BinaryPrimitives.WriteUInt32BigEndian(blob.AsSpan(24, 4), 16);
        BinaryPrimitives.WriteUInt32BigEndian(blob.AsSpan(28, 4), 0);
        BinaryPrimitives.WriteUInt32BigEndian(blob.AsSpan(32, 4), (uint)strBytes.Length);
        BinaryPrimitives.WriteUInt32BigEndian(blob.AsSpan(36, 4), (uint)structBytes.Length);

        structBytes.CopyTo(blob, (int)offStruct);
        strBytes.CopyTo(blob, (int)offStrings);
        return blob;
    }

    uint InternString(string value)
    {
        if (stringOffsets.TryGetValue(value, out var existing)) return existing;
        var offset = (uint)stringsBlock.Count;
        stringsBlock.AddRange(Encoding.UTF8.GetBytes(value));
        stringsBlock.Add(0);
        stringOffsets[value] = offset;
        return offset;
    }

    static void WriteUInt32(List<byte> target, uint value)
    {
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(buf, value);
        foreach (var b in buf) target.Add(b);
    }

    static void Pad4(List<byte> target)
    {
        while ((target.Count & 3) != 0) target.Add(0);
    }

    /// <summary>Builds a realistic RK3326 / R36S stock DTB exercising phandle resolution and all extracted fields.</summary>
    public static byte[] BuildSampleR36Dtb(bool withExtAmp = true, string pmicCompatible = "rockchip,rk817")
    {
        // Binary panel-init-sequence:
        // cmd 1: 0x39, delay 0, len 4, payload b9 f1 12 83
        // cmd 2: 0x15, delay 0, len 2, payload b4 80
        // cmd 3: 0x05, delay 0xc8, len 1, payload 11
        byte[] initSeq =
        [
            0x39, 0x00, 0x04, 0xb9, 0xf1, 0x12, 0x83,
            0x15, 0x00, 0x02, 0xb4, 0x80,
            0x05, 0xc8, 0x01, 0x11,
        ];

        var b = new FdtBuilder();
        b.BeginNode("")
            .PropString("model", "G80CA-MB V1.3-20251212 Panel 8")
            .PropStringList("compatible", "gameconsole,g80c", "rockchip,rk3326")
            .BeginNode("aliases")
                .PropString("gpio0", "/pinctrl/gpio0@ff040000")
                .PropString("gpio2", "/pinctrl/gpio2@ff260000")
                .PropString("gpio3", "/pinctrl/gpio3@ff270000")
            .EndNode()
            .BeginNode("pinctrl")
                .BeginNode("gpio0@ff040000")
                    .PropUInt32("phandle", 1)
                    .PropEmpty("gpio-controller")
                .EndNode()
                .BeginNode("gpio2@ff260000")
                    .PropUInt32("phandle", 2)
                    .PropEmpty("gpio-controller")
                .EndNode()
                .BeginNode("gpio3@ff270000")
                    .PropUInt32("phandle", 3)
                    .PropEmpty("gpio-controller")
                .EndNode()
            .EndNode()
            .BeginNode("vcc18-lcd0")
                .PropUInt32("phandle", 10)
                .PropString("compatible", "regulator-fixed")
                .PropString("regulator-name", "vcc18_lcd0")
                .PropUInt32("gpio", 3, 3, 0) // GPIO3_PA3 HIGH
                .PropEmpty("enable-active-high")
                .PropUInt32("regulator-min-microvolt", 1_800_000)
                .PropUInt32("regulator-max-microvolt", 1_800_000)
            .EndNode()
            .BeginNode("dsi@ff450000")
                .BeginNode("panel@0")
                    .PropString("compatible", "rockchip,panel-dsi")
                    .PropUInt32("reset-gpios", 3, 27, 1) // GPIO3_PD3 LOW
                    .PropUInt32("enable-gpios", 1, 13, 0) // GPIO0_PB5 HIGH
                    .PropUInt32("power-supply", 10)
                    .PropBytes("panel-init-sequence", initSeq)
                    .BeginNode("display-timings")
                        .PropUInt32("native-mode", 20)
                        .BeginNode("timing0")
                            .PropUInt32("phandle", 20)
                            .PropUInt32("clock-frequency", 30_000_000)
                            .PropUInt32("hactive", 640)
                            .PropUInt32("vactive", 480)
                            .PropUInt32("hfront-porch", 150)
                            .PropUInt32("hsync-len", 40)
                            .PropUInt32("hback-porch", 135)
                            .PropUInt32("vfront-porch", 20)
                            .PropUInt32("vsync-len", 6)
                            .PropUInt32("vback-porch", 12)
                        .EndNode()
                    .EndNode()
                .EndNode()
            .EndNode()
            .BeginNode("i2c@ff180000")
                .BeginNode("pmic@20")
                    .PropString("compatible", pmicCompatible)
                    .BeginNode("regulators")
                        .BeginNode("LDO_REG7")
                            .PropUInt32("regulator-min-microvolt", 1_800_000)
                            .PropUInt32("regulator-max-microvolt", 1_800_000)
                        .EndNode()
                        .BeginNode("LDO_REG8")
                            .PropUInt32("regulator-min-microvolt", 3_300_000)
                            .PropUInt32("regulator-max-microvolt", 3_300_000)
                        .EndNode()
                    .EndNode()
                .EndNode()
            .EndNode()
            .BeginNode("joypad")
                .PropUInt32("amux-en-gpios", 2, 11, 1) // GPIO2_PB3 LOW
                .PropUInt32("amux-channel-mapping", 2, 3, 1, 0)
                .PropEmpty("invert-absx")
                .PropEmpty("invert-absy")
            .EndNode();

        if (withExtAmp)
        {
            b.BeginNode("rk817-sound")
                .PropUInt32("spk-ctl-gpios", 3, 7, 0) // GPIO3_PA7 HIGH
                .PropEmpty("use-ext-amplifier")
            .EndNode();
        }

        b.EndNode();
        return b.Build();
    }
}

public class FdtInspectorTests
{
    [Fact]
    public void ExtractsPanelPhandlePowerSupplyPmicJoypadAndAmplifier()
    {
        var blob = FdtBuilder.BuildSampleR36Dtb(withExtAmp: true, pmicCompatible: "rockchip,rk817");
        var summary = FdtInspector.Inspect(blob, "rk3326-r36s-linux.dtb");

        Assert.NotNull(summary);
        Assert.Equal("rk3326-r36s-linux.dtb", summary.FileName);
        Assert.Equal(blob.Length, summary.Size);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(blob)), summary.Sha256);
        Assert.Equal("G80CA-MB V1.3-20251212 Panel 8", summary.Model);
        Assert.Equal<string>(["gameconsole,g80c", "rockchip,rk3326"], summary.Compatible);

        Assert.NotNull(summary.PanelResetGpio);
        Assert.Equal("GPIO3_PD3(LOW)", summary.PanelResetGpio.Format());
        Assert.NotNull(summary.PanelEnableGpio);
        Assert.Equal("GPIO0_PB5(HIGH)", summary.PanelEnableGpio.Format());

        Assert.NotNull(summary.PanelPowerSupply);
        Assert.Equal("power-supply", summary.PanelPowerSupply.PropertyName);
        Assert.Equal("vcc18_lcd0", summary.PanelPowerSupply.RegulatorName);
        Assert.Equal("&vcc18_lcd0(GPIO3_PA3 HIGH)", summary.PanelPowerSupply.Format());

        Assert.NotNull(summary.PanelInitSequence);
        Assert.Equal(16, summary.PanelInitSequence.ByteLength);
        Assert.Equal(3, summary.PanelInitSequence.CommandCount);
        Assert.Equal("b9f11283", summary.PanelInitSequence.FirstCommandHex);
        Assert.Equal(64, summary.PanelInitSequence.NormalizedSha256.Length);

        Assert.NotNull(summary.DisplayTiming);
        Assert.Equal("640x480@30000k H:150,40,135 V:20,6,12", summary.DisplayTiming.Format());

        Assert.Equal("rockchip,rk817", summary.PmicCompatible);
        Assert.Equal("1800mV", summary.LdoReg7?.Format());
        Assert.Equal("3300mV", summary.LdoReg8?.Format());

        Assert.NotNull(summary.JoypadAmuxEnGpio);
        Assert.Equal("GPIO2_PB3", summary.JoypadAmuxEnGpio.Format(includePolarity: false));
        Assert.Equal<uint>([2, 3, 1, 0], summary.JoypadChannelMapping);
        Assert.True(summary.JoypadInvertAbsX);
        Assert.True(summary.JoypadInvertAbsY);

        Assert.True(summary.HasExternalAmplifier);
        Assert.Equal("GPIO3_PA7(HIGH)", summary.SpeakerCtlGpio?.Format());

        var stockText = string.Join('\n', summary.FormatStockLines(0));
        Assert.Contains("panel_reset=GPIO3_PD3(LOW)", stockText, StringComparison.Ordinal);
        Assert.Contains("power_supply=&vcc18_lcd0(GPIO3_PA3 HIGH)", stockText, StringComparison.Ordinal);
        Assert.Contains("ldo8=3300mV", stockText, StringComparison.Ordinal);
        Assert.Contains("timing=640x480@30000k H:150,40,135 V:20,6,12", stockText, StringComparison.Ordinal);
        Assert.Contains("pmic=rockchip,rk817", stockText, StringComparison.Ordinal);
    }

    [Fact]
    public void NormalizedSequenceHashMatchesBetweenRockchipBinaryAndGenericDsiText()
    {
        var stockDtb = FdtInspector.Inspect(FdtBuilder.BuildSampleR36Dtb(withExtAmp: false, pmicCompatible: "rockchip,rk809"), "stock.dtb")!;

        var gizletBlob = new FdtBuilder()
            .BeginNode("")
                .PropString("model", "Game Console G80C")
                .BeginNode("gpio3@ff270000").PropUInt32("phandle", 3).PropEmpty("gpio-controller").EndNode()
                .BeginNode("vcc18-lcd0")
                    .PropUInt32("phandle", 11)
                    .PropString("regulator-name", "vcc18_lcd0")
                    .PropUInt32("gpio", 3, 3, 0)
                .EndNode()
                .BeginNode("panel@0")
                    .PropString("compatible", "rocknix,generic-dsi")
                    .PropUInt32("vdd-supply", 11)
                    .PropStringList(
                        "panel_description",
                        "G size=153,85 delays=20,20,20,120,20 format=rgb888 lanes=4 flags=0xa03",
                        "M clock=30000 horizontal=640,150,40,135 vertical=480,20,6,12 default=1",
                        "I seq=04 read=3",
                        "I seq=b9f11283",
                        "I seq=b480",
                        "I seq=11 wait=c8")
                .EndNode()
            .EndNode()
            .Build();

        var gizletDtb = FdtInspector.Inspect(gizletBlob, "g80c.dtb")!;

        Assert.Equal("rockchip,rk809", stockDtb.PmicCompatible);
        Assert.False(stockDtb.HasExternalAmplifier);
        Assert.NotNull(gizletDtb.PanelPowerSupply);
        Assert.Equal("vdd-supply", gizletDtb.PanelPowerSupply.PropertyName);
        Assert.NotNull(gizletDtb.PanelInitSequence);
        Assert.Equal(stockDtb.PanelInitSequence!.NormalizedSha256, gizletDtb.PanelInitSequence.NormalizedSha256);
        Assert.Equal(stockDtb.PanelInitSequence.FirstCommandHex, gizletDtb.PanelInitSequence.FirstCommandHex);
        Assert.Equal(stockDtb.PanelInitSequence.CommandCount, gizletDtb.PanelInitSequence.CommandCount);
        Assert.Equal(stockDtb.DisplayTiming, gizletDtb.DisplayTiming);
    }

    [Fact]
    public void RejectsOversizedTruncatedAndMalformedBlobsWithoutThrowing()
    {
        var valid = FdtBuilder.BuildSampleR36Dtb();

        // Oversized (> 2 MiB)
        var oversized = new byte[FdtInspector.MaxInputBytes + 4];
        BinaryPrimitives.WriteUInt32BigEndian(oversized, FdtInspector.Magic);
        Assert.Null(FdtInspector.Inspect(oversized, "huge.dtb"));

        // Truncated at every single prefix length from 0 to valid.Length - 1.
        for (var len = 0; len < valid.Length; len++)
        {
            Assert.Null(FdtInspector.Inspect(valid.AsSpan(0, len), "trunc.dtb"));
        }

        // Corrupted magic, version, totalsize, offsets, overflow sizes.
        var badMagic = (byte[])valid.Clone();
        badMagic[0] = 0x00;
        Assert.Null(FdtInspector.Inspect(badMagic, "bad-magic.dtb"));

        var badVersion = (byte[])valid.Clone();
        BinaryPrimitives.WriteUInt32BigEndian(badVersion.AsSpan(20, 4), 16);
        Assert.Null(FdtInspector.Inspect(badVersion, "old-ver.dtb"));

        var overflowStruct = (byte[])valid.Clone();
        BinaryPrimitives.WriteUInt32BigEndian(overflowStruct.AsSpan(36, 4), uint.MaxValue);
        Assert.Null(FdtInspector.Inspect(overflowStruct, "overflow.dtb"));

        var unalignedStruct = (byte[])valid.Clone();
        BinaryPrimitives.WriteUInt32BigEndian(unalignedStruct.AsSpan(8, 4), 41);
        Assert.Null(FdtInspector.Inspect(unalignedStruct, "unaligned.dtb"));

        // Deterministic fuzzing: mutate bytes across 128 variants; must never throw.
        uint state = 0x5EED_CAFE;
        for (var trial = 0; trial < 128; trial++)
        {
            var mutated = (byte[])valid.Clone();
            var flips = (int)(NextUInt(ref state) % 12) + 1;
            for (var f = 0; f < flips; f++)
            {
                var idx = (int)(NextUInt(ref state) % (uint)mutated.Length);
                mutated[idx] ^= (byte)(NextUInt(ref state) & 0xFF);
            }
            _ = FdtInspector.Inspect(mutated, string.Create(CultureInfo.InvariantCulture, $"fuzz-{trial}.dtb"));
        }
    }

    [Fact]
    public void InspectFileReadsValidDtbAndRejectsMissingOrOversizedFiles()
    {
        using var temp = new TempDirectory();
        var validPath = temp.Combine("emmc-0.dtb");
        File.WriteAllBytes(validPath, FdtBuilder.BuildSampleR36Dtb());

        var summary = FdtInspector.InspectFile(validPath);
        Assert.NotNull(summary);
        Assert.Equal("emmc-0.dtb", summary.FileName);
        Assert.Equal("G80CA-MB V1.3-20251212 Panel 8", summary.Model);

        Assert.Null(FdtInspector.InspectFile(temp.Combine("does-not-exist.dtb")));

        var hugePath = temp.Combine("too-big.dtb");
        using (var fs = File.Create(hugePath)) fs.SetLength(FdtInspector.MaxInputBytes + 64);
        Assert.Null(FdtInspector.InspectFile(hugePath));
    }

    [Fact]
    public void RejectsAdversarialLongNodeNameWithoutPathAmplification()
    {
        // A ~300 KB DTB with an oversized ancestor node name and 1,000 children would amplify memory
        // quadratically if expanded paths were stored eagerly; parser must reject it immediately.
        var b = new FdtBuilder();
        b.BeginNode("")
            .BeginNode(new string('a', 64 * 1024));
        for (var i = 0; i < 1000; i++)
        {
            b.BeginNode(string.Create(CultureInfo.InvariantCulture, $"c{i}")).EndNode();
        }
        b.EndNode().EndNode();
        var adversarial = b.Build();

        Assert.True(adversarial.Length < FdtInspector.MaxInputBytes);
        Assert.Null(FdtInspector.Inspect(adversarial, "adversarial.dtb"));
    }

    [Theory]
    [InlineData(0u, false, true, "&vcc18_lcd0(GPIO3_PA3 LOW)")]
    [InlineData(0u, true, false, "&vcc18_lcd0(GPIO3_PA3 HIGH)")]
    [InlineData(1u, false, true, "&vcc18_lcd0(GPIO3_PA3 LOW)")]
    [InlineData(1u, true, false, "&vcc18_lcd0(GPIO3_PA3 HIGH)")]
    public void RegulatorFixedUsesEnableActiveHighInsteadOfGpioSpecifierFlags(
        uint gpioFlagsCell,
        bool enableActiveHigh,
        bool expectedActiveLow,
        string expectedFormatted)
    {
        var b = new FdtBuilder();
        b.BeginNode("")
            .BeginNode("aliases")
                .PropString("gpio3", "/pinctrl/gpio3@ff270000")
            .EndNode()
            .BeginNode("pinctrl")
                .BeginNode("gpio3@ff270000")
                    .PropUInt32("phandle", 3)
                    .PropEmpty("gpio-controller")
                .EndNode()
            .EndNode()
            .BeginNode("vcc18-lcd0")
                .PropUInt32("phandle", 10)
                .PropString("compatible", "regulator-fixed")
                .PropString("regulator-name", "vcc18_lcd0")
                .PropUInt32("gpio", 3, 3, gpioFlagsCell);
        if (enableActiveHigh)
        {
            b.PropEmpty("enable-active-high");
        }
        b.EndNode()
            .BeginNode("dsi@ff450000")
                .BeginNode("panel@0")
                    .PropString("compatible", "rockchip,panel-dsi")
                    .PropUInt32("power-supply", 10)
                .EndNode()
            .EndNode()
        .EndNode();

        var summary = FdtInspector.Inspect(b.Build(), "fixed-reg.dtb");
        Assert.NotNull(summary);
        Assert.NotNull(summary.PanelPowerSupply);
        Assert.NotNull(summary.PanelPowerSupply.Gpio);
        Assert.Equal(expectedActiveLow, summary.PanelPowerSupply.Gpio.ActiveLow);
        Assert.Equal(expectedFormatted, summary.PanelPowerSupply.Format());
    }

    [Fact]
    public void ExtractsLdo9WifiRegulatorsAndUsbControllersForV30AndClones()
    {
        // V30-style DTB: LDO_REG9 = vcc_wifi(3300mV), usb@ff300000 dr_mode=host, ehci/ohci status
        var v30Blob = new FdtBuilder()
            .BeginNode("")
                .PropString("model", "Game Console R36S V30")
                .BeginNode("i2c@ff180000")
                    .BeginNode("pmic@20")
                        .PropString("compatible", "rockchip,rk817")
                        .BeginNode("regulators")
                            .BeginNode("LDO_REG9")
                                .PropString("regulator-name", "vcc_wifi")
                                .PropUInt32("regulator-min-microvolt", 3_300_000)
                                .PropUInt32("regulator-max-microvolt", 3_300_000)
                            .EndNode()
                        .EndNode()
                    .EndNode()
                .EndNode()
                .BeginNode("usb@ff300000")
                    .PropString("status", "okay")
                    .PropString("dr_mode", "host")
                .EndNode()
                .BeginNode("usb@ff340000")
                    .PropString("status", "okay")
                .EndNode()
                .BeginNode("usb@ff350000")
                    .PropString("status", "disabled")
                .EndNode()
            .EndNode()
            .Build();

        var v30 = FdtInspector.Inspect(v30Blob, "r36s-v30.dtb");
        Assert.NotNull(v30);
        Assert.Equal("vcc_wifi(3300mV)", v30.LdoReg9?.FormatWithName());
        Assert.Equal<string>(["usb20_otg(host)", "usb_ehci(okay)", "usb_ohci(disabled)"], v30.UsbControllers.Select(u => u.Format()).ToArray());
        var v30Text = string.Join('\n', v30.FormatStockLines(0));
        Assert.Contains("ldo9=vcc_wifi(3300mV)", v30Text, StringComparison.Ordinal);
        Assert.Contains("usb=usb20_otg(host),usb_ehci(okay),usb_ohci(disabled)", v30Text, StringComparison.Ordinal);

        // G80C / R36MAX2-style DTB: LDO_REG9 = vdd1v5_dvp(1500mV), vbus_wifi (GPIO0_PA1 LOW), vcc_host (GPIO0_PB7 HIGH)
        var cloneBlob = new FdtBuilder()
            .BeginNode("")
                .PropString("model", "Game Console G80C")
                .BeginNode("pinctrl")
                    .BeginNode("gpio@ff040000")
                        .PropUInt32("phandle", 10)
                        .PropEmpty("gpio-controller")
                    .EndNode()
                .EndNode()
                .BeginNode("vbus-wifi")
                    .PropUInt32("phandle", 21)
                    .PropString("compatible", "regulator-fixed")
                    .PropString("regulator-name", "vbus_wifi")
                    .PropUInt32("gpio", 10, 1, 0) // GPIO0_PA1 LOW (no enable-active-high)
                .EndNode()
                .BeginNode("vcc5v0-host")
                    .PropUInt32("phandle", 22)
                    .PropString("compatible", "regulator-fixed")
                    .PropString("regulator-name", "vcc_host")
                    .PropEmpty("enable-active-high")
                    .PropUInt32("gpio", 10, 15, 0) // GPIO0_PB7 HIGH
                .EndNode()
                .BeginNode("disabled-wifi")
                    .PropString("compatible", "regulator-fixed")
                    .PropString("regulator-name", "wifi_unused")
                    .PropString("status", "disabled")
                .EndNode()
                .BeginNode("i2c@ff180000")
                    .BeginNode("pmic@20")
                        .PropString("compatible", "rockchip,rk817")
                        .BeginNode("regulators")
                            .BeginNode("LDO_REG9")
                                .PropString("regulator-name", "vdd1v5_dvp")
                                .PropUInt32("regulator-min-microvolt", 1_500_000)
                                .PropUInt32("regulator-max-microvolt", 1_500_000)
                            .EndNode()
                        .EndNode()
                    .EndNode()
                .EndNode()
                .BeginNode("syscon@ff2c0000")
                    .BeginNode("usb2phy@100")
                        .BeginNode("otg-port")
                            .PropUInt32("phandle", 30)
                            .PropUInt32("vbus-supply", 22)
                        .EndNode()
                    .EndNode()
                .EndNode()
                .BeginNode("usb@ff300000")
                    .PropString("status", "okay")
                    .PropString("dr_mode", "host")
                    .PropUInt32("phys", 30)
                .EndNode()
            .EndNode()
            .Build();

        var clone = FdtInspector.Inspect(cloneBlob, "g80c.dtb");
        Assert.NotNull(clone);
        Assert.Equal("vdd1v5_dvp(1500mV)", clone.LdoReg9?.FormatWithName());
        Assert.Equal<string>(["&vbus_wifi(GPIO0_PA1 LOW)", "&vcc_host(GPIO0_PB7 HIGH)"], clone.WifiRegulators.Select(r => r.Format()).ToArray());
        Assert.Equal<string>(["usb20_otg(host,vbus=vcc_host)"], clone.UsbControllers.Select(u => u.Format()).ToArray());
        var cloneText = string.Join('\n', clone.FormatStockLines(0));
        Assert.Contains("ldo9=vdd1v5_dvp(1500mV)", cloneText, StringComparison.Ordinal);
        Assert.Contains("usb=usb20_otg(host,vbus=vcc_host)", cloneText, StringComparison.Ordinal);
        Assert.Contains("wifi_reg=&vbus_wifi(GPIO0_PA1 LOW),&vcc_host(GPIO0_PB7 HIGH)", cloneText, StringComparison.Ordinal);
        Assert.Contains("ldo9=vdd1v5_dvp(1500mV)", clone.FormatCompactLine(), StringComparison.Ordinal);
    }

    static uint NextUInt(ref uint state)
    {
        state ^= state << 13;
        state ^= state >> 17;
        state ^= state << 5;
        return state;
    }
}
