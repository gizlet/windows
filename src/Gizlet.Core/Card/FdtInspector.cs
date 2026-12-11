using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Gizlet.Core.Card;

/// <summary>A Rockchip GPIO reference decoded from a 3-cell FDT property (<c>&lt;&amp;gpioN pin flags&gt;</c>).</summary>
public sealed record FdtGpio(int? Bank, int Pin, bool ActiveLow, uint RawPhandle)
{
    /// <summary>Formats as <c>GPIO3_PD3(LOW)</c> (or <c>gpio#0x12_pin27(LOW)</c> when the bank phandle is unknown).</summary>
    public string Format(bool includePolarity = true)
    {
        var pinName = FormatPin();
        if (!includePolarity) return pinName;
        return $"{pinName}({(ActiveLow ? "LOW" : "HIGH")})";
    }

    /// <summary>Formats as <c>GPIO3_PA3 HIGH</c> for compact regulator annotations.</summary>
    public string FormatSpaced() => $"{FormatPin()} {(ActiveLow ? "LOW" : "HIGH")}";

    string FormatPin()
    {
        if (Bank is { } bank && Pin is >= 0 and < 32)
        {
            var port = (char)('A' + (Pin / 8));
            var bit = Pin % 8;
            return string.Create(CultureInfo.InvariantCulture, $"GPIO{bank}_P{port}{bit}");
        }
        if (Bank is { } knownBank)
        {
            return string.Create(CultureInfo.InvariantCulture, $"GPIO{knownBank}_{Pin}");
        }
        return string.Create(CultureInfo.InvariantCulture, $"gpio#0x{RawPhandle:x}_{Pin}");
    }
}

/// <summary>A regulator node resolved from a panel's <c>power-supply</c> / <c>vdd-supply</c> phandle.</summary>
public sealed record FdtRegulatorRef(
    string PropertyName,
    string NodeName,
    string? RegulatorName,
    FdtGpio? Gpio,
    int? MinMillivolts,
    int? MaxMillivolts)
{
    public string Format()
    {
        var label = !string.IsNullOrWhiteSpace(RegulatorName) ? RegulatorName : NodeName;
        if (Gpio is not null) return $"&{label}({Gpio.FormatSpaced()})";
        if (MinMillivolts is { } min && MaxMillivolts is { } max)
        {
            return min == max
                ? string.Create(CultureInfo.InvariantCulture, $"&{label}({min}mV)")
                : string.Create(CultureInfo.InvariantCulture, $"&{label}({min}-{max}mV)");
        }
        return $"&{label}";
    }
}

/// <summary>Summary of a panel's MIPI DSI initialization command sequence.</summary>
public sealed record FdtPanelSequence(
    int ByteLength,
    int CommandCount,
    string? FirstCommandHex,
    string NormalizedSha256)
{
    public string Format()
    {
        var shortHash = NormalizedSha256.Length >= 12 ? NormalizedSha256[..12] : NormalizedSha256;
        var first = string.IsNullOrEmpty(FirstCommandHex) ? "" : $" first={FirstCommandHex}";
        return string.Create(CultureInfo.InvariantCulture, $"{ByteLength}B/{CommandCount}cmds{first} norm_sha256={shortHash}");
    }
}

/// <summary>Panel timing parameters from <c>display-timings</c> or <c>panel_description</c>.</summary>
public sealed record FdtDisplayTiming(
    int HActive,
    int VActive,
    int ClockKhz,
    int HFrontPorch,
    int HSyncLen,
    int HBackPorch,
    int VFrontPorch,
    int VSyncLen,
    int VBackPorch)
{
    public string Format() => string.Create(
        CultureInfo.InvariantCulture,
        $"{HActive}x{VActive}@{ClockKhz}k H:{HFrontPorch},{HSyncLen},{HBackPorch} V:{VFrontPorch},{VSyncLen},{VBackPorch}");
}

/// <summary>PMIC regulator voltages (<c>LDO_REG7</c> / <c>LDO_REG8</c> / <c>LDO_REG9</c>) in millivolts.</summary>
public sealed record FdtVoltageRange(int? MinMillivolts, int? MaxMillivolts, string? RegulatorName = null)
{
    public string? Format()
    {
        if (MinMillivolts is null && MaxMillivolts is null) return null;
        if (MinMillivolts is { } min && MaxMillivolts is { } max)
        {
            return min == max
                ? string.Create(CultureInfo.InvariantCulture, $"{min}mV")
                : string.Create(CultureInfo.InvariantCulture, $"{min}-{max}mV");
        }
        var value = MinMillivolts ?? MaxMillivolts!.Value;
        return string.Create(CultureInfo.InvariantCulture, $"{value}mV");
    }

    public string? FormatWithName()
    {
        var volt = Format();
        var hasName = !string.IsNullOrWhiteSpace(RegulatorName);
        if (hasName && volt is not null) return $"{RegulatorName}({volt})";
        if (hasName) return RegulatorName;
        return volt;
    }
}

/// <summary>Status and mode of an RK3326/PX30 USB controller node (<c>usb@ff300000</c>, <c>ff340000</c>, <c>ff350000</c>).</summary>
public sealed record FdtUsbControllerInfo(
    string Label,
    string NodeName,
    string Status,
    string? DrMode = null,
    string? VbusSupply = null)
{
    public bool IsEnabled => Status.Equals("okay", StringComparison.OrdinalIgnoreCase)
        || Status.Equals("ok", StringComparison.OrdinalIgnoreCase);

    public string Format()
    {
        if (!IsEnabled) return $"{Label}({Status})";
        var parts = new List<string>(2);
        if (!string.IsNullOrWhiteSpace(DrMode)) parts.Add(DrMode);
        if (!string.IsNullOrWhiteSpace(VbusSupply)) parts.Add($"vbus={VbusSupply}");
        return parts.Count > 0 ? $"{Label}({string.Join(',', parts)})" : $"{Label}(okay)";
    }
}

/// <summary>Hardware summary extracted from a Flattened Device Tree (FDT v17) binary.</summary>
public sealed record FdtSummary
{
    public required string FileName { get; init; }
    public required long Size { get; init; }
    public required string Sha256 { get; init; }
    public string? Model { get; init; }
    public IReadOnlyList<string> Compatible { get; init; } = [];

