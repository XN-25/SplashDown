using System.Text.Json;
using SplashDown.Automation;
using SplashDown.Core.Models;
using SplashDown.Screen;

namespace SplashDown.Orchestration;

/// <summary>
/// Provides validated, compact per-app keyboard shortcuts for Live context.
/// </summary>
public interface IShortcutCatalog
{
    Task<IReadOnlyDictionary<string, string>> GetShortcutsAsync(
        string processName,
        IReadOnlyList<UIElement>? grounding,
        CancellationToken ct);
}

/// <summary>
/// Persistent per-app shortcut cache backed by JSON. Merges live UIA
/// <see cref="GroundedElement.AcceleratorKey"/> measurements first, validates
/// every combo through <see cref="SafeCatalog"/> (excluding destructive combos
/// like alt+f4, ctrl+w, ctrl+shift+w, and delete), and runs an optional
/// one-time discovery callback for shortcut-sparse apps (e.g. PWAs/Electron).
/// </summary>
public sealed class FileShortcutCatalog : IShortcutCatalog
{
    public const int MaxCachedPerApp = 12;
    public const int MaxReturnedPerApp = 8;
    public const int SparseThreshold = 3;

    private static readonly HashSet<string> BlockedCombos = new(StringComparer.OrdinalIgnoreCase)
    {
        "alt+f4",
        "ctrl+w",
        "ctrl+shift+w",
        "del",
        "delete"
    };

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    private readonly string _cachePath;
    private readonly Func<string, CancellationToken, Task<IReadOnlyDictionary<string, string>>>? _discoverAsync;
    private readonly SafeCatalog _safeCatalog;
    private readonly bool _backgroundDiscovery;
    private readonly object _gate = new();
    private readonly HashSet<string> _discoveryAttempted = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, Dictionary<string, string>>? _cache;

    public FileShortcutCatalog(
        string? cachePath = null,
        Func<string, CancellationToken, Task<IReadOnlyDictionary<string, string>>>? discoverAsync = null,
        SafeCatalog? safeCatalog = null,
        bool backgroundDiscovery = false)
    {
        _cachePath = string.IsNullOrWhiteSpace(cachePath)
            ? GetDefaultCachePath()
            : cachePath;
        _discoverAsync = discoverAsync;
        _safeCatalog = safeCatalog ?? new SafeCatalog();
        _backgroundDiscovery = backgroundDiscovery;
    }

