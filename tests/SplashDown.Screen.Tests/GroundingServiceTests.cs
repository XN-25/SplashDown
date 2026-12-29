using SplashDown.Core.Models;

namespace SplashDown.Screen.Tests;

public class GroundingServiceTests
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
    public async Task GroundAsync_CapturesSingleTarget_UiaGroundsSameHwnd_OcrMapsFrame_MergesUiaFirst()
    {
        var hwndHud = new IntPtr(1);
        var hwndTarget = new IntPtr(2);
        var frameBytes = new byte[] { 0x89, 0x50, 0x4E, 0x47 };
        var windows = new[]
        {
            Window(1, "SplashDown.App", "SplashDown HUD", 0, 0, 420, 80),
            Window(2, "notepad.exe", "Untitled - Notepad", 100, 120, 640, 480)
        };
        var frames = new Dictionary<IntPtr, byte[]>
        {
            [hwndHud] = [0x00],
            [hwndTarget] = frameBytes
        };
        var provider = new FakeWindowProvider(windows: windows, frames: frames)
        {
            ForegroundHwnd = hwndHud
        };
        var uiaSource = new FakeUiaSource(new GroundedElement
        {
            Id = "uia-submit",
            Name = string.Empty,
            ControlType = "ControlType.Button",
            BoundingBox = TestBoxes.Box(110, 130, 100, 32),
            Confidence = 0.99,
            Source = "uia"
        });
        var ocr = new FakeOcrProcessor(new OcrResult
        {
            Text = "SUBMIT",
            BoundingBox = new OcrResult.OcrBoundingBox { X = 112, Y = 132, Width = 96, Height = 28 },
            Confidence = 0.81
        });

        var service = new GroundingService(provider, uiaSource, ocr);

        var (frame, elements) = await service.GroundAsync();

        Assert.Same(frameBytes, frame.PngBytes);
        Assert.Equal(100, frame.X);
        Assert.Equal(120, frame.Y);
        Assert.Equal(640, frame.Width);
        Assert.Equal(480, frame.Height);
        Assert.Equal("notepad.exe", frame.ProcessName);

        Assert.Equal(hwndTarget, Assert.Single(provider.CaptureRequests));
        Assert.Equal(hwndTarget, Assert.Single(uiaSource.Calls));
        Assert.Same(frameBytes, ocr.LastReceivedBytes);

        var merged = Assert.Single(elements);
        Assert.Equal("uia-submit", merged.Id);
        Assert.Equal("SUBMIT", merged.Name);
        Assert.Equal("ControlType.Button", merged.ControlType);
        Assert.Equal(110, merged.BoundingBox.X);
        Assert.Equal(0.99, merged.GetConfidence());
        Assert.Equal("uia", merged.GetSource());
    }

    [Fact]
    public async Task GroundAsync_OnlyExcludedWindows_ThrowsWithoutCapturing()
    {
        var windows = new[]
        {
            Window(1, "SplashDown.App", "SplashDown HUD", 0, 0, 420, 80),
            Window(2, "WindowsTerminal.exe", "Terminal", 0, 0, 800, 600)
        };
        var provider = new FakeWindowProvider(windows: windows)
        {
            ForegroundHwnd = new IntPtr(1)
        };
        var uiaSource = new FakeUiaSource();
        var ocr = new FakeOcrProcessor();

        var service = new GroundingService(provider, uiaSource, ocr);

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.GroundAsync());
        Assert.Empty(provider.CaptureRequests);
        Assert.Empty(uiaSource.Calls);
        Assert.Equal(0, ocr.CallCount);
    }

    [Fact]
    public async Task GroundAsync_PreCancelled_ThrowsOperationCanceled()
    {
        var provider = new FakeWindowProvider();
        var service = new GroundingService(provider, new FakeUiaSource(), new FakeOcrProcessor());
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.GroundAsync(cts.Token));
        Assert.Empty(provider.CaptureRequests);
    }

    [Fact]
    public async Task GroundAsync_RunsUiaGroundingAndOcrMappingConcurrently()
    {
        var hwndTarget = new IntPtr(2);
        var frameBytes = new byte[] { 0x89, 0x50, 0x4E, 0x47 };
        var provider = new FakeWindowProvider(
            windows: [Window(2, "notepad.exe", "Untitled - Notepad", 0, 0, 640, 480)],
            frames: new Dictionary<IntPtr, byte[]> { [hwndTarget] = frameBytes })
        {
            ForegroundHwnd = hwndTarget
        };

        using var ocrStarted = new ManualResetEventSlim(false);
        var uiaSawOcrStart = false;
        var uiaSource = new SignalingUiaSource(hwnd =>
        {
            uiaSawOcrStart = ocrStarted.Wait(TimeSpan.FromSeconds(5));
            return
            [
                new GroundedElement
                {
                    Id = "uia-save",
                    Name = "Save",
                    ControlType = "ControlType.Button",
                    BoundingBox = TestBoxes.Box(10, 10, 80, 30),
                    Confidence = 1d,
                    Source = "uia"
                }
            ];
        });
        var ocr = new SignalingOcrProcessor(() =>
        {
            ocrStarted.Set();
            return
            [
                new OcrResult
                {
                    Text = "PRINT",
                    BoundingBox = new OcrResult.OcrBoundingBox { X = 300, Y = 200, Width = 80, Height = 30 },
                    Confidence = 0.8
                }
            ];
        });
        var timing = new List<string>();

        var service = new GroundingService(provider, uiaSource, ocr, timingLog: timing.Add);

        var (_, elements) = await service.GroundAsync();

        Assert.True(uiaSawOcrStart, "OCR must start while UIA grounding is still running.");
        Assert.Equal(hwndTarget, Assert.Single(uiaSource.Calls));
        Assert.Equal(1, ocr.CallCount);
        Assert.Contains(elements, element => element.Id == "uia-save");
        Assert.Contains(elements, element => element.GetSource() == "ocr");
        var timingLine = Assert.Single(timing);
        Assert.Matches("uia=[0-9]+ms ocr=[0-9]+ms merge=[0-9]+ms total=[0-9]+ms elements=[0-9]+", timingLine);
    }

    [Fact]
    public async Task ScreenMapper_MapAsync_UsesExistingOcrMapperOnProvidedFrameBytes_PreservingConfidence()
    {
        var bytes = new byte[] { 7, 8, 9 };
        var ocr = new FakeOcrProcessor(new OcrResult
        {
            Text = "SAVE",
            BoundingBox = new OcrResult.OcrBoundingBox { X = 5, Y = 6, Width = 70, Height = 24 },
            Confidence = 0.77
        });
        var mapper = new ScreenMapper(ocr);

        var elements = await mapper.MapAsync(bytes);

        Assert.Same(bytes, ocr.LastReceivedBytes);
        var element = Assert.Single(elements);
        Assert.Equal("SAVE", element.Name);
        Assert.Equal("Button", element.ControlType);
        Assert.Equal(5, element.BoundingBox.X);
        Assert.Equal(6, element.BoundingBox.Y);
        Assert.Equal(70, element.BoundingBox.Width);
        Assert.Equal(24, element.BoundingBox.Height);
        Assert.Equal(0.77, element.GetConfidence());
        Assert.Equal("ocr", element.GetSource());
    }

    private sealed class SignalingUiaSource(Func<IntPtr, IReadOnlyList<UIElement>> ground)
        : IUiaSource
    {
        public List<IntPtr> Calls { get; } = [];

        public IReadOnlyList<UIElement> Ground(IntPtr hwnd)
        {
            Calls.Add(hwnd);
            return ground(hwnd);
        }
    }

    private sealed class SignalingOcrProcessor(Func<IReadOnlyList<OcrResult>> process)
        : IOcrProcessor
    {
        private int _callCount;

        public int CallCount => Volatile.Read(ref _callCount);

        public Task<List<OcrResult>> ProcessAsync(byte[] imageBytes)
        {
            Interlocked.Increment(ref _callCount);
            return Task.FromResult(process().ToList());
        }
    }
}
