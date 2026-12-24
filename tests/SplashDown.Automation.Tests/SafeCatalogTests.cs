namespace SplashDown.Automation.Tests;

public class SafeCatalogTests
{
    private readonly SafeCatalog _catalog = new();

    [Theory]
    [InlineData("launch_app", "notepad.exe", SafeCommandKind.LaunchApp)]
    [InlineData("open_url", "https://example.com/path?q=1", SafeCommandKind.OpenUrl)]
    [InlineData("web_search", "splashdown docs", SafeCommandKind.WebSearch)]
    [InlineData("doc_insert", "hello world", SafeCommandKind.DocInsert)]
    [InlineData("click_element", "btn-submit", SafeCommandKind.UiClick)]
    [InlineData("type_text", "hello", SafeCommandKind.UiType)]
    [InlineData("scroll", "down", SafeCommandKind.Scroll)]
    public void TryResolve_KnownIntent_ResolvesToExpectedCommand(
        string actionType,
        string target,
        SafeCommandKind expectedKind)
    {
        var intent = TestData.Intent(actionType, target);

        var resolved = _catalog.TryResolve(intent, out var command);

        Assert.True(resolved);
        Assert.Equal(expectedKind, command.Kind);
    }

    [Fact]
    public void TryResolve_LaunchApp_ValidatesAndParsesArgs()
    {
        var intent = TestData.Intent(
            "launch_app",
            "notepad.exe",
            new Dictionary<string, string> { ["args"] = "--new-window file.txt" });

        var resolved = _catalog.TryResolve(intent, out var command);

        Assert.True(resolved);
        Assert.Equal(SafeCommandKind.LaunchApp, command.Kind);
        Assert.Equal("notepad.exe", command.App);
        Assert.Equal(new[] { "--new-window", "file.txt" }, command.Args);
    }

    [Fact]
    public void TryResolve_OpenUrl_AcceptsHttpAndHttps_RejectsOtherSchemes()
    {
        Assert.True(_catalog.TryResolve(
            TestData.Intent("open_url", "https://example.com/ok"),
            out _));
        Assert.True(_catalog.TryResolve(
            TestData.Intent("open_url", "http://example.com/ok"),
            out _));

        Assert.False(_catalog.TryResolve(
            TestData.Intent("open_url", "https://example.com/ok more"),
            out _));
        Assert.False(_catalog.TryResolve(
            TestData.Intent("open_url", "file:///C:/Windows/win.ini"),
            out _));
        Assert.False(_catalog.TryResolve(
            TestData.Intent("open_url", "javascript:alert(1)"),
            out _));
    }

    [Fact]
    public void TryResolve_TypeAtCoords_RequiresAndCarriesCanvasPoint()
    {
        var intent = TestData.Intent(
            "type_at_coords",
            string.Empty,
            new Dictionary<string, string>
            {
                ["text"] = "hello",
                ["x"] = "0.5",
                ["y"] = "0.25"
            });

        Assert.True(_catalog.TryResolve(intent, out var command));
        Assert.Equal(SafeCommandKind.UiType, command.Kind);
        Assert.True(command.HasCanvasCoords);
        Assert.Equal(0.5, command.X, 3);
        Assert.Equal(0.25, command.Y, 3);
        Assert.Equal("hello", command.Text);

        var noCoords = TestData.Intent(
            "type_at_coords",
            string.Empty,
            new Dictionary<string, string> { ["text"] = "hello" });
        Assert.False(_catalog.TryResolve(noCoords, out _));

        var partial = TestData.Intent(
            "type_at_coords",
            string.Empty,
            new Dictionary<string, string> { ["text"] = "hello", ["x"] = "0.5" });
        Assert.False(_catalog.TryResolve(partial, out _));
    }

    [Fact]
    public void TryResolve_TypeText_ReplaceParam_MapsToReplaceExisting()
    {
        var replace = TestData.Intent(
            "type_text",
            string.Empty,
            new Dictionary<string, string> { ["text"] = "query", ["replace"] = "true" });
        Assert.True(_catalog.TryResolve(replace, out var replaceCommand));
        Assert.True(replaceCommand.ReplaceExisting);

        var append = TestData.Intent(
            "type_text",
            string.Empty,
            new Dictionary<string, string> { ["text"] = "query", ["replace"] = "false" });
        Assert.True(_catalog.TryResolve(append, out var appendCommand));
        Assert.False(appendCommand.ReplaceExisting);

        var omitted = TestData.Intent(
            "type_text",
            string.Empty,
            new Dictionary<string, string> { ["text"] = "query" });
        Assert.True(_catalog.TryResolve(omitted, out var omittedCommand));
        Assert.False(omittedCommand.ReplaceExisting);

        var invalid = TestData.Intent(
            "type_text",
            string.Empty,
            new Dictionary<string, string> { ["text"] = "query", ["replace"] = "maybe" });
        Assert.False(_catalog.TryResolve(invalid, out _));
    }

