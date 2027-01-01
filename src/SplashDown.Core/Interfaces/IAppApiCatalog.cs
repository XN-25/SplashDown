using SplashDown.Core.Models;

namespace SplashDown.Core.Interfaces;

/// <summary>One compiled app action (hotkey or UIA click/type target).</summary>
public sealed record AppApiAction(
    string Name,
    string Kind,
    string Keys,
    string TargetId,
    string TargetName,
    string ControlType,
    string Description);

/// <summary>Cached per-app API compiled from a UIA grounding snapshot.</summary>
public sealed record AppApiSpec(
    string App,
    IReadOnlyList<AppApiAction> Actions,
    DateTimeOffset CompiledAtUtc);

/// <summary>Compiles a compact App API for one app from its UIA elements.</summary>
public interface IAppApiCompiler
{
    Task<AppApiSpec?> CompileAsync(
        string processName,
        IReadOnlyList<UIElement> grounding,
        CancellationToken ct);
}

/// <summary>
/// Cached per-app App API lookup. Compilation is skipped for browsers and
/// excluded processes, and specs (including empty ones) are cached so apps
/// are not re-queried on every prompt.
/// </summary>
public interface IAppApiCatalog
{
    Task<AppApiSpec?> GetOrCompileAsync(
        string processName,
        IReadOnlyList<UIElement>? grounding,
        CancellationToken ct,
        string? windowTitle = null);

    /// <summary>Drops any cached spec so the app recompiles on next visit.</summary>
    void Invalidate(string processName, string? windowTitle = null);
}
