using System.Runtime.InteropServices;
using Gizlet.Core.Input;

namespace Gizlet.Launcher.Services;

/// <summary>
/// Controllers read through SDL 3 as standard gamepads, the way apps read them through raylib or SDL, so a button
/// has the same position name here as there. SDL3.dll ships beside the Launcher and runs only while the controller
/// page is open; without it only the keyboard can be tested.
/// </summary>
sealed partial class Gamepads
{
    const uint InitGamepad = 0x2000;
    /// <summary><c>SDL_GAMEPAD_BUTTON_SOUTH</c> to <c>SDL_GAMEPAD_BUTTON_DPAD_RIGHT</c>, the order of <see cref="InputMapping.Positions"/>.</summary>
    const int ButtonCount = 15;
    readonly Dictionary<uint, nint> opened = [];
    bool running;

    public sealed record Connected(uint Id, string Name, InputPad Pad);

    public static bool Available { get; } = NativeLibrary.TryLoad("SDL3", typeof(Gamepads).Assembly, null, out _);

    public void Start()
    {
        if (running || !Available) return;
        // Otherwise SDL catches SIGINT and SIGTERM while it runs, and turns them into events nobody reads.
        SDL_SetHint("SDL_NO_SIGNAL_HANDLERS", "1");
        running = SDL_InitSubSystem(InitGamepad);
        if (!running) return;
        // State is polled; queued events would only pile up.
        SDL_SetGamepadEventsEnabled(false);
        SDL_SetJoystickEventsEnabled(false);
    }

    public void Stop()
    {
        if (!running) return;
        foreach (var pad in opened.Values) SDL_CloseGamepad(pad);
        opened.Clear();
        SDL_QuitSubSystem(InitGamepad);
        running = false;
    }

    /// <summary>Every connected controller's state now.</summary>
    public IReadOnlyList<Connected> Poll()
    {
        if (!running) return [];
        SDL_UpdateGamepads();
        var ids = new List<uint>();
        var list = SDL_GetGamepads(out var count);
        if (list != 0)
        {
            for (var i = 0; i < count; i++) ids.Add(unchecked((uint)Marshal.ReadInt32(list, i * sizeof(uint))));
            SDL_free(list);
        }
        foreach (var id in opened.Keys.Where(id => !ids.Contains(id)).ToList())
        {
            SDL_CloseGamepad(opened[id]);
            opened.Remove(id);
        }
        var connected = new List<Connected>();
        foreach (var id in ids)
        {
            if (!opened.TryGetValue(id, out var pad))
            {
                pad = SDL_OpenGamepad(id);
                if (pad == 0) continue;
                opened[id] = pad;
            }
            var buttons = new HashSet<string>(StringComparer.Ordinal);
            for (var button = 0; button < ButtonCount; button++)
            {
                if (SDL_GetGamepadButton(pad, button)) buttons.Add(InputMapping.Positions[button]);
            }
            var axes = new double[6];
            for (var axis = 0; axis < axes.Length; axis++)
            {
                var value = SDL_GetGamepadAxis(pad, axis) / 32767.0;
                axes[axis] = axis < 4 ? Math.Clamp(value, -1, 1) : Math.Clamp(value, 0, 1);
            }
            connected.Add(new Connected(id, Marshal.PtrToStringUTF8(SDL_GetGamepadName(pad)) ?? "Controller", new InputPad(buttons, axes)));
        }
        return connected;
    }

    [LibraryImport("SDL3", StringMarshalling = StringMarshalling.Utf8)]
    [return: MarshalAs(UnmanagedType.U1)]
    private static partial bool SDL_SetHint(string name, string value);

    [LibraryImport("SDL3")]
    [return: MarshalAs(UnmanagedType.U1)]
    private static partial bool SDL_InitSubSystem(uint flags);

    [LibraryImport("SDL3")]
    private static partial void SDL_QuitSubSystem(uint flags);

    [LibraryImport("SDL3")]
    private static partial void SDL_SetGamepadEventsEnabled([MarshalAs(UnmanagedType.U1)] bool enabled);

    [LibraryImport("SDL3")]
    private static partial void SDL_SetJoystickEventsEnabled([MarshalAs(UnmanagedType.U1)] bool enabled);

    [LibraryImport("SDL3")]
    private static partial void SDL_UpdateGamepads();

    [LibraryImport("SDL3")]
    private static partial nint SDL_GetGamepads(out int count);

    [LibraryImport("SDL3")]
    private static partial nint SDL_OpenGamepad(uint instanceId);

    [LibraryImport("SDL3")]
    private static partial void SDL_CloseGamepad(nint gamepad);

    [LibraryImport("SDL3")]
    private static partial nint SDL_GetGamepadName(nint gamepad);

    [LibraryImport("SDL3")]
    [return: MarshalAs(UnmanagedType.U1)]
    private static partial bool SDL_GetGamepadButton(nint gamepad, int button);

    [LibraryImport("SDL3")]
    private static partial short SDL_GetGamepadAxis(nint gamepad, int axis);

    [LibraryImport("SDL3")]
    private static partial void SDL_free(nint memory);
}