    [Fact]
    public void TryResolve_TypeAtCoords_ReplaceParam_MapsToReplaceExisting()
    {
        var intent = TestData.Intent(
            "type_at_coords",
            string.Empty,
            new Dictionary<string, string>
            {
                ["text"] = "query",
                ["x"] = "0.5",
                ["y"] = "0.5",
                ["replace"] = "true"
            });

        Assert.True(_catalog.TryResolve(intent, out var command));
        Assert.True(command.ReplaceExisting);
    }

    [Fact]
    public void TryResolve_TypeText_WithCanvasPoint_CarriesCoordinates()
    {
        var intent = TestData.Intent(
            "type_text",
            string.Empty,
            new Dictionary<string, string>
            {
                ["text"] = "hi",
                ["x"] = "0.1",
                ["y"] = "0.2"
            });

        Assert.True(_catalog.TryResolve(intent, out var command));
        Assert.True(command.HasCanvasCoords);
        Assert.Equal(0.1, command.X, 3);
    }

    [Fact]
    public void TryResolve_ClickCoords_NormalizesToCanvasCoordinates()
    {
        var intent = TestData.Intent(
            "click_coords",
            string.Empty,
            new Dictionary<string, string> { ["x"] = "0.25", ["y"] = "0.75" });

        var resolved = _catalog.TryResolve(intent, out var command);

        Assert.True(resolved);
        Assert.Equal(SafeCommandKind.UiClick, command.Kind);
        Assert.True(command.HasCanvasCoords);
        Assert.Equal(0.25, command.X, 3);
        Assert.Equal(0.75, command.Y, 3);
    }

    [Fact]
    public void TryResolve_FileOp_ValidatesOperationAndPath()
    {
        var intent = TestData.Intent(
            "file_op",
            @"C:\Temp\file.txt",
            new Dictionary<string, string> { ["op"] = "delete" });

        var resolved = _catalog.TryResolve(intent, out var command);

        Assert.True(resolved);
        Assert.Equal(SafeCommandKind.FileOp, command.Kind);
        Assert.Equal("delete", command.FileOperation);
        Assert.Equal(@"C:\Temp\file.txt", command.FilePath);
    }

    [Fact]
    public void TryResolve_FileOp_CopyRequiresValidDestination()
    {
        var noDestination = TestData.Intent(
            "file_op",
            @"C:\Temp\source.txt",
            new Dictionary<string, string> { ["op"] = "copy" });
        Assert.False(_catalog.TryResolve(noDestination, out _));

        var withDestination = TestData.Intent(
            "file_op",
            @"C:\Temp\source.txt",
            new Dictionary<string, string>
            {
                ["op"] = "copy",
                ["destination"] = @"C:\Temp\target.txt"
            });
        Assert.True(_catalog.TryResolve(withDestination, out var command));
        Assert.Equal(@"C:\Temp\target.txt", command.Destination);
    }

    [Fact]
    public void TryResolve_Drag_ValidatesNormalizedCoordsAndSteps()
    {
        var intent = TestData.Intent(
            "drag",
            string.Empty,
            new Dictionary<string, string>
            {
                ["fromX"] = "0.1",
                ["fromY"] = "0.2",
                ["toX"] = "0.9",
                ["toY"] = "0.8",
                ["steps"] = "6"
            });

        Assert.True(_catalog.TryResolve(intent, out var command));
        Assert.Equal(SafeCommandKind.Drag, command.Kind);
        Assert.Equal(6, command.Steps);
        Assert.Equal(0.1, command.FromX, 3);
        Assert.Equal(0.8, command.ToY, 3);
    }

    [Fact]
    public void TryResolve_KeyCombo_ValidatesKeys()
    {
        var valid = TestData.Intent(
            "key_combo",
            string.Empty,
            new Dictionary<string, string> { ["keys"] = "Ctrl+S" });

        Assert.True(_catalog.TryResolve(valid, out var command));
        Assert.Equal(SafeCommandKind.KeyCombo, command.Kind);
        Assert.Equal(new[] { "Ctrl", "S" }, command.Keys);
    }

