using System.Text;

namespace Gizlet.Core.Flash;

/// <summary>
/// The boards an image's system may replace, from its second sector: a <c>GIZLET-UPDATE-MODELS-1</c>
/// line, then one device-tree model per line, as the kernel reports it (<c>Machine model:</c> in
/// <c>gizlet.log</c>). As Gizlet OS's <c>flash.ps1</c> and <c>flash.sh</c> do, an update whose second
/// sector differs from the card's must list the model the card's kernel reported; an image without
/// the list predates it and is not checked.
/// </summary>
public static class UpdateModels
{
    public const string Marker = "GIZLET-UPDATE-MODELS-1";
    public const int Offset = 512;
    public const int Bytes = 512;

    /// <summary>The models a second sector lists, or null when it has no list.</summary>
    public static IReadOnlyList<string>? Parse(ReadOnlySpan<byte> sector)
    {
        var text = Encoding.ASCII.GetString(sector).TrimEnd('\0');
        var lines = text.Split('\n');
        if (lines.Length == 0 || lines[0] != Marker) return null;
        return lines.Skip(1).Where(line => line.Length > 0).ToList();
    }

    /// <summary>Whether an image with second sector <paramref name="image"/> may update a card with <paramref name="card"/>.</summary>
    public static bool Allows(ReadOnlySpan<byte> image, ReadOnlySpan<byte> card, string? machineModel)
    {
        if (Parse(image) is not { } models || image.SequenceEqual(card)) return true;
        return machineModel is { Length: > 0 } model && !model.Contains('\n', StringComparison.Ordinal) && models.Contains(model, StringComparer.Ordinal);
    }

    /// <summary>
    /// The downloaded image that may update a card, by board: the image whose list names the card's
    /// <paramref name="machineModel"/>, the newest of several that do (by <paramref name="tags"/>), as
    /// each lists the card itself. When none does, or the model is not known, only a board the person
    /// chose among <see cref="Choices"/>; never another board's image by its name.
    /// </summary>
    /// <param name="boards">Each downloaded image's board and its list (null when the image has none).</param>
    /// <param name="tags">Each downloaded image's release, to tell the newest of several that list the model.</param>
    public static string? Pick(IReadOnlyDictionary<string, IReadOnlyList<string>?> boards, string? machineModel, string? chosen, IReadOnlyDictionary<string, string?>? tags = null)
    {
        var listing = Listing(boards, machineModel);
        if (listing.Count == 1) return listing[0];
        if (Newest(listing, tags) is { } newest) return newest;
        return chosen is not null && Choices(boards, machineModel, tags).Contains(chosen, StringComparer.Ordinal) ? chosen : null;
    }

    /// <summary>
    /// The boards a person chooses from when <see cref="Pick"/> cannot tell: none when one image (or the
    /// newest of several) names the card's model; the several that do, of the same release; with the model
    /// known, the images without a list (the others exclude it); with it unknown, every image, which the
    /// helper checks again against the card.
    /// </summary>
    public static IReadOnlyList<string> Choices(IReadOnlyDictionary<string, IReadOnlyList<string>?> boards, string? machineModel, IReadOnlyDictionary<string, string?>? tags = null)
    {
        var listing = Listing(boards, machineModel);
        if (listing.Count == 1 || Newest(listing, tags) is not null) return [];
        if (listing.Count > 1) return listing;
        return boards.Where(pair => machineModel is null || pair.Value is null).Select(pair => pair.Key).Order(StringComparer.Ordinal).ToList();
    }

    /// <summary>Of several boards whose images list the model, the one with the newest release, when exactly one is.</summary>
    static string? Newest(List<string> listing, IReadOnlyDictionary<string, string?>? tags)
    {
        if (tags is null || listing.Count < 2) return null;
        if (listing.Any(board => tags.GetValueOrDefault(board) is null)) return null;
        var best = listing.Aggregate((a, b) => GizletVersion.Compare(tags[a]!, tags[b]!) >= 0 ? a : b);
        return listing.Count(board => GizletVersion.Compare(tags[board]!, tags[best]!) == 0) == 1 ? best : null;
    }

    static List<string> Listing(IReadOnlyDictionary<string, IReadOnlyList<string>?> boards, string? machineModel) => machineModel is null
        ? []
        : boards.Where(pair => pair.Value?.Contains(machineModel, StringComparer.Ordinal) == true).Select(pair => pair.Key).Order(StringComparer.Ordinal).ToList();

    /// <summary>The list of an image file, or null when it has none or cannot be read.</summary>
    public static IReadOnlyList<string>? Read(string imagePath)
    {
        try
        {
            using var image = new FileStream(imagePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (image.Length < Offset + Bytes) return null;
            var sector = new byte[Bytes];
            image.Position = Offset;
            image.ReadExactly(sector);
            return Parse(sector);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
