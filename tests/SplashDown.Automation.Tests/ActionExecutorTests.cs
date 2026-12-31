using System.Drawing;
using SplashDown.Core.Models;

namespace SplashDown.Automation.Tests;

public class ActionExecutorTests
{
    [Theory]
    [InlineData("run_shell")]
    [InlineData("shell")]
    [InlineData("powershell")]
    [InlineData("cmd")]
    [InlineData("execute_command")]
    [InlineData("totally_unknown_action")]
    public async Task ExecuteAsync_BlockedOrUnknownIntent_ReturnsFailedReceipt_WithoutInvokingAnything(string actionType)
    {
        var invokers = AllFakes();
        var resolver = new MechanismResolver(
            new FakeUiaProbe(available: true),
            new ExecutionCapabilities(ApiOrComAvailable: true, Win32MessageAvailable: true),
            invokers);
        var executor = new ActionExecutor(resolver);
        var intent = new ActionIntent
        {
            ActionType = actionType,
            Target = "calc.exe"
        };

        var receipt = await executor.ExecuteAsync(intent);

        Assert.Equal(ActionStatus.Failed, receipt.Status);
        Assert.Contains("Blocked", receipt.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Mechanism=None", receipt.Message);
        Assert.All(invokers, invoker => Assert.Equal(0, invoker.CallCount));
    }

    [Fact]
    public async Task ExecuteAsync_UnsafeLaunchArgument_IsBlockedWithoutInvoking()
    {
        var invokers = AllFakes();
        var launcher = new FakeProcessLauncher();
        invokers.Add(new FakeMechanismInvoker(Mechanism.VettedLaunch));
        var resolver = new MechanismResolver(new FakeUiaProbe(false), new ExecutionCapabilities(), invokers);
        var executor = new ActionExecutor(
            resolver,
            elementLookup: null);
        var intent = TestData.Intent(
            "launch_app",
            "notepad.exe",
            new Dictionary<string, string> { ["args"] = "file.txt; calc.exe" });

        var receipt = await executor.ExecuteAsync(intent);

        Assert.Equal(ActionStatus.Failed, receipt.Status);
        Assert.Contains("Blocked", receipt.Message);
        Assert.Equal(0, launcher.CallCount);
        Assert.All(invokers, invoker => Assert.Equal(0, invoker.CallCount));
    }

    [Fact]
    public async Task ExecuteAsync_ElementClick_WithUiaAvailable_RecordsUiaMechanismAndSucceeds()
    {
        var target = TestData.Button();
        var uiaInvoker = new FakeMechanismInvoker(Mechanism.Uia);
        var resolver = new MechanismResolver(
            new FakeUiaProbe(available: true),
            new ExecutionCapabilities(),
            new IMechanismInvoker[]
            {
                new FakeMechanismInvoker(Mechanism.ApiOrCom),
                new FakeMechanismInvoker(Mechanism.VettedLaunch),
                uiaInvoker,
                new FakeMechanismInvoker(Mechanism.Win32Message),
                new FakeMechanismInvoker(Mechanism.SynthesizedInput),
                new FakeMechanismInvoker(Mechanism.VisionCoords)
            });
        var executor = new ActionExecutor(resolver, new SafeCatalog(), new FakeElementLookup(target));
        var intent = TestData.Intent("click_element", "btn-submit");

        var receipt = await executor.ExecuteAsync(intent);

        Assert.Equal(ActionStatus.Success, receipt.Status);
        Assert.Contains("Mechanism=Uia", receipt.Message);
        Assert.Contains("ok:Uia", receipt.Message);
        Assert.Equal(1, uiaInvoker.CallCount);
        Assert.Same(target, uiaInvoker.Targets[0]);
    }

    [Fact]
    public async Task ExecuteAsync_ApiOrComAvailable_RecordsApiOrComMechanism()
    {
        var target = TestData.Button();
        var apiInvoker = new FakeMechanismInvoker(Mechanism.ApiOrCom);
        var resolver = new MechanismResolver(
            new FakeUiaProbe(available: true),
            new ExecutionCapabilities(ApiOrComAvailable: true),
            new IMechanismInvoker[]
            {
                apiInvoker,
                new FakeMechanismInvoker(Mechanism.Uia)
            });
        var executor = new ActionExecutor(resolver, new SafeCatalog(), new FakeElementLookup(target));

        var receipt = await executor.ExecuteAsync(TestData.Intent("click_element", "btn-submit"));

        Assert.Equal(ActionStatus.Success, receipt.Status);
        Assert.Contains("Mechanism=ApiOrCom", receipt.Message);
        Assert.Equal(1, apiInvoker.CallCount);
    }

    [Fact]
    public async Task ExecuteAsync_ElementWithoutUia_FallsBackToSynthesizedInput()
    {
        var target = TestData.Button();
        var input = new FakeInputSimulator();
        var synthInvoker = new SynthesizedInputInvoker(input);
        var uiaInvoker = new FakeMechanismInvoker(Mechanism.Uia);
        var resolver = new MechanismResolver(
            new FakeUiaProbe(available: false),
            new ExecutionCapabilities(),
            new IMechanismInvoker[]
            {
                new FakeMechanismInvoker(Mechanism.ApiOrCom),
                new FakeMechanismInvoker(Mechanism.VettedLaunch),
                uiaInvoker,
                new FakeMechanismInvoker(Mechanism.Win32Message),
                synthInvoker,
                new FakeMechanismInvoker(Mechanism.VisionCoords)
            });
        var executor = new ActionExecutor(resolver, new SafeCatalog(), new FakeElementLookup(target));

        var receipt = await executor.ExecuteAsync(TestData.Intent("click_element", "btn-submit"));

        Assert.Equal(ActionStatus.Success, receipt.Status);
        Assert.Contains("Mechanism=SynthesizedInput", receipt.Message);
        Assert.Equal(0, uiaInvoker.CallCount);
        // Element bounds: X=10,Y=20,W=100,H=30 -> center logical (60,35), DPI 1.
        Assert.Equal(new Point(60, 35), Assert.Single(input.Clicks));
    }

    [Fact]
    public async Task ExecuteAsync_Hover_WithElementTarget_CallsHoverWithoutClick()
    {
        var target = TestData.Button();
        var input = new FakeInputSimulator();
        var resolver = new MechanismResolver(
            new FakeUiaProbe(false),
            new ExecutionCapabilities(),
            new IMechanismInvoker[]
            {
                new SynthesizedInputInvoker(input),
                new FakeMechanismInvoker(Mechanism.VisionCoords)
            });
        var executor = new ActionExecutor(resolver, new SafeCatalog(), new FakeElementLookup(target));

        var receipt = await executor.ExecuteAsync(
            TestData.Intent("hover", "btn-submit"),
            Array.Empty<UIElement>(),
            CancellationToken.None);

        Assert.Equal(ActionStatus.Success, receipt.Status);
        Assert.Contains("Hovered at 60,35", receipt.Message, StringComparison.Ordinal);
        var hover = Assert.Single(input.Hovers);
        Assert.Equal(new Point(60, 35), hover);
        Assert.Empty(input.Clicks);
        Assert.Equal(new Point(60, 35), Assert.Single(input.PointerMoves));
        Assert.Contains("hover", input.Events);
    }

    [Fact]
    public async Task ExecuteAsync_Hover_WithCanvasCoords_UsesVisionCoordsAndHoversAtMappedPoint()
    {
        var input = new FakeInputSimulator();
        var canvas = new CanvasRect(0, 0, 100, 100);
        var resolver = new MechanismResolver(
            new FakeUiaProbe(false),
            new ExecutionCapabilities(),
            new IMechanismInvoker[]
            {
                new SynthesizedInputInvoker(input),
                new VisionCoordsInvoker(input, canvas, dpiScale: 1.0)
            });
        var executor = new ActionExecutor(resolver, new SafeCatalog(), new NullElementLookup());

        var receipt = await executor.ExecuteAsync(
            TestData.Intent(
                "hover",
                string.Empty,
                new Dictionary<string, string> { ["x"] = "0.5", ["y"] = "0.5" }),
            Array.Empty<UIElement>(),
            CancellationToken.None);

        Assert.Equal(ActionStatus.Success, receipt.Status);
        Assert.Contains("Mechanism=VisionCoords", receipt.Message, StringComparison.Ordinal);
        var hover = Assert.Single(input.Hovers);
        Assert.Equal(new Point(50, 50), hover);
        Assert.Empty(input.Clicks);
    }

    [Fact]
    public async Task ExecuteAsync_CanvasClickWithNoElement_RecordsVisionCoordsAndMapsCenter()
    {
        var input = new FakeInputSimulator();
        var canvas = new CanvasRect(0, 0, 400, 200);
        var resolver = new MechanismResolver(
            new FakeUiaProbe(available: false),
            new ExecutionCapabilities(),
            new IMechanismInvoker[]
            {
                new FakeMechanismInvoker(Mechanism.ApiOrCom),
                new FakeMechanismInvoker(Mechanism.VettedLaunch),
                new FakeMechanismInvoker(Mechanism.Uia),
                new FakeMechanismInvoker(Mechanism.Win32Message),
                new SynthesizedInputInvoker(input, dpiScale: 1.0, canvasRect: canvas),
                new VisionCoordsInvoker(input, canvas, dpiScale: 2.0)
            });
        var executor = new ActionExecutor(resolver, new SafeCatalog(), new NullElementLookup());
        var intent = TestData.Intent(
            "click_coords",
            string.Empty,
            new Dictionary<string, string> { ["x"] = "0.5", ["y"] = "0.5" });

        var receipt = await executor.ExecuteAsync(intent);

        Assert.Equal(ActionStatus.Success, receipt.Status);
        Assert.Contains("Mechanism=VisionCoords", receipt.Message);
        Assert.Equal(new Point(400, 200), Assert.Single(input.Clicks));
    }

    [Fact]
    public async Task ExecuteAsync_CanvasAwareClick_UsesSuppliedWindowRectInsteadOfHardcodedDesktop()
    {
        var input = new FakeInputSimulator();
        var seenRects = new List<CanvasRect>();
        var defaultInput = new FakeInputSimulator();
        var defaultResolver = new MechanismResolver(
            new FakeUiaProbe(available: false),
            new ExecutionCapabilities(),
            new IMechanismInvoker[]
            {
                new FakeMechanismInvoker(Mechanism.ApiOrCom),
                new FakeMechanismInvoker(Mechanism.VettedLaunch),
                new FakeMechanismInvoker(Mechanism.Uia),
                new FakeMechanismInvoker(Mechanism.Win32Message),
                new SynthesizedInputInvoker(defaultInput, dpiScale: 1.0, canvasRect: new CanvasRect(0, 0, 1920, 1080)),
                new VisionCoordsInvoker(defaultInput, new CanvasRect(0, 0, 1920, 1080), dpiScale: 1.0)
            });

        var executor = new ActionExecutor(
            defaultResolver,
            new SafeCatalog(),
            new NullElementLookup(),
            resolverFactory: canvasRect =>
            {
                seenRects.Add(canvasRect);
                return new MechanismResolver(
                    new FakeUiaProbe(available: false),
                    new ExecutionCapabilities(),
                    new IMechanismInvoker[]
                    {
                        new FakeMechanismInvoker(Mechanism.ApiOrCom),
                        new FakeMechanismInvoker(Mechanism.VettedLaunch),
                        new FakeMechanismInvoker(Mechanism.Uia),
                        new FakeMechanismInvoker(Mechanism.Win32Message),
                        new SynthesizedInputInvoker(input, dpiScale: 1.0, canvasRect: canvasRect),
                        new VisionCoordsInvoker(input, canvasRect, dpiScale: 1.0)
                    });
            });
        var windowRect = new CanvasRect(100, 200, 800, 600);
        var intent = TestData.Intent(
            "click_coords",
            string.Empty,
            new Dictionary<string, string> { ["x"] = "0.25", ["y"] = "0.5" });

        var receipt = await ((ICanvasAwareActionExecutor)executor).ExecuteAsync(
            intent,
            grounding: null,
            windowRect,
            CancellationToken.None);

        Assert.Equal(ActionStatus.Success, receipt.Status);
        Assert.Contains("Mechanism=VisionCoords", receipt.Message);
        Assert.Equal(windowRect, Assert.Single(seenRects));
        Assert.Empty(defaultInput.Clicks);
        // 100 + 0.25*800 = 300; 200 + 0.5*600 = 500.
        Assert.Equal(new Point(300, 500), Assert.Single(input.Clicks));
    }

    [Fact]
    public async Task ExecuteAsync_LaunchApp_InvokesVettedLaunchWithArgsAndRecordsMechanism()
    {
        var launcher = new FakeProcessLauncher(shouldSucceed: true);
        var resolver = new MechanismResolver(
            new FakeUiaProbe(available: false),
            new ExecutionCapabilities(),
            new IMechanismInvoker[]
            {
                new FakeMechanismInvoker(Mechanism.ApiOrCom),
                new VettedLaunchInvoker(launcher),
                new FakeMechanismInvoker(Mechanism.Uia),
                new FakeMechanismInvoker(Mechanism.Win32Message),
                new FakeMechanismInvoker(Mechanism.SynthesizedInput),
                new FakeMechanismInvoker(Mechanism.VisionCoords)
            });
        var executor = new ActionExecutor(resolver);
        var intent = TestData.Intent(
            "launch_app",
            "notepad.exe",
            new Dictionary<string, string> { ["args"] = "--new-window file.txt" });

        var receipt = await executor.ExecuteAsync(intent);

        Assert.Equal(ActionStatus.Success, receipt.Status);
        Assert.Contains("Mechanism=VettedLaunch", receipt.Message);
        Assert.Equal("notepad.exe", launcher.LastLaunchedApp);
        Assert.Equal(new[] { "--new-window", "file.txt" }, launcher.LaunchedArgLists[^1]);
    }

    [Fact]
    public async Task ExecuteAsync_LaunchFailure_ReturnsFailedReceiptWithMechanism()
    {
        var launcher = new FakeProcessLauncher(shouldSucceed: false);
        var resolver = new MechanismResolver(
            new FakeUiaProbe(false),
            new ExecutionCapabilities(),
            new IMechanismInvoker[]
            {
                new VettedLaunchInvoker(launcher)
            });
        // Resolver needs all needed invokers; only launch is selected here.
        var executor = new ActionExecutor(resolver);

        var receipt = await executor.ExecuteAsync(TestData.Intent("launch_app", "notepad.exe"));

        Assert.Equal(ActionStatus.Failed, receipt.Status);
        Assert.Contains("Mechanism=VettedLaunch", receipt.Message);
        Assert.Contains("Failed to launch", receipt.Message);
    }

    [Theory]
    [InlineData("lock")]
    [InlineData("sleep")]
    [InlineData("restart")]
    [InlineData("shutdown")]
    public async Task ExecuteAsync_SystemPower_UsesDedicatedInvokerAndRecordsMechanism(string action)
    {
        var power = new FakeSystemPowerExecutor();
        var resolver = new MechanismResolver(
            new FakeUiaProbe(available: false),
            new ExecutionCapabilities(),
            new IMechanismInvoker[] { new SystemPowerInvoker(power) });
        var executor = new ActionExecutor(resolver);
        var intent = TestData.Intent(
            "system_power",
            action,
            new Dictionary<string, string> { ["action"] = action });

        var receipt = await executor.ExecuteAsync(intent);

        Assert.Equal(ActionStatus.Success, receipt.Status);
        Assert.Contains("Mechanism=SystemPower", receipt.Message);
        Assert.Equal(action, Assert.Single(power.Actions));
    }

    [Fact]
    public async Task ExecuteAsync_SystemPowerExecutorFailure_ReturnsFailedReceipt()
    {
        var power = new FakeSystemPowerExecutor(shouldSucceed: false);
        var resolver = new MechanismResolver(
            new FakeUiaProbe(available: false),
            new ExecutionCapabilities(),
            new IMechanismInvoker[] { new SystemPowerInvoker(power) });
        var executor = new ActionExecutor(resolver);

        var receipt = await executor.ExecuteAsync(TestData.Intent("system_power", "lock"));

        Assert.Equal(ActionStatus.Failed, receipt.Status);
        Assert.Contains("Mechanism=SystemPower", receipt.Message);
        Assert.Equal("lock", Assert.Single(power.Actions));
    }

    [Fact]
    public async Task DefaultSystemPowerExecutor_LockAndSleep_UseWin32DelegatesWithoutLauncher()
    {
        var launcher = new FakeProcessLauncher();
        var lockCalls = 0;
        var sleepCalls = 0;
        var executor = new DefaultSystemPowerExecutor(
            launcher,
            lockWorkstation: () =>
            {
                lockCalls++;
                return true;
            },
            suspend: () =>
            {
                sleepCalls++;
                return true;
            });

        Assert.True(await executor.ExecuteAsync("lock", CancellationToken.None));
        Assert.True(await executor.ExecuteAsync("sleep", CancellationToken.None));

        Assert.Equal(1, lockCalls);
        Assert.Equal(1, sleepCalls);
        Assert.Equal(0, launcher.CallCount);
    }

    [Theory]
    [InlineData("restart", "/r")]
    [InlineData("shutdown", "/s")]
    public async Task DefaultSystemPowerExecutor_RestartAndShutdown_UseFixedShutdownArgs(
        string action,
        string flag)
    {
        var launcher = new FakeProcessLauncher();
        var executor = new DefaultSystemPowerExecutor(
            launcher,
            lockWorkstation: () => true,
            suspend: () => true);

        Assert.True(await executor.ExecuteAsync(action, CancellationToken.None));

        Assert.Equal("shutdown.exe", launcher.LastLaunchedApp);
        Assert.Equal(new[] { flag, "/t", "5" }, launcher.LaunchedArgLists[^1]);
    }

    [Fact]
    public async Task DefaultSystemPowerExecutor_UnknownAction_ReturnsFalseWithoutSideEffects()
    {
        var launcher = new FakeProcessLauncher();
        var lockCalls = 0;
        var sleepCalls = 0;
        var executor = new DefaultSystemPowerExecutor(
            launcher,
            lockWorkstation: () =>
            {
                lockCalls++;
                return true;
            },
            suspend: () =>
            {
                sleepCalls++;
                return true;
            });

        Assert.False(await executor.ExecuteAsync("hibernate", CancellationToken.None));

        Assert.Equal(0, lockCalls);
        Assert.Equal(0, sleepCalls);
        Assert.Equal(0, launcher.CallCount);
    }

    [Fact]
    public async Task ExecuteAsync_InvokerFailure_ReturnsFailedReceiptNotException()
    {
        var target = TestData.Button();
        var failing = new FakeMechanismInvoker(Mechanism.Uia, success: false);
        var fallback = new FakeMechanismInvoker(Mechanism.SynthesizedInput, success: false);
        var resolver = new MechanismResolver(
            new FakeUiaProbe(available: true),
            new ExecutionCapabilities(),
            new IMechanismInvoker[]
            {
                new FakeMechanismInvoker(Mechanism.ApiOrCom),
                new FakeMechanismInvoker(Mechanism.VettedLaunch),
                failing,
                new FakeMechanismInvoker(Mechanism.Win32Message),
                fallback,
                new FakeMechanismInvoker(Mechanism.VisionCoords)
            });
        var executor = new ActionExecutor(resolver, new SafeCatalog(), new FakeElementLookup(target));

        var receipt = await executor.ExecuteAsync(TestData.Intent("click_element", "btn-submit"));

        Assert.Equal(ActionStatus.Failed, receipt.Status);
        Assert.Contains("Mechanism=SynthesizedInput", receipt.Message);
        Assert.Contains("failed:SynthesizedInput", receipt.Message);
        Assert.Equal(1, failing.CallCount);
        Assert.Equal(1, fallback.CallCount);
    }

    [Fact]
    public async Task ExecuteAsync_UiaInvokerFailure_FallsBackToSynthesizedInputAndRecordsMechanism()
    {
        var target = TestData.Button();
        var uia = new FakeMechanismInvoker(Mechanism.Uia, success: false);
        var fallback = new FakeMechanismInvoker(Mechanism.SynthesizedInput);
        var resolver = new MechanismResolver(
            new FakeUiaProbe(available: true),
            new ExecutionCapabilities(),
            new IMechanismInvoker[]
            {
                new FakeMechanismInvoker(Mechanism.ApiOrCom),
                new FakeMechanismInvoker(Mechanism.VettedLaunch),
                uia,
                new FakeMechanismInvoker(Mechanism.Win32Message),
                fallback,
                new FakeMechanismInvoker(Mechanism.VisionCoords)
            });
        var executor = new ActionExecutor(resolver, new SafeCatalog(), new FakeElementLookup(target));

        var receipt = await executor.ExecuteAsync(TestData.Intent("click_element", "btn-submit"));

        Assert.Equal(ActionStatus.Success, receipt.Status);
        Assert.Contains("Mechanism=SynthesizedInput", receipt.Message);
        Assert.Contains("ok:SynthesizedInput", receipt.Message);
        Assert.Equal(1, uia.CallCount);
        Assert.Equal(1, fallback.CallCount);
        Assert.Same(target, Assert.Single(fallback.Targets));
    }

    [Fact]
    public async Task ExecuteAsync_Win32MessageFailure_FallsBackToSynthesizedInputAndRecordsMechanism()
    {
        var target = TestData.Button();
        var win32 = new FakeMechanismInvoker(Mechanism.Win32Message, success: false);
        var fallback = new FakeMechanismInvoker(Mechanism.SynthesizedInput);
        var resolver = new MechanismResolver(
            new FakeUiaProbe(available: false),
            new ExecutionCapabilities(Win32MessageAvailable: true),
            new IMechanismInvoker[]
            {
                new FakeMechanismInvoker(Mechanism.ApiOrCom),
                new FakeMechanismInvoker(Mechanism.VettedLaunch),
                new FakeMechanismInvoker(Mechanism.Uia),
                win32,
                fallback,
                new FakeMechanismInvoker(Mechanism.VisionCoords)
            });
        var executor = new ActionExecutor(resolver, new SafeCatalog(), new FakeElementLookup(target));

        var receipt = await executor.ExecuteAsync(TestData.Intent("click_element", "btn-submit"));

        Assert.Equal(ActionStatus.Success, receipt.Status);
        Assert.Contains("Mechanism=SynthesizedInput", receipt.Message);
        Assert.Contains("ok:SynthesizedInput", receipt.Message);
        Assert.Equal(1, win32.CallCount);
        Assert.Equal(1, fallback.CallCount);
    }

    [Fact]
    public async Task ExecuteAsync_OpenFile_WithVettedPath_OpensThroughVettedLaunch()
    {
        var launcher = new FakeProcessLauncher();
        var resolver = new MechanismResolver(
            new FakeUiaProbe(available: false),
            new ExecutionCapabilities(),
            new IMechanismInvoker[] { new VettedLaunchInvoker(launcher) });
        var executor = new ActionExecutor(resolver);
        var path = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            "nested",
            "report.pdf");
        var intent = TestData.Intent(
            "open_file",
            path,
            new Dictionary<string, string> { ["path"] = path });

        var receipt = await executor.ExecuteAsync(intent);

        Assert.Equal(ActionStatus.Success, receipt.Status);
        Assert.Contains("Mechanism=VettedLaunch", receipt.Message);
        Assert.Equal(path, Assert.Single(launcher.OpenedFiles));
        Assert.Empty(launcher.LaunchedApps);
    }

