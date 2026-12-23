using SplashDown.Core.Models;

namespace SplashDown.Screen.Tests;

public class CaptureTests
{
    private static CapturedWindow Window(
        int hwnd,
        string processName,
        string title,
        int x,
        int y,
        int width,
        int height)
    {
        return new CapturedWindow(new IntPtr(hwnd), processName, title, x, y, width, height);
    }

    [Fact]
    public void CaptureTarget_ReturnsOnlyChosenWindowFrame_BoundsMatchWindow()
    {
        var hwndNotepad = new IntPtr(10);
        var hwndCalc = new IntPtr(20);
        var raw = new[]
        {
            Window(10, "notepad.exe", "Notes", 100, 150, 640, 480),
            Window(20, "Calculator.exe", "Calculator", 900, 300, 320, 500)
        };

        var provider = new TestableWin32WindowProvider(raw, foreground: hwndNotepad);

        var frame = provider.CaptureTarget(_ => true);

        Assert.NotNull(frame);
        Assert.Equal(hwndNotepad, Assert.Single(provider.CapturedHwnds));
        Assert.Equal(
            TestableWin32WindowProvider.PayloadFor(hwndNotepad),
            frame!.PngBytes);
        Assert.Equal(100, frame.X);
        Assert.Equal(150, frame.Y);
        Assert.Equal(640, frame.Width);
        Assert.Equal(480, frame.Height);
        Assert.Equal("notepad.exe", frame.ProcessName);
    }

    [Fact]
    public void CaptureTarget_HonorsFilter_SelectsMatchingNonForegroundWindowOnly()
    {
        var hwndNotepad = new IntPtr(10);
        var hwndCalc = new IntPtr(20);
        var raw = new[]
        {
            Window(10, "notepad.exe", "Notes", 100, 150, 640, 480),
            Window(20, "Calculator.exe", "Calculator", 900, 300, 320, 500)
        };

        var provider = new TestableWin32WindowProvider(raw, foreground: hwndNotepad);

        var frame = provider.CaptureTarget(window => window.ProcessName.StartsWith("Calculator"));

        Assert.NotNull(frame);
        Assert.Equal(hwndCalc, Assert.Single(provider.CapturedHwnds));
        Assert.Equal(
            TestableWin32WindowProvider.PayloadFor(hwndCalc),
            frame!.PngBytes);
        Assert.Equal(900, frame.X);
        Assert.Equal(300, frame.Y);
        Assert.Equal(320, frame.Width);
        Assert.Equal(500, frame.Height);
        Assert.Equal("Calculator.exe", frame.ProcessName);
    }

    [Fact]
    public void CaptureTarget_ForegroundSelectedWhenItMatchesFilter()
    {
        var hwndNotepad = new IntPtr(10);
        var hwndCalc = new IntPtr(20);
        var raw = new[]
        {
            Window(10, "notepad.exe", "Notes", 0, 0, 220, 180),
            Window(20, "Calculator.exe", "Calculator", 50, 60, 320, 500)
        };

        var provider = new TestableWin32WindowProvider(raw, foreground: hwndCalc);

        var frame = provider.CaptureTarget(window => window.Width >= 200);

        Assert.NotNull(frame);
        Assert.Equal(hwndCalc, Assert.Single(provider.CapturedHwnds));
        Assert.Equal(320, frame!.Width);
        Assert.Equal(500, frame.Height);
    }

    [Fact]
    public void CaptureTarget_NoMatchingWindow_ReturnsNullAndCapturesNothing()
    {
        var raw = new[]
        {
            Window(10, "notepad.exe", "Notes", 0, 0, 640, 480)
        };

        var provider = new TestableWin32WindowProvider(raw, foreground: new IntPtr(10));

        var frame = provider.CaptureTarget(window => window.ProcessName.StartsWith("Calculator"));

        Assert.Null(frame);
        Assert.Empty(provider.CapturedHwnds);
    }

