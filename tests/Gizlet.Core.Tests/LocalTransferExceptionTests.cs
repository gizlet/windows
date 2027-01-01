using System.ComponentModel;
using System.Runtime.InteropServices;
using Gizlet.Core.Diagnostics;

namespace Gizlet.Core.Tests;

public class LocalTransferExceptionTests
{
    static int Win32HResult(int win32) => unchecked((int)(0x80070000u | (uint)(win32 & 0xFFFF)));

    [Theory]
    [InlineData(LocalTransferException.ErrorNoSuchDevice)]
    [InlineData(LocalTransferException.ErrorNotReady)]
    [InlineData(LocalTransferException.ErrorDevNotExist)]
    [InlineData(LocalTransferException.ErrorNetnameDeleted)]
    [InlineData(LocalTransferException.ErrorFileInvalid)]
    [InlineData(LocalTransferException.ErrorMediaChanged)]
    [InlineData(LocalTransferException.ErrorNoMediaInDrive)]
    [InlineData(LocalTransferException.ErrorIoDevice)]
    [InlineData(LocalTransferException.ErrorDeviceNotConnected)]
    [InlineData(LocalTransferException.ErrorDeviceRemoved)]
    [InlineData(LocalTransferException.ErrorCloudFileProviderNotRunning)]
    [InlineData(LocalTransferException.ErrorCloudFileUnsuccessful)]
    [InlineData(LocalTransferException.ErrorCloudFileRequestTimeout)]
    public void ClassifiesVolumeAndDeviceWin32ErrorsAsDeviceUnavailable(int win32Code)
    {
        var raw = new IOException("指定不存在的设备。", Win32HResult(win32Code));
        var ex = LocalTransferException.From(LocalTransferStage.Read, @"E:\ROMs\zelda.gba", raw);

        Assert.IsAssignableFrom<IOException>(ex);
        Assert.Equal(LocalTransferStage.Read, ex.Stage);
        Assert.Equal(LocalTransferFailureKind.DeviceUnavailable, ex.Kind);
        Assert.Equal(win32Code, ex.Win32Error);
        Assert.Equal(@"E:\ROMs\zelda.gba", ex.LocalPath);
        Assert.Equal("zelda.gba", ex.DisplayName);
        Assert.Equal("指定不存在的设备", ex.OsDetail);
        Assert.Equal($"Win32 {win32Code}: 指定不存在的设备", ex.FormatReasonDetail());
        Assert.Equal($"Win32 {win32Code}", ex.FormatReasonDetail(includeOsDetail: false));
    }

    [Fact]
    public void ClassifiesCommonFilesystemAndShellErrorsWithoutStringMatching()
    {
        var inUse = LocalTransferException.From(LocalTransferStage.Open, @"C:\Data\save.sav",
            new IOException("Sharing violation", Win32HResult(LocalTransferException.ErrorSharingViolation)));
        Assert.Equal(LocalTransferFailureKind.FileInUse, inUse.Kind);
        Assert.Equal(32, inUse.Win32Error);

        var locked = LocalTransferException.From(LocalTransferStage.Read, @"C:\Data\save.sav",
            new IOException("Lock violation", Win32HResult(LocalTransferException.ErrorLockViolation)));
        Assert.Equal(LocalTransferFailureKind.FileInUse, locked.Kind);
        Assert.Equal(33, locked.Win32Error);

        var diskFull = LocalTransferException.From(LocalTransferStage.Write, @"D:\backup.zip",
            new IOException("There is not enough space on the disk.", Win32HResult(LocalTransferException.ErrorDiskFull)));
        Assert.Equal(LocalTransferFailureKind.DiskFull, diskFull.Kind);
        Assert.Equal(112, diskFull.Win32Error);

        var notFound = LocalTransferException.From(LocalTransferStage.Scan, @"F:\pack.zip", new DirectoryNotFoundException("missing"));
        Assert.Equal(LocalTransferFailureKind.NotFound, notFound.Kind);
        Assert.Equal(3, notFound.Win32Error);

        var denied = LocalTransferException.From(LocalTransferStage.Open, @"C:\Secret\a.bin", new UnauthorizedAccessException("denied"));
        Assert.Equal(LocalTransferFailureKind.AccessDenied, denied.Kind);
        Assert.Equal(5, denied.Win32Error);

        // EndOfStreamException has HResult 0x80070026 (ERROR_HANDLE_EOF) and must classify as FileChanged.
        var shrunk = LocalTransferException.From(LocalTransferStage.Read, @"C:\ROMs\game.gba", new EndOfStreamException("eof"));
        Assert.Equal(LocalTransferFailureKind.FileChanged, shrunk.Kind);

        var com433 = new FakeShellException("No such device", Win32HResult(LocalTransferException.ErrorNoSuchDevice));
        var fromCom = LocalTransferException.From(LocalTransferStage.Scan, "", com433);
        Assert.Equal(LocalTransferFailureKind.DeviceUnavailable, fromCom.Kind);
        Assert.Equal(433, fromCom.Win32Error);
        Assert.Equal("", fromCom.DisplayName);

        var cancelled = new FakeShellException("Cancelled", Win32HResult(LocalTransferException.ErrorCancelled));
        Assert.True(LocalTransferException.IsCancelledError(cancelled));
        Assert.False(LocalTransferException.IsCancelledError(com433));

        var nestedWin32 = new IOException("wrapper", new Win32Exception(LocalTransferException.ErrorNoSuchDevice, "no device"));
        Assert.Equal(LocalTransferException.ErrorNoSuchDevice, LocalTransferException.TryGetWin32Error(nestedWin32));
        Assert.Equal(LocalTransferFailureKind.DeviceUnavailable, LocalTransferException.Classify(nestedWin32));

        var generic = LocalTransferException.From(LocalTransferStage.Read, "/tmp/demo.bin", new IOException("unexpected i/o error."));
        Assert.Equal(LocalTransferFailureKind.Other, generic.Kind);
        Assert.Null(generic.Win32Error);
        Assert.Equal("demo.bin", generic.DisplayName);
        Assert.Equal("unexpected i/o error", generic.FormatReasonDetail());
    }

