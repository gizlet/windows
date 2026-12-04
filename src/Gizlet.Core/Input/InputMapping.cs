using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Gizlet.Core.Input;

/// <summary>
/// A profile's keyboard and controller mapping for the apps it opens, version 1 of the desktop input guide in
/// gizlet/skill (<c>skills/gizlet-dev/references/desktop-input.md</c>). The Launcher keeps it as the profile's
/// <c>input.json</c> and passes that path to apps in <c>GIZLET_INPUT_CONFIG</c>.
/// </summary>
public sealed class InputMapping : IEquatable<InputMapping>
{
    /// <summary>What keys can drive: the Gizlet buttons, then the stick directions.</summary>
    public static IReadOnlyList<string> Targets { get; } =
    [
        "up", "down", "left", "right", "a", "b", "x", "y", "l1", "r1", "l2", "r2", "select", "start", "l3", "r3",
        "left_stick_up", "left_stick_down", "left_stick_left", "left_stick_right",
        "right_stick_up", "right_stick_down", "right_stick_left", "right_stick_right",
    ];

    /// <summary>The Gizlet buttons are the first targets; controllers map only these.</summary>
    public const int ButtonCount = 16;
    const int L2 = 10;
    public const double MaximumDeadzone = 0.9;

    /// <summary>Physical keys by their W3C <c>KeyboardEvent.code</c> name.</summary>
    public static IReadOnlyList<string> Keys { get; } =
    [
        "KeyA", "KeyB", "KeyC", "KeyD", "KeyE", "KeyF", "KeyG", "KeyH", "KeyI", "KeyJ", "KeyK", "KeyL", "KeyM",
        "KeyN", "KeyO", "KeyP", "KeyQ", "KeyR", "KeyS", "KeyT", "KeyU", "KeyV", "KeyW", "KeyX", "KeyY", "KeyZ",
        "Digit0", "Digit1", "Digit2", "Digit3", "Digit4", "Digit5", "Digit6", "Digit7", "Digit8", "Digit9",
        "ArrowUp", "ArrowDown", "ArrowLeft", "ArrowRight", "Enter", "Space", "Escape", "Backspace", "Tab",
        "Minus", "Equal", "BracketLeft", "BracketRight", "Backslash", "Semicolon", "Quote", "Backquote", "Comma", "Period", "Slash",
        "ShiftLeft", "ShiftRight", "ControlLeft", "ControlRight", "AltLeft", "AltRight", "MetaLeft", "MetaRight",
        "F1", "F2", "F3", "F4", "F5", "F6", "F7", "F8", "F9", "F10", "F11", "F12",
    ];

    /// <summary>
    /// Keys no Gizlet button may use: the system's and the browser's own (gizlet/device-input's
    /// <c>spec/reserved.json</c>). A file that lists them has them dropped, and they cannot be bound.
    /// </summary>
    public static IReadOnlySet<string> Reserved { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "Escape", "Tab", "F1", "F2", "F3", "F4", "F5", "F6", "F7", "F8", "F9", "F10", "F11", "F12",
        "ShiftLeft", "ShiftRight", "ControlLeft", "ControlRight", "AltLeft", "AltRight", "MetaLeft", "MetaRight",
    };

    /// <summary>Controller buttons by position, in SDL 3's <c>SDL_GamepadButton</c> order, then the triggers.</summary>
    public static IReadOnlyList<string> Positions { get; } =
    [
        "south", "east", "west", "north", "back", "guide", "start", "left_stick", "right_stick",
        "left_shoulder", "right_shoulder", "dpad_up", "dpad_down", "dpad_left", "dpad_right",
        "left_trigger", "right_trigger",
    ];

    static readonly string[][] DefaultKeyboard =
    [
        ["ArrowUp", "KeyW"], ["ArrowDown", "KeyS"], ["ArrowLeft", "KeyA"], ["ArrowRight", "KeyD"],
        ["Space", "Enter", "KeyK"], ["Backspace", "KeyJ"], ["KeyI"], ["KeyU"],
        ["KeyQ"], ["KeyE"], ["KeyZ"], ["KeyC"], ["KeyO"], ["KeyP"], [], [],
        [], [], [], [], ["KeyR"], ["KeyF"], [], [],
    ];

    static readonly string[][] DefaultGamepad =
    [
        ["dpad_up"], ["dpad_down"], ["dpad_left"], ["dpad_right"],
        ["east"], ["south"], ["north"], ["west"],
        ["left_shoulder"], ["right_shoulder"], ["left_trigger"], ["right_trigger"],
        ["back"], ["start"], ["left_stick"], ["right_stick"],
    ];