    [Fact]
    public void FakeWindowProvider_CaptureTarget_ReturnsFrameForChosenHwndOnly()
    {
        var hwndA = new IntPtr(1);
        var hwndB = new IntPtr(2);
        var windows = new[]
        {
            Window(1, "notepad.exe", "Notes", 10, 20, 200, 100),
            Window(2, "paint.exe", "Paint", 30, 40, 500, 400)
        };
        var frames = new Dictionary<IntPtr, byte[]>
        {
            [hwndA] = [0xAA, 0x01],
            [hwndB] = [0xBB, 0x02]
        };
        var provider = new FakeWindowProvider(windows: windows, frames: frames)
        {
            ForegroundHwnd = hwndA
        };

        var frame = provider.CaptureTarget(window => window.Hwnd == hwndB);

        Assert.NotNull(frame);
        Assert.Equal(new byte[] { 0xBB, 0x02 }, frame!.PngBytes);
        Assert.Equal(30, frame.X);
        Assert.Equal(40, frame.Y);
        Assert.Equal(500, frame.Width);
        Assert.Equal(400, frame.Height);
        Assert.Equal("paint.exe", frame.ProcessName);
        Assert.Equal(hwndB, provider.CaptureRequests[^1]);

        // The desktop is never an element of the provider's window list.
        Assert.DoesNotContain(provider.Enumerate(), window => window.Hwnd == IntPtr.Zero);
    }

    [Fact]
    public void Enumerate_ExcludesCloakedToolAndUndersizedWindows()
    {
        var hwndValid = new IntPtr(1);
        var hwndTooNarrow = new IntPtr(2);
        var hwndTooShort = new IntPtr(3);
        var hwndCloaked = new IntPtr(4);
        var hwndTool = new IntPtr(5);
        var raw = new[]
        {
            Window(1, "notepad.exe", "Notes", 0, 0, 200, 150),
            Window(2, "narrow.exe", "Narrow", 0, 0, 199, 400),
            Window(3, "short.exe", "Short", 0, 0, 400, 149),
            Window(4, "cloaked.exe", "Cloaked", 0, 0, 640, 480),
            Window(5, "tool.exe", "Tool", 0, 0, 640, 480)
        };
        var provider = new TestableWin32WindowProvider(raw, foreground: hwndValid);
        provider.CloakedHwnds.Add(hwndCloaked);
        provider.ToolWindowHwnds.Add(hwndTool);

        var visible = provider.Enumerate();

        Assert.Equal(hwndValid, Assert.Single(visible).Hwnd);
    }

    [Fact]
    public void CaptureTarget_SkipsBlankCapture_AndUsesNextUsableWindow()
    {
        var hwndGhost = new IntPtr(10);
        var hwndReal = new IntPtr(20);
        var raw = new[]
        {
            Window(10, "ghost.exe", "Ghost", 0, 0, 800, 600),
            Window(20, "notepad.exe", "Notes", 5, 6, 640, 480)
        };
        var provider = new TestableWin32WindowProvider(raw, foreground: hwndGhost);
        provider.CaptureOverrides[hwndGhost] = new byte[82];

        var frame = provider.CaptureTarget(_ => true);

        Assert.NotNull(frame);
        Assert.Equal("notepad.exe", frame!.ProcessName);
        Assert.Equal(new[] { hwndGhost, hwndReal }, provider.CapturedHwnds);
        Assert.Equal(640, frame.Width);
        Assert.Equal(480, frame.Height);
    }

    [Fact]
    public void CaptureTarget_AllCapturesBlank_ReturnsNull()
    {
        var hwndGhost = new IntPtr(10);
        var raw = new[]
        {
            Window(10, "ghost.exe", "Ghost", 0, 0, 800, 600)
        };
        var provider = new TestableWin32WindowProvider(raw, foreground: hwndGhost);
        provider.CaptureOverrides[hwndGhost] = new byte[82];

        var frame = provider.CaptureTarget(_ => true);

        Assert.Null(frame);
        Assert.Equal(new[] { hwndGhost }, provider.CapturedHwnds);
    }

    [Fact]
    public void GetCurrentThreadId_PInvoke_ResolvesAndReturnsNonZeroThreadId()
    {
        var method = typeof(Win32WindowProvider).GetMethod(
            "GetCurrentThreadId",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        Assert.NotNull(method);

        // A wrong DllImport (user32.dll) throws EntryPointNotFoundException here.
        var threadId = Assert.IsType<uint>(method.Invoke(null, null));

        Assert.NotEqual(0u, threadId);
    }

    [Fact]
    public void EnsureForeground_ZeroHandle_ReturnsFalseWithoutThrowing()
    {
        var provider = new Win32WindowProvider();

        Assert.False(provider.EnsureForeground(IntPtr.Zero));
    }
}
