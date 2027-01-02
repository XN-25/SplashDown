using SplashDown.Core.Interfaces;
using SplashDown.Core.Models;
using SplashDown.Orchestration;

namespace SplashDown.Orchestration.Tests;

public class FileAppApiCatalogTests : IDisposable
{
    private readonly string _directory;

    public FileAppApiCatalogTests()
    {
        _directory = Path.Combine(
            Path.GetTempPath(),
            "SplashDown.FileAppApiCatalogTests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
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

    private sealed class FakeCompiler : IAppApiCompiler
    {
        public int Calls;
        public string? LastProcessName;
        public Func<string, IReadOnlyList<UIElement>, CancellationToken, Task<AppApiSpec?>>? Handler;

        public Task<AppApiSpec?> CompileAsync(
            string processName,
            IReadOnlyList<UIElement> grounding,
            CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            LastProcessName = processName;
            return Handler is not null
                ? Handler(processName, grounding, ct)
                : Task.FromResult<AppApiSpec?>(DefaultSpec(processName));
        }

        public static AppApiSpec DefaultSpec(string app)
        {
            return new AppApiSpec(
                app,
                [
                    new AppApiAction("save", "hotkey", "ctrl+s", "", "", "", "Save"),
                    new AppApiAction("quit_app", "hotkey", "alt+f4", "", "", "", "Quit"),
                    new AppApiAction("bad_keys", "hotkey", "ctrl+banana", "", "", "", "Bad keys"),
                    new AppApiAction("click_save", "uia_click", "", "btn-save", "Save", "Button", "Click Save"),
                    new AppApiAction("type_note", "uia_type", "", "edit-note", "Note", "Edit", "Type a note")
                ],
                DateTimeOffset.UtcNow);
        }
    }

    private static List<UIElement> RichGrounding()
    {
        return
        [
            Element("btn-save", "Save", "Button"),
            Element("edit-note", "Note", "Edit"),
            Element("btn-find", "Find", "Button"),
            Element("btn-open", "Open", "Button"),
            Element("btn-print", "Print", "Button")
        ];
    }

    private static UIElement Element(string id, string name, string controlType)
    {
        return new UIElement
        {
            Id = id,
            Name = name,
            ControlType = controlType,
            BoundingBox = TestData.Box()
        };
    }

    [Fact]
    public async Task DiskCaching_ReloadsWithoutRecompiling_AndStripsUnsafeHotkeys()
    {
        var compiler = new FakeCompiler();
        var catalog = new FileAppApiCatalog(compiler, cacheDirectory: _directory);

        var spec = await catalog.GetOrCompileAsync("notepad.exe", RichGrounding(), CancellationToken.None);

        Assert.NotNull(spec);
        Assert.Equal("notepad", spec!.App);
        Assert.Equal(
            new[] { "save", "click_save", "type_note" },
            spec.Actions.Select(action => action.Name));
        Assert.Equal(1, compiler.Calls);
        Assert.True(File.Exists(Path.Combine(_directory, "notepad.json")));

        var again = await catalog.GetOrCompileAsync("notepad", RichGrounding(), CancellationToken.None);
        Assert.NotNull(again);
        Assert.Equal(1, compiler.Calls);

        var reloadedCompiler = new FakeCompiler();
        var reloaded = new FileAppApiCatalog(reloadedCompiler, cacheDirectory: _directory);
        var fromDisk = await reloaded.GetOrCompileAsync("notepad", null, CancellationToken.None);
        Assert.NotNull(fromDisk);
        Assert.Equal(
            new[] { "save", "click_save", "type_note" },
            fromDisk!.Actions.Select(action => action.Name));
        Assert.Equal("ctrl+s", fromDisk.Actions[0].Keys);
        Assert.Equal(0, reloadedCompiler.Calls);
    }

    [Fact]
    public async Task EmptySpec_IsCachedCleanlyAndNotRecompiled()
    {
        var compiler = new FakeCompiler
        {
            Handler = (app, _, _) => Task.FromResult<AppApiSpec?>(
                new AppApiSpec(app, [], DateTimeOffset.UtcNow))
        };
        var catalog = new FileAppApiCatalog(compiler, cacheDirectory: _directory);

        var first = await catalog.GetOrCompileAsync("game", RichGrounding(), CancellationToken.None);
        Assert.NotNull(first);
        Assert.Empty(first!.Actions);

        var reloadedCompiler = new FakeCompiler();
        var reloaded = new FileAppApiCatalog(reloadedCompiler, cacheDirectory: _directory);
        var fromDisk = await reloaded.GetOrCompileAsync("game", RichGrounding(), CancellationToken.None);
        Assert.NotNull(fromDisk);
        Assert.Empty(fromDisk!.Actions);
        Assert.Equal(1, compiler.Calls);
        Assert.Equal(0, reloadedCompiler.Calls);
    }

    [Fact]
    public async Task BrowserBlankAndExcludedProcesses_AreSkippedWithoutCompiling()
    {
        var compiler = new FakeCompiler();
        var catalog = new FileAppApiCatalog(compiler, cacheDirectory: _directory);

        Assert.Null(await catalog.GetOrCompileAsync("msedge.exe", RichGrounding(), CancellationToken.None));
        Assert.Null(await catalog.GetOrCompileAsync("chrome", RichGrounding(), CancellationToken.None));
        Assert.Null(await catalog.GetOrCompileAsync("   ", RichGrounding(), CancellationToken.None));
        Assert.Null(await catalog.GetOrCompileAsync("powershell.exe", RichGrounding(), CancellationToken.None));
        Assert.Equal(0, compiler.Calls);
    }

    [Fact]
    public async Task InsufficientGrounding_DoesNotCompileOrCache()
    {
        var compiler = new FakeCompiler();
        var catalog = new FileAppApiCatalog(compiler, cacheDirectory: _directory);
        var sparse = new List<UIElement>
        {
            Element("btn-save", "Save", "Button"),
            Element("edit-note", "Note", "Edit")
        };

        Assert.Null(await catalog.GetOrCompileAsync("notepad", sparse, CancellationToken.None));
        Assert.Equal(0, compiler.Calls);
        Assert.False(File.Exists(Path.Combine(_directory, "notepad.json")));

        var spec = await catalog.GetOrCompileAsync("notepad", RichGrounding(), CancellationToken.None);
        Assert.NotNull(spec);
        Assert.Equal(1, compiler.Calls);
    }

    [Fact]
    public async Task BackgroundCompile_ReturnsImmediatelyThenCaches()
    {
        var gate = new TaskCompletionSource<AppApiSpec?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var compiler = new FakeCompiler
        {
            Handler = (_, _, _) => gate.Task
        };
        var catalog = new FileAppApiCatalog(
            compiler,
            cacheDirectory: _directory,
            backgroundCompile: true);

        var first = await catalog.GetOrCompileAsync("notepad", RichGrounding(), CancellationToken.None);

        Assert.Null(first);
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref compiler.Calls) == 1, TimeSpan.FromSeconds(2)));