    [Theory]
    [InlineData("run_shell")]
    [InlineData("shell")]
    [InlineData("powershell")]
    [InlineData("cmd")]
    [InlineData("terminal")]
    [InlineData("execute_command")]
    [InlineData("delete_file")]
    [InlineData("")]
    [InlineData("   ")]
    public void TryResolve_UnknownOrDangerousIntent_FailsClosed(string actionType)
    {
        var intent = TestData.Intent(actionType, "calc.exe");

        Assert.False(_catalog.TryResolve(intent, out var command));
        Assert.Null(command);
    }

    [Theory]
    [InlineData("notepad.exe; calc.exe")]
    [InlineData("notepad.exe && del *")]
    [InlineData("cmd /c calc.exe")]
    [InlineData("..\\..\\windows\\system32\\cmd.exe")]
    [InlineData("")]
    public void TryResolve_LaunchApp_RejectsUnsafeAppNames(string app)
    {
        Assert.False(_catalog.TryResolve(TestData.Intent("launch_app", app), out _));
    }

    [Fact]
    public void TryResolve_LaunchApp_RejectsUnsafeArgs()
    {
        var intent = TestData.Intent(
            "launch_app",
            "notepad.exe",
            new Dictionary<string, string> { ["args"] = "file.txt; calc.exe" });

        Assert.False(_catalog.TryResolve(intent, out _));
    }

    [Theory]
    [InlineData("javascript:alert(1)")]
    [InlineData("file:///C:/Windows/System32/cmd.exe")]
    [InlineData("ms-msdt:/id")]
    [InlineData("notepad.exe")]
    [InlineData("http://exa mple.com")]
    public void TryResolve_OpenUrl_RejectsUnsafeOrNonHttpUrls(string url)
    {
        Assert.False(_catalog.TryResolve(TestData.Intent("open_url", url), out _));
    }

    [Theory]
    [InlineData("delete", @"relative\file.txt", null)]
    [InlineData("delete", @"C:\Temp\*.txt", null)]
    [InlineData("delete", @"C:\Temp\file.txt; calc", null)]
    [InlineData("shell", @"C:\Temp\file.txt", null)]
    [InlineData("", @"C:\Temp\file.txt", null)]
    [InlineData("copy", @"C:\Temp\file.txt", "relative.txt")]
    public void TryResolve_FileOp_RejectsInvalidValues(
        string operation,
        string path,
        string? destination)
    {
        var parameters = new Dictionary<string, string> { ["op"] = operation };
        if (destination is not null)
        {
            parameters["destination"] = destination;
        }

        var intent = TestData.Intent("file_op", path, parameters);

        Assert.False(_catalog.TryResolve(intent, out _));
    }

    [Theory]
    [InlineData("1.5", "0.5")]
    [InlineData("0.5", "-0.1")]
    [InlineData("abc", "0.5")]
    [InlineData("NaN", "0.5")]
    public void TryResolve_ClickCoords_RejectsOutOfRangeOrInvalidNumbers(string x, string y)
    {
        var intent = TestData.Intent(
            "click_coords",
            string.Empty,
            new Dictionary<string, string> { ["x"] = x, ["y"] = y });

        Assert.False(_catalog.TryResolve(intent, out _));
    }

    [Fact]
    public void TryResolve_ClickElement_RequiresElementOrCoords()
    {
        Assert.False(_catalog.TryResolve(TestData.Intent("click_element", ""), out _));
        Assert.True(_catalog.TryResolve(TestData.Intent("click_element", "btn-submit"), out _));
    }

    [Theory]
    [InlineData("sideways", "3")]
    [InlineData("down", "0")]
    [InlineData("down", "-2")]
    [InlineData("down", "5000")]
    [InlineData("down", "many")]
    public void TryResolve_Scroll_RejectsInvalidDirectionOrAmount(string direction, string amount)
    {
        var intent = TestData.Intent(
            "scroll",
            direction,
            new Dictionary<string, string> { ["amount"] = amount });

        Assert.False(_catalog.TryResolve(intent, out _));
    }

