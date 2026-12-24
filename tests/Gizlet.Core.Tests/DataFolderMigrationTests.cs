using Gizlet.Core.Assets;
using Gizlet.Core.Packages;

namespace Gizlet.Core.Tests;

public class DataFolderMigrationTests
{
    [Fact]
    public void ResolveRootFollowsEnvThenConfiguredThenFallback()
    {
        using var temp = new TempDirectory();
        var env = temp.Combine("env-root");
        var configured = temp.Combine("configured-root");
        var fallback = temp.Combine("fallback-root");

        // GIZLET_PREFIX overrides everything.
        Assert.Equal(DataLayout.NormalizeDirectoryPath(env), DataLayout.ResolveRoot(env, configured, fallback));

        // Valid configured custom root is used when env is empty.
        Assert.Equal(DataLayout.NormalizeDirectoryPath(configured), DataLayout.ResolveRoot(null, configured, fallback));
        Assert.Equal(DataLayout.NormalizeDirectoryPath(configured), DataLayout.ResolveRoot("   ", configured + Path.DirectorySeparatorChar, fallback));

        // Invalid configured roots (relative, UNC, drive root, forbidden) safely fall back.
        Assert.Equal(DataLayout.NormalizeDirectoryPath(fallback), DataLayout.ResolveRoot(null, "relative/path", fallback));
        Assert.Equal(DataLayout.NormalizeDirectoryPath(fallback), DataLayout.ResolveRoot(null, @"\\server\share\gizlet", fallback));
        Assert.Equal(DataLayout.NormalizeDirectoryPath(fallback), DataLayout.ResolveRoot(null, "/", fallback));
        Assert.Equal(DataLayout.NormalizeDirectoryPath(fallback), DataLayout.ResolveRoot(null, "", fallback));
    }

