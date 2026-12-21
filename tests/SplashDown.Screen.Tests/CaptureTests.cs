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
        Assert.Equal(BitConverter.GetBytes(hwndNotepad.ToInt64()), frame!.PngBytes);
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
        Assert.Equal(BitConverter.GetBytes(hwndCalc.ToInt64()), frame!.PngBytes);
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
            Window(10, "notepad.exe", "Notes", 0, 0, 100, 100),
            Window(20, "Calculator.exe", "Calculator", 50, 60, 320, 500)
        };

        var provider = new TestableWin32WindowProvider(raw, foreground: hwndCalc);

        var frame = provider.CaptureTarget(window => window.Width >= 100);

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
}