    public string? PanelCompatible { get; init; }
    public FdtGpio? PanelResetGpio { get; init; }
    public FdtGpio? PanelEnableGpio { get; init; }
    public FdtRegulatorRef? PanelPowerSupply { get; init; }
    public FdtPanelSequence? PanelInitSequence { get; init; }
    public FdtDisplayTiming? DisplayTiming { get; init; }

    public string? PmicCompatible { get; init; }
    public FdtVoltageRange? LdoReg7 { get; init; }
    public FdtVoltageRange? LdoReg8 { get; init; }
    public FdtVoltageRange? LdoReg9 { get; init; }
    public IReadOnlyList<FdtRegulatorRef> WifiRegulators { get; init; } = [];
    public IReadOnlyList<FdtUsbControllerInfo> UsbControllers { get; init; } = [];

    public FdtGpio? JoypadAmuxEnGpio { get; init; }
    public IReadOnlyList<uint> JoypadChannelMapping { get; init; } = [];
    public bool JoypadInvertAbsX { get; init; }
    public bool JoypadInvertAbsY { get; init; }

    public FdtGpio? SpeakerCtlGpio { get; init; }
    public bool HasExternalAmplifier { get; init; }
    public string? AudioAmplifier { get; init; }

    public string ShortSha256 => Sha256.Length >= 12 ? Sha256[..12] : Sha256;

    /// <summary>Formats multi-line details for the <c>[stock_dtb]</c> section of a boot log summary.</summary>
    public IReadOnlyList<string> FormatStockLines(int index)
    {
        var lines = new List<string>
        {
            string.Create(CultureInfo.InvariantCulture, $"dtb[{index}]={FileName} size={Size} sha256={ShortSha256}"),
        };
        if (!string.IsNullOrWhiteSpace(Model))
        {
            lines.Add($"  model={Model}");
        }
        else if (Compatible.Count > 0)
        {
            lines.Add($"  compatible={string.Join(',', Compatible)}");
        }

        var panelParts = new List<string>();
        if (PanelResetGpio is not null) panelParts.Add($"panel_reset={PanelResetGpio.Format()}");
        if (PanelEnableGpio is not null) panelParts.Add($"panel_enable={PanelEnableGpio.Format()}");
        if (PanelPowerSupply is not null) panelParts.Add($"power_supply={PanelPowerSupply.Format()}");
        if (LdoReg7?.Format() is { } ldo7) panelParts.Add($"ldo7={ldo7}");
        if (LdoReg8?.Format() is { } ldo8) panelParts.Add($"ldo8={ldo8}");
        if (LdoReg9?.FormatWithName() is { } ldo9) panelParts.Add($"ldo9={ldo9}");
        if (panelParts.Count > 0) lines.Add("  " + string.Join(' ', panelParts));

        if (PanelInitSequence is not null) lines.Add($"  panel_seq={PanelInitSequence.Format()}");
        if (DisplayTiming is not null) lines.Add($"  timing={DisplayTiming.Format()}");

        var hwParts = new List<string>();
        if (JoypadAmuxEnGpio is not null) hwParts.Add($"joypad_amux_en={JoypadAmuxEnGpio.Format(includePolarity: false)}");
        if (JoypadChannelMapping.Count > 0)
        {
            hwParts.Add("map=" + string.Join(',', JoypadChannelMapping.Select(v => v.ToString(CultureInfo.InvariantCulture))));
        }
        if (JoypadInvertAbsX || JoypadInvertAbsY)
        {
            var inv = JoypadInvertAbsX && JoypadInvertAbsY ? "xy" : JoypadInvertAbsX ? "x" : "y";
            hwParts.Add($"inv={inv}");
        }
        if (!string.IsNullOrWhiteSpace(PmicCompatible)) hwParts.Add($"pmic={PmicCompatible}");
        var ampText = HasExternalAmplifier
            ? SpeakerCtlGpio is not null ? $"yes({SpeakerCtlGpio.Format(includePolarity: false)})" : "yes"
            : "no";
        hwParts.Add($"ext_amp={ampText}");
        if (hwParts.Count > 0) lines.Add("  " + string.Join(' ', hwParts));

        var usbParts = new List<string>();
        if (UsbControllers.Count > 0) usbParts.Add("usb=" + string.Join(',', UsbControllers.Select(u => u.Format())));
        if (WifiRegulators.Count > 0) usbParts.Add("wifi_reg=" + string.Join(',', WifiRegulators.Select(r => r.Format())));
        if (usbParts.Count > 0) lines.Add("  " + string.Join(' ', usbParts));

        return lines;
    }

    /// <summary>Formats a compact single line for an eMMC DTB extracted onto <c>GIZLETBOOT</c>.</summary>
    public string FormatCompactLine()
    {
        var parts = new List<string>
        {
            string.Create(CultureInfo.InvariantCulture, $"{FileName}({Size}B sha={ShortSha256})"),
        };
        if (!string.IsNullOrWhiteSpace(Model)) parts.Add($"model='{Model}'");
        if (PanelResetGpio is not null) parts.Add($"rst={PanelResetGpio.Format()}");
        if (PanelPowerSupply is not null) parts.Add($"pwr={PanelPowerSupply.Format()}");
        else if (PanelEnableGpio is not null) parts.Add($"en={PanelEnableGpio.Format()}");
        if (PanelInitSequence is not null)
        {
            var shortNorm = PanelInitSequence.NormalizedSha256.Length >= 8
                ? PanelInitSequence.NormalizedSha256[..8]
                : PanelInitSequence.NormalizedSha256;
            parts.Add(string.Create(CultureInfo.InvariantCulture, $"seq={PanelInitSequence.ByteLength}B/{PanelInitSequence.CommandCount}cmds/{shortNorm}"));
        }
        if (DisplayTiming is not null)
        {
            parts.Add(string.Create(CultureInfo.InvariantCulture, $"{DisplayTiming.HActive}x{DisplayTiming.VActive}@{DisplayTiming.ClockKhz}k"));
        }
        if (JoypadAmuxEnGpio is not null) parts.Add($"amux={JoypadAmuxEnGpio.Format(includePolarity: false)}");
        if (!string.IsNullOrWhiteSpace(PmicCompatible)) parts.Add($"pmic={PmicCompatible}");
        if (LdoReg9?.FormatWithName() is { } ldo9) parts.Add($"ldo9={ldo9}");
        if (UsbControllers.Count > 0) parts.Add("usb=" + string.Join(',', UsbControllers.Select(u => u.Format())));
        if (WifiRegulators.Count > 0) parts.Add("wifi_reg=" + string.Join(',', WifiRegulators.Select(r => r.Format())));
        parts.Add($"ext_amp={(HasExternalAmplifier ? "yes" : "no")}");
        return string.Join(' ', parts);
    }
}

