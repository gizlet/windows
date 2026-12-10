using System.Runtime.InteropServices;
using Gizlet.Core.Library;
using Gizlet.Core.Packages;
using Gizlet.Core.Profiles;

namespace Gizlet.Core.Tests;

public class LibraryTests
{
    static bool NotRunning(string id) => false;

    [Fact]
    public void InstallsReplacesAndUninstallsKeepingEveryProfilesSaves()
    {
        using var temp = new TempDirectory();
        var layout = new DataLayout(temp.Combine("data"));
        var library = new AppLibrary(layout, new WindowsTarget(Architecture.X64));
        var profiles = new ProfileStore(layout);
        var first = profiles.Current();
        var second = profiles.Create("Second");

        var installed = library.Install(new TestPackage().WriteTo(temp.Combine("in")), new AppOrigin("github.com/a/b", 1, "v1.0.0"), NotRunning);
        Assert.Equal("1.0.0", installed.Manifest.Version);
        Assert.Equal(1, installed.Origin?.RepositoryId);
        File.WriteAllText(Path.Combine(profiles.SaveDirectory(first.Id, installed.Id), "save.txt"), "first");
        File.WriteAllText(Path.Combine(profiles.SaveDirectory(second.Id, installed.Id), "save.txt"), "second");

        var updated = library.Install(new TestPackage { Version = "1.1.0" }.WriteTo(temp.Combine("in")), new AppOrigin("github.com/a/b", 1, "v1.1.0"), NotRunning);
        Assert.Equal("1.1.0", updated.Manifest.Version);
        Assert.Single(library.List());

        library.Uninstall(installed.Id, NotRunning);
        Assert.Empty(library.List());
        Assert.Null(library.Find(installed.Id));
        Assert.Equal("first", File.ReadAllText(Path.Combine(layout.Saves(first.Id, installed.Id), "save.txt")));
        Assert.Equal("second", File.ReadAllText(Path.Combine(layout.Saves(second.Id, installed.Id), "save.txt")));
    }

    [Fact]
    public void ABadPackageLeavesTheInstalledAppAlone()
    {
        using var temp = new TempDirectory();
        var layout = new DataLayout(temp.Combine("data"));
        var library = new AppLibrary(layout, new WindowsTarget(Architecture.X64));
        library.Install(new TestPackage().WriteTo(temp.Combine("in")), null, NotRunning);
        var broken = new TestPackage { Version = "2.0.0" };
        broken.WrongChecksums["bin/test.exe"] = new string('0', 64);
        Assert.Throws<GizletException>(() => library.Install(broken.WriteTo(temp.Combine("in")), null, NotRunning));
        Assert.Equal("1.0.0", library.Find("io.gizlet.test")?.Manifest.Version);
        Assert.False(Directory.Exists(Path.Combine(layout.Apps, ".staging")) && Directory.EnumerateFileSystemEntries(Path.Combine(layout.Apps, ".staging")).Any());
    }

    [Fact]
    public void ReplacesAnotherRepositorysAppAndRefusesRunningApps()
    {
        using var temp = new TempDirectory();
        var layout = new DataLayout(temp.Combine("data"));
        var library = new AppLibrary(layout, new WindowsTarget(Architecture.X64));
        library.Install(new TestPackage().WriteTo(temp.Combine("in")), new AppOrigin("github.com/a/b", 1, "v1.0.0") { Channel = "dev" }, NotRunning);
        var saves = layout.Saves("0123456789ab", "io.gizlet.test");
        Directory.CreateDirectory(saves);
        File.WriteAllText(Path.Combine(saves, "save.dat"), "level 9");

        // Another repository's package with the same ID replaces it, and its record replaces the other's.
        var other = library.Install(new TestPackage { Version = "9.0.0" }.WriteTo(temp.Combine("in")), new AppOrigin("github.com/other/b", 2, "v9.0.0"), NotRunning);
        Assert.Equal("9.0.0", other.Manifest.Version);
        Assert.Equal(("github.com/other/b", 2L, "v9.0.0", (string?)null), (other.Origin!.Repo, other.Origin.RepositoryId, other.Origin.Tag, other.Origin.Channel));
        Assert.Equal("level 9", File.ReadAllText(Path.Combine(saves, "save.dat")));
        // So does the first repository again.
        var back = library.Install(new TestPackage().WriteTo(temp.Combine("in")), new AppOrigin("github.com/a/b", 1, "v1.0.0"), NotRunning);
        Assert.Equal(("github.com/a/b", 1L), (back.Origin!.Repo, back.Origin.RepositoryId));

        var running = Assert.Throws<GizletException>(() =>
            library.Install(new TestPackage().WriteTo(temp.Combine("in")), new AppOrigin("github.com/a/b", 1, "v1.0.0"), _ => true));
        Assert.Equal(GizletError.AppRunning, running.Error);
        Assert.Equal(GizletError.AppRunning, Assert.Throws<GizletException>(() => library.Uninstall("io.gizlet.test", _ => true)).Error);

        // A file install replaces it and forgets where it came from; the saves stay.
        var local = library.Install(new TestPackage { Version = "3.0.0" }.WriteTo(temp.Combine("in")), null, NotRunning);
        Assert.Null(local.Origin);
        Assert.Equal("level 9", File.ReadAllText(Path.Combine(saves, "save.dat")));
    }
}

