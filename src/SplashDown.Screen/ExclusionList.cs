namespace SplashDown.Screen;

/// <summary>
/// Processes and titles that must never be captured. Excludes terminals,
/// editors/IDEs, OpenCode, task manager and our own SplashDown HUD/windows.
/// Additional process names may be appended via the constructor or <see cref="Append"/>.
/// </summary>
public sealed class ExclusionList
{
    private readonly object _gate = new();
    private readonly HashSet<string> _processNames = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _titleMarkers = new(StringComparer.OrdinalIgnoreCase);

    public ExclusionList(
        IEnumerable<string>? additionalProcessNames = null,
        IEnumerable<string>? additionalTitleMarkers = null)
    {
        foreach (var name in DefaultProcessNames)
        {
            _processNames.Add(NormalizeProcessName(name));
        }

        foreach (var marker in DefaultTitleMarkers)
        {
            _titleMarkers.Add(marker.Trim());
        }

        if (additionalProcessNames is not null)
        {
            foreach (var name in additionalProcessNames)
            {
                AddNormalizedProcessName(name);
            }
        }

        if (additionalTitleMarkers is not null)
        {
            foreach (var marker in additionalTitleMarkers)
            {
                AddNormalizedTitleMarker(marker);
            }
        }
    }

    public IReadOnlyList<string> DefaultProcessNames { get; } =
    [
        "opencode",
        "code",
        "codium",
        "windowsterminal",
        "cmd",
        "powershell",
        "pwsh",
        "devenv",
        "splashdown",
        "splashdown.app",
        "splashdown.hud",
        "taskmgr"
    ];

    public IReadOnlyList<string> DefaultTitleMarkers { get; } =
    [
        "SplashDown HUD",
        "SplashDown Settings",
        "SplashDown Start Guide",
        "SplashDown Setup"
    ];

    /// <summary>
    /// Common application processes (browsers, document/office apps) that must
    /// NEVER be excluded by default title markers, even if their window title
    /// happens to mention "SplashDown" (for example a browser viewing
    /// github.com/XN-25/SplashDown or Word editing a SplashDown document).
    /// Custom title markers added by the user still apply to these processes.
    /// </summary>
    public IReadOnlyList<string> DefaultNonExcludedProcesses { get; } =
    [
        "msedge",
        "chrome",
        "firefox",
        "brave",
        "opera",
        "vivaldi",
        "arc",
        "winword",
        "notepad",
        "excel",
        "powerpnt"
    ];

    public static ExclusionList Default => new();

    public IReadOnlyCollection<string> ProcessNames
    {
        get
        {
            lock (_gate)
            {
                return _processNames.ToArray();
            }
        }
    }

    public IReadOnlyCollection<string> TitleMarkers
    {
        get
        {
            lock (_gate)
            {
                return _titleMarkers.ToArray();
            }
        }
    }

    public bool IsExcluded(CapturedWindow window)
    {
        ArgumentNullException.ThrowIfNull(window);
        if (IsExcludedProcess(window.ProcessName))
        {
            return true;
        }
        return IsExcludedTitle(window.Title, window.ProcessName);
    }

    public bool IsExcludedProcess(string? processName)
    {
        if (string.IsNullOrWhiteSpace(processName))
        {
            return false;
        }

        var normalized = NormalizeProcessName(processName);
        lock (_gate)
        {
            return _processNames.Contains(normalized);
        }
    }

    public bool IsExcludedTitle(string? title, string? processName = null)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return false;
        }

        lock (_gate)
        {
            foreach (var marker in _titleMarkers)
            {
                if (title.Contains(marker, StringComparison.OrdinalIgnoreCase))
                {
                    // Non-excluded processes (browsers, docs) are never
                    // excluded by default title markers only. Custom title
                    // markers added by the user still apply.
                    if (processName is not null &&
                        IsNonExcludedProcess(processName) &&
                        DefaultTitleMarkers.Contains(marker))
                    {
                        continue;
                    }
                    return true;
                }
            }
        }

        return false;
    }

    private bool IsNonExcludedProcess(string? processName)
    {
        if (string.IsNullOrWhiteSpace(processName))
        {
            return false;
        }

        var normalized = NormalizeProcessName(processName);
        return DefaultNonExcludedProcesses.Contains(normalized);
    }

    /// <summary>
    /// Returns a new list with the additional entries appended, leaving this
    /// instance unchanged (config-friendly).
    /// </summary>
    public ExclusionList Append(
        IEnumerable<string>? additionalProcessNames = null,
        IEnumerable<string>? additionalTitleMarkers = null)
    {
        return new ExclusionList(
            ProcessNames.Concat(additionalProcessNames ?? Array.Empty<string>()),
            TitleMarkers.Concat(additionalTitleMarkers ?? Array.Empty<string>()));
    }

    public void AddProcessName(string processName)
    {
        if (string.IsNullOrWhiteSpace(processName))
        {
            throw new ArgumentException("Process name must not be empty.", nameof(processName));
        }

        lock (_gate)
        {
            _processNames.Add(NormalizeProcessName(processName));
        }
    }

    public void AddTitleMarker(string marker)
    {
        if (string.IsNullOrWhiteSpace(marker))
        {
            throw new ArgumentException("Title marker must not be empty.", nameof(marker));
        }

        lock (_gate)
        {
            _titleMarkers.Add(marker.Trim());
        }
    }

    private void AddNormalizedProcessName(string processName)
    {
        if (string.IsNullOrWhiteSpace(processName))
        {
            return;
        }

        _processNames.Add(NormalizeProcessName(processName));
    }

    private void AddNormalizedTitleMarker(string marker)
    {
        if (string.IsNullOrWhiteSpace(marker))
        {
            return;
        }

        _titleMarkers.Add(marker.Trim());
    }

    private static string NormalizeProcessName(string processName)
    {
        var name = processName.Trim();

        var lastSeparator = name.LastIndexOfAny(['\\', '/']);
        if (lastSeparator >= 0)
        {
            name = name[(lastSeparator + 1)..];
        }

        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            name = name[..^4];
        }

        return name.ToLowerInvariant();
    }
}
