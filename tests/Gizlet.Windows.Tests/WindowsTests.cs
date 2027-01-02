using System.Runtime.InteropServices;
using Gizlet.Core.Flash;

namespace Gizlet.Windows.Tests;

/// <summary>Runs against the real Windows APIs on the CI runner; skipped on other systems.</summary>
public class WindowsTests
{
    static void OnlyOnWindows() => Assert.SkipUnless(RuntimeInformation.IsOSPlatform(OSPlatform.Windows), "Windows only");

    [Fact]
    public async Task FlashHelperCanSendProgressWhileWaitingForCancellation()
    {
        OnlyOnWindows();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        var name = "gizlet-flash-test-" + Guid.NewGuid().ToString("N");
        await using var server = FlashPipe.CreateServer(name);
        await using var client = FlashPipe.OpenClient(name);
        await Task.WhenAll(server.WaitForConnectionAsync(timeout.Token), client.ConnectAsync(timeout.Token));

        var cancel = new byte[1];
        var waitingForCancel = client.ReadExactlyAsync(cancel, timeout.Token).AsTask();
        var progress = new byte[1];
        await Task.WhenAll(server.ReadExactlyAsync(progress, timeout.Token).AsTask(),
            client.WriteAsync(new byte[] { 1 }, timeout.Token).AsTask());
        Assert.Equal(1, progress[0]);
        Assert.False(waitingForCancel.IsCompleted);

        await server.WriteAsync(new byte[] { 2 }, timeout.Token);
        await waitingForCancel;
        Assert.Equal(2, cancel[0]);
    }

