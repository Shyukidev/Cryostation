using System.Runtime.Versioning;
using System.Security;
using Microsoft.Win32;

namespace Launcher.Infrastructure.GameLibrary;

public sealed record SteamRootSearchResult(IReadOnlyList<string> Roots, int WarningCount);

public interface ISteamRootLocator
{
    SteamRootSearchResult FindRoots();
}

/// <summary>
/// Reads Steam's folder from the registry, read-only. The machine-wide <c>InstallPath</c>
/// (written by Steam's installer, under HKLM, which a standard user cannot change) comes first, in
/// the 32-bit and then the 64-bit view; the per-user <c>SteamPath</c> (under HKCU, which any
/// program of the user can change) comes last (ADR 0012). Duplicates are dropped; the order is kept.
/// </summary>
public sealed class WindowsSteamRootLocator : ISteamRootLocator
{
    /// <summary>The registry values asked for, in order: hive, view, key, value.</summary>
    [SupportedOSPlatform("windows")]
    internal static IReadOnlyList<(RegistryHive Hive, RegistryView View, string Key, string Value)> Sources() =>
    [
        (RegistryHive.LocalMachine, RegistryView.Registry32, @"Software\Valve\Steam", "InstallPath"),
        (RegistryHive.LocalMachine, RegistryView.Registry64, @"Software\Valve\Steam", "InstallPath"),
        (RegistryHive.CurrentUser, RegistryView.Default, @"Software\Valve\Steam", "SteamPath")
    ];

    private readonly Func<RegistryHive, RegistryView, string, string, object?>? _readValue;

    public WindowsSteamRootLocator()
    {
    }

    /// <param name="readValue">Reads one registry value; for tests. Exceptions count as warnings.</param>
    internal WindowsSteamRootLocator(Func<RegistryHive, RegistryView, string, string, object?> readValue)
    {
        _readValue = readValue;
    }

    public SteamRootSearchResult FindRoots()
    {
        if (!OperatingSystem.IsWindows())
        {
            return new SteamRootSearchResult([], 0);
        }

        return FindWindowsRoots();
    }

    [SupportedOSPlatform("windows")]
    private SteamRootSearchResult FindWindowsRoots()
    {
        var roots = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var warnings = 0;
        foreach (var (hive, view, key, value) in Sources())
        {
            try
            {
                if ((_readValue ?? ReadRegistryValue)(hive, view, key, value) is not string root || string.IsNullOrWhiteSpace(root))
                {
                    continue;
                }

                var fullPath = Path.GetFullPath(root);
                if (seen.Add(fullPath))
                {
                    roots.Add(fullPath);
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException or ArgumentException or NotSupportedException)
            {
                warnings++;
            }
        }

        return new SteamRootSearchResult(roots, warnings);
    }

    [SupportedOSPlatform("windows")]
    private static object? ReadRegistryValue(RegistryHive hive, RegistryView view, string subKeyPath, string valueName)
    {
        using var baseKey = RegistryKey.OpenBaseKey(hive, view);
        using var key = baseKey.OpenSubKey(subKeyPath);
        return key?.GetValue(valueName);
    }
}
