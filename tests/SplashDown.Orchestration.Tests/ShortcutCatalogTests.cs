using SplashDown.Core.Models;
using SplashDown.Orchestration;
using SplashDown.Screen;

namespace SplashDown.Orchestration.Tests;

public class ShortcutCatalogTests : IDisposable
{
    private readonly string _directory;
    private readonly string _cachePath;

    public ShortcutCatalogTests()
    {
        _directory = Path.Combine(
            Path.GetTempPath(),
            "SplashDown.ShortcutCatalogTests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
        _cachePath = Path.Combine(_directory, "shortcuts_cache.json");
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_directory))
            {
                Directory.Delete(_directory, recursive: true);
            }
        }
        catch
        {
            // Best-effort temp cleanup.
        }
    }

    [Fact]
    public async Task ExtractsValidAcceleratorKeys_RejectsDangerousCombos_AndPersists()
    {
        var grounding = new List<UIElement>
        {
            new GroundedElement { Id = "1", Name = "Save", AcceleratorKey = "Ctrl+S", BoundingBox = TestData.Box() },
            new GroundedElement { Id = "2", Name = "Find", AcceleratorKey = "Ctrl+F", BoundingBox = TestData.Box() },
            new GroundedElement { Id = "3", Name = "New", AcceleratorKey = "Ctrl+N", BoundingBox = TestData.Box() },
            new GroundedElement { Id = "4", Name = "Close App", AcceleratorKey = "Alt+F4", BoundingBox = TestData.Box() },
            new GroundedElement { Id = "5", Name = "Close Tab", AcceleratorKey = "Ctrl+W", BoundingBox = TestData.Box() },
            new GroundedElement { Id = "6", Name = "Remove", AcceleratorKey = "Del", BoundingBox = TestData.Box() }
        };

        var catalog = new FileShortcutCatalog(_cachePath);
        var shortcuts = await catalog.GetShortcutsAsync("WINWORD.EXE", grounding, CancellationToken.None);

        Assert.Equal("ctrl+s", shortcuts["Save"]);
        Assert.Equal("ctrl+f", shortcuts["Find"]);
        Assert.Equal("ctrl+n", shortcuts["New"]);
        Assert.False(shortcuts.ContainsKey("Close App"));
        Assert.False(shortcuts.ContainsKey("Close Tab"));
        Assert.False(shortcuts.ContainsKey("Remove"));
        Assert.True(File.Exists(_cachePath));

        // Reload from disk without grounding
        var reloaded = new FileShortcutCatalog(_cachePath);
        var fromDisk = await reloaded.GetShortcutsAsync("winword", null, CancellationToken.None);
        Assert.Equal(3, fromDisk.Count);
        Assert.Equal("ctrl+s", fromDisk["Save"]);
    }

    [Fact]
    public async Task OneTimeDiscovery_RunsOnceForSparseApp_CachesAndDoesNotRepeat()
    {
        var calls = 0;
        var catalog = new FileShortcutCatalog(
            _cachePath,
            discoverAsync: (app, _) =>
            {
                calls++;
                Assert.Equal("ms-teams", app);
                return Task.FromResult<IReadOnlyDictionary<string, string>>(
                    new Dictionary<string, string>
                    {
                        ["Search"] = "ctrl+e",
                        ["New Chat"] = "ctrl+n",
                        ["Mute"] = "ctrl+shift+m",
                        ["Quit"] = "alt+f4"
                    });
            });

        var first = await catalog.GetShortcutsAsync("ms-teams.exe", null, CancellationToken.None);
        Assert.Equal(1, calls);
        Assert.Equal("ctrl+e", first["Search"]);
        Assert.Equal("ctrl+n", first["New Chat"]);
        Assert.Equal("ctrl+shift+m", first["Mute"]);
        Assert.False(first.ContainsKey("Quit"));

        // Second call hits cache without calling discoverAsync again.
        var second = await catalog.GetShortcutsAsync("ms-teams", null, CancellationToken.None);
        Assert.Equal(1, calls);
        Assert.Equal(3, second.Count);
    }

    [Fact]
    public async Task BackgroundDiscovery_EmptyResultIsPersistedAndNotRepeatedAfterReload()
    {
        var calls = 0;
        var catalog = new FileShortcutCatalog(
            _cachePath,
            discoverAsync: (_, _) =>
            {
                Interlocked.Increment(ref calls);
                return Task.FromResult<IReadOnlyDictionary<string, string>>(
                    new Dictionary<string, string>());
            },
            backgroundDiscovery: true);

        Assert.Empty(await catalog.GetShortcutsAsync("empty-app", null, CancellationToken.None));
        Assert.True(SpinWait.SpinUntil(() => calls == 1, TimeSpan.FromSeconds(2)));

        var reloaded = new FileShortcutCatalog(
            _cachePath,
            discoverAsync: (_, _) =>
            {
                Interlocked.Increment(ref calls);
                return Task.FromResult<IReadOnlyDictionary<string, string>>(
                    new Dictionary<string, string>());
            },
            backgroundDiscovery: true);
        Assert.Empty(await reloaded.GetShortcutsAsync("empty-app", null, CancellationToken.None));
        Assert.Equal(1, calls);
    }

    [Fact]
    public void BuildLiveContext_IncludesCompactShortcutsLineForActiveProcess()
    {
        var frame = new CapturedFrame([1, 2, 3], 0, 0, 800, 600, "winword");
        var shortcuts = new Dictionary<string, string>
        {
            ["New"] = "ctrl+n",
            ["Save"] = "ctrl+s",
            ["Bold"] = "ctrl+b"
        };

        var context = Orchestrator.BuildLiveContext(
            "format document",
            frame,
            Array.Empty<UIElement>(),
            Array.Empty<TaggedElement>(),
            Array.Empty<string>(),
            shortcuts);

        Assert.Contains("Shortcuts (winword): New=ctrl+n | Save=ctrl+s | Bold=ctrl+b", context, StringComparison.Ordinal);
    }
}
