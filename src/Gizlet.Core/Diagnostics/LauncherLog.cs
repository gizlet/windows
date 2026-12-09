using System.Globalization;
using System.Text;

namespace Gizlet.Core.Diagnostics;

/// <summary>
/// Bounded, single-line diagnostic log stored in <c>device/launcher.log</c>.
/// Appends normally without rewriting the file and compacts on a line boundary back to
/// <see cref="RetainedBytes"/> once size exceeds <see cref="CompactThresholdBytes"/>.
/// </summary>
public sealed class LauncherLogStore
{
    public const int DefaultRetainedBytes = 128 * 1024;
    public const int DefaultCompactThresholdBytes = 160 * 1024;
    public const int MaxEntryChars = 2048;
    public const int MaxCrashChars = 8192;

    static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    readonly Lock gate = new();
    readonly string path;
    readonly Func<DateTimeOffset> clock;

    public LauncherLogStore(
        string path,
        int retainedBytes = DefaultRetainedBytes,
        int compactThresholdBytes = DefaultCompactThresholdBytes,
        Func<DateTimeOffset>? clock = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(retainedBytes);
        this.path = path;
        RetainedBytes = retainedBytes;
        CompactThresholdBytes = Math.Max(retainedBytes, compactThresholdBytes);
        this.clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    public int RetainedBytes { get; }
    public int CompactThresholdBytes { get; }

    /// <summary>Formats an operational exception as a single concise line without stack frames.</summary>
    public static string FormatError(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        var parts = new List<string>(3);
        Exception? current = exception;
        var depth = 0;
        while (current is not null && depth < 4)
        {
            var piece = FormatSingleException(current);
            if (piece.Length > 0 && (parts.Count == 0 || !parts[^1].Contains(piece, StringComparison.Ordinal)))
            {
                parts.Add(piece);
            }
            current = current is AggregateException aggregate
                ? aggregate.InnerExceptions.FirstOrDefault()
                : current.InnerException;
            depth++;
        }
        return parts.Count > 0 ? string.Join(" -> ", parts) : exception.GetType().Name;
    }

    static string FormatSingleException(Exception exception)
    {
        if (exception is GizletException gizlet)
        {
            var detail = SingleLine(gizlet.Detail ?? "");
            return detail.Length > 0 ? $"{gizlet.Error}: {detail}" : gizlet.Error.ToString();
        }
        var message = SingleLine(exception.Message);
        var name = exception.GetType().Name;
        return message.Length > 0 ? $"{name}: {message}" : name;
    }

    /// <summary>Collapses CR/LF/tabs and repeated spaces into single spaces, trimming ends.</summary>
    public static string SingleLine(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var sb = new StringBuilder(text.Length);
        var pendingSpace = false;
        foreach (var ch in text)
        {
            if (ch is '\r' or '\n' or '\t' or ' ')
            {
                if (sb.Length > 0) pendingSpace = true;
            }
            else
            {
                if (pendingSpace)
                {
                    sb.Append(' ');
                    pendingSpace = false;
                }
                sb.Append(ch);
            }
        }
        return sb.ToString();
    }

    /// <summary>Appends one single-line entry, compacting with hysteresis when past <see cref="CompactThresholdBytes"/>.</summary>
    public bool Write(string message)
    {
        ArgumentNullException.ThrowIfNull(message);
        var body = SingleLine(message);
        if (body.Length > MaxEntryChars) body = body[..MaxEntryChars];
        var timestamp = clock().ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
        return AppendRaw($"{timestamp} {body}\n");
    }

    /// <summary>Appends a message paired with a compact single-line exception summary.</summary>
    public bool Write(string message, Exception exception)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(exception);
        var baseText = SingleLine(message);
        var errorText = FormatError(exception);
        return Write(baseText.Length > 0 ? $"{baseText}: {errorText}" : errorText);
    }

