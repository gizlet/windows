namespace Gizlet.Core.Assets;

/// <summary>
/// Hard-excluded sensitive system, credential, and build-junk paths plus symlink/reparse-point guards
/// enforced identically for manual scanning, manual path binding, and launch-time mounting.
/// </summary>
public static class PathSafety
{
    static readonly HashSet<string> ForbiddenSegments = new(StringComparer.OrdinalIgnoreCase)
    {
        ".ssh",
        ".gnupg",
        ".aws",
        ".kube",
        "Keychains",
        "node_modules",
        ".git",
        "$Recycle.Bin",
        "System Volume Information",
    };

    static readonly string[] ForbiddenPosixPrefixes =
    [
        "/System",
        "/Windows",
        "/etc",
        "/proc",
        "/sys",
        "/dev",
        "/usr",
    ];

    static readonly string[] ForbiddenWindowsTopDirs =
    [
        "Windows",
        "$Recycle.Bin",
        "System Volume Information",
    ];

    /// <summary>
    /// Whether <paramref name="rawPath"/> is a forbidden sensitive system, credential, or garbage directory
    /// that must never be scanned or manually bound.
    /// </summary>
    /// <param name="allowNonSystemDriveRoot">
    /// True when validating a scan root so external/removable TF card drive roots (e.g. <c>E:\</c>) can be
    /// scanned while still blocking <c>C:\</c>, the OS system drive root, and <c>/</c>.
    /// </param>
    public static bool IsForbiddenPath(
        string? rawPath,
        bool allowNonSystemDriveRoot = false,
        string? userProfileOverride = null,
        string? windowsDirOverride = null)
    {
        if (string.IsNullOrWhiteSpace(rawPath)) return true;
        var trimmed = rawPath.Trim();
        if (trimmed.Contains('\0', StringComparison.Ordinal)) return true;

        var normalized = NormalizeForInspection(trimmed);
        if (normalized.Length == 0) return true;

        // Root "/" on Unix.
        if (normalized == "/") return true;

        // Windows drive-letter root, e.g. "C:/" or "C:".
        if (IsWindowsDrivePath(normalized, out var driveLetter, out var rest))
        {
            var systemDrive = GetSystemDriveLetter(windowsDirOverride);
            if (rest.Length == 0)
            {
                if (!allowNonSystemDriveRoot) return true;
                if (driveLetter == 'C' || (systemDrive.HasValue && driveLetter == systemDrive.Value)) return true;
            }
            var segments = rest.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length > 0)
            {
                foreach (var top in ForbiddenWindowsTopDirs)
                {
                    if (string.Equals(segments[0], top, StringComparison.OrdinalIgnoreCase)) return true;
                }
            }
            if (HasForbiddenSegmentSequence(segments)) return true;
        }
        else if (normalized.StartsWith('/'))
        {
            foreach (var prefix in ForbiddenPosixPrefixes)
            {
                if (string.Equals(normalized, prefix, StringComparison.OrdinalIgnoreCase)
                    || normalized.StartsWith(prefix + "/", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            var segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (HasForbiddenSegmentSequence(segments)) return true;
        }
        else
        {
            // Relative paths are never allowed as scan roots or manual bindings.
            return true;
        }

        // Exact user home / profile root is forbidden (subdirectories like ~/Games are allowed unless sensitive).
        var profile = userProfileOverride ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(profile))
        {
            var normProfile = NormalizeForInspection(profile);
            if (string.Equals(normalized, normProfile, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        // Exact or under actual Windows directory (if Windows is installed on a non-C drive).
        var winDir = windowsDirOverride ?? (OperatingSystem.IsWindows() ? Environment.GetFolderPath(Environment.SpecialFolder.Windows) : null);
        if (!string.IsNullOrWhiteSpace(winDir))
        {
            var normWin = NormalizeForInspection(winDir);
            if (string.Equals(normalized, normWin, StringComparison.OrdinalIgnoreCase)
                || normalized.StartsWith(normWin + "/", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Whether a single directory name encountered during traversal must be skipped.</summary>
    public static bool IsForbiddenSegment(string name) =>
        string.IsNullOrEmpty(name) || ForbiddenSegments.Contains(name);

    /// <summary>Whether a parent/child segment pair is <c>AppData/Roaming</c>.</summary>
    public static bool IsAppDataRoaming(string parentName, string childName) =>
        string.Equals(parentName, "AppData", StringComparison.OrdinalIgnoreCase)
        && string.Equals(childName, "Roaming", StringComparison.OrdinalIgnoreCase);

    static bool HasForbiddenSegmentSequence(string[] segments)
    {
        for (var i = 0; i < segments.Length; i++)
        {
            if (ForbiddenSegments.Contains(segments[i])) return true;
            if (i + 1 < segments.Length && IsAppDataRoaming(segments[i], segments[i + 1])) return true;
        }
        return false;
    }

    /// <summary>
    /// Checks whether <paramref name="path"/> is a symlink, NTFS junction, or other reparse point
    /// without following the link.
    /// </summary>
    public static bool IsReparsePointOrSymlink(string path)
    {
        try
        {
            var attrs = File.GetAttributes(path);
            if ((attrs & FileAttributes.ReparsePoint) != 0) return true;
            FileSystemInfo info = (attrs & FileAttributes.Directory) != 0 ? new DirectoryInfo(path) : new FileInfo(path);
            return info.LinkTarget is not null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    /// <summary>
    /// Verifies that <paramref name="candidate"/> stays strictly within (or equal to) <paramref name="root"/>
    /// and that no path component from <paramref name="root"/> down to <paramref name="candidate"/> is a
    /// symlink or reparse point.
    /// </summary>
    public static bool IsInsideRootWithoutSymlinks(string root, string candidate)
    {
        var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var fullCandidate = Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidate));
        if (!string.Equals(fullCandidate, fullRoot, StringComparison.OrdinalIgnoreCase)
            && !fullCandidate.StartsWith(fullRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        if (IsReparsePointOrSymlink(fullRoot)) return false;
        if (string.Equals(fullCandidate, fullRoot, StringComparison.OrdinalIgnoreCase)) return true;

        var rel = fullCandidate[(fullRoot.Length + 1)..];
        var cur = fullRoot;
        foreach (var part in rel.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries))
        {
            cur = Path.Combine(cur, part);
            if (!File.Exists(cur) && !Directory.Exists(cur)) return false;
            if (IsReparsePointOrSymlink(cur)) return false;
        }
        return true;
    }

    static string NormalizeForInspection(string raw)
    {
        var s = raw.Replace('\\', '/');
        while (s.Contains("//", StringComparison.Ordinal)) s = s.Replace("//", "/", StringComparison.Ordinal);
        if (s.Length > 1 && !(s.Length == 3 && char.IsAsciiLetter(s[0]) && s[1] == ':' && s[2] == '/'))
        {
            s = s.TrimEnd('/');
        }
        return s;
    }

    static bool IsWindowsDrivePath(string normalized, out char driveLetter, out string rest)
    {
        if (normalized.Length >= 2 && char.IsAsciiLetter(normalized[0]) && normalized[1] == ':')
        {
            driveLetter = char.ToUpperInvariant(normalized[0]);
            rest = normalized.Length > 2 && normalized[2] == '/' ? normalized[3..] : normalized[2..];
            return true;
        }
        driveLetter = '\0';
        rest = "";
        return false;
    }

    static char? GetSystemDriveLetter(string? windowsDirOverride)
    {
        var winDir = windowsDirOverride ?? (OperatingSystem.IsWindows() ? Environment.GetFolderPath(Environment.SpecialFolder.Windows) : null);
        if (!string.IsNullOrWhiteSpace(winDir) && winDir.Length >= 2 && char.IsAsciiLetter(winDir[0]) && winDir[1] == ':')
            return char.ToUpperInvariant(winDir[0]);
        return 'C';
    }
}
