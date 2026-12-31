using SplashDown.Core.Models;

namespace SplashDown.Screen.Tests;

public class ExclusionTests
{
    private static CapturedWindow Window(
        int hwnd,
        string processName,
        string title = "Some Window",
        int width = 800,
        int height = 600)
    {
        return new CapturedWindow(new IntPtr(hwnd), processName, title, 0, 0, width, height);
    }

    [Theory]
    [InlineData("opencode")]
    [InlineData("OpenCode.exe")]
    [InlineData("code")]
    [InlineData("Code.exe")]
    [InlineData("codium.exe")]
    [InlineData("WindowsTerminal.exe")]
    [InlineData("windowsterminal")]
    [InlineData("cmd.exe")]
    [InlineData("powershell.exe")]
    [InlineData("pwsh.exe")]
    [InlineData("devenv.exe")]
    [InlineData("SplashDown.App.exe")]
    [InlineData("SplashDown.App")]
    [InlineData("splashdown.hud.exe")]
    [InlineData("taskmgr.exe")]
    [InlineData(@"C:\Program Files\WindowsApps\OpenCode\opencode.exe")]
    public void IsExcludedProcess_DefaultSet_ReturnsTrue(string processName)
    {
        var exclusion = new ExclusionList();

        Assert.True(exclusion.IsExcludedProcess(processName));
        Assert.True(exclusion.IsExcluded(Window(1, processName)));
    }

    [Theory]
    [InlineData("notepad.exe")]
    [InlineData("notepad")]
    [InlineData("chrome.exe")]
    [InlineData("explorer.exe")]
    [InlineData("calc.exe")]
    [InlineData("winword.exe")]
    public void IsExcludedProcess_OrdinaryTargetApp_ReturnsFalse(string processName)
    {
        var exclusion = new ExclusionList();

        Assert.False(exclusion.IsExcludedProcess(processName));
        Assert.False(exclusion.IsExcluded(Window(2, processName, "My Document - App")));
    }

    [Fact]
    public void IsExcluded_OwnHudWindow_ExcludedByProcessAndTitle()
    {
        var exclusion = new ExclusionList();

        Assert.True(exclusion.IsExcluded(Window(10, "SplashDown.App", "SplashDown HUD")));
        Assert.True(exclusion.IsExcluded(Window(11, "SplashDown.App.exe", "Anything")));
        Assert.True(exclusion.IsExcluded(Window(12, "dotnet", "SplashDown HUD")));
        Assert.True(exclusion.IsExcluded(Window(13, "explorer", "SplashDown Settings")));
    }

    [Fact]
    public void CustomEntries_CanBeAppendedByConstructorOrConfig()
    {
        var constructed = new ExclusionList(additionalProcessNames: ["MyBank.exe"]);
        Assert.True(constructed.IsExcludedProcess("mybank"));
        Assert.True(constructed.IsExcludedProcess("MyBank.exe"));

        var appended = constructed.Append(["secret-tool.exe"], ["Confidential"]);
        Assert.True(appended.IsExcludedProcess("secret-tool"));
        Assert.True(appended.IsExcluded(Window(20, "notepad.exe", "Confidential Notes")));
        Assert.True(appended.IsExcludedProcess("mybank"));
        Assert.False(constructed.IsExcludedProcess("secret-tool"));
        Assert.False(constructed.IsExcludedTitle("Confidential Notes"));

        var mutable = new ExclusionList();
        mutable.AddProcessName("custom.exe");
        mutable.AddTitleMarker("Private");
        Assert.True(mutable.IsExcludedProcess("CUSTOM"));
        Assert.True(mutable.IsExcludedTitle("My Private Window"));
    }

    [Fact]
    public void IsExcluded_BrowserOrDocumentViewingSplashDownContent_ReturnsFalse()
    {
        var exclusion = new ExclusionList();

        // Browsers viewing SplashDown-related content must NOT be excluded.
        Assert.False(exclusion.IsExcluded(Window(25, "msedge.exe", "XN-25/SplashDown: Native Windows AI Agent - Microsoft Edge")));
        Assert.False(exclusion.IsExcluded(Window(26, "chrome.exe", "SplashDown — Native Windows AI Computer-Use Agent - Google Chrome")));

        // Document apps with SplashDown in the title must NOT be excluded.
        Assert.False(exclusion.IsExcluded(Window(27, "winword.exe", "SplashDown Project Notes.docx - Word")));
    }

    [Fact]
    public void ExcludedForegroundWindow_IsNeverCaptured_NonExcludedWindowBehindIsChosen()
    {
        var hwndOpenCode = new IntPtr(100);
        var hwndNotepad = new IntPtr(200);
        var hwndHud = new IntPtr(300);

        var raw = new[]
        {
            Window(100, "OpenCode.exe", "OpenCode"),
            Window(200, "notepad.exe", "Untitled - Notepad", 640, 480),
            Window(300, "SplashDown.App", "SplashDown HUD", 420, 80)
        };

        var provider = new TestableWin32WindowProvider(raw, foreground: hwndOpenCode);

        var frame = provider.CaptureTarget(_ => true);

        Assert.NotNull(frame);
        Assert.Equal(hwndNotepad, Assert.Single(provider.CapturedHwnds));
        Assert.DoesNotContain(hwndOpenCode, provider.CapturedHwnds);
        Assert.DoesNotContain(hwndHud, provider.CapturedHwnds);
        Assert.Equal("notepad.exe", frame!.ProcessName);
        Assert.Equal(640, frame.Width);
        Assert.Equal(480, frame.Height);
    }

    [Fact]
    public void OwnHudAsForeground_IsExcludedFromEnumerateAndCapture()
    {
        var hwndHud = new IntPtr(300);
        var raw = new[]
        {
            Window(300, "SplashDown.App", "SplashDown HUD", 420, 80),
            Window(301, "dotnet", "SplashDown HUD", 420, 80),
            Window(302, "notepad.exe", "Notes")
        };

        var provider = new TestableWin32WindowProvider(raw, foreground: hwndHud);

        var visible = provider.Enumerate();

        Assert.DoesNotContain(visible, window => window.Hwnd == hwndHud);
        Assert.DoesNotContain(visible, window => window.ProcessName == "SplashDown.App");
        Assert.DoesNotContain(visible, window => window.Title.Contains("SplashDown"));
        Assert.Contains(visible, window => window.Hwnd == new IntPtr(302));
    }

    [Fact]
    public void OnlyExcludedWindowsPresent_ReturnsNullAndCapturesNothing()
    {
        var raw = new[]
        {
            Window(400, "SplashDown.App", "SplashDown HUD"),
            Window(401, "WindowsTerminal.exe", "Terminal"),
            Window(402, "opencode.exe", "OpenCode")
        };

        var provider = new TestableWin32WindowProvider(raw, foreground: new IntPtr(400));

        var frame = provider.CaptureTarget(_ => true);

        Assert.Null(frame);
        Assert.Empty(provider.CapturedHwnds);
    }

    [Fact]
    public void FilterTargetingExcludedWindow_ReturnsNullAndCapturesNothing()
    {
        var hwndExcluded = new IntPtr(500);
        var raw = new[]
        {
            Window(500, "code.exe", "Editor"),
            Window(501, "notepad.exe", "Notes")
        };

        var provider = new TestableWin32WindowProvider(raw, foreground: hwndExcluded);

        var frame = provider.CaptureTarget(window => window.Hwnd == hwndExcluded);

        Assert.Null(frame);
        Assert.Empty(provider.CapturedHwnds);
    }
}