    /// <summary>Records an unhandled crash with stack trace, capped at <see cref="MaxCrashChars"/>.</summary>
    public bool WriteCrash(string context, object? exceptionObject)
    {
        ArgumentNullException.ThrowIfNull(context);
        var detail = exceptionObject?.ToString() ?? "";
        var header = SingleLine(context);
        var combined = detail.Length > 0 ? $"{header}: {detail}" : header;
        combined = combined.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').TrimEnd();
        if (combined.Length > MaxCrashChars) combined = combined[..MaxCrashChars];
        var timestamp = clock().ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
        return AppendRaw($"{timestamp} {combined}\n");
    }

    bool AppendRaw(string entry)
    {
        lock (gate)
        {
            try
            {
                var directory = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
                var bytes = Utf8NoBom.GetBytes(entry);
                long lengthAfter;
                using (var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read))
                {
                    stream.Write(bytes, 0, bytes.Length);
                    lengthAfter = stream.Length;
                }
                if (lengthAfter > CompactThresholdBytes) CompactLocked();
                return true;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }
    }

    /// <summary>Reads at most the newest <see cref="RetainedBytes"/> aligned to a line boundary.</summary>
    public string Read()
    {
        lock (gate)
        {
            try
            {
                return ReadTailLocked();
            }
            catch (FileNotFoundException) { return ""; }
            catch (DirectoryNotFoundException) { return ""; }
        }
    }

    /// <summary>Deletes <c>launcher.log</c> and any legacy rotated <c>launcher.log.old</c>.</summary>
    public void Clear()
    {
        lock (gate)
        {
            DeleteIfExists(path);
            DeleteIfExists(path + ".old");
        }
    }

    static void DeleteIfExists(string target)
    {
        if (!File.Exists(target)) return;
        try
        {
            File.Delete(target);
        }
        catch (IOException)
        {
            using var stream = new FileStream(target, FileMode.Truncate, FileAccess.Write, FileShare.ReadWrite);
        }
    }

    void CompactLocked()
    {
        var tail = ReadTailLocked();
        var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temporary, tail, Utf8NoBom);
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary))
            {
                try { File.Delete(temporary); } catch (IOException) { }
            }
        }
    }

    string ReadTailLocked()
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var start = Math.Max(0, stream.Length - RetainedBytes);
        stream.Position = start;
        var count = (int)(stream.Length - start);
        var buffer = new byte[count];
        var total = 0;
        while (total < count)
        {
            var read = stream.Read(buffer, total, count - total);
            if (read == 0) break;
            total += read;
        }
        var offset = 0;
        if (start > 0)
        {
            var nl = Array.IndexOf(buffer, (byte)'\n', 0, total);
            if (nl >= 0 && nl + 1 < total) offset = nl + 1;
        }
        return Utf8NoBom.GetString(buffer, offset, total - offset);
    }
}

/// <summary>
/// Deduplicates repeated background-poll failures: logs the first occurrence of an error summary
/// (and any manual check failure), suppresses identical subsequent failures, and signals once
/// when the operation recovers.
/// </summary>
public sealed class RepeatErrorGate
{
    readonly Lock gate = new();
    string? lastError;

    /// <summary>Returns true when <paramref name="errorSummary"/> should be logged.</summary>
    public bool ShouldLogFailure(string errorSummary, bool manual = false)
    {
        ArgumentNullException.ThrowIfNull(errorSummary);
        lock (gate)
        {
            if (!manual && string.Equals(lastError, errorSummary, StringComparison.Ordinal)) return false;
            lastError = errorSummary;
            return true;
        }
    }

    /// <summary>Marks success and returns true once if a prior failure had been logged.</summary>
    public bool RecordSuccess()
    {
        lock (gate)
        {
            if (lastError is null) return false;
            lastError = null;
            return true;
        }
    }

    /// <summary>Clears any remembered failure (for example, when the active Gizlet site changes).</summary>
    public void Reset()
    {
        lock (gate) lastError = null;
    }
}
