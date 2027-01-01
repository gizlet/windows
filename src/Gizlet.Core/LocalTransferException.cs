using System.ComponentModel;
using Gizlet.Core.Diagnostics;

namespace Gizlet.Core;

/// <summary>Stage of a local PC file operation during handheld or TF card transfer.</summary>
public enum LocalTransferStage
{
    Scan,
    Open,
    Read,
    Write,
}

/// <summary>Normalized reason a local PC file operation failed during transfer.</summary>
public enum LocalTransferFailureKind
{
    /// <summary>The volume, removable drive, card reader, or virtual/cloud drive is unavailable or disconnected.</summary>
    DeviceUnavailable,
    /// <summary>The local source file or folder path does not exist.</summary>
    NotFound,
    /// <summary>Windows denied permission to read or write the local path.</summary>
    AccessDenied,
    /// <summary>Another process holds an incompatible lock on the local file.</summary>
    FileInUse,
    /// <summary>The local destination volume has insufficient free space.</summary>
    DiskFull,
    /// <summary>The local source file shrank or changed while it was being read.</summary>
    FileChanged,
    /// <summary>The scanned folder hierarchy exceeds <see cref="LocalTransferScan.MaxDepth"/>.</summary>
    NestingTooDeep,
    /// <summary>The chosen shell item has no regular filesystem path (for example MTP or archive preview).</summary>
    VirtualSource,
    /// <summary>Any other local filesystem I/O failure.</summary>
    Other,
}

/// <summary>
/// Typed local PC filesystem error raised while scanning, opening, reading, or writing transfer files.
/// Inherits from <see cref="IOException"/> for caller compatibility while keeping local PC failures
/// strictly separate from remote handheld (<see cref="Lan.HandheldException"/>) and card-tool errors.
/// </summary>
public sealed class LocalTransferException : IOException
{
    public const int ErrorFileNotFound = 2;
    public const int ErrorPathNotFound = 3;
    public const int ErrorAccessDenied = 5;
    public const int ErrorNotReady = 21;
    public const int ErrorSharingViolation = 32;
    public const int ErrorLockViolation = 33;
    public const int ErrorHandleDiskFull = 39;
    public const int ErrorDevNotExist = 55;
    public const int ErrorNetnameDeleted = 64;
    public const int ErrorDiskFull = 112;
    public const int ErrorCloudFileProviderNotRunning = 362;
    public const int ErrorCloudFileUnsuccessful = 380;
    public const int ErrorCloudFileRequestTimeout = 396;
    public const int ErrorNoSuchDevice = 433;
    public const int ErrorFileInvalid = 1006;
    public const int ErrorMediaChanged = 1110;
    public const int ErrorNoMediaInDrive = 1112;
    public const int ErrorIoDevice = 1117;
    public const int ErrorDeviceNotConnected = 1167;
    public const int ErrorDeviceRemoved = 1617;
    public const int ErrorCancelled = 1223;

    LocalTransferException(
        LocalTransferStage stage,
        LocalTransferFailureKind kind,
        string localPath,
        int? win32Error,
        string? osDetail,
        Exception? inner)
        : base(FormatDiagnosticMessage(stage, kind, win32Error, localPath), inner)
    {
        Stage = stage;
        Kind = kind;
        LocalPath = localPath;
        DisplayName = ExtractDisplayName(localPath);
        Win32Error = win32Error;
        OsDetail = osDetail;
        if (inner is not null) HResult = inner.HResult;
    }

    public LocalTransferStage Stage { get; }
    public LocalTransferFailureKind Kind { get; }
    public string LocalPath { get; }
    public string DisplayName { get; }
    public int? Win32Error { get; }
    public string? OsDetail { get; }

    /// <summary>
    /// Wraps a local filesystem exception with transfer <paramref name="stage"/> and <paramref name="localPath"/>.
    /// Idempotent when <paramref name="inner"/> is already a <see cref="LocalTransferException"/> so nested
    /// recursive calls preserve the exact failing child path and stage.
    /// </summary>
    public static LocalTransferException From(LocalTransferStage stage, string localPath, Exception inner)
    {
        ArgumentNullException.ThrowIfNull(inner);
        if (inner is LocalTransferException existing) return existing;
        var path = localPath ?? "";
        var win32 = TryGetWin32Error(inner);
        var kind = Classify(inner);
        var osDetail = CleanOsDetail(inner.Message, path);
        return new LocalTransferException(stage, kind, path, win32, osDetail, inner);
    }

    /// <summary>Creates a structured nesting-limit error when scanning exceeds <paramref name="maxDepth"/>.</summary>
    public static LocalTransferException NestingTooDeep(string localPath, int maxDepth) =>
        new(LocalTransferStage.Scan, LocalTransferFailureKind.NestingTooDeep, localPath ?? "", win32Error: null,
            osDetail: $"max depth {maxDepth}", inner: null);

    /// <summary>Creates an error for shell/MTP/archive items that expose no Win32 filesystem path.</summary>
    public static LocalTransferException VirtualSource(string? displayName = null) =>
        new(LocalTransferStage.Scan, LocalTransferFailureKind.VirtualSource, displayName ?? "", win32Error: null,
            osDetail: null, inner: null);

    /// <summary>Reads the length of a local file, wrapping I/O and permission failures as <see cref="LocalTransferStage.Open"/>.</summary>
    public static long ReadFileLength(string localPath)
    {
        ArgumentException.ThrowIfNullOrEmpty(localPath);
        try
        {
            return new FileInfo(localPath).Length;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw From(LocalTransferStage.Open, localPath, e);
        }
    }