    [Fact]
    public void TryResolve_Scroll_WithNormalizedPoint_CarriesCanvasCoords()
    {
        var intent = TestData.Intent(
            "scroll",
            "down",
            new Dictionary<string, string>
            {
                ["amount"] = "2",
                ["x"] = "0.9",
                ["y"] = "0.5"
            });

        Assert.True(_catalog.TryResolve(intent, out var command));
        Assert.Equal(SafeCommandKind.Scroll, command.Kind);
        Assert.True(command.HasCanvasCoords);
        Assert.Equal(0.9, command.X, 3);
        Assert.Equal(0.5, command.Y, 3);
        Assert.Equal(2, command.Amount);
    }

    [Fact]
    public void TryResolve_Scroll_RejectsPartialOrOutOfRangePoint()
    {
        var partial = TestData.Intent(
            "scroll",
            "down",
            new Dictionary<string, string> { ["x"] = "0.5" });
        Assert.False(_catalog.TryResolve(partial, out _));

        var outOfRange = TestData.Intent(
            "scroll",
            "down",
            new Dictionary<string, string> { ["x"] = "1.5", ["y"] = "0.5" });
        Assert.False(_catalog.TryResolve(outOfRange, out _));
    }

    [Fact]
    public void TryResolve_Drag_RejectsTooFewStepsOrOutOfRangeCoords()
    {
        var invalidSteps = TestData.Intent(
            "drag",
            string.Empty,
            new Dictionary<string, string>
            {
                ["fromX"] = "0.1",
                ["fromY"] = "0.2",
                ["toX"] = "0.9",
                ["toY"] = "0.8",
                ["steps"] = "1"
            });
        Assert.False(_catalog.TryResolve(invalidSteps, out _));

        var outOfRange = TestData.Intent(
            "drag",
            string.Empty,
            new Dictionary<string, string>
            {
                ["fromX"] = "1.2",
                ["fromY"] = "0.2",
                ["toX"] = "0.9",
                ["toY"] = "0.8"
            });
        Assert.False(_catalog.TryResolve(outOfRange, out _));
    }

    [Theory]
    [InlineData("")]
    [InlineData("Ctrl+RunShell")]
    [InlineData("Ctrl+Shift+Alt+Win+K+J")]
    public void TryResolve_KeyCombo_RejectsUnknownOrTooManyKeys(string keys)
    {
        var intent = TestData.Intent(
            "key_combo",
            string.Empty,
            new Dictionary<string, string> { ["keys"] = keys });

        Assert.False(_catalog.TryResolve(intent, out _));
    }

    [Theory]
    [InlineData("lock")]
    [InlineData("sleep")]
    [InlineData("restart")]
    [InlineData("shutdown")]
    public void TryResolve_SystemPower_ValidVettedAction_Resolves(string action)
    {
        var intent = TestData.Intent(
            "system_power",
            action,
            new Dictionary<string, string> { ["action"] = action });

        var resolved = _catalog.TryResolve(intent, out var command);

        Assert.True(resolved);
        Assert.Equal(SafeCommandKind.SystemPower, command.Kind);
        Assert.Equal(action, command.SystemPowerAction);
    }

    [Theory]
    [InlineData("lock")]
    [InlineData("sleep")]
    [InlineData("restart")]
    [InlineData("shutdown")]
    public void TryResolve_SystemPower_TargetOnly_Resolves(string action)
    {
        var resolved = _catalog.TryResolve(
            TestData.Intent("system_power", action),
            out var command);

        Assert.True(resolved);
        Assert.Equal(SafeCommandKind.SystemPower, command.Kind);
        Assert.Equal(action, command.SystemPowerAction);
    }

    [Theory]
    [InlineData("")]
    [InlineData("hibernate")]
    [InlineData("shutdown /s")]
    [InlineData("format c:")]
    public void TryResolve_SystemPower_UnknownAction_FailsClosed(string action)
    {
        var intent = TestData.Intent(
            "system_power",
            action,
            new Dictionary<string, string> { ["action"] = action });

        Assert.False(_catalog.TryResolve(intent, out var command));
        Assert.Null(command);
    }

    [Fact]
    public void TryResolve_SystemPower_RejectsExtraParameterAndDisagreement()
    {
        var extra = TestData.Intent(
            "system_power",
            "shutdown",
            new Dictionary<string, string>
            {
                ["action"] = "shutdown",
                ["cmd"] = "shutdown /s /t 0"
            });
        Assert.False(_catalog.TryResolve(extra, out _));

        var disagree = TestData.Intent(
            "system_power",
            "shutdown",
            new Dictionary<string, string> { ["action"] = "lock" });
        Assert.False(_catalog.TryResolve(disagree, out _));
    }
}
