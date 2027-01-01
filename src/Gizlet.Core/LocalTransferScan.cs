using System.Text;

namespace Gizlet.Core;

/// <summary>One regular local file scheduled for transfer, with its POSIX relative destination path.</summary>
public sealed record LocalTransferFile(string LocalPath, string RelativePath, long Size);

/// <summary>An input or descendant skipped during scanning (symlink, special file, OS metadata junk, or invalid name).</summary>
public sealed record LocalTransferSkipped(string RelativePath, string Reason);

/// <summary>
/// Result of scanning mixed local files and folders: regular files to transfer in deterministic order,
/// maximal leaf empty directories to create explicitly, exact total bytes, and skipped items.
/// </summary>
public sealed record LocalTransferPlan(
    IReadOnlyList<string> Roots,
    IReadOnlyList<LocalTransferFile> Files,
    IReadOnlyList<string> EmptyDirectories,
    long TotalBytes,
    IReadOnlyList<LocalTransferSkipped> Skipped)
{
    public bool IsEmpty => Files.Count == 0 && EmptyDirectories.Count == 0;
}

/// <summary>
/// Recursively scans local files and folders for remote handheld uploads and offline TF card copies.
/// Mirrors <c>gizlet-card</c>'s safety rules: never follows symlinks/reparse points, skips OS metadata
/// junk (<c>._*</c>, <c>.DS_Store</c>, <c>Thumbs.db</c>, <c>desktop.ini</c>) and invalid POSIX names,
/// guards against excessive nesting, and deduplicates overlapping parent/child inputs.
/// </summary>
public static class LocalTransferScan
{
    public const int MaxDepth = 256;

    public const string ReasonLink = "link";
    public const string ReasonSpecial = "special";
    public const string ReasonSystem = "system";
    public const string ReasonTooLong = "too_long";
    public const string ReasonInvalid = "invalid";

    static StringComparer PathComparer => OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    /// <summary>Matches OS metadata junk filtered by <c>gizlet-card</c>.</summary>
    public static bool IsSystemJunk(string name) =>
        name.StartsWith("._", StringComparison.Ordinal)
        || name.Equals(".DS_Store", StringComparison.Ordinal)
        || name.Equals("Thumbs.db", StringComparison.OrdinalIgnoreCase)
        || name.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether <paramref name="name"/> is a valid single POSIX path segment within 255 UTF-8 bytes.</summary>
    public static bool IsValidSegment(string? name, out string? reason)
    {
        if (string.IsNullOrEmpty(name) || name is "." or ".." || name.IndexOfAny(['/', '\0']) >= 0)
        {
            reason = ReasonInvalid;
            return false;
        }
        if (Encoding.UTF8.GetByteCount(name) > 255)
        {
            reason = ReasonTooLong;
            return false;
        }
        reason = null;
        return true;
    }

    /// <summary>Scans <paramref name="inputs"/> (files and/or folders) into a deterministic <see cref="LocalTransferPlan"/>.</summary>
    public static LocalTransferPlan Build(IEnumerable<string> inputs, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        var normalized = NormalizeRoots(inputs);
        var files = new List<LocalTransferFile>();
        var emptyDirs = new List<string>();
        var skipped = new List<LocalTransferSkipped>();
        long totalBytes = 0;

        foreach (var root in normalized)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var name = Path.GetFileName(root);
            if (string.IsNullOrEmpty(name)) continue;
            ScanPath(root, name, name, depth: 0, files, emptyDirs, skipped, ref totalBytes, cancellationToken);
        }