    /// <summary>Extracts the Win32 error code from <see cref="Win32Exception"/> or a Win32 HRESULT (<c>0x8007xxxx</c>).</summary>
    public static int? TryGetWin32Error(Exception error)
    {
        ArgumentNullException.ThrowIfNull(error);
        if (error is LocalTransferException local) return local.Win32Error;
        if (error is Win32Exception win32 && win32.NativeErrorCode != 0)
        {
            return win32.NativeErrorCode;
        }
        var hr = error.HResult;
        if ((hr & unchecked((int)0xFFFF0000)) == unchecked((int)0x80070000))
        {
            var code = hr & 0xFFFF;
            if (code != 0) return code;
        }
        return error.InnerException is { } inner ? TryGetWin32Error(inner) : null;
    }

    /// <summary>True when a Windows file picker or shell call was cancelled by the user (<c>ERROR_CANCELLED</c>).</summary>
    public static bool IsCancelledError(Exception error) => TryGetWin32Error(error) == ErrorCancelled;

    /// <summary>Classifies a local filesystem exception from its type and Win32 error code, without string matching.</summary>
    public static LocalTransferFailureKind Classify(Exception error)
    {
        ArgumentNullException.ThrowIfNull(error);
        if (error is LocalTransferException existing) return existing.Kind;
        if (error is EndOfStreamException) return LocalTransferFailureKind.FileChanged;

        if (TryGetWin32Error(error) is { } code)
        {
            switch (code)
            {
                case ErrorNoSuchDevice:
                case ErrorNotReady:
                case ErrorDevNotExist:
                case ErrorNetnameDeleted:
                case ErrorFileInvalid:
                case ErrorMediaChanged:
                case ErrorNoMediaInDrive:
                case ErrorIoDevice:
                case ErrorDeviceNotConnected:
                case ErrorDeviceRemoved:
                case ErrorCloudFileProviderNotRunning:
                case ErrorCloudFileUnsuccessful:
                case ErrorCloudFileRequestTimeout:
                    return LocalTransferFailureKind.DeviceUnavailable;
                case ErrorSharingViolation:
                case ErrorLockViolation:
                    return LocalTransferFailureKind.FileInUse;
                case ErrorDiskFull:
                case ErrorHandleDiskFull:
                    return LocalTransferFailureKind.DiskFull;
                case ErrorFileNotFound:
                case ErrorPathNotFound:
                    return LocalTransferFailureKind.NotFound;
                case ErrorAccessDenied:
                    return LocalTransferFailureKind.AccessDenied;
            }
        }

        return error switch
        {
            FileNotFoundException or DirectoryNotFoundException => LocalTransferFailureKind.NotFound,
            UnauthorizedAccessException => LocalTransferFailureKind.AccessDenied,
            _ => LocalTransferFailureKind.Other,
        };
    }

    /// <summary>Compact diagnostic parenthetical for UI messages (for example <c>Win32 433: 指定不存在的设备</c> or <c>Win32 32</c>).</summary>
    public string? FormatReasonDetail(bool includeOsDetail = true)
    {
        var detail = includeOsDetail ? OsDetail : null;
        if (Win32Error is { } code)
        {
            if (detail is { Length: > 0 })
            {
                return detail.Contains($"Win32 {code}", StringComparison.OrdinalIgnoreCase)
                    ? detail
                    : $"Win32 {code}: {detail}";
            }
            return $"Win32 {code}";
        }
        return detail;
    }

    static string FormatDiagnosticMessage(LocalTransferStage stage, LocalTransferFailureKind kind, int? win32Error, string localPath)
    {
        var stageText = stage switch
        {
            LocalTransferStage.Scan => "scan",
            LocalTransferStage.Open => "open",
            LocalTransferStage.Read => "read",
            LocalTransferStage.Write => "write",
            _ => "transfer",
        };
        var parts = new List<string>(3) { kind.ToString() };
        if (win32Error is { } code) parts.Add($"Win32 {code}");
        if (localPath.Length > 0) parts.Add($"path={LauncherLogStore.SingleLine(localPath)}");
        return $"local {stageText} failed ({string.Join(", ", parts)})";
    }

    static string ExtractDisplayName(string localPath)
    {
        if (string.IsNullOrWhiteSpace(localPath)) return "";
        var trimmed = localPath.Trim().TrimEnd('\\', '/');
        if (trimmed.Length == 0) return localPath.Trim();
        if (trimmed.Length == 2 && char.IsAsciiLetter(trimmed[0]) && trimmed[1] == ':')
        {
            return trimmed + "\\";
        }
        var sep = trimmed.LastIndexOfAny(['\\', '/']);
        return sep >= 0 && sep + 1 < trimmed.Length ? trimmed[(sep + 1)..] : trimmed;
    }

    static string? CleanOsDetail(string? message, string localPath)
    {
        if (string.IsNullOrWhiteSpace(message)) return null;
        var text = LauncherLogStore.SingleLine(message);
        if (localPath.Length > 0)
        {
            string[] suffixes =
            [
                $" : '{localPath}'.",
                $" : '{localPath}'",
                $" : \"{localPath}\".",
                $" : \"{localPath}\"",
            ];
            foreach (var suffix in suffixes)
            {
                if (text.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                {
                    text = text[..^suffix.Length].TrimEnd();
                    break;
                }
            }
        }
        text = text.TrimEnd('.', '。', ' ');
        return text.Length > 0 ? text : null;
    }
}
