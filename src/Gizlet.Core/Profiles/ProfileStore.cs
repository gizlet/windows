using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Gizlet.Core.Input;

namespace Gizlet.Core.Profiles;

public sealed record Profile(string Id, string Name, DateTimeOffset CreatedAt);

public enum ThemeChoice { System, Light, Dark }

/// <summary>What one profile keeps besides its saves.</summary>
public sealed record ProfileSettings
{
    /// <summary><c>system</c>, <c>en</c>, <c>ja</c>, <c>zh-CN</c> or <c>zh-TW</c>.</summary>
    public string Language { get; init; } = "system";
    public ThemeChoice Theme { get; init; } = ThemeChoice.System;
    public IReadOnlyList<string> Favorites { get; init; } = [];
    /// <summary>App IDs, most recently started first.</summary>
    public IReadOnlyList<string> Recent { get; init; } = [];
    /// <summary>
    /// Favorites starred in the Store, by app ID, with what shows them when they are not installed on
    /// this PC: the repository, name and icon. Every one is in <see cref="Favorites"/> too.
    /// </summary>
    public IReadOnlyDictionary<string, FavoriteGizlet> StoreFavorites { get; init; } = new Dictionary<string, FavoriteGizlet>();

    /// <summary>The editor can also show uninstalled favorites with saved Store details.</summary>
    public IEnumerable<string> EditableFavorites(Func<string, bool> isInstalled) =>
        Favorites.Where(id => isInstalled(id) || StoreFavorites.ContainsKey(id));
}

/// <summary>A gizlet starred in the Store, as the Store described it.</summary>
public sealed record FavoriteGizlet
{
    public string Repo { get; init; } = "";
    public string Name { get; init; } = "";
    public Dictionary<string, string> Names { get; init; } = [];
    /// <summary><c>app</c> or <c>service</c>.</summary>
    public string Kind { get; init; } = "app";
    public string? Category { get; init; }
    public string? Color { get; init; }
    public Uri? IconUrl { get; init; }
    /// <summary>Whether it has a package for handhelds, and whether that needs a full-tier one.</summary>
    public bool Handheld { get; init; }
    public bool FullOnly { get; init; }
    /// <summary><c>dev</c> for a gizlet with only development releases, which installs follow.</summary>
    public string Channel { get; init; } = "stable";

    public string NameIn(string language) => Names.TryGetValue(language, out var name) ? name : Name;
}

sealed record DeviceSettings
{
    public string? CurrentProfile { get; init; }
}

/// <summary>
/// Local profiles: each person on this Windows account keeps their own saves, favourites and
/// settings over the shared apps. No sign-in. Switching only changes which profile is current; deleting
/// one removes its folder whole and is refused for the current one.
/// </summary>
public sealed class ProfileStore(DataLayout layout)
{
    public const int MaxNameLength = 40;
    readonly Lock gate = new();

    public event EventHandler? Changed;

    public IReadOnlyList<Profile> List()
    {
        lock (gate) return ListUnlocked();
    }

    /// <summary>The current profile; the first start creates one called <paramref name="defaultName"/>.</summary>
    public Profile Current(string defaultName = "Default")
    {
        lock (gate)
        {
            var profiles = ListUnlocked();
            var chosen = JsonFile.Read<DeviceSettings>(layout.DeviceSettings)?.CurrentProfile;
            var current = profiles.FirstOrDefault(p => p.Id == chosen) ?? profiles.FirstOrDefault();
            if (current is null) current = CreateUnlocked(defaultName, profiles);
            if (current.Id != chosen) JsonFile.Write(layout.DeviceSettings, new DeviceSettings { CurrentProfile = current.Id });
            return current;
        }
    }

    public Profile Create(string name)
    {
        Profile profile;
        lock (gate) profile = CreateUnlocked(name, ListUnlocked());
        Changed?.Invoke(this, EventArgs.Empty);
        return profile;
    }

