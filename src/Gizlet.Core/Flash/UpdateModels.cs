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
    /// The downloaded image that may update a card, by board: the one image whose list names the card's
    /// <paramref name="machineModel"/>. When none or several do, or the model is not known, only a board
    /// the person chose among <see cref="Choices"/>; never another board's image by its name.
    /// </summary>
    /// <param name="boards">Each downloaded image's board and its list (null when the image has none).</param>
    public static string? Pick(IReadOnlyDictionary<string, IReadOnlyList<string>?> boards, string? machineModel, string? chosen)
    {
        var listing = Listing(boards, machineModel);
        if (listing.Count == 1) return listing[0];
        return chosen is not null && Choices(boards, machineModel).Contains(chosen, StringComparer.Ordinal) ? chosen : null;
    }

    /// <summary>
    /// The boards a person chooses from when <see cref="Pick"/> cannot tell: none when one image names the
    /// card's model; the several that do; with the model known, the images without a list (the others
    /// exclude it); with it unknown, every image, which the helper checks again against the card.
    /// </summary>
    public static IReadOnlyList<string> Choices(IReadOnlyDictionary<string, IReadOnlyList<string>?> boards, string? machineModel)
    {
        var listing = Listing(boards, machineModel);
        if (listing.Count == 1) return [];
        if (listing.Count > 1) return listing;
        return boards.Where(pair => machineModel is null || pair.Value is null).Select(pair => pair.Key).Order(StringComparer.Ordinal).ToList();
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
