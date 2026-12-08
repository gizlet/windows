using System.Runtime.InteropServices;

namespace Gizlet.Launcher.Services;

sealed partial class TrayIcon : IDisposable
{
    const uint AddIcon = 0;
    const uint ModifyIcon = 1;
    const uint DeleteIcon = 2;
    const uint SetVersion = 4;
    const uint IconVersion = 4;
    const uint WindowDestroyed = 0x0082;
    const uint CallbackMessage = 0x8075;
    const uint IconSelected = 0x0400;
    const uint IconKeyboardSelected = 0x0401;
    const uint BalloonClicked = 0x0405;
    const uint ContextMenu = 0x007b;
    const uint CloseWindow = 0x0010;
    const uint MenuSeparator = 0x0800;
    const uint TrackRightButton = 0x0002;
    const uint TrackReturnCommand = 0x0100;
    const uint OpenCommand = 1;
    const uint QuitCommand = 2;
    const uint NotifyMessageIconAndTip = 0x0001 | 0x0002 | 0x0004 | 0x0080;
    const uint NotifyTip = 0x0004 | 0x0080;
    const uint NotifyInfo = 0x0010;
    const uint InfoIcon = 0x0001;
    const uint ImageIcon = 1;
    const int SmallIconWidth = 49;
    const int SmallIconHeight = 50;
    const uint LoadFromFile = 0x0010;

    readonly nint windowHandle;
    readonly Action activate;
    readonly Action quit;
    readonly SubclassProc callback;
    readonly uint taskbarCreated = RegisterWindowMessage("TaskbarCreated");
    nint iconHandle;
    string tip = "Gizlet";

    /// <param name="quit">Quit Gizlet in the menu; closes the window when not given.</param>
    public TrayIcon(nint windowHandle, Action activate, Action? quit = null)
    {
        this.windowHandle = windowHandle;
        this.activate = activate;
        this.quit = quit ?? (() => PostMessage(windowHandle, CloseWindow, 0, 0));
        callback = HandleMessage;
        var path = Path.Combine(AppContext.BaseDirectory, "Assets", "tray.ico");
        iconHandle = LoadImage(0, path, ImageIcon, GetSystemMetrics(SmallIconWidth), GetSystemMetrics(SmallIconHeight), LoadFromFile);
        if (iconHandle == 0) return;
        if (SetWindowSubclass(windowHandle, callback, 1, 0)) Register();
        else
        {
            DestroyIcon(iconHandle);
            iconHandle = 0;
        }
    }

    unsafe NotifyIconData CreateData() => new() { Size = (uint)sizeof(NotifyIconData), Window = windowHandle, Id = 1 };

    unsafe void Register()
    {
        var data = CreateData();
        data.Flags = NotifyMessageIconAndTip;
        data.CallbackMessage = CallbackMessage;
        data.Icon = iconHandle;
        Copy(tip, data.Tooltip, 128);
        if (!ShellNotifyIcon(AddIcon, ref data)) return;
        data.Version = IconVersion;
        ShellNotifyIcon(SetVersion, ref data);
    }

    nint HandleMessage(nint handle, uint message, nuint wParam, nint lParam, nuint subclassId, nuint referenceData)
    {
        if (message == CallbackMessage)
        {
            switch ((uint)lParam & 0xffff)
            {
                case IconSelected:
                case IconKeyboardSelected:
                case BalloonClicked:
                    activate();
                    return 0;
                case ContextMenu:
                    ShowMenu(unchecked((short)wParam), unchecked((short)(wParam >> 16)));
                    return 0;
            }
        }
        if (message == taskbarCreated && taskbarCreated != 0) Register();
        if (message == WindowDestroyed) Dispose();
        return DefSubclassProc(handle, message, wParam, lParam);
    }

    void ShowMenu(int x, int y)
    {
        var menu = CreatePopupMenu();
        if (menu == 0) return;
        try
        {
            if (!AppendMenu(menu, 0, OpenCommand, S.OpenLauncher) ||
                !AppendMenu(menu, MenuSeparator, 0, null) ||
                !AppendMenu(menu, 0, QuitCommand, S.QuitLauncher)) return;
            SetForegroundWindow(windowHandle);
            var command = TrackPopupMenu(menu, TrackReturnCommand | TrackRightButton, x, y, 0, windowHandle, 0);
            PostMessage(windowHandle, 0, 0, 0);
            if (command == OpenCommand) activate();
            if (command == QuitCommand) quit();
        }
        finally
        {
            DestroyMenu(menu);
        }
    }