    [Fact]
    public async Task ExecuteAsync_OpenFile_OutsideVettedFolders_IsBlockedWithoutLaunching()
    {
        var launcher = new FakeProcessLauncher();
        var resolver = new MechanismResolver(
            new FakeUiaProbe(available: false),
            new ExecutionCapabilities(),
            new IMechanismInvoker[] { new VettedLaunchInvoker(launcher) });
        var executor = new ActionExecutor(resolver);
        var path = Path.Combine(Path.GetTempPath(), "report.pdf");

        var receipt = await executor.ExecuteAsync(TestData.Intent("open_file", path));

        Assert.Equal(ActionStatus.Failed, receipt.Status);
        Assert.Contains("Blocked", receipt.Message);
        Assert.Empty(launcher.OpenedFiles);
        Assert.Equal(0, launcher.CallCount);
    }

    [Fact]
    public async Task ExecuteAsync_WebSearch_UsesVettedLaunchWithEncodedQuery()
    {
        var launcher = new FakeProcessLauncher(shouldSucceed: true);
        var resolver = new MechanismResolver(
            new FakeUiaProbe(false),
            new ExecutionCapabilities(),
            new IMechanismInvoker[] { new VettedLaunchInvoker(launcher) });
        var executor = new ActionExecutor(resolver);

        var receipt = await executor.ExecuteAsync(TestData.Intent("web_search", "splash down docs"));

        Assert.Equal(ActionStatus.Success, receipt.Status);
        Assert.Contains("Mechanism=VettedLaunch", receipt.Message);
        Assert.Equal("https://www.google.com/search?q=splash%20down%20docs", launcher.LastLaunchedApp);
    }

