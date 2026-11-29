using System.Globalization;

namespace Gizlet.Core.Profiles;

public static class ProfileLanguage
{
    public static string Normalize(string choice) => choice is "en" or "ja" or "zh-CN" or "zh-TW" ? choice : "system";

    public static string Resolve(string choice, CultureInfo systemCulture)
    {
        var language = Normalize(choice);
        if (language != "system") return language;

        return systemCulture.TwoLetterISOLanguageName switch
        {
            "ja" => "ja",
            "zh" => Chinese(systemCulture.Name),
            _ => "en",
        };
    }

    static string Chinese(string name)
    {
        var parts = name.Split('-');
        if (parts.Contains("Hant", StringComparer.OrdinalIgnoreCase)) return "zh-TW";
        if (parts.Contains("Hans", StringComparer.OrdinalIgnoreCase)) return "zh-CN";
        return parts.Any(part => part is "TW" or "HK" or "MO") ? "zh-TW" : "zh-CN";
    }
}
