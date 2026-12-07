namespace Gizlet.Core;

/// <summary>
/// The device names Windows keeps in every folder. A name whose part before the first dot, trailing
/// spaces dropped, is one of them (<c>CON</c>, <c>con .txt</c>, <c>COM¹.txt</c>, <c>CONIN$</c>) opens the
/// device, not a file. The one rule for every name made or accepted on this PC: paths inside a package,
/// inbox and staging names the helper accepts, and the names files exported from a card get.
/// </summary>
public static class WindowsNames
{
    static readonly HashSet<string> Devices = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$",
        "COM0", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "COM¹", "COM²", "COM³",
        "LPT0", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9", "LPT¹", "LPT²", "LPT³",
    };

    /// <summary>Whether <paramref name="name"/>, one path component, names a device such as <c>CON</c> or <c>COM1.txt</c>.</summary>
    public static bool IsDevice(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return Devices.Contains(name.Split('.')[0].TrimEnd(' '));
    }
}
