using System.Text;
using System.Text.Json;
using SplashDown.Automation;
using SplashDown.Core.Interfaces;
using SplashDown.Core.Models;
using SplashDown.Screen;

namespace SplashDown.Orchestration;

/// <summary>
/// Persistent per-app App API cache backed by one JSON file per app under
/// <c>app_apis/</c>. Mirrors <see cref="FileShortcutCatalog"/>: browsers and
/// excluded processes are skipped, every hotkey is validated through
/// <see cref="SafeCatalog"/>, empty specs are cached cleanly, and optional
/// background compilation keeps the current UI turn wait-free.
/// </summary>
public sealed class FileAppApiCatalog : IAppApiCatalog
{
    public const int MaxActions = 15;
    public const int MinGroundingElements = 4;
    public const int MaxAppKeyLength = 48;

    private static readonly HashSet<string> BrowserProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "msedge",
        "chrome",
        "firefox",
        "brave",
        "opera",
        "vivaldi",
        "arc"
    };

    private static readonly HashSet<string> BlockedCombos = new(StringComparer.OrdinalIgnoreCase)
    {
        "alt+f4",
        "ctrl+w",
        "ctrl+shift+w",
        "del",
        "delete"
    };

    private static readonly HashSet<string> ValidKinds = new(StringComparer.OrdinalIgnoreCase)
    {
        "hotkey",
        "uia_click",
        "uia_type"
    };

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    private readonly IAppApiCompiler _compiler;
    private readonly string _cacheDirectory;
    private readonly SafeCatalog _safeCatalog;
    private readonly ExclusionList _exclusion;
    private readonly bool _backgroundCompile;
    private readonly IRunLog? _runLog;
    private readonly object _gate = new();
    private readonly Dictionary<string, AppApiSpec> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _inFlight = new(StringComparer.OrdinalIgnoreCase);

    public FileAppApiCatalog(
        IAppApiCompiler compiler,
        string? cacheDirectory = null,
        SafeCatalog? safeCatalog = null,
        bool backgroundCompile = false,
        IRunLog? runLog = null)
    {
        _compiler = compiler ?? throw new ArgumentNullException(nameof(compiler));
        _cacheDirectory = string.IsNullOrWhiteSpace(cacheDirectory)
            ? GetDefaultCacheDirectory()
            : cacheDirectory;
        _safeCatalog = safeCatalog ?? new SafeCatalog();
        _exclusion = new ExclusionList();
        _backgroundCompile = backgroundCompile;
        _runLog = runLog;
    }

    public static string GetDefaultCacheDirectory()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(localAppData, "SplashDown", "app_apis");
    }

    /// <summary>
    /// Resolves the cache/App API key for a process. Normal Win32 apps use the
    /// normalized process name; UWP apps hosted in <c>ApplicationFrameHost.exe</c>
    /// share one process, so they are keyed by a slug of their window title
    /// (e.g. <c>uwp_clock</c>, <c>uwp_calculator</c>).
    /// </summary>
    public static string ResolveAppKey(string? processName, string? windowTitle)
    {
        var normalized = FileShortcutCatalog.NormalizeProcessName(processName);
        if (!string.Equals(normalized, "applicationframehost", StringComparison.OrdinalIgnoreCase))
        {
            return normalized;
        }

        var slug = SanitizeTitleSlug(windowTitle);
        if (slug.Length == 0)
        {
            return "applicationframehost";
        }

        const string prefix = "uwp_";
        const int maxTitleSlugLength = MaxAppKeyLength - 4;
        if (slug.Length > maxTitleSlugLength)
        {
            slug = slug[..maxTitleSlugLength].TrimEnd('_');
        }

        return slug.Length == 0 ? "applicationframehost" : prefix + slug;
    }

    private static string SanitizeTitleSlug(string? windowTitle)
    {
        if (string.IsNullOrWhiteSpace(windowTitle))
        {
            return string.Empty;
        }

        var builder = new StringBuilder(windowTitle.Length);
        var lastWasUnderscore = false;
        foreach (var ch in windowTitle.Trim().ToLowerInvariant())
        {
            if ((ch >= 'a' && ch <= 'z') || (ch >= '0' && ch <= '9'))
            {
                builder.Append(ch);
                lastWasUnderscore = false;
            }
            else if (builder.Length > 0 && !lastWasUnderscore)
            {
                builder.Append('_');
                lastWasUnderscore = true;
            }
        }

        return builder.ToString().Trim('_');
    }

    public async Task<AppApiSpec?> GetOrCompileAsync(
        string processName,
        IReadOnlyList<UIElement>? grounding,
        CancellationToken ct,
        string? windowTitle = null)
    {
        var appKey = ResolveAppKey(processName, windowTitle);
        if (appKey.Length == 0 || BrowserProcesses.Contains(appKey) || _exclusion.IsExcludedProcess(appKey))
        {
            return null;
        }

        lock (_gate)
        {
            if (_cache.TryGetValue(appKey, out var cached))
            {
                return cached;
            }
        }

        var loaded = TryLoadLocked(appKey);
        if (loaded is not null)
        {
            return loaded;
        }

        if (CountEligibleElements(grounding) < MinGroundingElements)
        {
            return null;
        }

        bool alreadyInFlight;
        lock (_gate)
        {
            if (_cache.TryGetValue(appKey, out var cached))
            {
                return cached;
            }

            alreadyInFlight = !_inFlight.Add(appKey);
        }

        if (alreadyInFlight)
        {
            return null;
        }

        if (_backgroundCompile)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    var compiled = await _compiler
                        .CompileAsync(appKey, grounding!, CancellationToken.None)
                        .ConfigureAwait(false);
                    if (compiled is null)
                    {
                        _runLog?.Log("app-api", $"empty app={appKey}");
                    }

                    StoreCompiled(appKey, compiled);
                }
                catch (OperationCanceledException)
                {
                    // Background compilation was cancelled; best-effort, never fail a prompt.
                }
                catch (Exception ex)
                {
                    // Background compilation is best-effort; never fail a prompt.
                    _runLog?.Log("app-api", $"compile-error app={appKey} error={ex.Message}");
                }
                finally
                {
                    lock (_gate)
                    {
                        _inFlight.Remove(appKey);
                    }
                }
            });
            return null;
        }

        try
        {
            var compiled = await _compiler.CompileAsync(appKey, grounding!, ct).ConfigureAwait(false);
            if (compiled is null)
            {
                _runLog?.Log("app-api", $"empty app={appKey}");
            }

            return StoreCompiled(appKey, compiled);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex)
        {
            _runLog?.Log("app-api", $"compile-error app={appKey} error={ex.Message}");
            return null;
        }
        finally
        {
            lock (_gate)
            {
                _inFlight.Remove(appKey);
            }
        }
    }

    public void Invalidate(string processName, string? windowTitle = null)
    {
        var appKey = ResolveAppKey(processName, windowTitle);
        if (appKey.Length == 0)
        {
            return;
        }

        lock (_gate)
        {
            _cache.Remove(appKey);
            _inFlight.Remove(appKey);
        }

        try
        {
            var path = GetCachePath(appKey);
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Best-effort cache clearing; never fail the caller.
        }
    }

    internal static int CountEligibleElements(IReadOnlyList<UIElement>? grounding)
    {
        if (grounding is null || grounding.Count == 0)
        {
            return 0;
        }

        var count = 0;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var element in grounding)
        {
            if (element is null)
            {
                continue;
            }

            var id = (element.Id ?? string.Empty).Trim();
            var name = (element.Name ?? string.Empty).Trim();
            var help = element is GroundedElement grounded
                ? (grounded.HelpText ?? string.Empty).Trim()
                : string.Empty;
            if (id.Length == 0 || (name.Length == 0 && help.Length == 0))
            {
                continue;
            }

            if (seen.Add(id))
            {
                count++;
            }
        }

        return count;
    }

    private AppApiSpec? StoreCompiled(string appKey, AppApiSpec? compiled)
    {
        if (compiled is null)
        {
            return null;
        }

        var validated = ValidateSpec(appKey, compiled);
        lock (_gate)
        {
            _cache[appKey] = validated;
            SaveLocked(validated);
        }

        _runLog?.Log("app-api", $"cached app={appKey} actions={validated.Actions.Count}");
        return validated;
    }

    private AppApiSpec? TryLoadLocked(string appKey)
    {
        var path = GetCachePath(appKey);
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }

            var json = File.ReadAllText(path);
            var dto = JsonSerializer.Deserialize<AppApiSpecDto>(json);
            if (dto is null)
            {
                return null;
            }

            var actions = (dto.Actions ?? [])
                .Select(action => new AppApiAction(
                    action.Name ?? string.Empty,
                    action.Kind ?? string.Empty,
                    action.Keys ?? string.Empty,
                    action.TargetId ?? string.Empty,
                    action.TargetName ?? string.Empty,
                    action.ControlType ?? string.Empty,
                    action.Description ?? string.Empty))
                .ToList();
            var validated = ValidateSpec(
                appKey,
                new AppApiSpec(appKey, actions, dto.CompiledAtUtc));
            lock (_gate)
            {
                _cache[appKey] = validated;
            }

            return validated;
        }
        catch
        {
            return null;
        }
    }

    private AppApiSpec ValidateSpec(string appKey, AppApiSpec spec)
    {
        var actions = new List<AppApiAction>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in spec.Actions ?? [])
        {
            if (actions.Count >= MaxActions || raw is null)
            {
                break;
            }

            var name = (raw.Name ?? string.Empty).Trim();
            var kind = (raw.Kind ?? string.Empty).Trim().ToLowerInvariant();
            if (name.Length == 0 || !ValidKinds.Contains(kind) || !seen.Add(name))
            {
                continue;
            }

            var keys = FileShortcutCatalog.NormalizeCombo(raw.Keys);
            var targetId = (raw.TargetId ?? string.Empty).Trim();
            var targetName = (raw.TargetName ?? string.Empty).Trim();
            if (kind == "hotkey")
            {
                if (keys.Length == 0 || BlockedCombos.Contains(keys) || !IsAllowedHotkey(keys))
                {
                    continue;
                }
            }
            else if (targetId.Length == 0 && targetName.Length == 0)
            {
                continue;
            }

            actions.Add(new AppApiAction(
                name,
                kind,
                kind == "hotkey" ? keys : (raw.Keys ?? string.Empty).Trim(),
                targetId,
                targetName,
                (raw.ControlType ?? string.Empty).Trim(),
                (raw.Description ?? string.Empty).Trim()));
        }

        return new AppApiSpec(appKey, actions, spec.CompiledAtUtc);
    }

    private bool IsAllowedHotkey(string normalizedCombo)
    {
        var intent = new ActionIntent
        {
            ActionType = "key_combo",
            Target = string.Empty,
            Parameters = new Dictionary<string, string> { ["keys"] = normalizedCombo }
        };
        return _safeCatalog.TryResolve(intent, out _);
    }

    private void SaveLocked(AppApiSpec spec)
    {
        try
        {
            Directory.CreateDirectory(_cacheDirectory);
            var dto = new AppApiSpecDto
            {
                App = spec.App,
                CompiledAtUtc = spec.CompiledAtUtc,
                Actions = spec.Actions.Select(action => new AppApiActionDto
                {
                    Name = action.Name,
                    Kind = action.Kind,
                    Keys = action.Keys,
                    TargetId = action.TargetId,
                    TargetName = action.TargetName,
                    ControlType = action.ControlType,
                    Description = action.Description
                }).ToList()
            };
            var json = JsonSerializer.Serialize(dto, JsonOptions);
            File.WriteAllText(GetCachePath(spec.App), json);
        }
        catch
        {
            // Best-effort cache write; never fail execution.
        }
    }

    private string GetCachePath(string appKey)
    {
        return Path.Combine(_cacheDirectory, $"{appKey}.json");
    }

    private sealed class AppApiSpecDto
    {
        public string? App { get; set; }
        public List<AppApiActionDto>? Actions { get; set; }
        public DateTimeOffset CompiledAtUtc { get; set; }
    }

    private sealed class AppApiActionDto
    {
        public string? Name { get; set; }
        public string? Kind { get; set; }
        public string? Keys { get; set; }
        public string? TargetId { get; set; }
        public string? TargetName { get; set; }
        public string? ControlType { get; set; }
        public string? Description { get; set; }
    }
}