        gate.SetResult(FakeCompiler.DefaultSpec("notepad"));

        AppApiSpec? cached = null;
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline && cached is null)
        {
            cached = await catalog.GetOrCompileAsync("notepad", RichGrounding(), CancellationToken.None);
            if (cached is null)
            {
                await Task.Delay(10);
            }
        }

        Assert.NotNull(cached);
        Assert.Equal(1, compiler.Calls);
    }

    [Fact]
    public async Task Invalidate_ClearsMemoryAndDisk_AndRecompilesNextTime()
    {
        var compiler = new FakeCompiler();
        var catalog = new FileAppApiCatalog(compiler, cacheDirectory: _directory);

        var first = await catalog.GetOrCompileAsync("notepad", RichGrounding(), CancellationToken.None);
        Assert.NotNull(first);
        Assert.Equal(1, compiler.Calls);

        catalog.Invalidate("notepad.exe");

        Assert.False(File.Exists(Path.Combine(_directory, "notepad.json")));
        var second = await catalog.GetOrCompileAsync("notepad", RichGrounding(), CancellationToken.None);
        Assert.NotNull(second);
        Assert.Equal(2, compiler.Calls);
    }

    [Fact]
    public void ResolveAppKey_MapsUwpHostByWindowTitle_AndLeavesWin32Unchanged()
    {
        Assert.Equal("uwp_clock", FileAppApiCatalog.ResolveAppKey("ApplicationFrameHost.exe", "Clock"));
        Assert.Equal("uwp_calculator", FileAppApiCatalog.ResolveAppKey("ApplicationFrameHost", "Calculator"));
        Assert.Equal("uwp_settings", FileAppApiCatalog.ResolveAppKey("applicationframehost.exe", "Settings"));
        Assert.Equal("uwp_microsoft_store", FileAppApiCatalog.ResolveAppKey("ApplicationFrameHost.exe", "Microsoft Store"));
        Assert.Equal("applicationframehost", FileAppApiCatalog.ResolveAppKey("ApplicationFrameHost.exe", "   "));
        Assert.Equal("notepad", FileAppApiCatalog.ResolveAppKey("notepad.exe", "sd_t1.txt - Notepad"));

        var capped = FileAppApiCatalog.ResolveAppKey("ApplicationFrameHost.exe", new string('A', 60));
        Assert.Equal(FileAppApiCatalog.MaxAppKeyLength, capped.Length);
        Assert.StartsWith("uwp_", capped, StringComparison.Ordinal);
    }

    [Fact]
    public async Task UwpApps_AreCachedSeparatelyByWindowTitle_WithoutOverwritingEachOther()
    {
        var compiler = new FakeCompiler();
        var catalog = new FileAppApiCatalog(compiler, cacheDirectory: _directory);

        var clock = await catalog.GetOrCompileAsync(
            "ApplicationFrameHost.exe", RichGrounding(), CancellationToken.None, "Clock");
        var calculator = await catalog.GetOrCompileAsync(
            "ApplicationFrameHost.exe", RichGrounding(), CancellationToken.None, "Calculator");

        Assert.NotNull(clock);
        Assert.NotNull(calculator);
        Assert.Equal("uwp_clock", clock!.App);
        Assert.Equal("uwp_calculator", calculator!.App);
        Assert.Equal(2, compiler.Calls);
        Assert.True(File.Exists(Path.Combine(_directory, "uwp_clock.json")));
        Assert.True(File.Exists(Path.Combine(_directory, "uwp_calculator.json")));

        var reloadCompiler = new FakeCompiler();
        var reloaded = new FileAppApiCatalog(reloadCompiler, cacheDirectory: _directory);
        var clockFromDisk = await reloaded.GetOrCompileAsync(
            "ApplicationFrameHost.exe", null, CancellationToken.None, "Clock");
        var calculatorFromDisk = await reloaded.GetOrCompileAsync(
            "ApplicationFrameHost.exe", null, CancellationToken.None, "Calculator");

        Assert.Equal("uwp_clock", clockFromDisk!.App);
        Assert.Equal("uwp_calculator", calculatorFromDisk!.App);
        Assert.Equal(0, reloadCompiler.Calls);

        catalog.Invalidate("ApplicationFrameHost.exe", "Clock");
        Assert.False(File.Exists(Path.Combine(_directory, "uwp_clock.json")));
        Assert.True(File.Exists(Path.Combine(_directory, "uwp_calculator.json")));
    }

    [Fact]
    public async Task CompileFailures_LogEmptyAndCompileError_ForForegroundPath()
    {
        var compiler = new FakeCompiler
        {
            Handler = (_, _, _) => Task.FromResult<AppApiSpec?>(null)
        };
        var runLog = new FakeRunLog();
        var catalog = new FileAppApiCatalog(
            compiler,
            cacheDirectory: _directory,
            runLog: runLog);

        Assert.Null(await catalog.GetOrCompileAsync("notepad", RichGrounding(), CancellationToken.None));
        Assert.Contains(runLog.Lines, line => line.Contains("[app-api] empty app=notepad", StringComparison.Ordinal));

        compiler.Handler = (_, _, _) => throw new InvalidOperationException("boom");
        Assert.Null(await catalog.GetOrCompileAsync("notepad", RichGrounding(), CancellationToken.None));
        Assert.Contains(
            runLog.Lines,
            line => line.Contains("[app-api] compile-error app=notepad error=boom", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CompileFailures_LogEmptyAndCompileError_ForBackgroundPath()
    {
        var compiler = new FakeCompiler
        {
            Handler = (_, _, _) => Task.FromResult<AppApiSpec?>(null)
        };
        var runLog = new FakeRunLog();
        var catalog = new FileAppApiCatalog(
            compiler,
            cacheDirectory: _directory,
            backgroundCompile: true,
            runLog: runLog);

        Assert.Null(await catalog.GetOrCompileAsync("notepad", RichGrounding(), CancellationToken.None));
        Assert.True(SpinWait.SpinUntil(
            () => HasRunLogLine(runLog, "[app-api] empty app=notepad"),
            TimeSpan.FromSeconds(2)));

        compiler.Handler = (_, _, _) => throw new InvalidOperationException("bg-boom");
        Assert.Null(await catalog.GetOrCompileAsync("calculator", RichGrounding(), CancellationToken.None));
        Assert.True(SpinWait.SpinUntil(
            () => HasRunLogLine(runLog, "[app-api] compile-error app=calculator error=bg-boom"),
            TimeSpan.FromSeconds(2)));
    }

    private static bool HasRunLogLine(FakeRunLog runLog, string fragment)
    {
        try
        {
            return runLog.Lines.Any(line => line.Contains(fragment, StringComparison.Ordinal));
        }
        catch (InvalidOperationException)
        {
            // Background compilation appends to the shared list concurrently.
            return false;
        }
    }

    [Fact]
    public async Task CompilerReturningNull_IsNotCached_AndRetriesNextTime()
    {
        var compiler = new FakeCompiler
        {
            Handler = (_, _, _) => Task.FromResult<AppApiSpec?>(null)
        };
        var catalog = new FileAppApiCatalog(compiler, cacheDirectory: _directory);

        Assert.Null(await catalog.GetOrCompileAsync("notepad", RichGrounding(), CancellationToken.None));
        Assert.False(File.Exists(Path.Combine(_directory, "notepad.json")));

        compiler.Handler = null;
        var spec = await catalog.GetOrCompileAsync("notepad", RichGrounding(), CancellationToken.None);
        Assert.NotNull(spec);
        Assert.Equal(2, compiler.Calls);
    }

    [Fact]
    public async Task CompiledSpec_StoresUpTo24Actions_AndCapsAt24()
    {
        var compiler = new FakeCompiler
        {
            Handler = (app, _, _) =>
            {
                var actions = Enumerable.Range(1, 30)
                    .Select(index => new AppApiAction(
                        $"action_{index}",
                        "hotkey",
                        "ctrl+s",
                        "",
                        "",
                        "",
                        $"Action {index}"))
                    .ToList();
                return Task.FromResult<AppApiSpec?>(new AppApiSpec(app, actions, DateTimeOffset.UtcNow));
            }
        };
        var catalog = new FileAppApiCatalog(compiler, cacheDirectory: _directory);

        var spec = await catalog.GetOrCompileAsync("notepad", RichGrounding(), CancellationToken.None);

        Assert.NotNull(spec);
        Assert.Equal(24, FileAppApiCatalog.MaxActions);
        Assert.Equal(24, spec!.Actions.Count);
        Assert.Equal("action_1", spec.Actions[0].Name);
        Assert.Equal("action_24", spec.Actions[^1].Name);
        Assert.DoesNotContain(spec.Actions, action => action.Name == "action_25");
    }
}
