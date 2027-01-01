namespace Gizlet.Core.Tests;

public class LocalTransferScanTests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    static string TempDir()
    {
        var path = Path.Combine(Path.GetTempPath(), $"gizlet-scan-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    [Fact]
    public void ScansMixedFilesNestedFoldersAndMaximalLeafEmptyDirectories()
    {
        var root = TempDir();
        try
        {
            var topFile = Path.Combine(root, "readme.txt");
            File.WriteAllBytes(topFile, new byte[12]);

            var folder = Path.Combine(root, "Games");
            Directory.CreateDirectory(Path.Combine(folder, "GBA", "Saves"));
            Directory.CreateDirectory(Path.Combine(folder, "EmptyParent", "EmptyChild"));
            Directory.CreateDirectory(Path.Combine(folder, "SoloEmpty"));
            File.WriteAllBytes(Path.Combine(folder, "GBA", "rom.gba"), new byte[100]);

            var plan = LocalTransferScan.Build([topFile, folder], Ct);

            Assert.Equal(2, plan.Roots.Count);
            Assert.Equal(112, plan.TotalBytes);
            Assert.Equal(["readme.txt", "Games/GBA/rom.gba"], plan.Files.Select(f => f.RelativePath));
            Assert.Equal([12L, 100L], plan.Files.Select(f => f.Size));
            // EmptyParent has a valid empty child, so only EmptyParent/EmptyChild is emitted;
            // GBA has rom.gba AND an empty sibling Saves, so Games/GBA/Saves is emitted.
            Assert.Equal(["Games/EmptyParent/EmptyChild", "Games/GBA/Saves", "Games/SoloEmpty"], plan.EmptyDirectories);
            Assert.Empty(plan.Skipped);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void DeduplicatesOverlappingParentAndChildInputs()
    {
        var root = TempDir();
        try
        {
            var dir = Path.Combine(root, "Pack");
            var sub = Path.Combine(dir, "Sub");
            Directory.CreateDirectory(sub);
            var file = Path.Combine(sub, "data.bin");
            File.WriteAllBytes(file, new byte[42]);

            var plan = LocalTransferScan.Build([dir, sub, file, dir], Ct);

            Assert.Single(plan.Roots);
            var only = Assert.Single(plan.Files);
            Assert.Equal("Pack/Sub/data.bin", only.RelativePath);
            Assert.Equal(42, plan.TotalBytes);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void SkipsSystemJunkAndSymlinksWithoutFollowingTargets()
    {
        var root = TempDir();
        try
        {
            var outside = Path.Combine(root, "outside");
            Directory.CreateDirectory(outside);
            var secret = Path.Combine(outside, "secret.txt");
            File.WriteAllBytes(secret, new byte[999]);

            var pack = Path.Combine(root, "Upload");
            Directory.CreateDirectory(pack);
            File.WriteAllBytes(Path.Combine(pack, "keep.txt"), new byte[10]);
            File.WriteAllBytes(Path.Combine(pack, ".DS_Store"), new byte[5]);
            File.WriteAllBytes(Path.Combine(pack, "._keep.txt"), new byte[5]);
            File.WriteAllBytes(Path.Combine(pack, "Thumbs.db"), new byte[5]);
            File.WriteAllBytes(Path.Combine(pack, "desktop.ini"), new byte[5]);

            var createdLink = false;
            try
            {
                File.CreateSymbolicLink(Path.Combine(pack, "file-link.txt"), secret);
                Directory.CreateSymbolicLink(Path.Combine(pack, "dir-link"), outside);
                createdLink = true;
            }
            catch (Exception e) when (e is UnauthorizedAccessException or IOException)
            {
                // Unprivileged Windows environments without Developer Mode may forbid creating symlinks.
            }

            var plan = LocalTransferScan.Build([pack], Ct);

            var kept = Assert.Single(plan.Files);
            Assert.Equal("Upload/keep.txt", kept.RelativePath);
            Assert.Equal(10, plan.TotalBytes);
            Assert.Equal(4, plan.Skipped.Count(s => s.Reason == LocalTransferScan.ReasonSystem));
            if (createdLink)
            {
                Assert.Equal(2, plan.Skipped.Count(s => s.Reason == LocalTransferScan.ReasonLink));
                Assert.DoesNotContain(plan.Files, f => f.RelativePath.Contains("secret", StringComparison.Ordinal));
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void ValidatesPosixSegmentsAndUtf8LengthLimits()
    {
        Assert.True(LocalTransferScan.IsValidSegment("normal-file.bin", out var reason));
        Assert.Null(reason);

        Assert.False(LocalTransferScan.IsValidSegment("", out reason));
        Assert.Equal(LocalTransferScan.ReasonInvalid, reason);

        Assert.False(LocalTransferScan.IsValidSegment(".", out reason));
        Assert.Equal(LocalTransferScan.ReasonInvalid, reason);

        Assert.False(LocalTransferScan.IsValidSegment("..", out reason));
        Assert.Equal(LocalTransferScan.ReasonInvalid, reason);

        Assert.False(LocalTransferScan.IsValidSegment("a/b", out reason));
        Assert.Equal(LocalTransferScan.ReasonInvalid, reason);

        // 86 Chinese characters = 258 UTF-8 bytes (> 255).
        Assert.False(LocalTransferScan.IsValidSegment(new string('中', 86), out reason));
        Assert.Equal(LocalTransferScan.ReasonTooLong, reason);

        // 85 Chinese characters = 255 UTF-8 bytes (exact limit).
        Assert.True(LocalTransferScan.IsValidSegment(new string('中', 85), out reason));
        Assert.Null(reason);
    }

    [Fact]
    public void ThrowsLocalTransferNotFoundForMissingRootInput()
    {
        var root = TempDir();
        try
        {
            var missing = Path.Combine(root, "vanished.gba");
            var ex = Assert.Throws<LocalTransferException>(() => LocalTransferScan.Build([missing], Ct));

            Assert.Equal(LocalTransferStage.Scan, ex.Stage);
            Assert.Equal(LocalTransferFailureKind.NotFound, ex.Kind);
            Assert.Equal(Path.GetFullPath(missing), ex.LocalPath);
            Assert.Equal("vanished.gba", ex.DisplayName);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void ThrowsLocalTransferNestingTooDeepWhenExceedingMaxDepth()
    {
        if (OperatingSystem.IsWindows()) return;
        var root = TempDir();
        try
        {
            var top = Path.Combine(root, "d");
            var current = top;
            Directory.CreateDirectory(current);
            for (var i = 0; i <= LocalTransferScan.MaxDepth; i++)
            {
                current = Path.Combine(current, "a");
                Directory.CreateDirectory(current);
            }

            var ex = Assert.Throws<LocalTransferException>(() => LocalTransferScan.Build([top], Ct));
            Assert.Equal(LocalTransferStage.Scan, ex.Stage);
            Assert.Equal(LocalTransferFailureKind.NestingTooDeep, ex.Kind);
            Assert.Equal(Path.GetFullPath(current), ex.LocalPath);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
