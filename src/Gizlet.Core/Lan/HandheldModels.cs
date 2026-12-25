namespace Gizlet.Core.Lan;

/// <summary><c>GET /api/info</c>: the handheld, the places its files are kept, and its system.</summary>
public sealed record HandheldInfo
{
    public string Device { get; init; } = "";
    public List<HandheldPlace> Places { get; init; } = [];

    /// <summary>The folder uploads to install go in, each in a folder of its own.</summary>
    public string Uploads { get; init; } = "/data/device/remote-uploads";
    public HandheldSystem System { get; init; } = new();
}

/// <summary>A place on the handheld: <c>home</c>, <c>tf1</c>, <c>tf2</c>, <c>profile</c>, <c>device</c> or <c>root</c>.</summary>
public sealed record HandheldPlace(string Id, string Path);

public sealed record HandheldSystem
{
    public string? Base { get; init; }
    public string? Launcher { get; init; }
    public string? Runtime { get; init; }
    public string? Channel { get; init; }
    public string? Os { get; init; }
    public string? Model { get; init; }
    public string? Kernel { get; init; }
    public bool GizletOs { get; init; }
    public List<HandheldStorage> Storage { get; init; } = [];

    /// <summary>The battery, on Gizlet OS releases that report it; null on older handhelds and on a computer.</summary>
    public HandheldBattery? Battery { get; init; }
}

/// <summary>A handheld's battery: how full it is, and whether it is charging.</summary>
public sealed record HandheldBattery
{
    public int Percent { get; init; }
    public bool Charging { get; init; }

    /// <summary>The level as shown: 0 to 100.</summary>
    public int Shown => Math.Clamp(Percent, 0, 100);
}

/// <summary>A filesystem: <c>system</c>/<c>data</c> (<c>/var/lib/gizlet</c> or legacy <c>/data</c>), <c>tf1</c> (<c>/media/tf1</c>), or the second card <c>tf2</c> (<c>/media/tf2</c>).</summary>
public sealed record HandheldStorage
{
    public string Id { get; init; } = "";
    public string Path { get; init; } = "";
    public string? Fs { get; init; }
    public long Free { get; init; }
    public long Total { get; init; }

    /// <summary>Whether this entry is the TF1 exFAT user storage partition (<c>/media/tf1</c>).</summary>
    public bool IsTf1 => string.Equals(Id, "tf1", StringComparison.OrdinalIgnoreCase)
        || string.Equals(Path.TrimEnd('/'), "/media/tf1", StringComparison.Ordinal);

    /// <summary>Whether this entry is the second TF2 card (<c>/media/tf2</c>).</summary>
    public bool IsTf2 => string.Equals(Id, "tf2", StringComparison.OrdinalIgnoreCase)
        || string.Equals(Path.TrimEnd('/'), "/media/tf2", StringComparison.Ordinal);

    /// <summary>
    /// Whether this entry is the ext4 system state partition (<c>/var/lib/gizlet</c>, <c>id == "system"</c>,
    /// or <c>id == "data"</c> on a 4-partition handheld where <c>tf1</c> is also present).
    /// </summary>
    public bool IsSystemPartition(bool hasTf1) =>
        string.Equals(Id, "system", StringComparison.OrdinalIgnoreCase)
        || string.Equals(Path.TrimEnd('/'), "/var/lib/gizlet", StringComparison.Ordinal)
        || (hasTf1 && string.Equals(Id, "data", StringComparison.OrdinalIgnoreCase));
}

/// <summary><c>GET /api/apps</c>: apps and games, then services.</summary>
public sealed record HandheldPrograms
{
    public List<HandheldProgram> Programs { get; init; } = [];

    /// <summary>Why the services could not be read, when they could not.</summary>
    public string? ServicesProblem { get; init; }
}

public sealed record HandheldProgram
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string Version { get; init; } = "";

    /// <summary><c>app</c>, <c>game</c> or <c>service</c>.</summary>
    public string Kind { get; init; } = "app";
    public string? Color { get; init; }
    public long? Size { get; init; }

    /// <summary>The Store repository it was installed from, such as <c>github.com/gizlet/live</c>; null from a file.</summary>
    public string? Source { get; init; }
    public string? State { get; init; }
    public bool? Running { get; init; }
    /// <summary>The systemd unit name for a service, when reported by <c>/api/apps</c>.</summary>
    public string? Unit { get; init; }

    public bool IsService => Kind == "service";
    public string Shown => Name.Length > 0 ? Name : Id;
}

/// <summary><c>POST /api/install</c>: what was installed.</summary>
public sealed record HandheldInstalled
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string Version { get; init; } = "";
    public string Kind { get; init; } = "";

    /// <summary>It replaced an installed version.</summary>
    public bool Updated { get; init; }

    /// <summary>
    /// For a Store package: its origin was recorded in the handheld's <c>origins.json</c>, by the handheld with
    /// the install (its answer's <c>origin_recorded</c>) or by this PC afterwards for a handheld from before.
    /// </summary>
    public bool OriginRecorded { get; init; }
}

/// <summary><c>GET /api/list</c>: a folder on the handheld.</summary>
public sealed record HandheldFolder
{
    public string Path { get; init; } = "/";
    public List<HandheldEntry> Entries { get; init; } = [];
    public string? Fs { get; init; }
    public long? Free { get; init; }
    public long? Total { get; init; }
    public long? MaxFile { get; init; }
    public bool Readonly { get; init; }
}

public sealed record HandheldEntry
{
    public string Name { get; init; } = "";

    /// <summary>A folder, or a link to one.</summary>
    public bool Dir { get; init; }
    public long? Size { get; init; }

    /// <summary>How many visible items a folder holds (up to a limit).</summary>
    public int? Items { get; init; }
    public DateTimeOffset? Modified { get; init; }
    public string? Link { get; init; }

    /// <summary>Neither a folder nor a regular file: a device, socket or pipe.</summary>
    public bool Special { get; init; }

    public bool Hidden => Name.StartsWith('.');
}

/// <summary>A session the handheld gave this PC.</summary>
public sealed record LanSession(string Token, TimeSpan ExpiresIn);

/// <summary>Paths on the handheld, which are POSIX paths.</summary>
public static class HandheldPaths
{
    /// <summary><paramref name="name"/> inside <paramref name="folder"/>.</summary>
    public static string Join(string folder, string name)
    {
        ArgumentNullException.ThrowIfNull(folder);
        ArgumentNullException.ThrowIfNull(name);
        return folder.EndsWith('/') ? folder + name : $"{folder}/{name}";
    }

    /// <summary>The folder holding <paramref name="path"/>; <c>/</c> for <c>/</c>.</summary>
    public static string Parent(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        var trimmed = path.TrimEnd('/');
        var slash = trimmed.LastIndexOf('/');
        return slash <= 0 ? "/" : trimmed[..slash];
    }

    /// <summary>A name the handheld's filesystems take: not empty, no <c>/</c> or NUL, not <c>.</c> or <c>..</c>.</summary>
    public static bool IsName(string? name) =>
        name is { Length: > 0 and <= 255 } && name is not ("." or "..") && name.IndexOfAny(['/', '\0']) < 0;
}
