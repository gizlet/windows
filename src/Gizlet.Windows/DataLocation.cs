using Gizlet.Core;
using Microsoft.Win32;

namespace Gizlet.Windows;

/// <summary>
/// Persists the user's chosen Gizlet data folder in <c>HKCU\Software\Gizlet\Launcher</c> (<c>DataDir</c>),
/// surviving installs, updates, uninstalls, and manual deletion of the old default folder on <c>C:</c>.
/// </summary>
public static class DataLocation
{
    internal const string DefaultKeyPath = @"Software\Gizlet\Launcher";
    const string ValueName = "DataDir";

    public static string? ReadCustomRoot(string keyPath = DefaultKeyPath)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(keyPath);
            return key?.GetValue(ValueName) is string value && !string.IsNullOrWhiteSpace(value)
                ? value.Trim()
                : null;
        }
        catch (Exception e) when (e is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return null;
        }
    }

    /// <summary>
    /// Saves a custom data folder for this Windows user, or removes the override when <paramref name="path"/>
    /// is blank or equals <paramref name="defaultFallbackRoot"/> (defaults to <c>%LOCALAPPDATA%\Gizlet</c>).
    /// </summary>
    public static void SaveCustomRoot(string? path, string keyPath = DefaultKeyPath, string? defaultFallbackRoot = null)
    {
        using var key = Registry.CurrentUser.CreateSubKey(keyPath);
        if (string.IsNullOrWhiteSpace(path))
        {
            key.DeleteValue(ValueName, throwOnMissingValue: false);
            return;
        }
        if (!DataLayout.IsUsableCustomRoot(path))
            throw new ArgumentException($"Not a usable custom data folder: {path}", nameof(path));
        var normalized = DataLayout.NormalizeDirectoryPath(path);
        var defaultRoot = DataLayout.NormalizeDirectoryPath(defaultFallbackRoot ?? DataLayout.DefaultFallbackRoot);
        if (string.Equals(normalized, defaultRoot, StringComparison.OrdinalIgnoreCase))
        {
            key.DeleteValue(ValueName, throwOnMissingValue: false);
            return;
        }
        key.SetValue(ValueName, normalized, RegistryValueKind.String);
    }
}