    /// <summary>The icon's tooltip: what runs in the background, such as an upload's progress.</summary>
    public unsafe void SetTip(string? text)
    {
        var next = string.IsNullOrEmpty(text) ? "Gizlet" : text;
        if (next == tip) return;
        tip = next;
        if (iconHandle == 0) return;
        var data = CreateData();
        data.Flags = NotifyTip;
        Copy(tip, data.Tooltip, 128);
        ShellNotifyIcon(ModifyIcon, ref data);
    }

    /// <summary>A notification from the icon, which Windows shows as a toast; choosing it opens the window.</summary>
    public unsafe void Notify(string title, string body)
    {
        if (iconHandle == 0) return;
        var data = CreateData();
        data.Flags = NotifyInfo;
        data.InfoFlags = InfoIcon;
        Copy(title, data.InfoTitle, 64);
        Copy(body.Length > 0 ? body : title, data.Info, 256);
        ShellNotifyIcon(ModifyIcon, ref data);
    }

    /// <summary>Copies text into a fixed buffer, cut to fit with its terminating zero.</summary>
    static unsafe void Copy(string text, char* buffer, int length)
    {
        var span = new Span<char>(buffer, length);
        span.Clear();
        text.AsSpan(0, Math.Min(text.Length, length - 1)).CopyTo(span);
    }

    public void Dispose()
    {
        if (iconHandle == 0) return;
        var data = CreateData();
        ShellNotifyIcon(DeleteIcon, ref data);
        RemoveWindowSubclass(windowHandle, callback, 1);
        DestroyIcon(iconHandle);
        iconHandle = 0;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    unsafe struct NotifyIconData
    {
        public uint Size;
        public nint Window;
        public uint Id;
        public uint Flags;
        public uint CallbackMessage;
        public nint Icon;
        public fixed char Tooltip[128];
        public uint State;
        public uint StateMask;
        public fixed char Info[256];
        public uint Version;
        public fixed char InfoTitle[64];
        public uint InfoFlags;
        public Guid Guid;
        public nint BalloonIcon;
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    delegate nint SubclassProc(nint handle, uint message, nuint wParam, nint lParam, nuint subclassId, nuint referenceData);

    [LibraryImport("shell32.dll", EntryPoint = "Shell_NotifyIconW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ShellNotifyIcon(uint message, ref NotifyIconData data);

    [LibraryImport("user32.dll", EntryPoint = "RegisterWindowMessageW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint RegisterWindowMessage(string message);

    [LibraryImport("user32.dll", EntryPoint = "LoadImageW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint LoadImage(nint instance, string name, uint type, int width, int height, uint flags);

    [LibraryImport("user32.dll")]
    private static partial int GetSystemMetrics(int index);

    [LibraryImport("user32.dll")]
    private static partial nint CreatePopupMenu();

    [LibraryImport("user32.dll", EntryPoint = "AppendMenuW", StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AppendMenu(nint menu, uint flags, nuint command, string? text);

    [LibraryImport("user32.dll")]
    private static partial uint TrackPopupMenu(nint menu, uint flags, int x, int y, int reserved, nint window, nint rect);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyMenu(nint menu);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetForegroundWindow(nint window);

    [LibraryImport("user32.dll", EntryPoint = "PostMessageW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool PostMessage(nint window, uint message, nuint wParam, nint lParam);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyIcon(nint handle);

    [LibraryImport("comctl32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetWindowSubclass(nint handle, SubclassProc callback, nuint subclassId, nuint referenceData);

    [LibraryImport("comctl32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool RemoveWindowSubclass(nint handle, SubclassProc callback, nuint subclassId);

    [LibraryImport("comctl32.dll")]
    private static partial nint DefSubclassProc(nint handle, uint message, nuint wParam, nint lParam);
}
