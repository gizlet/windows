namespace Gizlet.Core.Lan;

/// <summary>How this PC names itself to a handheld, which lists it among the computers connected.</summary>
public static class ComputerName
{
    /// <summary>This PC's host name, else its NetBIOS name, as one line of at most 64 characters.</summary>
    public static string Current()
    {
        string name;
        try
        {
            name = System.Net.Dns.GetHostName();
        }
        catch (System.Net.Sockets.SocketException)
        {
            name = "";
        }
        if (string.IsNullOrWhiteSpace(name)) name = Environment.MachineName;
        return Clean(name);
    }

    /// <summary>One line of at most 64 characters, control characters made spaces; <c>Windows PC</c> when nothing is left.</summary>
    public static string Clean(string? name)
    {
        var text = new string((name ?? "").Select(c => char.IsControl(c) ? ' ' : c).ToArray()).Trim();
        if (text.Length == 0) return "Windows PC";
        var runes = text.EnumerateRunes().Take(64).ToList();
        return string.Concat(runes.Select(r => r.ToString()));
    }
}