    public static string GetDefaultCachePath()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(localAppData, "SplashDown", "shortcuts_cache.json");
    }

    public async Task<IReadOnlyDictionary<string, string>> GetShortcutsAsync(
        string processName,
        IReadOnlyList<UIElement>? grounding,
        CancellationToken ct)
    {
        var appKey = NormalizeProcessName(processName);
        if (appKey.Length == 0)
        {
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }

        bool dirty = false;
        bool shouldDiscover = false;

        lock (_gate)
        {
            var cache = EnsureLoadedLocked();
            if (!cache.TryGetValue(appKey, out var appShortcuts))
            {
                appShortcuts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                cache[appKey] = appShortcuts;
                dirty = true;
            }

            if (MergeFromGrounding(appShortcuts, grounding))
            {
                dirty = true;
            }

            if (appShortcuts.Count < SparseThreshold &&
                _discoverAsync is not null &&
                !_discoveryAttempted.Contains(appKey))
            {
                // Record the attempt in memory and persist the marker even when
                // discovery later returns zero usable shortcuts.
                _discoveryAttempted.Add(appKey);
                shouldDiscover = true;
                dirty = true;
            }

            if (dirty && (!shouldDiscover || _backgroundDiscovery))
            {
                SaveLocked(cache);
            }
        }

        if (shouldDiscover)
        {
            if (_backgroundDiscovery)
            {
                // Return cached + live UIA shortcuts immediately; discovery runs
                // in the background and is merged for subsequent turns.
                var discover = _discoverAsync!;
                _ = Task.Run(async () =>
                {
                    try
                    {
                        var discovered = await discover(appKey, CancellationToken.None).ConfigureAwait(false);
                        if (discovered is null)
                        {
                            return;
                        }

                        lock (_gate)
                        {
                            var cache = EnsureLoadedLocked();
                            if (!cache.TryGetValue(appKey, out var appShortcuts))
                            {
                                appShortcuts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                                cache[appKey] = appShortcuts;
                            }

                            if (MergeFromDictionary(appShortcuts, discovered, MaxCachedPerApp))
                            {
                                SaveLocked(cache);
                            }
                        }
                    }
                    catch
                    {
                        // Background discovery is best-effort; never fail a prompt.
                    }
                });
            }
            else
            {
                IReadOnlyDictionary<string, string>? discovered = null;
                try
                {
                    discovered = await _discoverAsync!(appKey, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch
                {
                    // One-time discovery is best-effort; never fail a prompt.
                    discovered = null;
                }

                lock (_gate)
                {
                    var cache = EnsureLoadedLocked();
                    if (!cache.TryGetValue(appKey, out var appShortcuts))
                    {
                        appShortcuts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                        cache[appKey] = appShortcuts;
                    }

                    if (discovered is not null && MergeFromDictionary(appShortcuts, discovered, MaxCachedPerApp))
                    {
                        dirty = true;
                    }

                    if (dirty)
                    {
                        SaveLocked(cache);
                    }
                }
            }
        }

        lock (_gate)
        {
            var cache = EnsureLoadedLocked();
            if (!cache.TryGetValue(appKey, out var appShortcuts) || appShortcuts.Count == 0)
            {
                return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            }

            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var pair in appShortcuts.Take(MaxReturnedPerApp))
            {
                result[pair.Key] = pair.Value;
            }

            return result;
        }
    }

    public static string NormalizeProcessName(string? processName)
    {
        if (string.IsNullOrWhiteSpace(processName))
        {
            return string.Empty;
        }

        var trimmed = processName.Trim();
        var slash = trimmed.LastIndexOfAny(['\\', '/']);
        if (slash >= 0)
        {
            trimmed = trimmed[(slash + 1)..];
        }

        if (trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[..^4];
        }

        return trimmed.ToLowerInvariant();
    }

    public static string NormalizeCombo(string? rawCombo)
    {
        if (string.IsNullOrWhiteSpace(rawCombo))
        {
            return string.Empty;
        }

        var parts = rawCombo
            .Split(['+', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(part => part.ToLowerInvariant() switch
            {
                "control" => "ctrl",
                "return" => "enter",
                "escape" => "esc",
                var other => other
            })
            .ToArray();

        return parts.Length == 0 ? string.Empty : string.Join('+', parts);
    }

    private bool IsAllowedShortcut(string normalizedCombo)
    {
        if (string.IsNullOrWhiteSpace(normalizedCombo) ||
            BlockedCombos.Contains(normalizedCombo))
        {
            return false;
        }

        var intent = new ActionIntent
        {
            ActionType = "key_combo",
            Target = string.Empty,
            Parameters = new Dictionary<string, string> { ["keys"] = normalizedCombo }
        };
        return _safeCatalog.TryResolve(intent, out _);
    }

    private bool MergeFromGrounding(
        Dictionary<string, string> target,
        IReadOnlyList<UIElement>? grounding)
    {
        if (grounding is null || grounding.Count == 0)
        {
            return false;
        }

        var changed = false;
        foreach (var element in grounding)
        {
            if (target.Count >= MaxCachedPerApp)
            {
                break;
            }

            if (element is not GroundedElement grounded ||
                string.IsNullOrWhiteSpace(grounded.AcceleratorKey))
            {
                continue;
            }

            var label = NormalizeLabel(grounded.Name);
            if (label.Length == 0)
            {
                continue;
            }

            var combo = NormalizeCombo(grounded.AcceleratorKey);
            if (!IsAllowedShortcut(combo))
            {
                continue;
            }

            if (!target.TryGetValue(label, out var existing) ||
                !string.Equals(existing, combo, StringComparison.OrdinalIgnoreCase))
            {
                target[label] = combo;
                changed = true;
            }
        }

        return changed;
    }

    private bool MergeFromDictionary(
        Dictionary<string, string> target,
        IReadOnlyDictionary<string, string> source,
        int maxCount)
    {
        var changed = false;
        foreach (var (rawLabel, rawCombo) in source)
        {
            if (target.Count >= maxCount)
            {
                break;
            }

            var label = NormalizeLabel(rawLabel);
            if (label.Length == 0)
            {
                continue;
            }

            var combo = NormalizeCombo(rawCombo);
            if (!IsAllowedShortcut(combo))
            {
                continue;
            }

            if (!target.ContainsKey(label))
            {
                target[label] = combo;
                changed = true;
            }
        }

        return changed;
    }

    private static string NormalizeLabel(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        var compact = string.Join(
            ' ',
            raw.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return compact.Length <= 24 ? compact : compact[..24].TrimEnd();
    }

    private Dictionary<string, Dictionary<string, string>> EnsureLoadedLocked()
    {
        if (_cache is not null)
        {
            return _cache;
        }

        _cache = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (!File.Exists(_cachePath))
            {
                return _cache;
            }

            var json = File.ReadAllText(_cachePath);
            var parsed = JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, string>>>(json);
            if (parsed is null)
            {
                return _cache;
            }

            foreach (var (rawApp, entries) in parsed)
            {
                var appKey = NormalizeProcessName(rawApp);
                if (appKey.Length == 0 || entries is null)
                {
                    continue;
                }

                // Presence of an entry (even empty) records that discovery was
                // already attempted for this app.
                _discoveryAttempted.Add(appKey);
                var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                MergeFromDictionary(map, entries, MaxCachedPerApp);
                _cache[appKey] = map;
            }
        }
        catch
        {
            // Corrupt or unreadable cache file starts clean.
        }

        return _cache;
    }

    private void SaveLocked(Dictionary<string, Dictionary<string, string>> cache)
    {
        try
        {
            var directory = Path.GetDirectoryName(_cachePath);
            if (!string.IsNullOrWhiteSpace(directory) && !Directory.Exists(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var json = JsonSerializer.Serialize(cache, JsonOptions);
            File.WriteAllText(_cachePath, json);
        }
        catch
        {
            // Best-effort cache write; never fail execution.
        }
    }
}