public class ProfileTests
{
    [Theory]
    [InlineData("system", "ja-JP", "ja")]
    [InlineData("system", "zh-Hant", "zh-TW")]
    [InlineData("system", "zh-HK", "zh-TW")]
    [InlineData("system", "zh-SG", "zh-CN")]
    [InlineData("system", "fr-FR", "en")]
    [InlineData("zh-TW", "en-US", "zh-TW")]
    [InlineData("ja", "zh-CN", "ja")]
    public void ResolvesTheProfileLanguage(string choice, string systemCulture, string expected)
    {
        Assert.Equal(expected, ProfileLanguage.Resolve(choice, System.Globalization.CultureInfo.GetCultureInfo(systemCulture)));
        using var temp = new TempDirectory();
        var store = new ProfileStore(new DataLayout(temp.Path));
        var profile = store.Current();
        store.SaveSettings(profile.Id, new ProfileSettings { Language = choice });
        Assert.Equal(choice, store.Settings(profile.Id).Language);
    }

    [Fact]
    public void CreatesTheFirstProfileAndKeepsSettingsApart()
    {
        using var temp = new TempDirectory();
        var store = new ProfileStore(new DataLayout(temp.Path));
        var first = store.Current("Default");
        Assert.Equal("Default", first.Name);
        Assert.Equal(first, store.Current("ignored"));

        var second = store.Create("Lin");
        store.SaveSettings(first.Id, new ProfileSettings { Language = "zh-CN", Theme = ThemeChoice.Dark, Favorites = ["io.gizlet.a"] });
        Assert.Empty(store.Settings(second.Id).Favorites);
        Assert.Equal("system", store.Settings(second.Id).Language);

        store.Switch(second.Id);
        Assert.Equal(second.Id, store.Current().Id);
        Assert.Equal(["io.gizlet.a"], store.Settings(first.Id).Favorites);
        Assert.Equal(ThemeChoice.Dark, store.Settings(first.Id).Theme);
    }

    [Fact]
    public void ProtectsTheCurrentAndLastProfile()
    {
        using var temp = new TempDirectory();
        var store = new ProfileStore(new DataLayout(temp.Path));
        var first = store.Current();
        Assert.Equal(GizletError.ProfileLast, Assert.Throws<GizletException>(() => store.Delete(first.Id)).Error);
        var second = store.Create("Second");
        Assert.Equal(GizletError.ProfileCurrent, Assert.Throws<GizletException>(() => store.Delete(first.Id)).Error);
        Assert.Equal(GizletError.ProfileBadName, Assert.Throws<GizletException>(() => store.Create("second")).Error);
        Assert.Equal(GizletError.ProfileBadName, Assert.Throws<GizletException>(() => store.Create("  ")).Error);
        store.Rename(second.Id, "Renamed");
        store.Delete(second.Id);
        Assert.Single(store.List());
    }

    [Fact]
    public void IgnoresUnsafeIdsInSettings()
    {
        using var temp = new TempDirectory();
        var layout = new DataLayout(temp.Path);
        var store = new ProfileStore(layout);
        var profile = store.Current();
        File.WriteAllText(layout.ProfileSettings(profile.Id), """{"language":"fr","favorites":["../../x","io.gizlet.ok"]}""");
        var settings = store.Settings(profile.Id);
        Assert.Equal("system", settings.Language);
        Assert.Equal(["io.gizlet.ok"], settings.Favorites);
        Assert.Throws<ArgumentException>(() => layout.Saves(profile.Id, "..\\..\\x"));
        Assert.Throws<ArgumentException>(() => layout.Profile(".."));
    }
}