    [Fact]
    public async Task ExecuteAsync_OpenUrlWithUnsafeScheme_ReturnsFailedReceiptAndNoLaunch()
    {
        var launcher = new FakeProcessLauncher();
        var resolver = new MechanismResolver(
            new FakeUiaProbe(false),
            new ExecutionCapabilities(),
            new IMechanismInvoker[] { new VettedLaunchInvoker(launcher) });
        var executor = new ActionExecutor(resolver);

        var receipt = await executor.ExecuteAsync(TestData.Intent("open_url", "javascript:alert(1)"));

        Assert.Equal(ActionStatus.Failed, receipt.Status);
        Assert.Contains("Mechanism=None", receipt.Message);
        Assert.Equal(0, launcher.CallCount);
    }

    [Fact]
    public async Task ExecuteAsync_DragWithCanvas_MapsEndpointsAndMovesInMultipleSteps()
    {
        var input = new FakeInputSimulator();
        var canvas = new CanvasRect(0, 0, 200, 100);
        var resolver = new MechanismResolver(
            new FakeUiaProbe(false),
            new ExecutionCapabilities(),
            new IMechanismInvoker[]
            {
                new SynthesizedInputInvoker(input, dpiScale: 1.0, canvasRect: canvas),
                new VisionCoordsInvoker(input, canvas, dpiScale: 1.0)
            });
        var executor = new ActionExecutor(resolver);
        var intent = TestData.Intent(
            "drag",
            string.Empty,
            new Dictionary<string, string>
            {
                ["fromX"] = "0",
                ["fromY"] = "0",
                ["toX"] = "1",
                ["toY"] = "0",
                ["steps"] = "5"
            });

        var receipt = await executor.ExecuteAsync(intent);

        Assert.Equal(ActionStatus.Success, receipt.Status);
        Assert.Contains("Mechanism=VisionCoords", receipt.Message);
        Assert.Equal(new Point(0, 0), input.PointerMoves[0]);
        Assert.Equal(new Point(200, 0), input.PointerMoves[^1]);
        Assert.Equal(6, input.PointerMoves.Count);
        Assert.True(input.PointerMoves.Count > 2);
    }