    readonly List<string>[] keyboard;
    readonly List<string>[] gamepad;
    readonly double[] deadzones;

    InputMapping(IEnumerable<IEnumerable<string>> keyboard, IEnumerable<IEnumerable<string>> gamepad, double left, double right)
    {
        this.keyboard = keyboard.Select(keys => keys.ToList()).ToArray();
        this.gamepad = gamepad.Select(positions => positions.ToList()).ToArray();
        deadzones = [left, right];
    }

    /// <summary>A new copy of the default mapping.</summary>
    public static InputMapping Defaults() => new(DefaultKeyboard, DefaultGamepad, 0.2, 0.18);

    public InputMapping Clone() => new(keyboard, gamepad, deadzones[0], deadzones[1]);

    /// <summary>Back to the defaults.</summary>
    public void Reset()
    {
        var defaults = Defaults();
        defaults.keyboard.CopyTo(keyboard, 0);
        defaults.gamepad.CopyTo(gamepad, 0);
        defaults.deadzones.CopyTo(deadzones, 0);
    }

    /// <summary>The keys for one of <see cref="Targets"/>.</summary>
    public IReadOnlyList<string> KeysFor(int target) => keyboard[target];

    /// <summary>The controller positions for one of the Gizlet buttons.</summary>
    public IReadOnlyList<string> PositionsFor(int button) => gamepad[button];

    /// <summary>The left (0) or right (1) stick's dead zone, 0 to 0.9.</summary>
    public double Deadzone(int side) => deadzones[side];

    public void SetDeadzone(int side, double value) => deadzones[side] = ClampDeadzone(value);

    public static double ClampDeadzone(double value) => double.IsNaN(value) ? 0 : Math.Clamp(value, 0, MaximumDeadzone);

    /// <summary>
    /// A configuration file's mapping: the defaults with each target it lists replaced. Reserved keys are dropped;
    /// a target whose listed keys were all reserved keeps its defaults. <c>null</c> when the file is not a version
    /// 1 configuration.
    /// </summary>
    public static InputMapping? Parse(string text)
    {
        try
        {
            using var document = JsonDocument.Parse(text);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("version", out var version)
                || version.ValueKind != JsonValueKind.Number
                || !version.TryGetInt32(out var number)
                || number != 1)
            {
                return null;
            }
            var mapping = Defaults();
            if (root.TryGetProperty("keyboard", out var keys) && keys.ValueKind == JsonValueKind.Object)
            {
                for (var target = 0; target < Targets.Count; target++)
                {
                    if (!keys.TryGetProperty(Targets[target], out var list) || list.ValueKind != JsonValueKind.Array) continue;
                    var listed = Known(list, Keys);
                    var allowed = listed.Where(key => !Reserved.Contains(key)).ToList();
                    if (allowed.Count == 0 && listed.Count > 0) continue;
                    mapping.keyboard[target] = allowed;
                }
            }
            if (root.TryGetProperty("gamepad", out var buttons) && buttons.ValueKind == JsonValueKind.Object)
            {
                for (var target = 0; target < ButtonCount; target++)
                {
                    if (buttons.TryGetProperty(Targets[target], out var list) && list.ValueKind == JsonValueKind.Array) mapping.gamepad[target] = Known(list, Positions);
                }
            }
            if (root.TryGetProperty("sticks", out var sticks) && sticks.ValueKind == JsonValueKind.Object)
            {
                string[] sides = ["left", "right"];
                for (var side = 0; side < 2; side++)
                {
                    if (sticks.TryGetProperty(sides[side], out var stick) && stick.ValueKind == JsonValueKind.Object
                        && stick.TryGetProperty("deadzone", out var deadzone) && deadzone.ValueKind == JsonValueKind.Number)
                    {
                        mapping.deadzones[side] = ClampDeadzone(deadzone.GetDouble());
                    }
                }
            }
            return mapping;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    static List<string> Known(JsonElement list, IReadOnlyList<string> table)
    {
        var known = new List<string>();
        foreach (var item in list.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String && item.GetString() is { } name && table.Contains(name) && !known.Contains(name)) known.Add(name);
        }
        return known;
    }

