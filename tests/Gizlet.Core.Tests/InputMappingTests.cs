using System.Text.Json;
using Gizlet.Core.Input;
using Gizlet.Core.Library;
using Gizlet.Core.Profiles;

namespace Gizlet.Core.Tests;

/// <summary>
/// <c>desktop-input-cases.json</c> and <c>desktop-input-default.json</c> are copies of gizlet/device-input's
/// <c>spec/cases.json</c> and <c>spec/default.json</c>, which every implementation of the mapping runs.
/// </summary>
public class InputMappingTests
{
    static readonly string[] Axes = ["left_x", "left_y", "right_x", "right_y", "left_trigger", "right_trigger"];

    static StickValue Stick(JsonElement expect, string name) =>
        expect.TryGetProperty(name, out var pair) ? new StickValue(pair[0].GetDouble(), pair[1].GetDouble()) : default;

    static void Close(StickValue expected, StickValue actual, string what) =>
        Assert.True(Math.Abs(expected.X - actual.X) < 1e-4 && Math.Abs(expected.Y - actual.Y) < 1e-4, $"{what}: {actual}, expected {expected}");

    [Fact]
    public void NeverBindsReservedKeys()
    {
        var mapping = InputMapping.Defaults();
        var before = mapping.Render();
        foreach (var key in new[] { "Escape", "Tab", "F5", "MetaLeft", "ControlLeft" }) Assert.False(mapping.BindKey(key, 4), key);
        Assert.Equal(before, mapping.Render());
        Assert.True(mapping.BindKey("KeyL", 12));
        Assert.Contains("\"select\": [\"KeyO\", \"KeyL\"]", mapping.Render());
        Assert.DoesNotContain(InputMapping.Reserved, key => InputMapping.Defaults().Render().Contains($"\"{key}\"", StringComparison.Ordinal));
    }

    [Fact]
    public void FollowsTheSharedCases()
    {
        using var document = JsonDocument.Parse(Fixtures.Text("desktop-input-cases.json"));
        var cases = document.RootElement.GetProperty("cases");
        Assert.True(cases.GetArrayLength() > 20);
        foreach (var test in cases.EnumerateArray())
        {
            // The Launchers pass GIZLET_SWAP_AB=0: they never swap A and B themselves.
            if (test.TryGetProperty("swap_ab", out var swap) && swap.ValueKind == JsonValueKind.True) continue;
            var name = test.GetProperty("name").GetString();
            var config = test.GetProperty("config");
            var mapping = config.ValueKind switch
            {
                JsonValueKind.String => InputMapping.Parse(config.GetString()!),
                JsonValueKind.Object => InputMapping.Parse(config.GetRawText()),
                _ => null,
            } ?? InputMapping.Defaults();
            var input = test.GetProperty("input");
            var keys = new HashSet<string>(StringComparer.Ordinal);
            if (input.TryGetProperty("keys", out var keyList)) foreach (var key in keyList.EnumerateArray()) keys.Add(key.GetString()!);
            Assert.True(keys.IsSubsetOf(InputMapping.Keys), name);
            var pads = new List<InputPad>();
            if (input.TryGetProperty("pads", out var padList))
            {
                foreach (var pad in padList.EnumerateArray())
                {
                    var buttons = new HashSet<string>(StringComparer.Ordinal);
                    if (pad.TryGetProperty("buttons", out var held)) foreach (var button in held.EnumerateArray()) buttons.Add(button.GetString()!);
                    var axes = Axes.Select(axis => pad.TryGetProperty("axes", out var values) && values.TryGetProperty(axis, out var value) ? value.GetDouble() : 0).ToArray();
                    pads.Add(new InputPad(buttons, axes));
                }
            }
            var state = mapping.Resolve(keys, pads);
            var expect = test.GetProperty("expect");
            var expected = expect.GetProperty("buttons").EnumerateArray().Select(b => b.GetString()!).Order(StringComparer.Ordinal).ToArray();
            var pressed = InputMapping.Targets.Take(InputMapping.ButtonCount).Where((_, i) => state.Buttons[i]).Order(StringComparer.Ordinal).ToArray();
            Assert.True(expected.SequenceEqual(pressed), $"{name}: buttons {string.Join(",", pressed)}");
            string[] sides = ["left", "right"];
            for (var side = 0; side < 2; side++)
            {
                Close(Stick(expect, $"{sides[side]}_stick"), state.Sticks[side], $"{name}: {sides[side]} stick");
                if (expect.TryGetProperty($"{sides[side]}_raw", out _)) Close(Stick(expect, $"{sides[side]}_raw"), state.Raw[side], $"{name}: {sides[side]} raw");
            }
            string[] triggers = ["l2", "r2"];
            for (var trigger = 0; trigger < 2; trigger++)
            {
                var want = expect.TryGetProperty(triggers[trigger], out var value) ? value.GetDouble() : 0;
                Assert.True(Math.Abs(state.Triggers[trigger] - want) < 1e-4, $"{name}: {triggers[trigger]} {state.Triggers[trigger]}");
            }
        }
    }