    [Fact]
    public void Receipt_RecordsMechanismFailureAndElapsed()
    {
        // Compile-time guard: ActionReceipt still exposes the fields the
        // executor populates for every outcome.
        var receipt = new ActionReceipt
        {
            Status = ActionStatus.Failed,
            Message = "Mechanism=None; Blocked",
            ElapsedMs = 1
        };

        Assert.Equal(ActionStatus.Failed, receipt.Status);
        Assert.Contains("Mechanism=None", receipt.Message);
        Assert.True(receipt.ElapsedMs >= 0);
    }

    [Fact]
    public async Task ExecuteAsync_ResolvesTargetByNameFromGrounding()
    {
        var target = TestData.Button();
        var uiaInvoker = new FakeMechanismInvoker(Mechanism.Uia);
        var resolver = new MechanismResolver(
            new FakeUiaProbe(available: true),
            new ExecutionCapabilities(),
            new IMechanismInvoker[] { uiaInvoker });
        var executor = new ActionExecutor(resolver, new SafeCatalog(), new NullElementLookup());
        var intent = TestData.Intent("click_element", "Save");
        var grounding = new List<UIElement>
        {
            new UIElement
            {
                Id = "uia-7",
                Name = "Save",
                ControlType = "ControlType.Button",
                BoundingBox = target.BoundingBox
            }
        };

        var receipt = await executor.ExecuteAsync(intent, grounding, CancellationToken.None);

        Assert.Equal(ActionStatus.Success, receipt.Status);
        Assert.Equal(1, uiaInvoker.CallCount);
        Assert.Equal("uia-7", uiaInvoker.Targets[0]!.Id);
    }

