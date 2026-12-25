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
    private const int MaxStartMenuShortcutsScanned = 2000;

    private static readonly IReadOnlyDictionary<string, string> FriendlyAliases =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["word"] = "WINWORD.EXE",
            ["ms word"] = "WINWORD.EXE",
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
            ["ms teams"] = "ms-teams.exe",
            ["vs code"] = "Code.exe",
            ["vscode"] = "Code.exe",
            ["chrome"] = "chrome.exe",
            ["edge"] = "msedge.exe",
            ["firefox"] = "firefox.exe",
            ["notepad"] = "notepad.exe",
            ["calculator"] = "calc.exe",
            ["calc"] = "calc.exe"
        };

    private static readonly IReadOnlyDictionary<string, string> StartMenuAliases =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["ms teams"] = "teams",
            ["teams"] = "teams",
            ["vs code"] = "visual studio code",
            ["vscode"] = "visual studio code",
            ["ms word"] = "word"
        };

    private readonly Func<string, string?> _appPathReader;
    private readonly Func<string, bool> _fileExists;
    private readonly IReadOnlyList<string> _startMenuRoots;

    public AppPathResolver(
        Func<string, string?>? appPathReader = null,
        Func<string, bool>? fileExists = null,
        IEnumerable<string>? startMenuRoots = null)
    {
        _appPathReader = appPathReader ?? ReadAppPathFromRegistry;
        _fileExists = fileExists ?? File.Exists;
        _startMenuRoots = NormalizeRoots(startMenuRoots ?? DefaultStartMenuRoots());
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

        var startMenuQuery = trimmed;
        if (TryNormalizeProtocolSlug(trimmed, out var normalizedSlug))
        {
            startMenuQuery = normalizedSlug;
        }
        else if (trimmed.Contains(':'))
        {
            // Unsupported URI forms (ms-settings:display, spotify:track:123)
            // are never app names and must not fall through to Start Menu.
            return false;
        }

        if (TryResolveFromRegistry(trimmed, out var resolved) ||
            (!string.Equals(startMenuQuery, trimmed, StringComparison.OrdinalIgnoreCase) &&
             TryResolveFromRegistry(startMenuQuery, out resolved)))
        {
            executablePath = resolved;
            return true;
        }

        if (TryResolveStartMenuShortcut(startMenuQuery, out var shortcutPath))
        {
            executablePath = shortcutPath;
            return true;
        }

        return false;
    }

    /// <summary>
    /// Store/PWA launch targets sometimes arrive as protocol slugs such as
    /// <c>ms-teams:</c>, <c>teams:</c>, <c>spotify:</c> or <c>whatsapp:</c>.
    /// Strips the trailing colon and turns hyphens/underscores into spaces so
    /// the Start Menu .lnk lookup can find the installed app entry. Full
    /// protocols (http/https/ms-settings) are deliberately rejected.
    /// </summary>
    private static bool TryNormalizeProtocolSlug(string value, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var trimmed = value.Trim();
        if (trimmed.Contains("://", StringComparison.Ordinal))
        {
            return false;
        }

        var trailingColon = trimmed.EndsWith(':');
        var colonIndex = trimmed.IndexOf(':');
        if (colonIndex >= 0 && colonIndex != trimmed.Length - 1)
        {
            return false;
        }

        var name = trailingColon ? trimmed[..^1] : trimmed;
        if (name.Length == 0 ||
            name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
            name.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var scheme = name.Replace('_', '-').ToLowerInvariant();
        if (scheme is "http" or "https" or "ms-settings")
        {
            return false;
        }

        // Only slug-looking values need rewriting; plain names are already
        // handled by FriendlyAliases/StartMenuAliases and token matching.
        if (!trailingColon &&
            !name.Contains('-') &&
            !name.Contains('_'))
        {
            normalized = name;
            return true;
        }

        var spaced = name.Replace('-', ' ').Replace('_', ' ');
        var parts = spaced.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
        {
            return false;
        }

        normalized = string.Join(' ', parts);
        return true;
    }

    private bool TryResolveFromRegistry(string appName, out string resolvedPath)
    {
        resolvedPath = string.Empty;
        var candidateExe = FriendlyAliases.TryGetValue(appName, out var mapped)
            ? mapped
            : appName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                ? appName
                : appName + ".exe";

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
        if (resolved is not null &&
            Path.IsPathFullyQualified(resolved) &&
            IsExePath(resolved) &&
            SafeFileExists(resolved))
        {
            resolvedPath = resolved;
            return true;
        }

        return false;
    }

    private bool TryResolveStartMenuShortcut(string appName, out string shortcutPath)
    {
        shortcutPath = string.Empty;
        if (_startMenuRoots.Count == 0)
        {
            return false;
        }

        var queryName = StartMenuAliases.TryGetValue(appName, out var alias)
            ? alias
            : appName;
        if (queryName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
            queryName.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
        {
            queryName = queryName[..^4];
        }

        var queryTokens = TokenizeName(queryName);
        if (queryTokens.Count == 0)
        {
            return false;
        }

        string? bestPath = null;
        var bestExact = false;
        var bestLength = int.MaxValue;
        var scanned = 0;

        foreach (var root in _startMenuRoots)
        {
            if (scanned >= MaxStartMenuShortcutsScanned)
            {
                break;
            }

            if (!Directory.Exists(root))
            {
                continue;
            }

            var options = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true
            };

            try
            {
                foreach (var file in Directory.EnumerateFiles(root, "*.lnk", options))
                {
                    if (scanned >= MaxStartMenuShortcutsScanned)
                    {
                        break;
                    }

                    scanned++;
                    if (!string.Equals(
                            Path.GetExtension(file),
                            ".lnk",
                            StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var fullPath = TryGetFullPath(file);
                    if (fullPath is null || !IsStrictlyInsideStartMenuRoot(fullPath))
                    {
                        continue;
                    }

                    var fileName = Path.GetFileNameWithoutExtension(fullPath);
                    var fileTokens = TokenizeName(fileName);
                    if (!ContainsAllTokens(fileTokens, queryTokens))
                    {
                        continue;
                    }

                    var exact = TokensEqual(fileTokens, queryTokens);
                    if (bestPath is null ||
                        (exact && !bestExact) ||
                        (exact == bestExact && fileName.Length < bestLength) ||
                        (exact == bestExact && fileName.Length == bestLength &&
                         string.Compare(fullPath, bestPath, StringComparison.OrdinalIgnoreCase) < 0))
                    {
                        bestPath = fullPath;
                        bestExact = exact;
                        bestLength = fileName.Length;
                    }
                }
            }
            catch (Exception ex) when (ex is IOException
                                           or UnauthorizedAccessException
                                           or System.Security.SecurityException
                                           or ArgumentException
                                           or NotSupportedException)
            {
                // Inaccessible or disappearing Start Menu folders are skipped.
            }
        }

        if (bestPath is null || !IsStrictlyInsideStartMenuRoot(bestPath))
        {
            return false;
        }

        shortcutPath = bestPath;
        return true;
    }

    private static IReadOnlyList<string> DefaultStartMenuRoots()
    {
        var roots = new List<string>(2);
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (!string.IsNullOrWhiteSpace(appData))
        {
            roots.Add(Path.Combine(
                appData,
                "Microsoft",
                "Windows",
                "Start Menu",
                "Programs"));
        }

        var programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        if (!string.IsNullOrWhiteSpace(programData))
        {
            roots.Add(Path.Combine(
                programData,
                "Microsoft",
                "Windows",
                "Start Menu",
                "Programs"));
        }

        return roots;
    }

    private static IReadOnlyList<string> NormalizeRoots(IEnumerable<string> roots)
    {
        var normalized = new List<string>();
        foreach (var root in roots)
        {
            var fullPath = TryGetFullPath(root);
            if (fullPath is null)
            {
                continue;
            }

            if (!normalized.Contains(fullPath, StringComparer.OrdinalIgnoreCase))
            {
                normalized.Add(fullPath);
            }
        }

        return normalized;
    }

    private bool IsStrictlyInsideStartMenuRoot(string path)
    {
        foreach (var root in _startMenuRoots)
        {
            if (IsStrictlyInside(root, path))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsStrictlyInside(string root, string candidate)
    {
        var fullRoot = TryGetFullPath(root);
        var fullCandidate = TryGetFullPath(candidate);
        if (fullRoot is null || fullCandidate is null)
        {
            return false;
        }

        var rootWithSeparator = fullRoot.EndsWith(Path.DirectorySeparatorChar) ||
                                fullRoot.EndsWith(Path.AltDirectorySeparatorChar)
            ? fullRoot
            : fullRoot + Path.DirectorySeparatorChar;
        return !string.Equals(fullRoot, fullCandidate, StringComparison.OrdinalIgnoreCase) &&
               fullCandidate.StartsWith(rootWithSeparator, StringComparison.OrdinalIgnoreCase);
    }

    private static string? TryGetFullPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        try
        {
            return Path.GetFullPath(path.Trim());
        }
        catch (Exception ex) when (ex is ArgumentException
                                       or NotSupportedException
                                       or PathTooLongException
                                       or System.Security.SecurityException)
        {
            return null;
        }
    }

    private static List<string> TokenizeName(string value)
    {
        var tokens = new List<string>();
        var tokenStart = -1;
        for (var index = 0; index <= value.Length; index++)
        {
            var isTokenChar = index < value.Length && char.IsLetterOrDigit(value[index]);
            if (isTokenChar)
            {
                if (tokenStart < 0)
                {
                    tokenStart = index;
                }

                continue;
            }

            if (tokenStart >= 0)
            {
                var token = value[tokenStart..index].ToLowerInvariant();
                tokens.Add(string.Equals(token, "ms", StringComparison.Ordinal)
                    ? "microsoft"
                    : token);
                tokenStart = -1;
            }
        }

        return tokens;
    }

    private static bool ContainsAllTokens(List<string> candidate, List<string> query)
    {
        foreach (var token in query)
        {
            if (!candidate.Contains(token))
            {
                return false;
            }
        }

        return true;
    }

    private static bool TokensEqual(List<string> left, List<string> right)
    {
        if (left.Count != right.Count)
        {
            return false;
        }

        for (var index = 0; index < left.Count; index++)
        {
            if (!string.Equals(left[index], right[index], StringComparison.Ordinal))
            {
                return false;
            }
        }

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
