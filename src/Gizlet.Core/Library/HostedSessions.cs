using Gizlet.Core.Packages;

namespace Gizlet.Core.Library;

public sealed class HostedSessions(DataLayout layout)
{
    sealed record Session(string AppId, long Started);

    string Record(int pid) => Path.Combine(layout.Device, "hosted-sessions", $"{pid}.json");

    public void Remember(int pid, long started, string id)
    {
        if (!PackageManifest.IsValidId(id)) throw new ArgumentException("Invalid app id", nameof(id));
        JsonFile.Write(Record(pid), new Session(id, started));
    }

    public string? Find(int pid, long started)
    {
        var session = JsonFile.Read<Session>(Record(pid));
        return session is { AppId: not null } && session.Started == started && PackageManifest.IsValidId(session.AppId)
            ? session.AppId : null;
    }

    public void ForgetExited()
    {
        var directory = Path.GetDirectoryName(Record(0))!;
        if (!Directory.Exists(directory)) return;
        foreach (var path in Directory.EnumerateFiles(directory, "*.json"))
        {
            if (!int.TryParse(Path.GetFileNameWithoutExtension(path), out var pid) || pid < 1) continue;
            try
            {
                using var process = System.Diagnostics.Process.GetProcessById(pid);
                if (Find(pid, process.StartTime.ToUniversalTime().Ticks) is not null) continue;
            }
            catch (ArgumentException) { }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { continue; }
            File.Delete(path);
        }
    }
}