    [Fact]
    public async Task ExecuteAsync_UnresolvedTarget_FailsWithClearReason()
    {
        var invokers = AllFakes();
        var resolver = new MechanismResolver(
            new FakeUiaProbe(available: false),
            new ExecutionCapabilities(),
            invokers);
        var executor = new ActionExecutor(resolver, new SafeCatalog(), new NullElementLookup());
        var intent = TestData.Intent("click_element", "missing-element");

        var receipt = await executor.ExecuteAsync(intent, Array.Empty<UIElement>(), CancellationToken.None);

        Assert.Equal(ActionStatus.Failed, receipt.Status);
        Assert.Contains("could not resolve target 'missing-element'", receipt.Message, StringComparison.OrdinalIgnoreCase);
        Assert.All(invokers, invoker => Assert.Equal(0, invoker.CallCount));
    }

    [Fact]
    public async Task ExecuteAsync_NoElementButCanvasCoords_StillUsesVisionCoords()
    {
        var input = new FakeInputSimulator();
        var resolver = new MechanismResolver(
            new FakeUiaProbe(available: false),
            new ExecutionCapabilities(),
            new IMechanismInvoker[]
            {
                new SynthesizedInputInvoker(input),
                new VisionCoordsInvoker(input, new CanvasRect(0, 0, 100, 100))
            });
        var executor = new ActionExecutor(resolver, new SafeCatalog(), new NullElementLookup());
        var intent = TestData.Intent(
            "click_coords",
            string.Empty,
            new Dictionary<string, string> { ["x"] = "0.5", ["y"] = "0.5" });

        var receipt = await executor.ExecuteAsync(intent, Array.Empty<UIElement>(), CancellationToken.None);

        Assert.Equal(ActionStatus.Success, receipt.Status);
        Assert.Contains("Mechanism=VisionCoords", receipt.Message);
        var click = Assert.Single(input.Clicks);
        Assert.Equal(50, click.X);
        Assert.Equal(50, click.Y);
    }