/// <summary>
/// Pure C#, bounds-checked, read-only Flattened Device Tree (FDT v17, magic <c>0xd00dfeed</c>)
/// inspector for RK3326 / R36 handheld DTBs (<c>emmc-*.dtb</c> on Gizlet cards and stock <c>*.dtb</c>).
/// Never throws on malformed or truncated binaries and caps inputs to 2 MiB.
/// </summary>
public static class FdtInspector
{
    public const int MaxInputBytes = 2 * 1024 * 1024;
    public const uint Magic = 0xd00dfeed;

    const int HeaderSize = 40;
    const uint TokenBeginNode = 1;
    const uint TokenEndNode = 2;
    const uint TokenProp = 3;
    const uint TokenNop = 4;
    const uint TokenEnd = 9;

    const int MaxDepth = 64;
    const int MaxNodes = 8192;
    const int MaxProperties = 65536;
    const int MaxNodeNameBytes = 256;
    const int MaxPropertyNameBytes = 256;
    const int MaxTotalNameBytes = 512 * 1024;
    const int MaxFirstCommandHexBytes = 16;

    static readonly string[] SupplyPropertyNames = ["power-supply", "vdd-supply", "vcc-supply", "iovcc-supply"];
    static readonly string[] SpeakerGpioNames = ["spk-ctl-gpios", "spk-ctl-gpio", "spk-con-gpio", "spk-con-gpios"];

    sealed class FdtNode(string name)
    {
        public string Name { get; } = name;
        public List<FdtNode> Children { get; } = [];
        public Dictionary<string, byte[]> Properties { get; } = new(StringComparer.Ordinal);
    }

