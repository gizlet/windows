using Gizlet.Core.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Gizlet.Launcher;

/// <summary>
/// The Launcher. App.xaml merges the Fluent control resources; every page is built in code.
/// </summary>
sealed partial class App : Application
{
    readonly bool autostart;
    static string LogPath => Path.Combine(Core.DataLayout.Default.Device, "launcher.log");
    static readonly LauncherLogStore LogStore = new(LogPath);

    /// <summary>Raised after a log entry is written or the log is cleared.</summary>
    public static event EventHandler? LogChanged;

    public App(bool autostart)
    {
        this.autostart = autostart;
        Current = this;
        InitializeComponent();
        UnhandledException += (_, e) =>
        {
            LogCrash("Unhandled UI exception", e.Exception);
            e.Handled = true;
        };
        // Off the UI thread an exception ends the process: it is logged first.
        AppDomain.CurrentDomain.UnhandledException += (_, e) => LogCrash("Unhandled, ending", e.ExceptionObject);
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            LogCrash("Unobserved task exception", e.Exception);
            e.SetObserved();
        };
    }

    public static new App? Current { get; private set; }

    internal MainWindow? Window { get; private set; }

    internal Services.Launcher? Launcher { get; private set; }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        Launcher = new Services.Launcher();
        Log($"Gizlet Launcher {Services.Launcher.Version} on Windows {Environment.OSVersion.Version} ({Services.Launcher.Architecture}).");
        Window = new MainWindow(Launcher);
        Window.Show(minimized: autostart);
        _ = Launcher.StartAsync();
    }

    public void BringToFront() => Window?.DispatcherQueue.TryEnqueue(() => Window.Show(minimized: false));

    public static void Log(Exception exception)
    {
        if (LogStore.Write(LauncherLogStore.FormatError(exception))) LogChanged?.Invoke(null, EventArgs.Empty);
    }

    public static void Log(string message, Exception exception)
    {
        if (LogStore.Write(message, exception)) LogChanged?.Invoke(null, EventArgs.Empty);
    }

    public static void Log(string message)
    {
        if (LogStore.Write(message)) LogChanged?.Invoke(null, EventArgs.Empty);
    }

    public static void LogCrash(string context, object? exceptionObject)
    {
        if (LogStore.WriteCrash(context, exceptionObject)) LogChanged?.Invoke(null, EventArgs.Empty);
    }

    public static string ReadLog() => LogStore.Read();

    public static Task<string> ReadLogAsync() => Task.Run(LogStore.Read);

    public static async Task ClearLogAsync()
    {
        await Task.Run(LogStore.Clear);
        LogChanged?.Invoke(null, EventArgs.Empty);
    }
}
