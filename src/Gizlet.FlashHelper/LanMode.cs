using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Gizlet.Core.Lan;
using Gizlet.Windows;

namespace Gizlet.FlashHelper;

/// <summary>
/// Virtual LAN mode (<c>--lan</c>): stages both <c>gizlet-lan.exe</c> and <c>wintun.dll</c> into an
/// administrator-only folder, verifies both SHA-256 digests against the compile-time pins in
/// <see cref="LanTool"/>, obtains the unelevated Launcher user's SID from the authenticated control
/// pipe, and supervises <c>gizlet-lan.exe serve</c> (which runs one <c>gizlet-lan host</c> child per LAN the
/// Launcher hosts) until the Launcher sends <c>stop</c> or disconnects. The Launcher's request names only
/// its pipe; the daemon's arguments are fixed here.
/// </summary>
static class LanMode
{
    static readonly Encoding Utf8NoBom = new UTF8Encoding(false);

    public static int Run(string encoded)
    {
        LanHelperRequest request;
        try
        {
            request = LanHelperRequest.Decode(encoded);
        }
        catch (Exception e) when (e is FormatException or JsonException)
        {
            return 2;
        }

        using var pipe = FlashPipe.OpenClient(request.Pipe);
        try
        {
            pipe.Connect(10_000);
        }
        catch (Exception e) when (e is TimeoutException or IOException or UnauthorizedAccessException)
        {
            return 3;
        }

        var output = new Lines(new StreamWriter(pipe, Utf8NoBom, 4096, leaveOpen: true) { AutoFlush = true, NewLine = "\n" });
        using var input = new StreamReader(pipe, Utf8NoBom, false, 4096, leaveOpen: true);

        // Identify the unelevated caller's Windows SID over the authenticated control pipe.
        string? callerSid = null;
        try
        {
            using var user = UserFiles.FromLauncher(
                pipe.SafePipeHandle,
                name => output.Send(Event("identify", name)),
                TimeSpan.FromSeconds(15));
            callerSid = user.AsUser(() => WindowsIdentity.GetCurrent().User?.Value);
        }
        catch (Exception e)
        {
            output.Send(Event("failed", $"Failed to identify Launcher user: {e.Message}"));
            return 1;
        }

        if (!LanTool.IsValidSid(callerSid))
        {
            output.Send(Event("failed", "Could not resolve valid Windows user SID for Named Pipe ACL."));
            return 1;
        }

        AdminFolder? folder = null;
        Process? daemon = null;
        try
        {
            folder = AdminFolder.Create();
            var stagedDaemon = StageAndVerify(folder.Path, LanTool.FileName, LanTool.AllowsDaemon, "gizlet-lan.exe");
            var stagedWintun = StageAndVerify(folder.Path, LanTool.WintunFileName, LanTool.AllowsWintun, "wintun.dll");

            var psi = new ProcessStartInfo(stagedDaemon)
            {
                WorkingDirectory = folder.Path,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = false,
                RedirectStandardError = false,
            };
            foreach (var arg in LanTool.ServeArguments(callerSid!, stagedWintun))
            {
                psi.ArgumentList.Add(arg);
            }
            daemon = Process.Start(psi) ?? throw new IOException("gizlet-lan.exe did not start");
            output.Send(new JsonObject { ["event"] = "ready", ["pid"] = daemon.Id }.ToJsonString());

            // Wait until the Launcher disconnects, sends "stop", or gizlet-lan exits.
            while (!daemon.HasExited)
            {
                var readTask = input.ReadLineAsync();
                while (!readTask.IsCompleted && !daemon.HasExited)
                {
                    daemon.WaitForExit(250);
                }
                if (daemon.HasExited) break;
                var line = readTask.GetAwaiter().GetResult();
                if (line is null || string.Equals(line.Trim(), "stop", StringComparison.OrdinalIgnoreCase))
                {
                    break;
                }
            }
            return 0;
        }
        catch (Exception e)
        {
            output.Send(Event("failed", e.Message));
            return 1;
        }
        finally
        {
            if (daemon is not null)
            {
                try
                {
                    if (!daemon.HasExited) daemon.Kill(entireProcessTree: true);
                    daemon.WaitForExit(3000);
                }
                catch
                {
                }
                daemon.Dispose();
            }
            folder?.Dispose();
        }
    }

    static string StageAndVerify(string adminDir, string fileName, Func<string, bool> allows, string label)
    {
        var shipped = Path.Combine(AppContext.BaseDirectory, fileName);
        if (!File.Exists(shipped)) throw new FileNotFoundException($"{label} is not shipped with this build", shipped);
        var staged = Path.Combine(adminDir, fileName);
        File.Copy(shipped, staged, overwrite: true);
        using var check = new FileStream(staged, FileMode.Open, FileAccess.Read, FileShare.Read);
        var actual = Convert.ToHexStringLower(SHA256.HashData(check));
        if (!allows(actual))
        {
            throw new InvalidOperationException($"{label} SHA-256 mismatch ({actual})");
        }
        return staged;
    }

    static string Event(string kind, string? detail = null)
    {
        var obj = new JsonObject { ["event"] = kind };
        if (detail is not null) obj["detail"] = detail;
        return obj.ToJsonString();
    }
}
