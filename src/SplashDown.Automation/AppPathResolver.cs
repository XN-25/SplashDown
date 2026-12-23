using Microsoft.Win32;

namespace SplashDown.Automation;

/// <summary>
/// Resolves executable names through the Windows App Paths registry so apps
/// that are not on PATH (for example Microsoft Office) can be launched
/// directly with <c>UseShellExecute = false</c> and discrete arguments.
/// Tests inject fake registry and file-existence delegates and never touch the
/// real registry or filesystem.
/// </summary>
public sealed class AppPathResolver
{
    private const string AppPathsKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\";
    private const string Wow6432AppPathsKey =
        @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\App Paths\";

    private static readonly IReadOnlyDictionary<string, string> FriendlyAliases =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["word"] = "WINWORD.EXE",
            ["winword"] = "WINWORD.EXE",
            ["excel"] = "EXCEL.EXE",
            ["powerpoint"] = "POWERPNT.EXE",
            ["ppt"] = "POWERPNT.EXE",
            ["outlook"] = "OUTLOOK.EXE",
            ["onenote"] = "ONENOTE.EXE",
            ["access"] = "MSACCESS.EXE",
            ["publisher"] = "MSPUB.EXE",
            ["visio"] = "VISIO.EXE",
            ["teams"] = "ms-teams.exe",
            ["chrome"] = "chrome.exe",
            ["edge"] = "msedge.exe",
            ["firefox"] = "firefox.exe",
            ["notepad"] = "notepad.exe",
            ["calculator"] = "calc.exe",
            ["calc"] = "calc.exe"
        };

    private readonly Func<string, string?> _appPathReader;
    private readonly Func<string, bool> _fileExists;

    public AppPathResolver(
        Func<string, string?>? appPathReader = null,
        Func<string, bool>? fileExists = null)
    {
        _appPathReader = appPathReader ?? ReadAppPathFromRegistry;
        _fileExists = fileExists ?? File.Exists;
    }

    public static IReadOnlyDictionary<string, string> Aliases => FriendlyAliases;

    /// <summary>
    /// Resolves <paramref name="appName"/> to a fully-qualified .exe path. A
    /// rooted path that exists is accepted as-is; friendly aliases and bare
    /// executable names are looked up in HKCU/HKLM App Paths.
    /// </summary>
    public bool TryResolve(string? appName, out string executablePath)
    {
        executablePath = string.Empty;
        if (string.IsNullOrWhiteSpace(appName))
        {
            return false;
        }

        var trimmed = appName.Trim();
        if (trimmed.Length > 260 || trimmed.Contains('\0'))
        {
            return false;
        }

        if (trimmed.IndexOfAny(new[] { '\\', '/' }) >= 0 ||
            Path.IsPathFullyQualified(trimmed))
        {
            if (!Path.IsPathFullyQualified(trimmed) ||
                !IsExePath(trimmed) ||
                !SafeFileExists(trimmed))
            {
                return false;
            }

            executablePath = trimmed;
            return true;
        }

        var candidateExe = FriendlyAliases.TryGetValue(trimmed, out var mapped)
            ? mapped
            : trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                ? trimmed
                : trimmed + ".exe";

        string? raw;
        try
        {
            raw = _appPathReader(candidateExe);
        }
        catch
        {
            raw = null;
        }

        var resolved = NormalizeRegistryValue(raw);
        if (resolved is null ||
            !Path.IsPathFullyQualified(resolved) ||
            !IsExePath(resolved) ||
            !SafeFileExists(resolved))
        {
            return false;
        }

        executablePath = resolved;
        return true;
    }

    private bool SafeFileExists(string path)
    {
        try
        {
            return _fileExists(path);
        }
        catch
        {
            return false;
        }
    }

    private static bool IsExePath(string path)
    {
        return string.Equals(
            Path.GetExtension(path),
            ".exe",
            StringComparison.OrdinalIgnoreCase);
    }

    private static string? NormalizeRegistryValue(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var value = raw.Trim();
        if (value.Contains('\0'))
        {
            return null;
        }

        if (value.StartsWith('"'))
        {
            var closing = value.IndexOf('"', 1);
            if (closing <= 1)
            {
                return null;
            }

            // Registry command templates may contain a quoted executable followed
            // by switches. We never accept those switches here: only a bare
            // quoted path is a valid App Paths executable entry.
            if (!string.IsNullOrWhiteSpace(value[(closing + 1)..]))
            {
                return null;
            }

            value = value[1..closing].Trim();
        }
        else if (value.Contains('"'))
        {
            return null;
        }

        return value.Length == 0 ? null : value;
    }

    private static string? ReadAppPathFromRegistry(string exeName)
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        return ReadFromHive(Registry.CurrentUser, AppPathsKey + exeName, exeName)
               ?? ReadFromHive(Registry.LocalMachine, AppPathsKey + exeName, exeName)
               ?? ReadFromHive(Registry.LocalMachine, Wow6432AppPathsKey + exeName, exeName);
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static string? ReadFromHive(RegistryKey hive, string keyPath, string valueName)
    {
        try
        {
            using var key = hive.OpenSubKey(keyPath, writable: false);
            if (key is null)
            {
                return null;
            }

            return key.GetValue(null) as string ?? key.GetValue(valueName) as string;
        }
        catch
        {
            return null;
        }
    }
}