        return new LocalTransferPlan(normalized, files, emptyDirs, totalBytes, skipped);
    }

    static List<string> NormalizeRoots(IEnumerable<string> inputs)
    {
        var seen = new HashSet<string>(PathComparer);
        var raw = new List<(string Full, bool IsDir)>();
        foreach (var input in inputs)
        {
            if (string.IsNullOrWhiteSpace(input)) continue;
            string full;
            try
            {
                full = Path.GetFullPath(input);
            }
            catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
            {
                continue;
            }
            var trimmed = TrimTrailingSeparators(full);
            if (!seen.Add(trimmed)) continue;
            var isDir = IsNonLinkDirectory(trimmed);
            raw.Add((trimmed, isDir));
        }

        // Drop any input already contained inside another selected directory so dropping [dir, dir/file]
        // never uploads the child twice or flattens it beside the parent.
        var dirPrefixes = raw.Where(x => x.IsDir).Select(x => EnsureTrailingSeparator(x.Full)).ToList();
        var result = new List<string>(raw.Count);
        foreach (var item in raw)
        {
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            var contained = dirPrefixes.Any(prefix =>
                item.Full.Length > prefix.Length && item.Full.StartsWith(prefix, comparison));
            if (!contained) result.Add(item.Full);
        }
        return result;
    }

    static string TrimTrailingSeparators(string path)
    {
        var root = Path.GetPathRoot(path) ?? "";
        if (path.Length <= root.Length) return path;
        return path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    static string EnsureTrailingSeparator(string path) =>
        path.EndsWith(Path.DirectorySeparatorChar) || path.EndsWith(Path.AltDirectorySeparatorChar)
            ? path
            : path + Path.DirectorySeparatorChar;

    static bool IsNonLinkDirectory(string path)
    {
        try
        {
            var info = new DirectoryInfo(path);
            if (!info.Exists) return false;
            return !IsLink(info);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    static bool IsLink(FileSystemInfo info) =>
        info.Attributes.HasFlag(FileAttributes.ReparsePoint) || info.LinkTarget is not null;

    /// <summary>
    /// Scans <paramref name="fullPath"/> and returns whether it contributed at least one regular file
    /// or non-empty child directory (used to emit only maximal leaf empty directories).
    /// </summary>
    static bool ScanPath(
        string fullPath,
        string name,
        string relativePath,
        int depth,
        List<LocalTransferFile> files,
        List<string> emptyDirs,
        List<LocalTransferSkipped> skipped,
        ref long totalBytes,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (IsSystemJunk(name))
        {
            skipped.Add(new LocalTransferSkipped(relativePath, ReasonSystem));
            return false;
        }
        if (!IsValidSegment(name, out var nameReason))
        {
            skipped.Add(new LocalTransferSkipped(relativePath, nameReason!));
            return false;
        }
        if (depth > MaxDepth)
        {
            throw LocalTransferException.NestingTooDeep(fullPath, MaxDepth);
        }

        FileAttributes attributes;
        try
        {
            attributes = File.GetAttributes(fullPath);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            if (depth == 0) throw LocalTransferException.From(LocalTransferStage.Scan, fullPath, e);
            return false;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw LocalTransferException.From(LocalTransferStage.Scan, fullPath, e);
        }

        var isDir = attributes.HasFlag(FileAttributes.Directory);
        FileSystemInfo info = isDir ? new DirectoryInfo(fullPath) : new FileInfo(fullPath);
        bool isLink;
        try
        {
            isLink = IsLink(info);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw LocalTransferException.From(LocalTransferStage.Scan, fullPath, e);
        }
        if (isLink)
        {
            skipped.Add(new LocalTransferSkipped(relativePath, ReasonLink));
            return false;
        }

        if (!isDir)
        {
            if (attributes.HasFlag(FileAttributes.Device))
            {
                skipped.Add(new LocalTransferSkipped(relativePath, ReasonSpecial));
                return false;
            }
            long size;
            try
            {
                size = ((FileInfo)info).Length;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                throw LocalTransferException.From(LocalTransferStage.Scan, fullPath, e);
            }
            files.Add(new LocalTransferFile(fullPath, relativePath, size));
            totalBytes += size;
            return true;
        }

        List<FileSystemInfo> children;
        try
        {
            children = ((DirectoryInfo)info).EnumerateFileSystemInfos()
                .OrderBy(e => !e.Attributes.HasFlag(FileAttributes.Directory))
                .ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(e => e.Name, StringComparer.Ordinal)
                .ToList();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw LocalTransferException.From(LocalTransferStage.Scan, fullPath, e);
        }

        var hasAnyChildContribution = false;
        var hasValidSubdir = false;
        foreach (var child in children)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var childRel = $"{relativePath}/{child.Name}";
            bool childIsDir;
            try
            {
                childIsDir = child.Attributes.HasFlag(FileAttributes.Directory) && !IsLink(child);
            }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
            {
                continue;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                throw LocalTransferException.From(LocalTransferStage.Scan, child.FullName, e);
            }
            if (childIsDir && !IsSystemJunk(child.Name) && IsValidSegment(child.Name, out _))
            {
                hasValidSubdir = true;
            }
            if (ScanPath(child.FullName, child.Name, childRel, depth + 1, files, emptyDirs, skipped, ref totalBytes, cancellationToken))
            {
                hasAnyChildContribution = true;
            }
        }

        // Leaf empty directory: no regular files anywhere underneath AND no valid subdirectory
        // (if a valid empty subdirectory existed, that leaf already covers creating this ancestor).
        if (!hasAnyChildContribution && !hasValidSubdir)
        {
            emptyDirs.Add(relativePath);
        }
        return hasAnyChildContribution;
    }
}