    [Fact]
    public void WrappingIsIdempotentAndStripsRedundantDotNetPathSuffix()
    {
        const string path = @"E:\ROMs\zelda.gba";
        var raw = new IOException($"指定不存在的设备。 : '{path}'.", Win32HResult(LocalTransferException.ErrorNoSuchDevice));
        var first = LocalTransferException.From(LocalTransferStage.Scan, path, raw);
        var wrappedAgain = LocalTransferException.From(LocalTransferStage.Read, @"E:\ROMs", first);

        Assert.Same(first, wrappedAgain);
        Assert.Equal(LocalTransferStage.Scan, wrappedAgain.Stage);
        Assert.Equal(path, wrappedAgain.LocalPath);
        Assert.Equal("指定不存在的设备", wrappedAgain.OsDetail);
        Assert.Equal("Win32 433: 指定不存在的设备", wrappedAgain.FormatReasonDetail());
    }

    [Fact]
    public void FormatsSingleLineDiagnosticEntryAndSpecialFactories()
    {
        var raw = new IOException("指定不存在的设备。\r\n", Win32HResult(LocalTransferException.ErrorNoSuchDevice));
        var ex = LocalTransferException.From(LocalTransferStage.Read, @"E:\ROMs\zelda.gba", raw);
        var formatted = LauncherLogStore.FormatError(ex);

        Assert.DoesNotContain('\n', formatted);
        Assert.DoesNotContain('\r', formatted);
        Assert.Contains("local read failed (DeviceUnavailable, Win32 433, path=E:\\ROMs\\zelda.gba)", formatted, StringComparison.Ordinal);
        Assert.Contains("IOException: 指定不存在的设备。", formatted, StringComparison.Ordinal);

        var driveRoot = LocalTransferException.From(LocalTransferStage.Scan, @"E:\", raw);
        Assert.Equal(@"E:\", driveRoot.DisplayName);

        var tooDeep = LocalTransferException.NestingTooDeep(@"C:\a\b\deep", LocalTransferScan.MaxDepth);
        Assert.Equal(LocalTransferStage.Scan, tooDeep.Stage);
        Assert.Equal(LocalTransferFailureKind.NestingTooDeep, tooDeep.Kind);
        Assert.Equal("deep", tooDeep.DisplayName);

        var virtualItem = LocalTransferException.VirtualSource();
        Assert.Equal(LocalTransferStage.Scan, virtualItem.Stage);
        Assert.Equal(LocalTransferFailureKind.VirtualSource, virtualItem.Kind);
        Assert.Equal("", virtualItem.DisplayName);
    }

    [Fact]
    public void ReadFileLengthReturnsSizeOrThrowsTypedOpenException()
    {
        using var temp = new TempDirectory();
        var file = temp.Combine("rom.gba");
        File.WriteAllBytes(file, new byte[123]);

        Assert.Equal(123, LocalTransferException.ReadFileLength(file));

        var missing = temp.Combine("missing.gba");
        var ex = Assert.Throws<LocalTransferException>(() => LocalTransferException.ReadFileLength(missing));
        Assert.Equal(LocalTransferStage.Open, ex.Stage);
        Assert.Equal(LocalTransferFailureKind.NotFound, ex.Kind);
        Assert.Equal(missing, ex.LocalPath);
        Assert.Equal("missing.gba", ex.DisplayName);
    }

    sealed class FakeShellException(string message, int hResult) : ExternalException(message, hResult);
}