    [Fact]
    public void RejectsForbiddenWindowsDriveRootsAndSystemPaths()
    {
        Assert.False(DataLayout.IsUsableCustomRoot(@"C:\", userProfileOverride: @"C:\Users\alice", windowsDirOverride: @"C:\Windows"));
        Assert.False(DataLayout.IsUsableCustomRoot(@"D:\", userProfileOverride: @"C:\Users\alice", windowsDirOverride: @"C:\Windows"));
        Assert.False(DataLayout.IsUsableCustomRoot(@"C:\Windows\Gizlet", userProfileOverride: @"C:\Users\alice", windowsDirOverride: @"C:\Windows"));
        Assert.False(DataLayout.IsUsableCustomRoot(@"C:\Users\alice", userProfileOverride: @"C:\Users\alice", windowsDirOverride: @"C:\Windows"));
        Assert.False(DataLayout.IsUsableCustomRoot(@"\\nas\share\Gizlet", userProfileOverride: @"C:\Users\alice", windowsDirOverride: @"C:\Windows"));
        Assert.False(DataLayout.IsUsableCustomRoot("relative\\Gizlet", userProfileOverride: @"C:\Users\alice", windowsDirOverride: @"C:\Windows"));
    }

    [Fact]
    public void ValidatesTargetFolderOverlapProgramLinksAndContents()
    {
        using var temp = new TempDirectory();
        var current = temp.Combine("current");
        var program = temp.Combine("program");
        Directory.CreateDirectory(current);
        Directory.CreateDirectory(program);

        // Same folder, child of current, parent of current.
        Assert.Equal(DataFolderError.SameAsCurrent, DataFolderMigration.ValidateTarget(current, current, program).Error);
        Assert.Equal(DataFolderError.OverlapsCurrent, DataFolderMigration.ValidateTarget(Path.Combine(current, "sub"), current, program).Error);
        Assert.Equal(DataFolderError.OverlapsCurrent, DataFolderMigration.ValidateTarget(temp.Path, current, program).Error);

        // Program folder overlap (equal, child, parent).
        Assert.Equal(DataFolderError.OverlapsProgram, DataFolderMigration.ValidateTarget(program, current, program).Error);
        Assert.Equal(DataFolderError.OverlapsProgram, DataFolderMigration.ValidateTarget(Path.Combine(program, "data"), current, program).Error);

        // Regular file at target.
        var file = temp.Combine("not-a-dir");
        File.WriteAllText(file, "x");
        Assert.Equal(DataFolderError.IsLinkOrFile, DataFolderMigration.ValidateTarget(file, current, program).Error);

        // Non-empty unrelated folder is refused.
        var unrelated = temp.Combine("photos");
        Directory.CreateDirectory(unrelated);
        File.WriteAllText(Path.Combine(unrelated, "vacation.jpg"), "img");
        Assert.Equal(DataFolderError.NotEmpty, DataFolderMigration.ValidateTarget(unrelated, current, program).Error);

        // Empty folder (existing or not yet created) -> Empty (migrate).
        var emptyExisting = temp.Combine("empty-existing");
        Directory.CreateDirectory(emptyExisting);
        var checkEmpty = DataFolderMigration.ValidateTarget(emptyExisting, current, program);
        Assert.True(checkEmpty.Ok);
        Assert.Equal(DataFolderTargetKind.Empty, checkEmpty.TargetKind);

        var fresh = temp.Combine("brand-new");
        var checkFresh = DataFolderMigration.ValidateTarget(fresh, current, program);
        Assert.True(checkFresh.Ok);
        Assert.Equal(DataFolderTargetKind.Empty, checkFresh.TargetKind);

        // Folder already containing Gizlet data (device/ or profiles/) -> ExistingData (switch without overwriting).
        var existingData = temp.Combine("existing-gizlet");
        Directory.CreateDirectory(Path.Combine(existingData, "device"));
        Directory.CreateDirectory(Path.Combine(existingData, "profiles"));
        var checkExisting = DataFolderMigration.ValidateTarget(existingData, current, program);
        Assert.True(checkExisting.Ok);
        Assert.Equal(DataFolderTargetKind.ExistingData, checkExisting.TargetKind);

        // An interrupted migration (marker still present) MUST NOT be accepted as complete ExistingData.
        var interrupted = temp.Combine("interrupted-gizlet");
        Directory.CreateDirectory(Path.Combine(interrupted, "device"));
        File.WriteAllText(Path.Combine(interrupted, DataFolderMigration.InProgressMarker), "migrating");
        Assert.Equal(DataFolderError.NotEmpty, DataFolderMigration.ValidateTarget(interrupted, current, program).Error);

        // Folder with device/ plus unrelated files is still refused.
        File.WriteAllText(Path.Combine(existingData, "notes.txt"), "unrelated");
        Assert.Equal(DataFolderError.NotEmpty, DataFolderMigration.ValidateTarget(existingData, current, program).Error);
    }

    [Fact]
    public void CopiesDataSkipsEphemeralAndSymlinksRewritesUnpackedBindingsAndCleansUpOldData()
    {
        using var temp = new TempDirectory();
        var source = temp.Combine("old-data");
        var target = temp.Combine("new-data");
        var external = temp.Combine("external-steam");
        var sourceLayout = new DataLayout(source);
        var targetLayout = new DataLayout(target);

        Directory.CreateDirectory(Path.Combine(sourceLayout.Apps, "demo-app"));
        Directory.CreateDirectory(sourceLayout.Downloads);
        Directory.CreateDirectory(sourceLayout.Updates);
        Directory.CreateDirectory(Path.Combine(sourceLayout.Device, "hosted-sessions"));
        Directory.CreateDirectory(sourceLayout.Images);
        Directory.CreateDirectory(sourceLayout.Store);
        Directory.CreateDirectory(Path.Combine(sourceLayout.Profiles, "0123456789ab", "apps", "demo-app"));
        Directory.CreateDirectory(Path.Combine(sourceLayout.UserAssets, "demo-app", "pack"));
        var internalSharedRoms = Path.Combine(sourceLayout.Device, "shared", "demo-app", "roms");
        Directory.CreateDirectory(internalSharedRoms);
        Directory.CreateDirectory(external);

        File.WriteAllText(Path.Combine(sourceLayout.Apps, "demo-app", "game.bin"), "game-payload");
        File.WriteAllText(Path.Combine(sourceLayout.Images, "os.img"), "os-image-bytes");
        File.WriteAllText(sourceLayout.DeviceSettings, """{"currentProfile":"0123456789ab"}""");
        File.WriteAllText(Path.Combine(sourceLayout.Profiles, "0123456789ab", "apps", "demo-app", "save.dat"), "save-state");
        File.WriteAllText(Path.Combine(internalSharedRoms, "level.dat"), "shared-rom");
        var unpackedFile = Path.Combine(sourceLayout.UserAssets, "demo-app", "pack", "rom.bin");
        File.WriteAllText(unpackedFile, "rom-bytes");
        File.SetAttributes(unpackedFile, File.GetAttributes(unpackedFile) | FileAttributes.ReadOnly);

        // Ephemeral files and logs must not be copied.
        File.WriteAllText(Path.Combine(sourceLayout.Downloads, "temp.part"), "partial");
        File.WriteAllText(Path.Combine(sourceLayout.Updates, "setup.exe"), "installer");
        File.WriteAllText(Path.Combine(sourceLayout.Device, "hosted-sessions", "123.json"), "{}");
        File.WriteAllText(Path.Combine(sourceLayout.Device, "launcher.log"), "live log");

        // External file linked via symlink inside device/apps must NEVER be traversed or deleted.
        var externalSecret = Path.Combine(external, "keep-me.dat");
        File.WriteAllText(externalSecret, "external-content");
        var symlinkPath = Path.Combine(sourceLayout.Apps, "demo-app", "mounted-external");
        var symlinkCreated = false;
        try
        {
            Directory.CreateSymbolicLink(symlinkPath, external);
            symlinkCreated = true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
        }

        // Persist unpacked + internal manual bindings (both inside migrated subtrees) and one external manual binding.
        var bindingsStore = new AssetBindingsStore(sourceLayout.AssetBindings);
        bindingsStore.Update(_ => new AssetBindingsFile
        {
            Apps = new Dictionary<string, Dictionary<string, AssetBinding>>(StringComparer.Ordinal)
            {
                ["demo-app"] = new Dictionary<string, AssetBinding>(StringComparer.Ordinal)
                {
                    ["pack"] = new AssetBinding { Mode = AssetBindingMode.Unpacked, Kind = AssetKind.File, Path = unpackedFile },
                    ["shared-roms"] = new AssetBinding { Mode = AssetBindingMode.Manual, Kind = AssetKind.Dir, Path = internalSharedRoms },
                    ["steam"] = new AssetBinding { Mode = AssetBindingMode.Manual, Kind = AssetKind.Dir, Path = external },
                },
            },
        });

        // Persist asset-index.json and asset-scan.json with both internal and external paths.
        new AssetIndexStore(sourceLayout.AssetIndex).Update(_ => new AssetIndexFile
        {
            Volumes = new Dictionary<string, AssetVolumeIndex>(StringComparer.Ordinal)
            {
                ["vol-1"] = new AssetVolumeIndex
                {
                    Label = "DATA",
                    Root = Path.GetPathRoot(source) ?? "/",
                    Matches = new Dictionary<string, Dictionary<string, List<AssetIndexMatch>>>(StringComparer.Ordinal)
                    {
                        ["demo-app"] = new Dictionary<string, List<AssetIndexMatch>>(StringComparer.Ordinal)
                        {
                            ["shared-roms"] =
                            [
                                new AssetIndexMatch { Path = internalSharedRoms, Root = Path.Combine(sourceLayout.Device, "shared") },
                                new AssetIndexMatch { Path = external, Root = external },
                            ],
                        },
                    },
                },
            },
        });
        new AssetScanSettingsStore(sourceLayout.AssetScanSettings).Update(_ => new AssetScanSettings
        {
            CustomRoots = [internalSharedRoms, external],
        });

        var lastProgress = (Done: -1L, Total: -1L);
        var progress = new SyncProgress<(long Done, long Total)>(p => lastProgress = p);

        DataFolderMigration.CopyData(source, target, progress: progress);

        Assert.True(lastProgress.Total > 0);
        Assert.Equal(lastProgress.Total, lastProgress.Done);
        Assert.Equal("game-payload", File.ReadAllText(Path.Combine(targetLayout.Apps, "demo-app", "game.bin")));
        Assert.Equal("os-image-bytes", File.ReadAllText(Path.Combine(targetLayout.Images, "os.img")));
        Assert.Equal("save-state", File.ReadAllText(Path.Combine(targetLayout.Profiles, "0123456789ab", "apps", "demo-app", "save.dat")));
        var copiedUnpacked = Path.Combine(targetLayout.UserAssets, "demo-app", "pack", "rom.bin");
        Assert.Equal("rom-bytes", File.ReadAllText(copiedUnpacked));
        Assert.NotEqual(0, (int)(File.GetAttributes(copiedUnpacked) & FileAttributes.ReadOnly));

        // Ephemeral dirs/logs skipped.
        Assert.False(Directory.Exists(targetLayout.Downloads));
        Assert.False(Directory.Exists(targetLayout.Updates));
        Assert.False(File.Exists(Path.Combine(targetLayout.Device, "launcher.log")));

        // Symlinked directory was NOT copied into target.
        if (symlinkCreated)
        {
            Assert.False(Directory.Exists(Path.Combine(targetLayout.Apps, "demo-app", "mounted-external")));
        }

        // Unpacked and internal manual bindings are remapped to target; external manual binding is untouched.
        var migratedBindings = new AssetBindingsStore(targetLayout.AssetBindings).Read();
        var expectedMigratedSharedRoms = Path.Combine(targetLayout.Device, "shared", "demo-app", "roms");
        Assert.Equal(copiedUnpacked, migratedBindings.Apps["demo-app"]["pack"].Path);
        Assert.Equal(expectedMigratedSharedRoms, migratedBindings.Apps["demo-app"]["shared-roms"].Path);
        Assert.Equal(external, migratedBindings.Apps["demo-app"]["steam"].Path);

        // Asset index matches and custom scan roots inside migrated subtrees are remapped too.
        var migratedIndex = new AssetIndexStore(targetLayout.AssetIndex).Read();
        var indexedMatches = migratedIndex.Volumes["vol-1"].Matches["demo-app"]["shared-roms"];
        Assert.Equal(expectedMigratedSharedRoms, indexedMatches[0].Path);
        Assert.Equal(Path.Combine(targetLayout.Device, "shared"), indexedMatches[0].Root);
        Assert.Equal(external, indexedMatches[1].Path);
        Assert.Equal(external, indexedMatches[1].Root);

        var migratedScan = new AssetScanSettingsStore(targetLayout.AssetScanSettings).Read();
        Assert.Equal<string>([expectedMigratedSharedRoms, external], migratedScan.CustomRoots);

        // Cleanup removes old data safely (including read-only unpacked assets), leaving external target intact.
        Assert.True(DataFolderMigration.CleanupOldData(source));
        Assert.False(Directory.Exists(sourceLayout.Apps));
        Assert.False(Directory.Exists(sourceLayout.Profiles));
        Assert.False(Directory.Exists(sourceLayout.UserAssets));
        Assert.True(File.Exists(externalSecret));
        Assert.Equal("external-content", File.ReadAllText(externalSecret));

        // EnsureWritable succeeds on target and cleans up its probe file.
        DataFolderMigration.EnsureWritable(target);
        Assert.Empty(Directory.GetFiles(target, ".gizlet-write-check-*"));
    }

    [Fact]
    public void RollsBackPartialTargetWhenCancelled()
    {
        using var temp = new TempDirectory();
        var source = temp.Combine("src");
        var target = temp.Combine("dst");
        Directory.CreateDirectory(Path.Combine(source, "device", "apps", "a"));
        File.WriteAllText(Path.Combine(source, "device", "apps", "a", "data.bin"), "hello");

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        Assert.ThrowsAny<OperationCanceledException>(() =>
            DataFolderMigration.CopyData(source, target, cancellationToken: cts.Token));
        Assert.False(Directory.Exists(target));
        Assert.True(File.Exists(Path.Combine(source, "device", "apps", "a", "data.bin")));
    }

    [Fact]
    public void RejectsTargetWhoseAncestorIsASymlinkIntoCurrentRootOrElsewhere()
    {
        using var temp = new TempDirectory();
        var current = temp.Combine("current");
        var currentDevice = Path.Combine(current, "device");
        var elsewhere = temp.Combine("elsewhere");
        var program = temp.Combine("program");
        Directory.CreateDirectory(currentDevice);
        Directory.CreateDirectory(elsewhere);
        Directory.CreateDirectory(program);

        var aliasToDevice = temp.Combine("alias-device");
        var aliasToElsewhere = temp.Combine("alias-elsewhere");
        var aliasToProgram = temp.Combine("alias-program");
        try
        {
            Directory.CreateSymbolicLink(aliasToDevice, currentDevice);
            Directory.CreateSymbolicLink(aliasToElsewhere, elsewhere);
            Directory.CreateSymbolicLink(aliasToProgram, program);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return;
        }

        // Empty child inside a symlink to current/device MUST be rejected as overlapping current.
        var nestedInCurrentAlias = Path.Combine(aliasToDevice, "new");
        Directory.CreateDirectory(nestedInCurrentAlias);
        Assert.Equal(DataFolderError.OverlapsCurrent, DataFolderMigration.ValidateTarget(nestedInCurrentAlias, current, program).Error);
        Assert.Throws<InvalidOperationException>(() => DataFolderMigration.CopyData(current, nestedInCurrentAlias, program));

        // Non-existent child inside a symlink to current/device MUST also be rejected.
        var freshInCurrentAlias = Path.Combine(aliasToDevice, "fresh");
        Assert.Equal(DataFolderError.OverlapsCurrent, DataFolderMigration.ValidateTarget(freshInCurrentAlias, current, program).Error);

        // Child inside a symlink to program dir MUST be rejected as overlapping program.
        Assert.Equal(DataFolderError.OverlapsProgram, DataFolderMigration.ValidateTarget(Path.Combine(aliasToProgram, "data"), current, program).Error);

        // Child inside an unrelated ancestor symlink MUST be rejected as a link.
        var nestedInElsewhereAlias = Path.Combine(aliasToElsewhere, "gizlet");
        Assert.Equal(DataFolderError.IsLinkOrFile, DataFolderMigration.ValidateTarget(nestedInElsewhereAlias, current, program).Error);
        Assert.Throws<IOException>(() => DataFolderMigration.EnsureWritable(nestedInElsewhereAlias));
    }

    [Fact]
    public void RollbackPreservesInProgressMarkerWhenPartialCleanupFailsOnWindows()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var temp = new TempDirectory();
        var current = temp.Combine("current");
        var target = temp.Combine("target");
        var targetDevice = Path.Combine(target, "device");
        Directory.CreateDirectory(current);
        Directory.CreateDirectory(targetDevice);
        var lockedPath = Path.Combine(targetDevice, "locked.bin");
        var markerPath = Path.Combine(target, DataFolderMigration.InProgressMarker);
        File.WriteAllText(lockedPath, "in-use");
        File.WriteAllText(markerPath, "migrating");

        using (new FileStream(lockedPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            DataFolderMigration.RollbackPartialTarget(target, targetExisted: true);
            Assert.True(File.Exists(markerPath));
            Assert.Equal(DataFolderError.NotEmpty, DataFolderMigration.ValidateTarget(target, current).Error);
        }

        // Once unlocked, rollback removes all partial data and the marker.
        DataFolderMigration.RollbackPartialTarget(target, targetExisted: true);
        Assert.False(File.Exists(markerPath));
        Assert.False(Directory.Exists(targetDevice));
        Assert.Equal(DataFolderTargetKind.Empty, DataFolderMigration.ValidateTarget(target, current).TargetKind);
    }

    sealed class SyncProgress<T>(Action<T> onReport) : IProgress<T>
    {
        public void Report(T value) => onReport(value);
    }
}