    [Fact]
    public async Task SynthesizedType_FocusesTargetBeforeSendingInput()
    {
        var target = TestData.Button();
        var input = new FakeInputSimulator();
        var invoker = new SynthesizedInputInvoker(input);
        var command = new SafeCommand { Kind = SafeCommandKind.UiType, Text = "hello" };

        var result = await invoker.InvokeAsync(command, target, CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal("focus", input.Events[0]);
        Assert.Contains("keycombo", input.Events);
        Assert.Same(target, Assert.Single(input.FocusedTargets));
    }

    [Fact]
    public async Task SynthesizedClick_FocusesTargetBeforeClick()
    {
        var target = TestData.Button();
        var input = new FakeInputSimulator();
        var invoker = new SynthesizedInputInvoker(input);
        var command = new SafeCommand { Kind = SafeCommandKind.UiClick };

        var result = await invoker.InvokeAsync(command, target, CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal(["focus", "click"], input.Events);
    }

    [Fact]
    public async Task SynthesizedType_WithCanvasCoords_ClicksCanvasPointBeforePaste()
    {
        var input = new FakeInputSimulator();
        var canvas = new CanvasRect(0, 0, 200, 100);
        var invoker = new SynthesizedInputInvoker(input, dpiScale: 1.0, canvasRect: canvas);
        var command = new SafeCommand
        {
            Kind = SafeCommandKind.UiType,
            Text = "hello",
            HasCanvasCoords = true,
            X = 0.25,
            Y = 0.5
        };

        var result = await invoker.InvokeAsync(command, null, CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal(new Point(50, 50), Assert.Single(input.Clicks));
        Assert.Contains("keycombo", input.Events);
    }

    [Theory]
    [InlineData("ControlType.Pane")]
    [InlineData("ControlType.Window")]
    [InlineData("ControlType.Group")]
    public async Task SynthesizedType_ContainerTarget_DoesNotAutoClick(string controlType)
    {
        var target = new UIElement
        {
            Id = "container",
            Name = "Container",
            ControlType = controlType,
            BoundingBox = TestData.Button().BoundingBox
        };
        var input = new FakeInputSimulator();
        var invoker = new SynthesizedInputInvoker(input);

        var result = await invoker.InvokeAsync(
            new SafeCommand { Kind = SafeCommandKind.UiType, Text = "hello" },
            target,
            CancellationToken.None);

        Assert.True(result.Success);
        Assert.Empty(input.Clicks);
        Assert.Contains("keycombo", input.Events);
    }

    [Fact]
    public async Task SynthesizedType_EditableTarget_AutoClicksControl()
    {
        var target = new UIElement
        {
            Id = "edit",
            Name = "Search",
            ControlType = "ControlType.Edit",
            BoundingBox = TestData.Button().BoundingBox
        };
        var input = new FakeInputSimulator();
        var invoker = new SynthesizedInputInvoker(input);

        await invoker.InvokeAsync(
            new SafeCommand { Kind = SafeCommandKind.UiType, Text = "hello" },
            target,
            CancellationToken.None);

        Assert.Single(input.Clicks);
    }

    [Fact]
    public async Task SynthesizedType_ReplaceExisting_SelectsAllBeforePaste()
    {
        var input = new FakeInputSimulator();
        var invoker = new SynthesizedInputInvoker(input);
        var command = new SafeCommand
        {
            Kind = SafeCommandKind.UiType,
            Text = "greenwashing",
            ReplaceExisting = true
        };

        var result = await invoker.InvokeAsync(command, null, CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal(2, input.KeyCombos.Count);
        Assert.Equal(new[] { "ctrl", "a" }, input.KeyCombos[0]);
        Assert.Equal(new[] { "Ctrl", "V" }, input.KeyCombos[1]);
    }

    [Fact]
    public async Task SynthesizedType_WithoutReplace_DoesNotSelectAll()
    {
        var input = new FakeInputSimulator();
        var invoker = new SynthesizedInputInvoker(input);
        var command = new SafeCommand { Kind = SafeCommandKind.UiType, Text = "greenwashing" };

        var result = await invoker.InvokeAsync(command, null, CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal(new[] { "Ctrl", "V" }, Assert.Single(input.KeyCombos));
        Assert.DoesNotContain(
            input.KeyCombos,
            keys => keys.SequenceEqual(new[] { "ctrl", "a" }, StringComparer.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task SynthesizedType_ComboBoxTarget_UsesSendKeysInsteadOfPaste()
    {
        var target = new UIElement
        {
            Id = "color-select",
            Name = "Color",
            ControlType = "ControlType.ComboBox",
            BoundingBox = TestData.Button().BoundingBox
        };
        var input = new FakeInputSimulator();
        var invoker = new SynthesizedInputInvoker(input);

        var result = await invoker.InvokeAsync(
            new SafeCommand { Kind = SafeCommandKind.UiType, Text = "QA" },
            target,
            CancellationToken.None);

        Assert.True(result.Success);
        Assert.Single(input.Clicks);
        Assert.Single(input.TypedKeys);
        Assert.Equal("QA", input.TypedKeys[0]);
        Assert.DoesNotContain(
            input.KeyCombos,
            keys => keys.SequenceEqual(new[] { "Ctrl", "V" }, StringComparer.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task SynthesizedType_EditTarget_StillUsesPaste()
    {
        var target = new UIElement
        {
            Id = "search-box",
            Name = "Search",
            ControlType = "ControlType.Edit",
            BoundingBox = TestData.Button().BoundingBox
        };
        var input = new FakeInputSimulator();
        var invoker = new SynthesizedInputInvoker(input);

        var result = await invoker.InvokeAsync(
            new SafeCommand { Kind = SafeCommandKind.UiType, Text = "greenwashing" },
            target,
            CancellationToken.None);

        Assert.True(result.Success);
        Assert.Single(input.Clicks);
        Assert.Equal(new[] { "Ctrl", "V" }, Assert.Single(input.KeyCombos));
        Assert.Empty(input.TypedKeys);
    }

    [Fact]
    public async Task SynthesizedScroll_WithCanvasCoords_WheelsAtMappedPoint()
    {
        var input = new FakeInputSimulator();
        var canvas = new CanvasRect(0, 0, 200, 100);
        var invoker = new SynthesizedInputInvoker(input, dpiScale: 1.0, canvasRect: canvas);
        var command = new SafeCommand
        {
            Kind = SafeCommandKind.Scroll,
            Direction = "down",
            Amount = 2,
            HasCanvasCoords = true,
            X = 0.5,
            Y = 0.25
        };

        var result = await invoker.InvokeAsync(command, null, CancellationToken.None);

        Assert.True(result.Success);
        var wheel = Assert.Single(input.Wheels);
        Assert.Equal(-240, wheel.Delta);
        Assert.Equal(new Point(100, 25), wheel.At);
    }

    [Fact]
    public async Task SynthesizedScroll_WithoutPoint_WheelsWithoutCoordinates()
    {
        var input = new FakeInputSimulator();
        var invoker = new SynthesizedInputInvoker(input);
        var command = new SafeCommand
        {
            Kind = SafeCommandKind.Scroll,
            Direction = "down",
            Amount = 1
        };

        var result = await invoker.InvokeAsync(command, null, CancellationToken.None);

        Assert.True(result.Success);
        var wheel = Assert.Single(input.Wheels);
        Assert.Equal(-120, wheel.Delta);
        Assert.Null(wheel.At);
    }

    [Fact]
    public async Task ExecuteAsync_ClickElement_WithUiaBanned_SkipsUiaAndUsesSynthesizedInput()
    {
        var target = TestData.Button();
        var uiaInvoker = new FakeMechanismInvoker(Mechanism.Uia);
        var input = new FakeInputSimulator();
        var synthInvoker = new SynthesizedInputInvoker(input);
        var resolver = new MechanismResolver(
            new FakeUiaProbe(available: true),
            new ExecutionCapabilities(),
            new IMechanismInvoker[]
            {
                new FakeMechanismInvoker(Mechanism.ApiOrCom),
                new FakeMechanismInvoker(Mechanism.VettedLaunch),
                uiaInvoker,
                new FakeMechanismInvoker(Mechanism.Win32Message),
                synthInvoker,
                new FakeMechanismInvoker(Mechanism.VisionCoords)
            });
        var executor = new ActionExecutor(resolver, new SafeCatalog(), new FakeElementLookup(target));

        var receipt = await executor.ExecuteAsync(
            TestData.Intent("click_element", "btn-submit"),
            Array.Empty<UIElement>(),
            canvasRect: null,
            allowUia: false,
            CancellationToken.None);

        Assert.Equal(ActionStatus.Success, receipt.Status);
        Assert.Contains("Mechanism=SynthesizedInput", receipt.Message);
        Assert.Equal(0, uiaInvoker.CallCount);
        Assert.Equal(new Point(60, 35), Assert.Single(input.Clicks));
    }

    [Theory]
    [InlineData("msedge.exe")]
    [InlineData("chrome.exe")]
    [InlineData("BRAVE")]
    [InlineData("firefox.exe")]
    [InlineData("Opera.exe")]
    [InlineData("vivaldi.exe")]
    [InlineData("arc.exe")]
    [InlineData("  chrome.exe  ")]
    public void IsBrowserProcess_BrowserProcessNames_ReturnsTrue(string processName)
    {
        Assert.True(ActionExecutor.IsBrowserProcess(processName));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("notepad.exe")]
    [InlineData("WINWORD.EXE")]
    [InlineData("explorer.exe")]
    [InlineData("Code.exe")]
    public void IsBrowserProcess_NonBrowserProcessNames_ReturnsFalse(string? processName)
    {
        Assert.False(ActionExecutor.IsBrowserProcess(processName));
    }

    private static List<FakeMechanismInvoker> AllFakes()
    {
        return Enum.GetValues<Mechanism>()
            .Select(mechanism => new FakeMechanismInvoker(mechanism))
            .ToList();
    }
}
