using System.Diagnostics.CodeAnalysis;

namespace Gizlet.Core.Store;

/// <summary>
/// A gizlet's key: <c>github.com/&lt;owner&gt;/&lt;repo&gt;</c> for one GitHub Actions publishes, or
/// <c>gizlet.io/&lt;owner&gt;/&lt;slug&gt;</c> for a hosted one its developer uploads. A key is an
/// identity, not an address: a hosted key stays <c>gizlet.io</c> on every mirror, so it is never
/// rewritten to the active site.
/// </summary>
public sealed record RepoKey
{
    public const string GitHubHost = "github.com";
    public const string HostedHost = "gizlet.io";

    RepoKey(string host, string owner, string name)
    {
        Host = host;
        Owner = owner;
        Name = name;
    }

    /// <summary><c>github.com</c> or <c>gizlet.io</c>.</summary>
    public string Host { get; }

    /// <summary>The GitHub owner, or the handle of the account that made a hosted gizlet.</summary>
    public string Owner { get; }

    /// <summary>The repository, or a hosted gizlet's slug.</summary>
    public string Name { get; }

    public bool IsHosted => Host == HostedHost;

    /// <summary>The key, as the Store and <c>origins.json</c> write it.</summary>
    public override string ToString() => $"{Host}/{Owner}/{Name}";

    /// <summary>The key as an API path, each part escaped: <c>gizlet.io/idy/rocket-snail</c>.</summary>
    public string ApiPath => string.Join('/', new[] { Host, Owner, Name }.Select(Uri.EscapeDataString));

    /// <summary>
    /// How a key reads where its source is shown: <c>owner/repo</c> for GitHub, the whole key for a
    /// hosted gizlet, which has no repository.
    /// </summary>
    public string Display => IsHosted ? ToString() : $"{Owner}/{Name}";

    public static bool TryParse(string? text, [NotNullWhen(true)] out RepoKey? key)
    {
        key = null;
        if (text is null) return false;
        var parts = text.Split('/');
        if (parts.Length != 3 || parts[0] is not (GitHubHost or HostedHost)) return false;
        if (!IsPart(parts[1]) || !IsPart(parts[2])) return false;
        // Hosted keys are stored in lower case; one in another case is not the same gizlet's.
        if (parts[0] == HostedHost && (parts[1].Any(char.IsAsciiLetterUpper) || parts[2].Any(char.IsAsciiLetterUpper))) return false;
        key = new RepoKey(parts[0], parts[1], parts[2]);
        return true;
    }

    public static RepoKey Parse(string text) =>
        TryParse(text, out var key) ? key : throw new GizletException(GizletError.StoreUnavailable, $"not a repository: {text}");

    /// <summary>A hosted gizlet's key from its owner's handle and its slug, both lower-cased.</summary>
    public static RepoKey Hosted(string owner, string slug) => Parse($"{HostedHost}/{owner.ToLowerInvariant()}/{slug.ToLowerInvariant()}");

    /// <summary>
    /// A slug as GitHub names repositories: <c>[A-Za-z0-9._-]</c>, 1 to 100 characters, not
    /// <c>.</c> or <c>..</c>.
    /// </summary>
    public static bool IsValidSlug(string? slug) =>
        slug is { Length: >= 1 and <= 100 } && slug is not ("." or "..") && slug.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');

    static bool IsPart(string part) =>
        part.Length is >= 1 and <= 100 && part is not ("." or "..") && part.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');
}