    [Fact]
    public void TheWindowsDiskHoldsTheSystemAndIsNeverWritable()
    {
        OnlyOnWindows();
        var system = Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.Windows))!;
        var disks = DiskEnumerator.List();
        Assert.NotEmpty(disks);
        var windows = disks.Where(d => d.Volumes.Any(v => string.Equals(v.MountPoint, system, StringComparison.OrdinalIgnoreCase))).ToList();
        Assert.Single(windows);
        Assert.True(windows[0].HoldsSystem);
        Assert.Equal(DiskRefusalReason.HoldsSystem, DiskRules.RefusalReason(windows[0]));
        Assert.NotNull(DiskRules.Refusal(windows[0]));
        Assert.All(disks.Where(d => !d.RemovableMedia), d => Assert.NotNull(DiskRules.Refusal(d)));
        Assert.All(disks.Where(d => !DiskRules.IsSupportedBus(d.Bus)), d => Assert.NotNull(DiskRules.Refusal(d)));
        var scan = DiskRules.Partition(disks);
        Assert.DoesNotContain(scan.Eligible, d => d.HoldsSystem || !d.RemovableMedia);
        Assert.DoesNotContain(scan.Skipped, s => s.Disk.HoldsSystem || s.Disk.Size <= 0);
        Assert.All(disks, d => Assert.StartsWith(@"\\?\", d.DevicePath, StringComparison.Ordinal));
        // Windows records when each disk device arrived; a reader plugged in again gets a new time.
        Assert.All(disks, d => Assert.NotNull(d.ArrivedAt));
        Assert.Equal(windows[0].ArrivedAt, DiskEnumerator.ArrivalOf(windows[0].DevicePath));
    }

    [Fact]
    public void TheDiskHoldingTheLauncherIsProtected()
    {
        OnlyOnWindows();
        var here = Path.GetPathRoot(AppContext.BaseDirectory)!;
        var disk = DiskEnumerator.List([AppContext.BaseDirectory])
            .Single(d => d.Volumes.Any(v => string.Equals(v.MountPoint, here, StringComparison.OrdinalIgnoreCase)));
        Assert.True(disk.HoldsSystem);
    }

    [Fact]
    public async Task TakesTheLaunchersIdentityOnItsOwnPipe()
    {
        OnlyOnWindows();
        // The Launcher serves the main pipe; the helper is its client.
        var mainName = "gizlet-test-" + Guid.NewGuid().ToString("N");
        await using var server = FlashPipe.CreateServer(mainName);
        await using var client = FlashPipe.OpenClient(mainName);
        var accepting = server.WaitForConnectionAsync();
        await client.ConnectAsync(10_000);
        await accepting;
        var self = (uint)Environment.ProcessId;
        Task? handing = null;
        using (var user = await Task.Run(() => UserFiles.FromLauncher(client.SafePipeHandle, name => handing = UserFiles.HandOverAsync(name, self, CancellationToken.None), TimeSpan.FromSeconds(30))))
        {
            await handing!;
            using var me = System.Security.Principal.WindowsIdentity.GetCurrent();
            var (sid, level) = user.AsUser(() =>
            {
                using var now = System.Security.Principal.WindowsIdentity.GetCurrent();
                return (now.User, now.ImpersonationLevel);
            });
            Assert.Equal(me.User, sid);
            Assert.Equal(System.Security.Principal.TokenImpersonationLevel.Impersonation, level);
        }
        // Nobody answers: no identity, and no wait without end.
        Assert.Throws<TimeoutException>(() => UserFiles.FromLauncher(client.SafePipeHandle, _ => { }, TimeSpan.FromMilliseconds(300)));
        // The Launcher hands its identity only to the helper it started.
        Task? refused = null;
        Assert.ThrowsAny<Exception>(() => UserFiles.FromLauncher(client.SafePipeHandle, name => refused = UserFiles.HandOverAsync(name, self + 1, CancellationToken.None), TimeSpan.FromSeconds(3)));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => refused!);
        Assert.False(UserFiles.IsIdentityPipe(@"..\gizlet-user-0123456789abcdef01234567"));
        Assert.True(UserFiles.IsIdentityPipe("gizlet-user-0123456789abcdef01234567"));
    }

    [Fact]
    public void CopiesTheUsersFilesAsTheUser()
    {
        OnlyOnWindows();
        var root = Path.Combine(Path.GetTempPath(), "gizlet-userfiles-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "in", "Album"));
        try
        {
            File.WriteAllBytes(Path.Combine(root, "in", "Album", "a.mp3"), new byte[1000]);
            File.WriteAllBytes(Path.Combine(root, "in", "b.txt"), [1, 2, 3]);
            using var user = UserFiles.ForProcess((uint)Environment.ProcessId);
            var copied = user.CopyIn(Path.Combine(root, "in"), Path.Combine(root, "staged"));
            Assert.Equal(2, copied.Files);
            Assert.Equal(1003, copied.Bytes);
            Assert.Empty(copied.Skipped);
            var back = user.CopyOut(Path.Combine(root, "staged"), Path.Combine(root, "out"));
            Assert.Equal(2, back.Files);
            Assert.True(File.Exists(Path.Combine(root, "out", "Album", "a.mp3")));
            // The destination must be new: an export never overwrites.
            Assert.Throws<IOException>(() => user.CopyOut(Path.Combine(root, "staged"), Path.Combine(root, "out")));

            var sha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(new byte[] { 1, 2, 3 }));
            user.CopyInChecked(Path.Combine(root, "in", "b.txt"), Path.Combine(root, "b-checked"), 3, sha);
            Assert.Throws<InvalidDataException>(() => user.CopyInChecked(Path.Combine(root, "in", "b.txt"), Path.Combine(root, "b-wrong"), 3, new string('0', 64)));
            Assert.Throws<InvalidDataException>(() => user.CopyInChecked(Path.Combine(root, "in", "b.txt"), Path.Combine(root, "b-size"), 4, sha));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void TheCardFolderIsForAdministratorsOnly()
    {
        OnlyOnWindows();
        using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
        Assert.SkipUnless(new System.Security.Principal.WindowsPrincipal(identity).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator), "needs administrator rights");
        string path;
        using (var folder = AdminFolder.Create())
        {
            path = folder.Path;
            Assert.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.Windows), path, StringComparison.OrdinalIgnoreCase);
            var rules = new DirectoryInfo(path).GetAccessControl().GetAccessRules(true, true, typeof(System.Security.Principal.SecurityIdentifier))
                .OfType<System.Security.AccessControl.FileSystemAccessRule>().ToList();
            var allowed = new[] { System.Security.Principal.WellKnownSidType.BuiltinAdministratorsSid, System.Security.Principal.WellKnownSidType.LocalSystemSid }
                .Select(type => new System.Security.Principal.SecurityIdentifier(type, null)).ToList();
            Assert.NotEmpty(rules);
            Assert.All(rules, rule => Assert.Contains((System.Security.Principal.SecurityIdentifier)rule.IdentityReference, allowed));
            Assert.All(rules, rule => Assert.False(rule.IsInherited));
        }
        Assert.False(Directory.Exists(path));
    }

    [Fact]
    public void CardCopiesStayInTheirFolder()
    {
        OnlyOnWindows();
        var folder = Path.Combine(Path.GetTempPath(), "gizlet-child-" + Guid.NewGuid().ToString("N"));
        foreach (var bad in new[] { "C:payload.gzl", "C:", @"C:\Windows", "D:x", "con.gzl", "COM1.txt", "a.", "a ", "..", ".", @"a\b", "a/b", @"\\server\share", "a:stream", "a\u0001", "" })
        {
            Assert.Null(AdminFolder.Child(folder, bad));
        }
        Assert.Equal(Path.Combine(folder, "a.gzl"), AdminFolder.Child(folder, "a.gzl"));
        Assert.Equal(Path.Combine(folder, ".config"), AdminFolder.Child(folder + Path.DirectorySeparatorChar, ".config"));
    }

    [Fact]
    public void CardCleanupRemovesOnlyItsOwnSlots()
    {
        OnlyOnWindows();
        using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
        Assert.SkipUnless(new System.Security.Principal.WindowsPrincipal(identity).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator), "needs administrator rights");
        var outside = Path.Combine(Path.GetTempPath(), "gizlet-outside-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "keep.txt"), "keep");
        try
        {
            using var folder = AdminFolder.Create();
            Assert.Throws<ArgumentException>(() => folder.NewSlot("C:payload.gzl"));
            Assert.Throws<ArgumentException>(() => folder.NewSlot("con"));
            Assert.Throws<ArgumentException>(() => folder.NewSlot(".."));
            var slot = folder.NewSlot("a.gzl");
            Assert.Equal(folder.Path, Path.GetDirectoryName(slot.Directory));
            Assert.Equal(Path.Combine(slot.Directory, "a.gzl"), slot.Path);
            File.WriteAllText(slot.Path, "x");
            // Slots it did not make, even inside its own folder, are left alone.
            folder.Remove(new AdminFolder.Slot(outside, "keep.txt", Path.Combine(outside, "keep.txt")));
            folder.Remove(new AdminFolder.Slot(folder.Path, "x", Path.Combine(folder.Path, "x")));
            folder.Remove(slot with { Directory = outside });
            Assert.True(File.Exists(Path.Combine(outside, "keep.txt")));
            Assert.True(Directory.Exists(folder.Path));
            Assert.True(File.Exists(slot.Path));
            folder.Remove(slot);
            Assert.False(Directory.Exists(slot.Directory));
            Assert.True(Directory.Exists(folder.Path));
        }
        finally
        {
            Directory.Delete(outside, recursive: true);
        }
    }

    [Fact]
    public void TrustsMicrosoftSignedFilesOnly()
    {
        OnlyOnWindows();
        var signed = typeof(object).Assembly.Location;
        Assert.True(Authenticode.IsTrusted(signed));
        Assert.Contains("Microsoft", Authenticode.Signer(signed), StringComparison.Ordinal);

        var directory = Path.Combine(Path.GetTempPath(), "gizlet-authenticode-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var tampered = Path.Combine(directory, "tampered.dll");
            var bytes = File.ReadAllBytes(signed);
            bytes[bytes.Length / 2] ^= 0xFF;
            File.WriteAllBytes(tampered, bytes);
            Assert.False(Authenticode.IsTrusted(tampered));

            var unsigned = Path.Combine(directory, "unsigned.exe");
            File.WriteAllBytes(unsigned, [(byte)'M', (byte)'Z', 0, 0]);
            Assert.False(Authenticode.IsTrusted(unsigned));
            Assert.Null(Authenticode.Signer(unsigned));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void HandsAnOpenDiskToAChildOnlyThroughAnInheritableCopy()
    {
        OnlyOnWindows();
        var path = Path.Combine(Path.GetTempPath(), "gizlet-handle-" + Guid.NewGuid().ToString("N"));
        try
        {
            File.WriteAllBytes(path, new byte[4096]);
            using var file = File.OpenHandle(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
            Assert.False(RawDisk.IsInheritable(file));
            using (var copy = RawDisk.Inheritable(file))
            {
                Assert.True(RawDisk.IsInheritable(copy));
                Assert.NotEqual(file.DangerousGetHandle(), copy.DangerousGetHandle());
                // The same open file, with the same access: written through the copy, read through the original.
                RandomAccess.Write(copy, new byte[] { 1, 2, 3 }, 512);
                var back = new byte[3];
                Assert.Equal(3, RandomAccess.Read(file, back, 512));
                Assert.Equal(new byte[] { 1, 2, 3 }, back);
            }
            // The original is never handed down.
            Assert.False(RawDisk.IsInheritable(file));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void TheAccountTokenIsProtectedForThisUserOnly()
    {
        OnlyOnWindows();
        var dpapi = new Dpapi();
        var secret = "gizlet-desktop-token"u8.ToArray();
        var protectedSecret = dpapi.Protect(secret);
        Assert.NotEqual(secret, protectedSecret);
        Assert.Equal(secret, dpapi.Unprotect(protectedSecret));
        protectedSecret[^1] ^= 0xFF;
        Assert.ThrowsAny<System.Security.Cryptography.CryptographicException>(() => dpapi.Unprotect(protectedSecret));

        var path = Path.Combine(Path.GetTempPath(), $"gizlet-token-{Guid.NewGuid():N}");
        try
        {
            var store = new Gizlet.Core.Publish.AccountTokenStore(path, dpapi);
            store.Write("tok-123");
            Assert.Equal("tok-123", store.Read());
            Assert.DoesNotContain("tok-123", System.Text.Encoding.UTF8.GetString(File.ReadAllBytes(path)), StringComparison.Ordinal);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void BootVolumeWriterOperatesStrictlyRelativeToOpenDirectoryHandle()
    {
        OnlyOnWindows();
        var root = Path.Combine(Path.GetTempPath(), "gizlet-bootvol-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            using var dirHandle = BootVolumeWriter.OpenDirectoryHandle(root);
            var (_, serial) = BootVolumeWriter.ReadVolumeInfo(dirHandle);

            var verifiedCreate = false;
            BootVolumeWriter.CreateEmptyFileRelative(dirHandle, "freq.txt", opened =>
            {
                var (_, openedSerial) = BootVolumeWriter.ReadVolumeInfo(opened);
                Assert.Equal(serial, openedSerial);
                verifiedCreate = true;
            });
            Assert.True(verifiedCreate);
            var marker = Path.Combine(root, "freq.txt");
            Assert.True(File.Exists(marker));
            Assert.Equal(0, new FileInfo(marker).Length);

            // Idempotent create does not fail when marker already exists.
            BootVolumeWriter.CreateEmptyFileRelative(dirHandle, "freq.txt");

            // Handle-bound delete removes the exact open handle, and second delete is a no-op.
            var verifiedDelete = false;
            Assert.True(BootVolumeWriter.DeleteFileRelative(dirHandle, "freq.txt", opened =>
            {
                var (_, openedSerial) = BootVolumeWriter.ReadVolumeInfo(opened);
                Assert.Equal(serial, openedSerial);
                verifiedDelete = true;
            }));
            Assert.True(verifiedDelete);
            Assert.False(File.Exists(marker));
            Assert.False(BootVolumeWriter.DeleteFileRelative(dirHandle, "freq.txt"));

            // Traversal and multi-segment names are refused before NtCreateFile.
            Assert.Throws<ArgumentException>(() => BootVolumeWriter.CreateEmptyFileRelative(dirHandle, "../escape"));
            Assert.Throws<ArgumentException>(() => BootVolumeWriter.DeleteFileRelative(dirHandle, @"sub\file"));
            Assert.Throws<ArgumentException>(() => BootVolumeWriter.OpenSubdirectoryRelative(dirHandle, "../escape", 0x00100081));
            Assert.Throws<ArgumentException>(() => BootVolumeWriter.DeleteEmptyDirectoryRelative(dirHandle, @"a\b"));

            // Subdirectory handle-relative open, file delete, and empty-directory removal.
            var diagPath = Path.Combine(root, "diagnostics");
            Directory.CreateDirectory(diagPath);
            var snapFile = Path.Combine(diagPath, "wifi.log");
            File.WriteAllText(snapFile, "diag");
            // Non-empty directory removal returns false without throwing.
            Assert.False(BootVolumeWriter.DeleteEmptyDirectoryRelative(dirHandle, "diagnostics"));
            Assert.True(Directory.Exists(diagPath));
            using (var subHandle = BootVolumeWriter.OpenSubdirectoryRelative(dirHandle, "diagnostics", 0x00100081, opened =>
            {
                var (_, openedSerial) = BootVolumeWriter.ReadVolumeInfo(opened);
                Assert.Equal(serial, openedSerial);
            }))
            {
                Assert.NotNull(subHandle);
                Assert.True(BootVolumeWriter.DeleteFileRelative(subHandle, "wifi.log"));
            }
            Assert.False(File.Exists(snapFile));
            Assert.True(BootVolumeWriter.DeleteEmptyDirectoryRelative(dirHandle, "diagnostics"));
            Assert.False(Directory.Exists(diagPath));

            // Relative file write inside a verified subdirectory (dtbs/selection.txt).
            var dtbsPath = Path.Combine(root, "dtbs");
            Directory.CreateDirectory(dtbsPath);
            using (var dtbsHandle = BootVolumeWriter.OpenSubdirectoryRelative(dirHandle, "dtbs", 0x00100081))
            {
                Assert.NotNull(dtbsHandle);
                BootVolumeWriter.WriteFileRelative(dtbsHandle, "selection.txt", "g80c.dtb\n"u8);
                Assert.Equal("g80c.dtb\n", File.ReadAllText(Path.Combine(dtbsPath, "selection.txt")));
                BootVolumeWriter.WriteFileRelative(dtbsHandle, "selection.txt", "auto\n"u8);
                Assert.Equal("auto\n", File.ReadAllText(Path.Combine(dtbsPath, "selection.txt")));
            }

            // System / fixed / non-GIZLETBOOT disks are always refused.
            var systemDisk = DiskEnumerator.List().First(d => d.HoldsSystem);
            Assert.Throws<InvalidOperationException>(() => BootVolumeWriter.ResetFreqConfig(systemDisk));
            Assert.Throws<InvalidOperationException>(() => BootVolumeWriter.SetBoardSelection(systemDisk, "g80c.dtb"));
            Assert.Throws<InvalidOperationException>(() => BootVolumeWriter.ClearOldLogs(systemDisk));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void BootVolumeWriterPreservesAndVerifiesBootFilesAndRefusesLinksAndOversize()
    {
        OnlyOnWindows();
        var root = Path.Combine(Path.GetTempPath(), "gizlet-bootfiles-" + Guid.NewGuid().ToString("N"));
        var outsideDir = Path.Combine(Path.GetTempPath(), "gizlet-bootfiles-out-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(outsideDir);
        try
        {
            var outsideFile = Path.Combine(outsideDir, "secret.txt");
            File.WriteAllText(outsideFile, "outside-secret");

            using (var dirHandle = BootVolumeWriter.OpenNonReparseDirectoryHandle(root))
            {
                var keyBytes = "ssh-ed25519 AAAA test@windows\n"u8.ToArray();
                var iniBytes = "mode=1\n"u8.ToArray();
                BootVolumeWriter.WriteAndVerifyFileRelative(dirHandle, "authorized_keys", keyBytes);
                BootVolumeWriter.WriteAndVerifyFileRelative(dirHandle, "setup.ini", iniBytes);
                var readBack = BootVolumeWriter.ReadPreservedBootFilesRelative(dirHandle);
                Assert.Equal(2, readBack.Count);
                Assert.Equal("authorized_keys", readBack[0].Name);
                Assert.Equal(keyBytes, readBack[0].Data);
                Assert.Equal("setup.ini", readBack[1].Name);
                Assert.Equal(iniBytes, readBack[1].Data);

                // Oversized payload is refused on write and on read.
                var tooBig = new byte[PreservedBootFile.MaxFileBytes + 1];
                Assert.Throws<IOException>(() => BootVolumeWriter.WriteAndVerifyFileRelative(dirHandle, "authorized_keys", tooBig));
                File.WriteAllBytes(Path.Combine(root, "authorized_keys"), tooBig);
                Assert.Throws<IOException>(() => BootVolumeWriter.ReadPreservedBootFilesRelative(dirHandle));
                Assert.Throws<IOException>(() => BootVolumeWriter.ReadFileRelative(dirHandle, "authorized_keys"));
            }

            // Directory named setup.ini is refused on read and on write.
            var dirRoot = Path.Combine(root, "dir-case");
            Directory.CreateDirectory(Path.Combine(dirRoot, "setup.ini"));
            using (var dirHandle = BootVolumeWriter.OpenNonReparseDirectoryHandle(dirRoot))
            {
                Assert.Throws<IOException>(() => BootVolumeWriter.ReadPreservedBootFilesRelative(dirHandle));
                Assert.Throws<IOException>(() => BootVolumeWriter.WriteAndVerifyFileRelative(dirHandle, "setup.ini", "x"u8));
            }

            // Symlinked file and symlinked root are refused when unprivileged symlinks are allowed.
            var symRoot = Path.Combine(root, "sym-case");
            Directory.CreateDirectory(symRoot);
            var symCreated = false;
            try
            {
                File.CreateSymbolicLink(Path.Combine(symRoot, "authorized_keys"), outsideFile);
                symCreated = true;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
            }
            if (symCreated)
            {
                using (var symHandle = BootVolumeWriter.OpenNonReparseDirectoryHandle(symRoot))
                {
                    Assert.Throws<IOException>(() => BootVolumeWriter.ReadPreservedBootFilesRelative(symHandle));
                    Assert.Throws<IOException>(() => BootVolumeWriter.WriteAndVerifyFileRelative(symHandle, "authorized_keys", "x"u8));
                    Assert.Equal("outside-secret", File.ReadAllText(outsideFile));
                }
                var symDir = Path.Combine(root, "sym-dir");
                Directory.CreateSymbolicLink(symDir, outsideDir);
                Assert.Throws<IOException>(() => BootVolumeWriter.OpenNonReparseDirectoryHandle(symDir));
            }

            // Junction root is always rejected even without Developer Mode.
            var junctionRoot = Path.Combine(root, "junction-dir");
            using (var proc = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/c mklink /J \"{junctionRoot}\" \"{outsideDir}\"",
                CreateNoWindow = true,
                UseShellExecute = false,
            }))
            {
                proc?.WaitForExit(5000);
            }
            if (Directory.Exists(junctionRoot))
            {
                Assert.Throws<IOException>(() => BootVolumeWriter.OpenNonReparseDirectoryHandle(junctionRoot));
            }

            // Empty file list is a safe no-op; system disks are always refused even with files.
            var fakeDisk = DiskEnumerator.List().First(d => d.HoldsSystem);
            BootVolumeWriter.RestorePreservedBootFiles(DiskIdentity.Of(fakeDisk), []);
            Assert.Throws<IOException>(() => BootVolumeWriter.RestorePreservedBootFiles(
                DiskIdentity.Of(fakeDisk),
                [new PreservedBootFile("setup.ini", "x"u8.ToArray())],
                mountWaitTimeout: TimeSpan.Zero));
        }
        finally
        {
            var junction = Path.Combine(root, "junction-dir");
            if (Directory.Exists(junction)) Directory.Delete(junction);
            Directory.Delete(root, recursive: true);
            Directory.Delete(outsideDir, recursive: true);
        }
    }

    [Fact]
    public void MountPointReparseBufferEncodesNtfsJunctionFormat()
    {
        var buf = WindowsAssetMounter.BuildMountPointReparseBuffer(@"D:\Games\GTA");
        var tag = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(0, 4));
        var dataLen = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(4, 2));
        var subOff = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(8, 2));
        var subLen = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(10, 2));
        var printOff = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(12, 2));
        var printLen = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(14, 2));

        Assert.Equal(0xA0000003u, tag);
        Assert.Equal(buf.Length - 8, dataLen);
        Assert.Equal(0, subOff);
        Assert.Equal(@"\??\D:\Games\GTA", System.Text.Encoding.Unicode.GetString(buf, 16 + subOff, subLen));
        Assert.Equal(subLen + 2, printOff);
        Assert.Equal(@"D:\Games\GTA", System.Text.Encoding.Unicode.GetString(buf, 16 + printOff, printLen));
    }

    [Fact]
    public void WindowsAssetMounterCreatesNtfsJunctionAndUnmountsWithoutTouchingSource()
    {
        OnlyOnWindows();
        var root = Path.Combine(Path.GetTempPath(), "gizlet-junction-" + Guid.NewGuid().ToString("N"));
        var sourceDir = Path.Combine(root, "source-data");
        var sourceRom = Path.Combine(root, "source.gba");
        var appDir = Path.Combine(root, "app");
        var dirMount = Path.Combine(appDir, "data");
        var fileMount = Path.Combine(appDir, "roms", "game.gba");
        Directory.CreateDirectory(sourceDir);
        Directory.CreateDirectory(appDir);
        try
        {
            var sentinel = Path.Combine(sourceDir, "keep.bin");
            File.WriteAllText(sentinel, "ORIGINAL");
            File.WriteAllText(sourceRom, "ROM-BYTES");

            var mounter = WindowsAssetMounter.Instance;
            mounter.MountDirectory(dirMount, sourceDir);
            Assert.True((File.GetAttributes(dirMount) & FileAttributes.ReparsePoint) != 0);
            Assert.Equal("ORIGINAL", File.ReadAllText(Path.Combine(dirMount, "keep.bin")));

            mounter.MountFile(fileMount, sourceRom, out var isCopy);
            Assert.Equal("ROM-BYTES", File.ReadAllText(fileMount));

            // Unmounting removes only the junction and file link/copy, never source files.
            mounter.UnmountDirectory(dirMount);
            mounter.UnmountFile(fileMount, isCopy);
            Assert.False(Directory.Exists(dirMount));
            Assert.False(File.Exists(fileMount));
            Assert.Equal("ORIGINAL", File.ReadAllText(sentinel));
            Assert.Equal("ROM-BYTES", File.ReadAllText(sourceRom));

            // SafeDeleteDirectory over an active junction never deletes target files.
            mounter.MountDirectory(dirMount, sourceDir);
            Gizlet.Core.Packages.PackageReader.SafeDeleteDirectory(appDir);
            Assert.False(Directory.Exists(appDir));
            Assert.Equal("ORIGINAL", File.ReadAllText(sentinel));
        }
        finally
        {
            if (Directory.Exists(root)) Gizlet.Core.Packages.PackageReader.SafeDeleteDirectory(root);
        }
    }

    [Fact]
    public void DataLocationPersistsAndClearsCustomRootInUserRegistry()
    {
        OnlyOnWindows();
        var testKey = $@"Software\Gizlet\LauncherTest-{Guid.NewGuid():N}";
        var fallback = Path.Combine(Path.GetTempPath(), "gizlet-default-" + Guid.NewGuid().ToString("N"));
        var custom = Path.Combine(Path.GetTempPath(), "gizlet-custom-" + Guid.NewGuid().ToString("N"));
        try
        {
            Assert.Null(DataLocation.ReadCustomRoot(testKey));

            DataLocation.SaveCustomRoot(custom + Path.DirectorySeparatorChar, testKey, fallback);
            Assert.Equal(Gizlet.Core.DataLayout.NormalizeDirectoryPath(custom), DataLocation.ReadCustomRoot(testKey));

            // Saving the fallback path clears the custom override.
            DataLocation.SaveCustomRoot(fallback, testKey, fallback);
            Assert.Null(DataLocation.ReadCustomRoot(testKey));

            // Forbidden drive roots / UNC paths are rejected.
            Assert.Throws<ArgumentException>(() => DataLocation.SaveCustomRoot(@"D:\", testKey, fallback));
            Assert.Throws<ArgumentException>(() => DataLocation.SaveCustomRoot(@"\\server\share\Gizlet", testKey, fallback));
        }
        finally
        {
            Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(testKey, throwOnMissingSubKey: false);
        }
    }

    [Fact]
    public void DataFolderMigrationRejectsAncestorNtfsJunctions()
    {
        OnlyOnWindows();
        var root = Path.Combine(Path.GetTempPath(), "gizlet-junction-mig-" + Guid.NewGuid().ToString("N"));
        var current = Path.Combine(root, "current");
        var currentDevice = Path.Combine(current, "device");
        var outside = Path.Combine(root, "outside");
        var aliasToDevice = Path.Combine(root, "alias-device");
        var aliasToOutside = Path.Combine(root, "alias-outside");
        Directory.CreateDirectory(currentDevice);
        Directory.CreateDirectory(outside);
        try
        {
            WindowsAssetMounter.Instance.MountDirectory(aliasToDevice, currentDevice);
            WindowsAssetMounter.Instance.MountDirectory(aliasToOutside, outside);

            var nestedInCurrent = Path.Combine(aliasToDevice, "new");
            Directory.CreateDirectory(nestedInCurrent);
            Assert.Equal(Gizlet.Core.DataFolderError.OverlapsCurrent,
                Gizlet.Core.DataFolderMigration.ValidateTarget(nestedInCurrent, current).Error);
            Assert.Throws<InvalidOperationException>(() =>
                Gizlet.Core.DataFolderMigration.CopyData(current, nestedInCurrent));

            var nestedInOutside = Path.Combine(aliasToOutside, "gizlet");
            Assert.Equal(Gizlet.Core.DataFolderError.IsLinkOrFile,
                Gizlet.Core.DataFolderMigration.ValidateTarget(nestedInOutside, current).Error);
            Assert.Throws<IOException>(() =>
                Gizlet.Core.DataFolderMigration.EnsureWritable(nestedInOutside));
        }
        finally
        {
            if (Directory.Exists(root)) Gizlet.Core.Packages.PackageReader.SafeDeleteDirectory(root);
        }
    }

    [Fact]
    public void DiskEnumeratorVolumesOfAndNoFsInfoKeepSystemSafetyWithoutQueryingFileSystem()
    {
        OnlyOnWindows();
        var system = Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.Windows))!;
        var lightDisks = DiskEnumerator.List(queryFileSystemInfo: false);
        Assert.NotEmpty(lightDisks);
        var windows = lightDisks.Single(d => d.Volumes.Any(v => string.Equals(v.MountPoint, system, StringComparison.OrdinalIgnoreCase)));
        Assert.True(windows.HoldsSystem);
        Assert.NotNull(DiskRules.Refusal(windows));
        Assert.All(lightDisks.SelectMany(d => d.Volumes), v =>
        {
            Assert.Null(v.Label);
            Assert.Null(v.FileSystem);
            Assert.Null(v.Serial);
        });

        var volumesOfWindows = DiskEnumerator.VolumesOf(windows.Number);
        Assert.NotEmpty(volumesOfWindows);
        Assert.Contains(volumesOfWindows, v => string.Equals(v.MountPoint, system, StringComparison.OrdinalIgnoreCase));
        Assert.All(volumesOfWindows, v =>
        {
            Assert.Null(v.Label);
            Assert.Null(v.FileSystem);
            Assert.Null(v.Serial);
        });
    }
}
