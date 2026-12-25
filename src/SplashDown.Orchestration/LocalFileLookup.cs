namespace SplashDown.Orchestration;

/// <summary>One local file match returned to the Live actor.</summary>
public sealed record FileLookupEntry(
    string Name,
    string Path,
    double SizeKb,
    DateTime ModifiedUtc);

/// <summary>
/// Read-only local filename lookup behind find_files. Injectable so offline
/// tests can supply their own folder roots without touching the real profile.
/// </summary>
public interface IFileLookup
{
    IReadOnlyList<FileLookupEntry> Find(string folder, string query);
}

/// <summary>
/// Pure C# local lookup over the user's Downloads, Documents, Desktop and
/// Pictures folders. Recursive scan is capped (2500 files / 2 seconds) and
/// returns up to the 10 newest filename matches, all query tokens required
/// (case-insensitive).
/// </summary>
public sealed class LocalFileLookup : IFileLookup
{
    public const int DefaultMaxScannedFiles = 2500;
    public const int MaxResults = 10;
    public static readonly TimeSpan DefaultScanBudget = TimeSpan.FromSeconds(2);

    private static readonly string[] AllowedFolders =
    [
        "downloads",
        "documents",
        "desktop",
        "pictures"
    ];

    private readonly Func<string, string?> _folderResolver;
    private readonly int _maxScannedFiles;
    private readonly TimeSpan _scanBudget;

    public LocalFileLookup(
        Func<string, string?>? folderResolver = null,
        int maxScannedFiles = DefaultMaxScannedFiles,
        TimeSpan? scanBudget = null)
    {
        if (maxScannedFiles <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxScannedFiles));
        }

        _folderResolver = folderResolver ?? ResolveDefaultFolder;
        _maxScannedFiles = maxScannedFiles;
        _scanBudget = scanBudget ?? DefaultScanBudget;
        if (_scanBudget <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(scanBudget));
        }
    }

    public static bool IsAllowedFolder(string? folder)
    {
        if (string.IsNullOrWhiteSpace(folder))
        {
            return true;
        }

        var normalized = folder.Trim().ToLowerInvariant();
        return Array.IndexOf(AllowedFolders, normalized) >= 0;
    }

    public static string? ResolveDefaultFolder(string folder)
    {
        if (string.IsNullOrWhiteSpace(folder))
        {
            folder = "downloads";
        }

        var normalized = folder.Trim().ToLowerInvariant();
        switch (normalized)
        {
            case "downloads":
            {
                var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                return string.IsNullOrWhiteSpace(profile)
                    ? null
                    : Path.Combine(profile, "Downloads");
            }

            case "documents":
                return NullIfEmpty(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments));

            case "desktop":
                return NullIfEmpty(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory));

            case "pictures":
                return NullIfEmpty(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures));

            default:
                return null;
        }
    }

    public IReadOnlyList<FileLookupEntry> Find(string folder, string query)
    {
        if (string.IsNullOrWhiteSpace(query) || !IsAllowedFolder(folder))
        {
            return Array.Empty<FileLookupEntry>();
        }

        var normalizedFolder = string.IsNullOrWhiteSpace(folder)
            ? "downloads"
            : folder.Trim().ToLowerInvariant();

        string? root;
        try
        {
            root = _folderResolver(normalizedFolder);
        }
        catch
        {
            return Array.Empty<FileLookupEntry>();
        }

        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
        {
            return Array.Empty<FileLookupEntry>();
        }

        var tokens = query.Split(
            (char[]?)null,
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (tokens.Length == 0)
        {
            return Array.Empty<FileLookupEntry>();
        }

        var results = new List<FileLookupEntry>();
        var scanned = 0;
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var pending = new Stack<string>();
        pending.Push(root);

        while (pending.Count > 0 &&
               scanned < _maxScannedFiles &&
               stopwatch.Elapsed < _scanBudget)
        {
            var directory = pending.Pop();

            string[] files;
            try
            {
                files = Directory.GetFiles(directory);
            }
            catch
            {
                files = Array.Empty<string>();
            }

            foreach (var file in files)
            {
                if (scanned >= _maxScannedFiles || stopwatch.Elapsed >= _scanBudget)
                {
                    break;
                }

                scanned++;
                var name = Path.GetFileName(file);
                if (!MatchesAllTokens(name, tokens))
                {
                    continue;
                }

                try
                {
                    var info = new FileInfo(file);
                    if (!info.Exists)
                    {
                        continue;
                    }

                    results.Add(new FileLookupEntry(
                        info.Name,
                        info.FullName,
                        info.Length / 1024d,
                        info.LastWriteTimeUtc));
                }
                catch
                {
                    // A file that vanishes mid-scan is simply skipped.
                }
            }

            if (scanned >= _maxScannedFiles || stopwatch.Elapsed >= _scanBudget)
            {
                break;
            }

            string[] subdirectories;
            try
            {
                subdirectories = Directory.GetDirectories(directory);
            }
            catch
            {
                subdirectories = Array.Empty<string>();
            }

            foreach (var subdirectory in subdirectories)
            {
                if (stopwatch.Elapsed >= _scanBudget)
                {
                    break;
                }

                pending.Push(subdirectory);
            }
        }

        return results
            .OrderByDescending(entry => entry.ModifiedUtc)
            .ThenBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase)
            .Take(MaxResults)
            .ToArray();
    }

    private static bool MatchesAllTokens(string name, string[] tokens)
    {
        foreach (var token in tokens)
        {
            if (!name.Contains(token, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    private static string? NullIfEmpty(string? value)
    {
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }
}
