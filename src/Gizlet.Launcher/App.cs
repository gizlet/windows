using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Gizlet.Launcher;

/// <summary>
/// The Launcher. App.xaml merges the Fluent control resources; every page is built in code.
/// </summary>
sealed partial class App : Application
{
    readonly bool autostart;
    static readonly object LogLock = new();
    static string LogPath => Path.Combine(Core.DataLayout.Default.Device, "launcher.log");

    public App(bool autostart)
    {
        this.autostart = autostart;
        Current = this;
        InitializeComponent();
        UnhandledException += (_, e) =>
        {
            Log(e.Exception);
            e.Handled = true;
        };
        // Off the UI thread an exception ends the process: it is logged first.
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Log($"Unhandled, ending: {e.ExceptionObject}");
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            Log(e.Exception);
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

    public static void Log(Exception exception) => Log(exception.ToString());

    public static void Log(string message)
    {
        lock (LogLock)
        {
            try
            {
                var path = LogPath;
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                if (File.Exists(path) && new FileInfo(path).Length > 1 << 20) File.Move(path, path + ".old", overwrite: true);
                File.AppendAllText(path, $"{DateTimeOffset.Now:O} {message}\n");
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    public static string ReadLog()
    {
        lock (LogLock)
        {
            const int maxBytes = 128 * 1024;
            try
            {
                using var stream = new FileStream(LogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                var start = Math.Max(0, stream.Length - maxBytes);
                stream.Position = start;
                using var reader = new StreamReader(stream);
                if (start > 0) reader.ReadLine();
                return reader.ReadToEnd();
            }
            catch (FileNotFoundException) { return ""; }
            catch (DirectoryNotFoundException) { return ""; }
        }
    }
}
