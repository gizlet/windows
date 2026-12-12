using System.Text.Json.Nodes;
using Gizlet.Core.Profiles;

namespace Gizlet.Core.Tests;

public class FavoriteOrderTests
{
    const string A = "io.gizlet.a", B = "io.gizlet.b", C = "io.gizlet.c", Hidden = "io.gizlet.hidden";

    [Fact]
    public void DraftIncludesUninstalledStoreFavoritesAndOnlySavesTheOrder()
    {
        using var temp = new TempDirectory();
        var layout = new DataLayout(temp.Path);
        var store = new ProfileStore(layout);
        var profile = store.Current();
        var path = layout.ProfileSettings(profile.Id);
        File.WriteAllText(path, """
            {"language":"ja","recent":["io.gizlet.b"],"other":42,
             "favorites":["io.gizlet.a","io.gizlet.hidden","io.gizlet.b","io.gizlet.c"],
             "store_favorites":{"io.gizlet.c":{"repo":"github.com/owner/c","handheld":true,"channel":"dev",
                 "names":{"ja":"シー"},"icon_url":"https://example.com/icon.png","extra":true}}}
            """);
        var before = JsonNode.Parse(File.ReadAllText(path))!;
        var installed = new HashSet<string>([B, A]);
        var original = store.Settings(profile.Id);
        var draft = original.EditableFavorites(installed.Contains).ToList();
        Assert.Equal([A, B, C], draft);
        draft.RemoveAt(2);
        draft.Insert(0, C);
        Assert.Equal([A, Hidden, B, C], original.Favorites);
        Assert.True(JsonNode.DeepEquals(before, JsonNode.Parse(File.ReadAllText(path))));

        var saved = store.SaveFavoriteOrder(profile.Id, draft, installed);
        Assert.Equal([C, Hidden, A, B], saved.Favorites);
        var restarted = new ProfileStore(layout);
        Assert.Equal(saved.Favorites, restarted.Settings(profile.Id).Favorites);
        Assert.Equal("シー", restarted.AllStoreFavorites()[C].NameIn("ja"));
        before["favorites"] = new JsonArray(C, Hidden, A, B);
        Assert.True(JsonNode.DeepEquals(before, JsonNode.Parse(File.ReadAllText(path))));
    }

    [Fact]
    public void OnlyCommonEditableSlotsMoveWhenMembershipOrVisibilityChanged()
    {
        using var temp = new TempDirectory();
        var store = new ProfileStore(new DataLayout(temp.Path));
        var id = store.Current().Id;
        const string removed = "io.gizlet.removed", added = "io.gizlet.new";
        store.SaveSettings(id, new ProfileSettings { Favorites = [A, Hidden, removed, B, C] });
        var draft = store.Settings(id).EditableFavorites(app => app != Hidden).Reverse().ToList();

        // B was uninstalled, Hidden reinstalled, and a new favorite took a slot in the middle.
        store.SaveSettings(id, new ProfileSettings { Favorites = [A, added, Hidden, B, C], Recent = [C], Theme = ThemeChoice.Dark });
        var saved = store.SaveFavoriteOrder(id, draft, new HashSet<string>([A, added, Hidden, C, removed]));
        Assert.Equal([C, added, Hidden, B, A], saved.Favorites);
        Assert.Equal([C], saved.Recent);
        Assert.Equal(ThemeChoice.Dark, saved.Theme);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(300)]
    public void HandlesShortAndLongListsWithoutAddingOrDuplicatingFavorites(int count)
    {
        using var temp = new TempDirectory();
        var store = new ProfileStore(new DataLayout(temp.Path));
        var id = store.Current().Id;
        var ids = Enumerable.Range(0, count).Select(i => $"io.gizlet.app{i}").ToList();
        store.SaveSettings(id, new ProfileSettings { Favorites = ids });
        var reversed = ids.AsEnumerable().Reverse().ToList();
        var saved = store.SaveFavoriteOrder(id, [.. reversed, .. reversed, Hidden], ids.ToHashSet());
        Assert.Equal(reversed, saved.Favorites);
        Assert.Equal(reversed, store.Settings(id).Favorites);
    }

    [Fact]
    public void AStaleDialogCannotWriteAfterSwitchingProfiles()
    {
        using var temp = new TempDirectory();
        var store = new ProfileStore(new DataLayout(temp.Path));
        var first = store.Current().Id;
        var second = store.Create("Other").Id;
        store.SaveSettings(first, new ProfileSettings { Favorites = [A, B] });
        store.SaveSettings(second, new ProfileSettings { Favorites = [A, B, C] });
        store.Switch(second);
        Assert.Throws<GizletException>(() => store.SaveFavoriteOrder(first, [B, A], new HashSet<string>([A, B])));
        Assert.Equal([A, B], store.Settings(first).Favorites);
        Assert.Equal([A, B, C], store.Settings(second).Favorites);
    }

    [Fact]
    public void FailedSaveLeavesTheDraftReadyForRetry()
    {
        using var temp = new TempDirectory();
        var layout = new DataLayout(temp.Path);
        var store = new ProfileStore(layout);
        var id = store.Current().Id;
        store.SaveSettings(id, new ProfileSettings { Favorites = [A, B] });
        var installed = new HashSet<string>([A, B]);
        var draft = new List<string> { B, A };
        using (File.Open(layout.ProfileSettings(id), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.ThrowsAny<IOException>(() => store.SaveFavoriteOrder(id, draft, installed));
        Assert.Equal([A, B], store.Settings(id).Favorites);
        store.SaveFavoriteOrder(id, draft, installed);
        Assert.Equal([B, A], store.Settings(id).Favorites);
    }
}