    /// <summary>Reads and inspects a DTB file safely, returning <see langword="null"/> if missing, oversized, or malformed.</summary>
    public static FdtSummary? InspectFile(string filePath, string? displayName = null)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return null;
        try
        {
            var info = new FileInfo(filePath);
            if (!info.Exists || (info.Attributes & FileAttributes.ReparsePoint) != 0 || info.LinkTarget is not null)
            {
                return null;
            }
            if (info.Length is < HeaderSize or > MaxInputBytes) return null;
            var bytes = new byte[info.Length];
            using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            var read = stream.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
            if (read < HeaderSize) return null;
            return Inspect(bytes.AsSpan(0, read), displayName ?? Path.GetFileName(filePath));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>Inspects an in-memory FDT v17 binary blob. Returns <see langword="null"/> on invalid or truncated input.</summary>
    public static FdtSummary? Inspect(ReadOnlySpan<byte> data, string fileName)
    {
        if (data.Length is < HeaderSize or > MaxInputBytes) return null;

        var magic = BinaryPrimitives.ReadUInt32BigEndian(data);
        if (magic != Magic) return null;

        var totalSize = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(4, 4));
        var offStruct = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(8, 4));
        var offStrings = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(12, 4));
        var version = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(20, 4));
        var lastCompVersion = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(24, 4));
        var sizeStrings = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(32, 4));
        var sizeStruct = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(36, 4));

        if (version < 17 || lastCompVersion > 17) return null;
        if (totalSize < HeaderSize || totalSize > (uint)data.Length) return null;
        if (offStruct < HeaderSize || sizeStruct < 4 || (long)offStruct + sizeStruct > totalSize) return null;
        if (offStrings < HeaderSize || (long)offStrings + sizeStrings > totalSize) return null;
        if ((offStruct & 3) != 0) return null;

        var root = ParseTree(data, (int)offStruct, (int)sizeStruct, (int)offStrings, (int)sizeStrings);
        if (root is null) return null;

        var allNodes = new List<FdtNode>();
        var phandles = new Dictionary<uint, FdtNode>();
        CollectNodes(root, allNodes, phandles);

        var gpioBanks = BuildGpioBankMap(root, allNodes);

        var sha256 = Convert.ToHexStringLower(SHA256.HashData(data));
        var model = ReadString(root, "model");
        var compatible = ReadStringList(root, "compatible");

        // Panel extraction (prefer enabled panel@0 or node with panel-init-sequence / panel_description).
        var panelNode = FindPanelNode(allNodes);
        string? panelCompat = null;
        FdtGpio? panelReset = null;
        FdtGpio? panelEnable = null;
        FdtRegulatorRef? panelPower = null;
        FdtPanelSequence? panelSeq = null;
        FdtDisplayTiming? displayTiming = null;

        if (panelNode is not null)
        {
            panelCompat = ReadString(panelNode, "compatible");
            panelReset = ReadGpio(panelNode, "reset-gpios", gpioBanks) ?? ReadGpio(panelNode, "reset-gpio", gpioBanks);
            panelEnable = ReadGpio(panelNode, "enable-gpios", gpioBanks) ?? ReadGpio(panelNode, "enable-gpio", gpioBanks);
            panelPower = ResolvePanelSupply(panelNode, phandles, gpioBanks);
            panelSeq = ExtractPanelSequence(panelNode);
            displayTiming = ExtractDisplayTiming(panelNode, phandles);
        }

        // PMIC (pmic@20 / rk817 / rk809) + LDO_REG7 / LDO_REG8 / LDO_REG9.
        var pmicNode = FindPmicNode(allNodes);
        string? pmicCompat = null;
        FdtVoltageRange? ldo7 = null;
        FdtVoltageRange? ldo8 = null;
        FdtVoltageRange? ldo9 = null;
        if (pmicNode is not null)
        {
            pmicCompat = ReadString(pmicNode, "compatible");
            ldo7 = FindRegulatorVoltage(pmicNode, "LDO_REG7");
            ldo8 = FindRegulatorVoltage(pmicNode, "LDO_REG8");
            ldo9 = FindRegulatorVoltage(pmicNode, "LDO_REG9");
        }
        ldo7 ??= FindRegulatorVoltageInList(allNodes, "LDO_REG7");
        ldo8 ??= FindRegulatorVoltageInList(allNodes, "LDO_REG8");
        ldo9 ??= FindRegulatorVoltageInList(allNodes, "LDO_REG9");

        // Wi-Fi / VBUS fixed regulators and USB controllers.
        var wifiRegulators = ExtractWifiVbusRegulators(allNodes, gpioBanks);
        var usbControllers = ExtractUsbControllers(allNodes, phandles);

        // Joypad.
        var joypadNode = FindJoypadNode(allNodes);
        FdtGpio? joypadAmuxEn = null;
        List<uint> joypadMap = [];
        var invX = false;
        var invY = false;
        if (joypadNode is not null)
        {
            joypadAmuxEn = ReadGpio(joypadNode, "amux-en-gpios", gpioBanks) ?? ReadGpio(joypadNode, "amux-en-gpio", gpioBanks);
            joypadMap = ReadUInt32Array(joypadNode, "amux-channel-mapping");
            invX = joypadNode.Properties.ContainsKey("invert-absx");
            invY = joypadNode.Properties.ContainsKey("invert-absy");
        }

        // Speaker amplifier.
        var (spkGpio, hasExtAmp, audioAmp) = ExtractSpeakerAmp(allNodes, gpioBanks);

        return new FdtSummary
        {
            FileName = fileName,
            Size = data.Length,
            Sha256 = sha256,
            Model = model,
            Compatible = compatible,
            PanelCompatible = panelCompat,
            PanelResetGpio = panelReset,
            PanelEnableGpio = panelEnable,
            PanelPowerSupply = panelPower,
            PanelInitSequence = panelSeq,
            DisplayTiming = displayTiming,
            PmicCompatible = pmicCompat,
            LdoReg7 = ldo7,
            LdoReg8 = ldo8,
            LdoReg9 = ldo9,
            WifiRegulators = wifiRegulators,
            UsbControllers = usbControllers,
            JoypadAmuxEnGpio = joypadAmuxEn,
            JoypadChannelMapping = joypadMap,
            JoypadInvertAbsX = invX,
            JoypadInvertAbsY = invY,
            SpeakerCtlGpio = spkGpio,
            HasExternalAmplifier = hasExtAmp,
            AudioAmplifier = audioAmp,
        };
    }

    static FdtNode? ParseTree(ReadOnlySpan<byte> data, int offStruct, int sizeStruct, int offStrings, int sizeStrings)
    {
        var pos = offStruct;
        var end = offStruct + sizeStruct;
        var stringsEnd = offStrings + sizeStrings;
        var stack = new Stack<FdtNode>();
        FdtNode? root = null;
        var nodeCount = 0;
        var propCount = 0;
        var totalNameBytes = 0;

        while (pos <= end - 4)
        {
            var token = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(pos, 4));
            pos += 4;

            switch (token)
            {
                case TokenBeginNode:
                {
                    if (stack.Count >= MaxDepth || ++nodeCount > MaxNodes) return null;
                    var nul = IndexOfZero(data, pos, end);
                    if (nul < 0) return null;
                    var nameLen = nul - pos;
                    if (nameLen > MaxNodeNameBytes || totalNameBytes + nameLen > MaxTotalNameBytes) return null;
                    totalNameBytes += nameLen;
                    var name = Encoding.UTF8.GetString(data.Slice(pos, nameLen));
                    pos = Align4(nul + 1);
                    if (pos > end) return null;

                    FdtNode node;
                    if (stack.Count == 0)
                    {
                        if (root is not null) return null;
                        node = new FdtNode(name);
                        root = node;
                    }
                    else
                    {
                        node = new FdtNode(name);
                        stack.Peek().Children.Add(node);
                    }
                    stack.Push(node);
                    break;
                }

                case TokenEndNode:
                {
                    if (stack.Count == 0) return null;
                    stack.Pop();
                    break;
                }

                case TokenProp:
                {
                    if (stack.Count == 0 || pos > end - 8 || ++propCount > MaxProperties) return null;
                    var propLen = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(pos, 4));
                    var nameOff = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(pos + 4, 4));
                    pos += 8;

                    if (propLen > (uint)(end - pos)) return null;
                    if (nameOff >= (uint)sizeStrings) return null;

                    var nameStart = offStrings + (int)nameOff;
                    var nameNul = IndexOfZero(data, nameStart, stringsEnd);
                    if (nameNul < 0) return null;
                    var propNameLen = nameNul - nameStart;
                    if (propNameLen > MaxPropertyNameBytes || totalNameBytes + propNameLen > MaxTotalNameBytes) return null;
                    totalNameBytes += propNameLen;
                    var propName = Encoding.UTF8.GetString(data.Slice(nameStart, propNameLen));

                    var propBytes = data.Slice(pos, (int)propLen).ToArray();
                    pos = Align4(pos + (int)propLen);
                    if (pos > end) return null;

                    stack.Peek().Properties[propName] = propBytes;
                    break;
                }

                case TokenNop:
                    break;

                case TokenEnd:
                    return stack.Count == 0 ? root : null;

                default:
                    return null;
            }
        }

        return null;
    }

    static int IndexOfZero(ReadOnlySpan<byte> data, int start, int end)
    {
        if (start < 0 || start >= end || end > data.Length) return -1;
        var relative = data.Slice(start, end - start).IndexOf((byte)0);
        return relative < 0 ? -1 : start + relative;
    }

    static int Align4(int value) => (value + 3) & ~3;

    static void CollectNodes(FdtNode node, List<FdtNode> allNodes, Dictionary<uint, FdtNode> phandles)
    {
        allNodes.Add(node);
        if (ReadUInt32(node, "phandle") is { } phandle && phandle != 0) phandles[phandle] = node;
        if (ReadUInt32(node, "linux,phandle") is { } linuxPhandle && linuxPhandle != 0) phandles.TryAdd(linuxPhandle, node);
        foreach (var child in node.Children) CollectNodes(child, allNodes, phandles);
    }

    static FdtNode? FindNodeByPath(FdtNode root, string path)
    {
        if (string.IsNullOrEmpty(path) || path[0] != '/') return null;
        if (path.Length == 1) return root;
        var current = root;
        foreach (var segment in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            var next = current.Children.Find(c => string.Equals(c.Name, segment, StringComparison.Ordinal));
            if (next is null) return null;
            current = next;
        }
        return current;
    }

    static Dictionary<uint, int> BuildGpioBankMap(FdtNode root, List<FdtNode> allNodes)
    {
        var map = new Dictionary<uint, int>();

        // 1. Resolve via /aliases (gpio0..gpio7 -> node path).
        var aliases = root.Children.Find(c => string.Equals(c.Name, "aliases", StringComparison.Ordinal));
        if (aliases is not null)
        {
            foreach (var (key, raw) in aliases.Properties)
            {
                if (!key.StartsWith("gpio", StringComparison.Ordinal) || key.Length <= 4) continue;
                if (!int.TryParse(key.AsSpan(4), NumberStyles.Integer, CultureInfo.InvariantCulture, out var bankIndex)) continue;
                var targetPath = DecodeFirstString(raw);
                if (targetPath is not null && FindNodeByPath(root, targetPath) is { } bankNode)
                {
                    AddBankPhandle(bankNode, bankIndex, map);
                }
            }
        }

        // 2. Resolve via node name (gpio0@..., gpio3@...) or known RK3326/PX30 register addresses.
        foreach (var node in allNodes)
        {
            if (TryParseGpioBankIndex(node.Name, out var bankIndex))
            {
                AddBankPhandle(node, bankIndex, map);
            }
        }

        // 3. Fallback: remaining rockchip,gpio-bank controllers in tree order.
        var fallbackBank = 0;
        foreach (var node in allNodes)
        {
            if (!node.Properties.ContainsKey("gpio-controller")) continue;
            var compat = ReadString(node, "compatible");
            if (compat is null || !compat.Contains("gpio", StringComparison.OrdinalIgnoreCase)) continue;
            var ph = ReadPhandle(node);
            if (ph is null || map.ContainsKey(ph.Value)) continue;
            while (map.ContainsValue(fallbackBank)) fallbackBank++;
            map[ph.Value] = fallbackBank++;
        }

        return map;
    }

    static void AddBankPhandle(FdtNode node, int bankIndex, Dictionary<uint, int> map)
    {
        if (ReadUInt32(node, "phandle") is { } ph && ph != 0) map[ph] = bankIndex;
        if (ReadUInt32(node, "linux,phandle") is { } lph && lph != 0) map.TryAdd(lph, bankIndex);
    }

    static bool TryParseGpioBankIndex(string nodeName, out int bankIndex)
    {
        bankIndex = -1;
        var at = nodeName.IndexOf('@');
        var prefix = at >= 0 ? nodeName[..at] : nodeName;
        if (prefix.StartsWith("gpio", StringComparison.OrdinalIgnoreCase) && prefix.Length > 4
            && int.TryParse(prefix.AsSpan(4), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            && parsed is >= 0 and <= 15)
        {
            bankIndex = parsed;
            return true;
        }
        if (at >= 0 && prefix.Equals("gpio", StringComparison.OrdinalIgnoreCase))
        {
            var addr = nodeName[(at + 1)..];
            if (addr.Equals("ff040000", StringComparison.OrdinalIgnoreCase)) { bankIndex = 0; return true; }
            if (addr.Equals("ff250000", StringComparison.OrdinalIgnoreCase)) { bankIndex = 1; return true; }
            if (addr.Equals("ff260000", StringComparison.OrdinalIgnoreCase)) { bankIndex = 2; return true; }
            if (addr.Equals("ff270000", StringComparison.OrdinalIgnoreCase)) { bankIndex = 3; return true; }
        }
        return false;
    }

    static bool IsDisabled(FdtNode node)
    {
        var status = ReadString(node, "status");
        return status is not null && !status.Equals("okay", StringComparison.OrdinalIgnoreCase) && !status.Equals("ok", StringComparison.OrdinalIgnoreCase);
    }

    static FdtNode? FindPanelNode(List<FdtNode> allNodes)
    {
        FdtNode? best = null;
        var bestScore = -1;
        foreach (var node in allNodes)
        {
            if (IsDisabled(node)) continue;
            var score = 0;
            if (node.Name.Equals("panel@0", StringComparison.OrdinalIgnoreCase)) score += 100;
            else if (node.Name.StartsWith("panel@", StringComparison.OrdinalIgnoreCase) || node.Name.Equals("panel", StringComparison.OrdinalIgnoreCase)) score += 60;
            if (node.Properties.ContainsKey("panel-init-sequence")) score += 50;
            if (node.Properties.ContainsKey("panel_description")) score += 50;
            if (node.Properties.ContainsKey("reset-gpios") || node.Properties.ContainsKey("reset-gpio")) score += 20;
            var compat = ReadString(node, "compatible");
            if (compat is not null && (compat.Contains("panel", StringComparison.OrdinalIgnoreCase) || compat.Contains("generic-dsi", StringComparison.OrdinalIgnoreCase)))
            {
                score += 25;
            }
            if (score > 20 && score > bestScore)
            {
                bestScore = score;
                best = node;
            }
        }
        return best;
    }

    static FdtRegulatorRef? ResolvePanelSupply(FdtNode panelNode, Dictionary<uint, FdtNode> phandles, Dictionary<uint, int> gpioBanks)
    {
        foreach (var prop in SupplyPropertyNames)
        {
            if (ReadUInt32(panelNode, prop) is not { } phandle || phandle == 0) continue;
            if (!phandles.TryGetValue(phandle, out var regNode)) continue;
            var regName = ReadString(regNode, "regulator-name");
            var gpio = ReadGpio(regNode, "gpio", gpioBanks) ?? ReadGpio(regNode, "gpios", gpioBanks);
            if (gpio is not null)
            {
                if (HasCompatible(regNode, "regulator-fixed"))
                {
                    // Per DT regulator-fixed binding, enable-active-high controls polarity and defaults to active-low;
                    // the 3rd GPIO specifier cell does not override it.
                    gpio = gpio with { ActiveLow = !regNode.Properties.ContainsKey("enable-active-high") };
                }
                else if (regNode.Properties.ContainsKey("enable-active-high"))
                {
                    gpio = gpio with { ActiveLow = false };
                }
            }
            var minUv = ReadUInt32(regNode, "regulator-min-microvolt");
            var maxUv = ReadUInt32(regNode, "regulator-max-microvolt");
            return new FdtRegulatorRef(
                prop,
                regNode.Name,
                regName,
                gpio,
                minUv is { } min ? (int)(min / 1000) : null,
                maxUv is { } max ? (int)(max / 1000) : null);
        }
        return null;
    }

    static bool HasCompatible(FdtNode node, string value)
    {
        foreach (var compat in ReadStringList(node, "compatible"))
        {
            if (compat.Equals(value, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    static FdtPanelSequence? ExtractPanelSequence(FdtNode panelNode)
    {
        // Stock Rockchip binary format: repeated [cmd_type(1), delay_ms(1), payload_len(1), payload(payload_len)].
        if (panelNode.Properties.TryGetValue("panel-init-sequence", out var raw) && raw.Length >= 3)
        {
            var pos = 0;
            var count = 0;
            string? firstHex = null;
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var validStructure = true;

            while (pos < raw.Length)
            {
                if (pos + 3 > raw.Length)
                {
                    validStructure = false;
                    break;
                }
                var payloadLen = raw[pos + 2];
                pos += 3;
                if (pos + payloadLen > raw.Length)
                {
                    validStructure = false;
                    break;
                }
                var payload = raw.AsSpan(pos, payloadLen);
                pos += payloadLen;
                count++;
                if (firstHex is null && payloadLen > 0)
                {
                    var shown = Math.Min((int)payloadLen, MaxFirstCommandHexBytes);
                    firstHex = Convert.ToHexStringLower(payload[..shown]);
                }
                ReadOnlySpan<byte> lenByte = [payloadLen];
                hash.AppendData(lenByte);
                hash.AppendData(payload);
            }

            if (validStructure && count > 0)
            {
                return new FdtPanelSequence(raw.Length, count, firstHex, Convert.ToHexStringLower(hash.GetHashAndReset()));
            }
            var fallbackHash = Convert.ToHexStringLower(SHA256.HashData(raw));
            var rawShown = Math.Min(raw.Length, MaxFirstCommandHexBytes);
            return new FdtPanelSequence(raw.Length, count, Convert.ToHexStringLower(raw.AsSpan(0, rawShown)), fallbackHash);
        }

        // ROCKNIX / Gizlet generic-dsi text format: panel_description string list with "I seq=<hex>".
        var descriptions = ReadStringList(panelNode, "panel_description");
        if (descriptions.Count > 0)
        {
            var count = 0;
            var totalBytes = 0;
            string? firstHex = null;
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            foreach (var entry in descriptions)
            {
                if (!entry.StartsWith("I ", StringComparison.Ordinal)) continue;
                var seq = ExtractTokenValue(entry, "seq=");
                if (string.IsNullOrEmpty(seq)) continue;
                if (entry.Contains("read=", StringComparison.Ordinal)) continue;
                if (!TryParseHexBytes(seq, out var payload) || payload.Length == 0 || payload.Length > 255) continue;
                count++;
                totalBytes += payload.Length;
                if (firstHex is null)
                {
                    var shown = Math.Min(payload.Length, MaxFirstCommandHexBytes);
                    firstHex = Convert.ToHexStringLower(payload.AsSpan(0, shown));
                }
                ReadOnlySpan<byte> lenByte = [(byte)payload.Length];
                hash.AppendData(lenByte);
                hash.AppendData(payload);
            }
            if (count > 0)
            {
                return new FdtPanelSequence(totalBytes, count, firstHex, Convert.ToHexStringLower(hash.GetHashAndReset()));
            }
        }

        return null;
    }

    static FdtDisplayTiming? ExtractDisplayTiming(FdtNode panelNode, Dictionary<uint, FdtNode> phandles)
    {
        var timingsContainer = panelNode.Children.FirstOrDefault(c => c.Name.Equals("display-timings", StringComparison.OrdinalIgnoreCase));
        if (timingsContainer is not null)
        {
            FdtNode? timingNode = null;
            if (ReadUInt32(timingsContainer, "native-mode") is { } nativePhandle && phandles.TryGetValue(nativePhandle, out var nativeNode))
            {
                timingNode = nativeNode;
            }
            timingNode ??= timingsContainer.Children.FirstOrDefault(c => c.Properties.ContainsKey("hactive") && c.Properties.ContainsKey("vactive"));
            if (timingNode is not null
                && ReadUInt32(timingNode, "hactive") is { } hActive
                && ReadUInt32(timingNode, "vactive") is { } vActive)
            {
                var rawClock = ReadUInt32(timingNode, "clock-frequency") ?? 0;
                var clockKhz = rawClock >= 1_000_000 ? (int)(rawClock / 1000) : (int)rawClock;
                return new FdtDisplayTiming(
                    (int)hActive,
                    (int)vActive,
                    clockKhz,
                    (int)(ReadUInt32(timingNode, "hfront-porch") ?? 0),
                    (int)(ReadUInt32(timingNode, "hsync-len") ?? 0),
                    (int)(ReadUInt32(timingNode, "hback-porch") ?? 0),
                    (int)(ReadUInt32(timingNode, "vfront-porch") ?? 0),
                    (int)(ReadUInt32(timingNode, "vsync-len") ?? 0),
                    (int)(ReadUInt32(timingNode, "vback-porch") ?? 0));
            }
        }

        // Fallback: ROCKNIX / Gizlet panel_description "M clock=30000 horizontal=640,150,40,135 vertical=480,20,6,12 default=1".
        var descriptions = ReadStringList(panelNode, "panel_description");
        string? bestMode = null;
        foreach (var entry in descriptions)
        {
            if (!entry.StartsWith("M ", StringComparison.Ordinal)) continue;
            if (bestMode is null || entry.Contains("default=1", StringComparison.Ordinal))
            {
                bestMode = entry;
                if (entry.Contains("default=1", StringComparison.Ordinal)) break;
            }
        }
        if (bestMode is not null)
        {
            var clockStr = ExtractTokenValue(bestMode, "clock=");
            var horizStr = ExtractTokenValue(bestMode, "horizontal=");
            var vertStr = ExtractTokenValue(bestMode, "vertical=");
            if (clockStr is not null && horizStr is not null && vertStr is not null
                && int.TryParse(clockStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out var clockKhz)
                && TryParseCsvInts(horizStr, out var h) && h.Length == 4
                && TryParseCsvInts(vertStr, out var v) && v.Length == 4)
            {
                return new FdtDisplayTiming(h[0], v[0], clockKhz, h[1], h[2], h[3], v[1], v[2], v[3]);
            }
        }

        return null;
    }

    static FdtNode? FindPmicNode(List<FdtNode> allNodes)
    {
        foreach (var node in allNodes)
        {
            if (IsDisabled(node)) continue;
            if (node.Name.Equals("pmic@20", StringComparison.OrdinalIgnoreCase)) return node;
            var compat = ReadString(node, "compatible");
            if (compat is not null && (compat.Contains("rk817", StringComparison.OrdinalIgnoreCase) || compat.Contains("rk809", StringComparison.OrdinalIgnoreCase)))
            {
                return node;
            }
        }
        return null;
    }

    static FdtVoltageRange? FindRegulatorVoltage(FdtNode pmicNode, string regulatorNodeName)
    {
        var stack = new Stack<FdtNode>();
        stack.Push(pmicNode);
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            if (current.Name.Equals(regulatorNodeName, StringComparison.OrdinalIgnoreCase))
            {
                var range = ReadVoltageRange(current);
                if (range is not null) return range;
            }
            foreach (var child in current.Children) stack.Push(child);
        }
        return null;
    }

    static FdtVoltageRange? FindRegulatorVoltageInList(List<FdtNode> allNodes, string regulatorNodeName)
    {
        foreach (var node in allNodes)
        {
            if (node.Name.Equals(regulatorNodeName, StringComparison.OrdinalIgnoreCase))
            {
                var range = ReadVoltageRange(node);
                if (range is not null) return range;
            }
        }
        return null;
    }

    static FdtVoltageRange? ReadVoltageRange(FdtNode node)
    {
        var regName = ReadString(node, "regulator-name");
        var minUv = ReadUInt32(node, "regulator-min-microvolt");
        var maxUv = ReadUInt32(node, "regulator-max-microvolt");
        if (minUv is null && maxUv is null && string.IsNullOrWhiteSpace(regName)) return null;
        return new FdtVoltageRange(
            minUv is { } min ? (int)(min / 1000) : null,
            maxUv is { } max ? (int)(max / 1000) : null,
            regName);
    }

    static List<FdtRegulatorRef> ExtractWifiVbusRegulators(List<FdtNode> allNodes, Dictionary<uint, int> gpioBanks)
    {
        var result = new List<FdtRegulatorRef>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var node in allNodes)
        {
            if (IsDisabled(node) || !HasCompatible(node, "regulator-fixed")) continue;
            var regName = ReadString(node, "regulator-name");
            var haystack = $"{node.Name} {regName}";
            var matches = haystack.Contains("wifi", StringComparison.OrdinalIgnoreCase)
                || haystack.Contains("vcc_host", StringComparison.OrdinalIgnoreCase)
                || haystack.Contains("vbus", StringComparison.OrdinalIgnoreCase)
                || haystack.Contains("otg_switch", StringComparison.OrdinalIgnoreCase)
                || haystack.Contains("otg-switch", StringComparison.OrdinalIgnoreCase);
            if (!matches) continue;

            var gpio = ReadFixedRegulatorGpio(node, gpioBanks);
            var minUv = ReadUInt32(node, "regulator-min-microvolt");
            var maxUv = ReadUInt32(node, "regulator-max-microvolt");
            var item = new FdtRegulatorRef(
                "regulator-fixed",
                node.Name,
                regName,
                gpio,
                minUv is { } min ? (int)(min / 1000) : null,
                maxUv is { } max ? (int)(max / 1000) : null);
            if (seen.Add(item.Format()))
            {
                result.Add(item);
            }
        }
        return result;
    }

    static FdtGpio? ReadFixedRegulatorGpio(FdtNode regNode, Dictionary<uint, int> gpioBanks)
    {
        if (!regNode.Properties.TryGetValue("gpio", out var bytes)
            && !regNode.Properties.TryGetValue("gpios", out bytes))
        {
            return null;
        }
        if (bytes.Length < 8) return null;
        var phandle = BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(0, 4));
        var pin = BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(4, 4));
        int? bank = gpioBanks.TryGetValue(phandle, out var resolved) ? resolved : null;
        // Per DT regulator-fixed binding, enable-active-high controls polarity and defaults to active-low.
        var activeLow = !regNode.Properties.ContainsKey("enable-active-high");
        return new FdtGpio(bank, (int)pin, activeLow, phandle);
    }

    static List<FdtUsbControllerInfo> ExtractUsbControllers(List<FdtNode> allNodes, Dictionary<uint, FdtNode> phandles)
    {
        (string Addr, string Label)[] targets =
        [
            ("@ff300000", "usb20_otg"),
            ("@ff340000", "usb_ehci"),
            ("@ff350000", "usb_ohci"),
        ];
        var result = new List<FdtUsbControllerInfo>();
        foreach (var (addr, label) in targets)
        {
            var node = allNodes.FirstOrDefault(n => n.Name.EndsWith(addr, StringComparison.OrdinalIgnoreCase));
            if (node is null) continue;
            var status = ReadString(node, "status") ?? "okay";
            var drMode = ReadString(node, "dr_mode");
            string? vbusSupply = null;
            if (ReadUInt32(node, "vbus-supply") is { } vbusPh && phandles.TryGetValue(vbusPh, out var regNode))
            {
                vbusSupply = ReadString(regNode, "regulator-name") ?? regNode.Name;
            }
            else if (ReadUInt32(node, "phys") is { } phyPh && phandles.TryGetValue(phyPh, out var phyNode)
                && ReadUInt32(phyNode, "vbus-supply") is { } phyVbusPh && phandles.TryGetValue(phyVbusPh, out var phyReg))
            {
                vbusSupply = ReadString(phyReg, "regulator-name") ?? phyReg.Name;
            }
            result.Add(new FdtUsbControllerInfo(label, node.Name, status, drMode, vbusSupply));
        }
        return result;
    }

    static FdtNode? FindJoypadNode(List<FdtNode> allNodes)
    {
        foreach (var node in allNodes)
        {
            if (IsDisabled(node)) continue;
            if (node.Name.Contains("joypad", StringComparison.OrdinalIgnoreCase)
                || node.Properties.ContainsKey("amux-en-gpios")
                || node.Properties.ContainsKey("amux-channel-mapping"))
            {
                return node;
            }
        }
        return null;
    }

    static (FdtGpio? SpeakerCtlGpio, bool HasExternalAmplifier, string? AudioAmplifier) ExtractSpeakerAmp(List<FdtNode> allNodes, Dictionary<uint, int> gpioBanks)
    {
        FdtGpio? spkGpio = null;
        var hasExtAmp = false;
        string? audioAmp = null;

        foreach (var node in allNodes)
        {
            if (IsDisabled(node)) continue;

            if (spkGpio is null)
            {
                foreach (var prop in SpeakerGpioNames)
                {
                    if (ReadGpio(node, prop, gpioBanks) is { } gpio)
                    {
                        spkGpio = gpio;
                        hasExtAmp = true;
                        break;
                    }
                }
            }

            if (node.Properties.TryGetValue("use-ext-amplifier", out var extProp))
            {
                if (extProp.Length == 0 || (extProp.Length >= 4 && BinaryPrimitives.ReadUInt32BigEndian(extProp) != 0))
                {
                    hasExtAmp = true;
                }
            }

            var compat = ReadString(node, "compatible");
            if (node.Name.Contains("audio-amplifier", StringComparison.OrdinalIgnoreCase)
                || node.Name.Contains("sound-amplified", StringComparison.OrdinalIgnoreCase)
                || (compat is not null && compat.Contains("audio-amplifier", StringComparison.OrdinalIgnoreCase)))
            {
                hasExtAmp = true;
                audioAmp ??= compat ?? node.Name;
                spkGpio ??= ReadGpio(node, "enable-gpios", gpioBanks) ?? ReadGpio(node, "enable-gpio", gpioBanks);
            }

            if (node.Properties.ContainsKey("audio-amplifier"))
            {
                hasExtAmp = true;
                audioAmp ??= ReadString(node, "audio-amplifier") ?? node.Name;
            }
        }

        return (spkGpio, hasExtAmp, audioAmp);
    }

    static FdtGpio? ReadGpio(FdtNode node, string propertyName, Dictionary<uint, int> gpioBanks)
    {
        if (!node.Properties.TryGetValue(propertyName, out var bytes) || bytes.Length < 12) return null;
        var phandle = BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(0, 4));
        var pin = BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(4, 4));
        var flags = BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(8, 4));
        int? bank = gpioBanks.TryGetValue(phandle, out var resolved) ? resolved : null;
        return new FdtGpio(bank, (int)pin, ActiveLow: (flags & 1) != 0, phandle);
    }

    static uint? ReadPhandle(FdtNode node) => ReadUInt32(node, "phandle") ?? ReadUInt32(node, "linux,phandle");

    static uint? ReadUInt32(FdtNode node, string propertyName)
    {
        if (!node.Properties.TryGetValue(propertyName, out var bytes) || bytes.Length < 4) return null;
        return BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(0, 4));
    }

    static List<uint> ReadUInt32Array(FdtNode node, string propertyName)
    {
        if (!node.Properties.TryGetValue(propertyName, out var bytes) || bytes.Length < 4 || (bytes.Length % 4) != 0)
        {
            return [];
        }
        var count = bytes.Length / 4;
        var list = new List<uint>(count);
        for (var i = 0; i < count; i++)
        {
            list.Add(BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(i * 4, 4)));
        }
        return list;
    }

    static string? ReadString(FdtNode node, string propertyName)
    {
        if (!node.Properties.TryGetValue(propertyName, out var bytes)) return null;
        return DecodeFirstString(bytes);
    }

    static string? DecodeFirstString(byte[] bytes)
    {
        if (bytes.Length == 0) return null;
        var nul = Array.IndexOf(bytes, (byte)0);
        var len = nul >= 0 ? nul : bytes.Length;
        if (len == 0) return null;
        return Encoding.UTF8.GetString(bytes, 0, len);
    }

    static List<string> ReadStringList(FdtNode node, string propertyName)
    {
        if (!node.Properties.TryGetValue(propertyName, out var bytes) || bytes.Length == 0) return [];
        var list = new List<string>();
        var start = 0;
        while (start < bytes.Length)
        {
            var nul = Array.IndexOf(bytes, (byte)0, start);
            var end = nul >= 0 ? nul : bytes.Length;
            if (end > start) list.Add(Encoding.UTF8.GetString(bytes, start, end - start));
            start = end + 1;
        }
        return list;
    }

    static string? ExtractTokenValue(string line, string prefix)
    {
        foreach (var token in line.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (token.StartsWith(prefix, StringComparison.Ordinal) && token.Length > prefix.Length)
            {
                return token[prefix.Length..];
            }
        }
        return null;
    }

    static bool TryParseHexBytes(string hex, out byte[] bytes)
    {
        bytes = [];
        if (hex.Length == 0 || (hex.Length & 1) != 0) return false;
        try
        {
            bytes = Convert.FromHexString(hex);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    static bool TryParseCsvInts(string csv, out int[] values)
    {
        var parts = csv.Split(',');
        values = new int[parts.Length];
        for (var i = 0; i < parts.Length; i++)
        {
            if (!int.TryParse(parts[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out values[i]))
            {
                values = [];
                return false;
            }
        }
        return true;
    }
}
