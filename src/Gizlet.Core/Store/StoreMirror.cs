namespace Gizlet.Core.Store;

public sealed class StoreMirror(DataLayout layout)
{
    public const string OfficialDomain = "gizlet.io";
    string PathName => Path.Combine(layout.Store, "mirror.json");

    public static string? Domain(string input)
    {
        var value = input.Trim().ToLowerInvariant();
        if (value.Length == 0) return OfficialDomain;
        if (value.Length > 253) return null;
        var labels = value.Split('.');
        if (labels.Length < 2 || !labels[^1].Any(char.IsAsciiLetter)) return null;
        foreach (var label in labels)
        {
            if (label.Length is 0 or > 63 || label.StartsWith('-') || label.EndsWith('-')
                || !label.All(character => char.IsAsciiLetterOrDigit(character) || character == '-')) return null;
        }
        return value;
    }

    public Uri Api
    {
        get
        {
            var saved = JsonFile.Read<string>(PathName);
            return saved is not null && Domain(saved) is { } domain
                ? new Uri($"https://{domain}/api/")
                : StoreClient.DefaultApi;
        }
    }

    public void Save(string domain) =>
        JsonFile.Write(PathName, Domain(domain) ?? throw new ArgumentException("Invalid mirror domain", nameof(domain)));
}