    [Fact]
    public void WritesTheSharedDefaultFile()
    {
        var shared = Fixtures.Text("desktop-input-default.json");
        Assert.Equal(InputMapping.Defaults(), InputMapping.Parse(shared));
        Assert.Equal(InputMapping.Defaults(), InputMapping.Parse(InputMapping.Defaults().Render()));
        using var ours = JsonDocument.Parse(InputMapping.Defaults().Render());
        using var theirs = JsonDocument.Parse(shared);
        Assert.True(JsonElement.DeepEquals(ours.RootElement, theirs.RootElement));
    }

    [Theory]
    [InlineData("""{"version": 2}""")]
    [InlineData("""{"version": 1.5}""")]
    [InlineData("""{"version": true}""")]
    [InlineData("""{"version": "1"}""")]
    [InlineData("[]")]
    [InlineData("{")]
    public void RejectsOtherVersions(string text) => Assert.Null(InputMapping.Parse(text));

    [Fact]
    public void MovesAKeyToItsNewTarget()
    {
        var mapping = InputMapping.Defaults();
        var a = InputMapping.Targets.ToList().IndexOf("a");
        var b = InputMapping.Targets.ToList().IndexOf("b");
        mapping.BindKey("KeyK", b);
        Assert.Equal(["Space", "Enter"], mapping.KeysFor(a));
        Assert.Equal(["Backspace", "KeyJ", "KeyK"], mapping.KeysFor(b));
        Assert.True(mapping.Resolve(new HashSet<string> { "KeyK" }, []).Buttons[b]);
        mapping.BindPosition("south", a);
        Assert.Empty(mapping.PositionsFor(b));
        Assert.Equal(["east", "south"], mapping.PositionsFor(a));
        mapping.UnbindKey("KeyK", b);
        Assert.DoesNotContain(true, mapping.Resolve(new HashSet<string> { "KeyK" }, []).Buttons);
        Assert.Equal(mapping, InputMapping.Parse(mapping.Render()));
        Assert.NotEqual(InputMapping.Defaults(), mapping);
    }

    [Fact]
    public void KeepsDeadzonesInRange()
    {
        var mapping = InputMapping.Defaults();
        mapping.SetDeadzone(0, 2);
        mapping.SetDeadzone(1, 0.354);
        var reread = InputMapping.Parse(mapping.Render())!;
        Assert.Equal(0.9, reread.Deadzone(0));
        Assert.Equal(0.354, reread.Deadzone(1));
    }

    [Fact]
    public void NamesWindowsKeysByPosition()
    {
        Assert.Equal("KeyK", InputMapping.KeyForScanCode(0x25, false));
        Assert.Equal("ArrowUp", InputMapping.KeyForScanCode(0x48, true));
        Assert.Null(InputMapping.KeyForScanCode(0x48, false));
        Assert.Equal("ControlRight", InputMapping.KeyForScanCode(0x1D, true));
        Assert.Equal("MetaLeft", InputMapping.KeyForScanCode(0x5B, true));
        Assert.Equal("F12", InputMapping.KeyForScanCode(0x58, false));
        Assert.Equal(InputMapping.Keys.Order(StringComparer.Ordinal), InputMapping.ScanCodeKeys.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void KeepsTheMappingInTheProfileOnlyWhenChanged()
    {
        var root = Directory.CreateTempSubdirectory("gizlet-input-").FullName;
        try
        {
            var store = new ProfileStore(new DataLayout(root));
            var id = store.Current().Id;
            Assert.Equal(InputMapping.Defaults(), store.Input(id));
            Assert.Null(store.InputConfigPath(id));
            var mapping = InputMapping.Defaults();
            mapping.BindKey("KeyK", 5);
            store.SaveInput(id, mapping);
            Assert.Equal(Path.Combine(root, "profiles", id, "input.json"), store.InputConfigPath(id));
            Assert.Equal(mapping, store.Input(id));
            store.SaveInput(id, InputMapping.Defaults());
            Assert.Null(store.InputConfigPath(id));
            store.SaveInput(id, InputMapping.Defaults());
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void PassesTheMappingToAppsOnlyWhenThereIsOne()
    {
        var manifest = new Packages.PackageManifest
        {
            Schema = 2, Kind = "app", Id = "io.gizlet.test", Name = "Test", Version = "1.0.0",
            Target = "x86_64-pc-windows-msvc", Tier = "full", Entry = "bin/test.exe",
        };
        var app = new InstalledApp(manifest, "/apps/io.gizlet.test", null);
        using var temp = new TempDirectory();
        var layout = new DataLayout(temp.Path);
        Assert.False(AppLaunch.Environment(app, "0123456789ab", layout, "en").ContainsKey("GIZLET_INPUT_CONFIG"));
        var environment = AppLaunch.Environment(app, "0123456789ab", layout, "en", "/profiles/0123456789ab/input.json");
        Assert.Equal("/profiles/0123456789ab/input.json", environment["GIZLET_INPUT_CONFIG"]);
        Assert.Equal("0", environment["GIZLET_SWAP_AB"]);
    }
}