    public void Rename(string id, string name)
    {
        lock (gate)
        {
            var profiles = ListUnlocked();
            var profile = profiles.FirstOrDefault(p => p.Id == id) ?? throw new GizletException(GizletError.ProfileNotFound, id);
            name = CheckName(name, profiles.Where(p => p.Id != id));
            JsonFile.Write(ProfileFile(id), profile with { Name = name });
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Switch(string id)
    {
        lock (gate)
        {
            if (ListUnlocked().All(p => p.Id != id)) throw new GizletException(GizletError.ProfileNotFound, id);
            JsonFile.Write(layout.DeviceSettings, new DeviceSettings { CurrentProfile = id });
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Deletes a profile that is not current, with all its saves and settings.</summary>
    public void Delete(string id)
    {
        lock (gate)
        {
            var profiles = ListUnlocked();
            if (profiles.All(p => p.Id != id)) throw new GizletException(GizletError.ProfileNotFound, id);
            if (profiles.Count == 1) throw new GizletException(GizletError.ProfileLast, id);
            if (JsonFile.Read<DeviceSettings>(layout.DeviceSettings)?.CurrentProfile == id) throw new GizletException(GizletError.ProfileCurrent, id);
            // Renamed first, so a deletion cut short never leaves a half profile listed.
            var trash = Path.Combine(layout.Profiles, ".trash", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.GetDirectoryName(trash)!);
            Directory.Move(layout.Profile(id), trash);
            Directory.Delete(trash, recursive: true);
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public ProfileSettings Settings(string id) =>
        Normalize(JsonFile.Read<ProfileSettings>(layout.ProfileSettings(id)) ?? new ProfileSettings());

    static ProfileSettings Normalize(ProfileSettings settings)
    {
        return settings with
        {
            Language = ProfileLanguage.Normalize(settings.Language),
            Favorites = settings.Favorites.Where(Packages.PackageManifest.IsValidId).Distinct().ToList(),
            Recent = settings.Recent.Where(Packages.PackageManifest.IsValidId).Distinct().Take(50).ToList(),
            StoreFavorites = (settings.StoreFavorites ?? new Dictionary<string, FavoriteGizlet>())
                .Where(pair => Packages.PackageManifest.IsValidId(pair.Key) && settings.Favorites.Contains(pair.Key) && pair.Value.Repo.Length > 0)
                .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal),
        };
    }

    /// <summary>Every profile's Store favorites, by app ID: what the handheld package cache keeps.</summary>
    public IReadOnlyDictionary<string, FavoriteGizlet> AllStoreFavorites()
    {
        var all = new Dictionary<string, FavoriteGizlet>(StringComparer.Ordinal);
        foreach (var profile in List())
        {
            foreach (var (id, favorite) in Settings(profile.Id).StoreFavorites) all.TryAdd(id, favorite);
        }
        return all;
    }

    public void SaveSettings(string id, ProfileSettings settings)
    {
        lock (gate)
        {
            if (!Directory.Exists(layout.Profile(id))) throw new GizletException(GizletError.ProfileNotFound, id);
            JsonFile.Write(layout.ProfileSettings(id), settings);
        }
    }

    /// <summary>Only the slots still editable in both the draft and the current profile can move.</summary>
    public ProfileSettings SaveFavoriteOrder(string id, IEnumerable<string> draft, IReadOnlySet<string> installed)
    {
        lock (gate)
        {
            if (JsonFile.Read<DeviceSettings>(layout.DeviceSettings)?.CurrentProfile != id)
                throw new GizletException(GizletError.ProfileNotFound, id);

            // Read strictly and patch just the order. Keep even details saved by a newer Launcher.
            var path = layout.ProfileSettings(id);
            var document = JsonNode.Parse(File.ReadAllText(path))?.AsObject() ?? throw new JsonException();
            var latest = Normalize(document.Deserialize<ProfileSettings>(JsonFile.Options) ?? throw new JsonException());
            var wanted = draft.Intersect(latest.EditableFavorites(installed.Contains), StringComparer.Ordinal).ToArray();
            var slots = wanted.ToHashSet(StringComparer.Ordinal);
            var index = 0;
            var next = latest.Favorites.Select(app => slots.Contains(app) ? wanted[index++] : app).ToList();
            if (next.SequenceEqual(latest.Favorites)) return latest;

            document["favorites"] = JsonSerializer.SerializeToNode(next);
            JsonFile.Write(path, document);
            return latest with { Favorites = next };
        }
    }

    /// <summary>The app's save folder in the profile, created if needed.</summary>
    public string SaveDirectory(string profileId, string appId)
    {
        var directory = layout.Saves(profileId, appId);
        Directory.CreateDirectory(directory);
        return directory;
    }

    /// <summary>The profile's key and controller mapping, or the defaults.</summary>
    public InputMapping Input(string id)
    {
        try
        {
            return InputMapping.Parse(File.ReadAllText(layout.ProfileInput(id))) ?? InputMapping.Defaults();
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException or IOException or UnauthorizedAccessException)
        {
            return InputMapping.Defaults();
        }
    }

    /// <summary>Writes the mapping, or removes the file when it is the default one.</summary>
    public void SaveInput(string id, InputMapping input)
    {
        ArgumentNullException.ThrowIfNull(input);
        lock (gate)
        {
            if (!Directory.Exists(layout.Profile(id))) throw new GizletException(GizletError.ProfileNotFound, id);
            if (input.Equals(InputMapping.Defaults())) File.Delete(layout.ProfileInput(id));
            else JsonFile.WriteText(layout.ProfileInput(id), input.Render());
        }
    }

    /// <summary><c>GIZLET_INPUT_CONFIG</c> for the apps the profile opens: the mapping's path, when it has one.</summary>
    public string? InputConfigPath(string id) => File.Exists(layout.ProfileInput(id)) ? layout.ProfileInput(id) : null;

    string ProfileFile(string id) => Path.Combine(layout.Profile(id), "profile.json");

    List<Profile> ListUnlocked()
    {
        var profiles = new List<Profile>();
        if (!Directory.Exists(layout.Profiles)) return profiles;
        foreach (var directory in Directory.EnumerateDirectories(layout.Profiles))
        {
            var id = Path.GetFileName(directory);
            if (id.StartsWith('.')) continue;
            try
            {
                DataLayout.CheckProfileId(id);
            }
            catch (ArgumentException)
            {
                continue;
            }
            if (JsonFile.Read<Profile>(ProfileFile(id)) is { } profile && profile.Id == id && !string.IsNullOrWhiteSpace(profile.Name))
            {
                profiles.Add(profile);
            }
        }
        profiles.Sort((a, b) => a.CreatedAt != b.CreatedAt ? a.CreatedAt.CompareTo(b.CreatedAt) : string.CompareOrdinal(a.Id, b.Id));
        return profiles;
    }

    Profile CreateUnlocked(string name, IEnumerable<Profile> others)
    {
        name = CheckName(name, others);
        var id = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(6));
        var profile = new Profile(id, name, DateTimeOffset.UtcNow);
        Directory.CreateDirectory(Path.Combine(layout.Profile(id), "apps"));
        JsonFile.Write(ProfileFile(id), profile);
        return profile;
    }

    static string CheckName(string name, IEnumerable<Profile> others)
    {
        name = name.Trim();
        if (name.Length is 0 or > MaxNameLength || name.Any(char.IsControl)) throw new GizletException(GizletError.ProfileBadName, name);
        if (others.Any(p => StringComparer.CurrentCultureIgnoreCase.Equals(p.Name, name))) throw new GizletException(GizletError.ProfileBadName, name);
        return name;
    }
}