    /// <summary>The file the Launcher writes: every target and both dead zones, in a fixed order.</summary>
    public string Render()
    {
        static string Section(List<string>[] lists) => string.Join(",\n", lists.Select((names, target) =>
            $"    \"{Targets[target]}\": [{string.Join(", ", names.Select(name => $"\"{name}\""))}]"));
        static string Number(double value) => Math.Round(value, 3).ToString(CultureInfo.InvariantCulture);
        var text = new StringBuilder();
        text.Append("{\n  \"version\": 1,\n  \"keyboard\": {\n").Append(Section(keyboard)).Append("\n  },\n");
        text.Append("  \"gamepad\": {\n").Append(Section(gamepad)).Append("\n  },\n");
        text.Append("  \"sticks\": {\n");
        text.Append("    \"left\": { \"deadzone\": ").Append(Number(deadzones[0])).Append(" },\n");
        text.Append("    \"right\": { \"deadzone\": ").Append(Number(deadzones[1])).Append(" }\n");
        text.Append("  }\n}\n");
        return text.ToString();
    }

    /// <summary>
    /// Makes <paramref name="key"/> act as <paramref name="target"/> alone: one key drives one target. False, and
    /// nothing changes, for a reserved key.
    /// </summary>
    public bool BindKey(string key, int target)
    {
        if (Reserved.Contains(key)) return false;
        foreach (var keys in keyboard) keys.Remove(key);
        keyboard[target].Add(key);
        return true;
    }

    /// <summary>Makes the controller button at <paramref name="position"/> act as the Gizlet button <paramref name="target"/> alone.</summary>
    public void BindPosition(string position, int target)
    {
        foreach (var positions in gamepad) positions.Remove(position);
        gamepad[target].Add(position);
    }

    public void UnbindKey(string key, int target) => keyboard[target].Remove(key);

    public void UnbindPosition(string position, int target) => gamepad[target].Remove(position);

    /// <summary>The Gizlet controls for the keys held and the controllers connected.</summary>
    public InputState Resolve(IReadOnlySet<string> keysHeld, IReadOnlyList<InputPad> pads)
    {
        ArgumentNullException.ThrowIfNull(keysHeld);
        ArgumentNullException.ThrowIfNull(pads);
        var buttons = new HashSet<string>(StringComparer.Ordinal);
        var axes = new double[6];
        foreach (var pad in pads)
        {
            buttons.UnionWith(pad.Buttons);
            for (var axis = 0; axis < Math.Min(6, pad.Axes.Count); axis++)
            {
                if (Math.Abs(pad.Axes[axis]) > Math.Abs(axes[axis])) axes[axis] = pad.Axes[axis];
            }
        }
        double Value(string position) => position switch
        {
            "left_trigger" => axes[4],
            "right_trigger" => axes[5],
            _ => buttons.Contains(position) ? 1 : 0,
        };
        bool KeyHeld(int target) => keyboard[target].Exists(keysHeld.Contains);
        var pressed = new bool[ButtonCount];
        var triggers = new double[2];
        for (var button = 0; button < ButtonCount; button++)
        {
            var value = gamepad[button].Select(Value).Aggregate(KeyHeld(button) ? 1.0 : 0.0, Math.Max);
            pressed[button] = value >= 0.5;
            if (button is L2 or L2 + 1) triggers[button - L2] = value;
        }
        var raw = new StickValue[2];
        var sticks = new StickValue[2];
        for (var side = 0; side < 2; side++)
        {
            double Direction(int offset) => KeyHeld(ButtonCount + 4 * side + offset) ? 1 : 0;
            var keys = new StickValue(Direction(3) - Direction(2), Direction(1) - Direction(0));
            if (keys != default)
            {
                raw[side] = keys;
                sticks[side] = keys;
            }
            else
            {
                raw[side] = new StickValue(axes[2 * side], axes[2 * side + 1]);
                sticks[side] = ApplyDeadzone(raw[side], deadzones[side]);
            }
        }
        return new InputState(pressed, raw, sticks, triggers);
    }

    /// <summary>A stick past a round dead zone: zero inside it, then rising evenly to 1 at full deflection, in the same direction.</summary>
    public static StickValue ApplyDeadzone(StickValue stick, double deadzone)
    {
        var magnitude = Math.Sqrt(stick.X * stick.X + stick.Y * stick.Y);
        if (magnitude <= deadzone || magnitude == 0) return default;
        var scale = Math.Min((magnitude - deadzone) / (1 - deadzone), 1) / magnitude;
        return new StickValue(stick.X * scale, stick.Y * scale);
    }

    /// <summary>The key a Windows set-1 scan code names, by position, with its extended (E0) flag.</summary>
    public static string? KeyForScanCode(uint scanCode, bool extended) =>
        ScanCodes.TryGetValue((scanCode, extended), out var key) ? key : null;

    static readonly Dictionary<(uint, bool), string> ScanCodes = new()
    {
        [(0x1E, false)] = "KeyA", [(0x30, false)] = "KeyB", [(0x2E, false)] = "KeyC", [(0x20, false)] = "KeyD",
        [(0x12, false)] = "KeyE", [(0x21, false)] = "KeyF", [(0x22, false)] = "KeyG", [(0x23, false)] = "KeyH",
        [(0x17, false)] = "KeyI", [(0x24, false)] = "KeyJ", [(0x25, false)] = "KeyK", [(0x26, false)] = "KeyL",
        [(0x32, false)] = "KeyM", [(0x31, false)] = "KeyN", [(0x18, false)] = "KeyO", [(0x19, false)] = "KeyP",
        [(0x10, false)] = "KeyQ", [(0x13, false)] = "KeyR", [(0x1F, false)] = "KeyS", [(0x14, false)] = "KeyT",
        [(0x16, false)] = "KeyU", [(0x2F, false)] = "KeyV", [(0x11, false)] = "KeyW", [(0x2D, false)] = "KeyX",
        [(0x15, false)] = "KeyY", [(0x2C, false)] = "KeyZ",
        [(0x0B, false)] = "Digit0", [(0x02, false)] = "Digit1", [(0x03, false)] = "Digit2", [(0x04, false)] = "Digit3",
        [(0x05, false)] = "Digit4", [(0x06, false)] = "Digit5", [(0x07, false)] = "Digit6", [(0x08, false)] = "Digit7",
        [(0x09, false)] = "Digit8", [(0x0A, false)] = "Digit9",
        [(0x48, true)] = "ArrowUp", [(0x50, true)] = "ArrowDown", [(0x4B, true)] = "ArrowLeft", [(0x4D, true)] = "ArrowRight",
        [(0x1C, false)] = "Enter", [(0x39, false)] = "Space", [(0x01, false)] = "Escape", [(0x0E, false)] = "Backspace", [(0x0F, false)] = "Tab",
        [(0x0C, false)] = "Minus", [(0x0D, false)] = "Equal", [(0x1A, false)] = "BracketLeft", [(0x1B, false)] = "BracketRight",
        [(0x2B, false)] = "Backslash", [(0x27, false)] = "Semicolon", [(0x28, false)] = "Quote", [(0x29, false)] = "Backquote",
        [(0x33, false)] = "Comma", [(0x34, false)] = "Period", [(0x35, false)] = "Slash",
        [(0x2A, false)] = "ShiftLeft", [(0x36, false)] = "ShiftRight", [(0x1D, false)] = "ControlLeft", [(0x1D, true)] = "ControlRight",
        [(0x38, false)] = "AltLeft", [(0x38, true)] = "AltRight", [(0x5B, true)] = "MetaLeft", [(0x5C, true)] = "MetaRight",
        [(0x3B, false)] = "F1", [(0x3C, false)] = "F2", [(0x3D, false)] = "F3", [(0x3E, false)] = "F4", [(0x3F, false)] = "F5",
        [(0x40, false)] = "F6", [(0x41, false)] = "F7", [(0x42, false)] = "F8", [(0x43, false)] = "F9", [(0x44, false)] = "F10",
        [(0x57, false)] = "F11", [(0x58, false)] = "F12",
    };

    internal static IEnumerable<string> ScanCodeKeys => ScanCodes.Values;

    public bool Equals(InputMapping? other) =>
        other is not null
        && keyboard.Zip(other.keyboard).All(pair => pair.First.SequenceEqual(pair.Second, StringComparer.Ordinal))
        && gamepad.Zip(other.gamepad).All(pair => pair.First.SequenceEqual(pair.Second, StringComparer.Ordinal))
        && deadzones.SequenceEqual(other.deadzones);

    public override bool Equals(object? obj) => Equals(obj as InputMapping);

    public override int GetHashCode() => HashCode.Combine(keyboard.Sum(keys => keys.Count), gamepad.Sum(positions => positions.Count), deadzones[0], deadzones[1]);
}

/// <summary>One controller's state as a standard gamepad.</summary>
/// <param name="Buttons">The positions held, the triggers aside.</param>
/// <param name="Axes">Left x and y, right x and y, right and down positive in -1..1; then the left and right triggers in 0..1.</param>
public sealed record InputPad(IReadOnlySet<string> Buttons, IReadOnlyList<double> Axes);

public readonly record struct StickValue(double X, double Y);

/// <summary>What apps read for a frame.</summary>
/// <param name="Buttons">Which Gizlet buttons are down, in <see cref="InputMapping.Targets"/> order.</param>
/// <param name="Raw">The left and right sticks as reported, or the stick keys held, which replace them.</param>
/// <param name="Sticks">The sticks past their dead zones.</param>
/// <param name="Triggers">L2 and R2, 0..1.</param>
public sealed record InputState(IReadOnlyList<bool> Buttons, IReadOnlyList<StickValue> Raw, IReadOnlyList<StickValue> Sticks, IReadOnlyList<double> Triggers);
