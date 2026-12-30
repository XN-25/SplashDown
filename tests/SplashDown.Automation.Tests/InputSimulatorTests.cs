using System.Drawing;

namespace SplashDown.Automation.Tests;

public class InputSimulatorTests
{
    [Fact]
    public void Drag_ProducesIntermediateMoves_NotSingleJump()
    {
        var simulator = new FakeInputSimulator();
        var from = new Point(0, 0);
        var to = new Point(100, 50);

        simulator.Drag(from, to, steps: 8);

        Assert.Equal(from, simulator.PointerMoves[0]);
        Assert.Equal(to, simulator.PointerMoves[^1]);
        Assert.True(simulator.PointerMoves.Count > 2);
        Assert.Equal(9, simulator.PointerMoves.Count);
        Assert.Equal(1, simulator.MouseDownCount);
        Assert.Equal(1, simulator.MouseUpCount);

        // Strictly intermediate points exist between start and end.
        var intermediate = simulator.PointerMoves.Skip(1).SkipLast(1).ToList();
        Assert.NotEmpty(intermediate);
        Assert.All(intermediate, point =>
        {
            Assert.InRange(point.X, from.X, to.X);
            Assert.InRange(point.Y, from.Y, to.Y);
        });
        Assert.Contains(simulator.PointerMoves, point => point != from && point != to);
    }

    [Fact]
    public void Drag_ClampsStepsToMinimumAndStillMovesSmoothly()
    {
        var simulator = new FakeInputSimulator();

        simulator.Drag(new Point(0, 0), new Point(10, 10), steps: 1);

        // Minimum steps is 4, so there are 5 pointer positions (start, 3 mid, end).
        Assert.Equal(DragPath.MinimumSteps + 1, simulator.PointerMoves.Count);
        Assert.True(simulator.PointerMoves.Count - 2 >= 2);
    }

    [Fact]
    public void DragPath_InterpolatesLinearlyBetweenEndpoints()
    {
        var points = DragPath.Build(new Point(0, 0), new Point(100, 50), steps: 4);

        Assert.Equal(5, points.Count);
        Assert.Equal(new Point(0, 0), points[0]);
        Assert.Equal(new Point(25, 13), points[1]);
        Assert.Equal(new Point(50, 25), points[2]);
        Assert.Equal(new Point(75, 38), points[3]);
        Assert.Equal(new Point(100, 50), points[4]);
    }

    [Fact]
    public void Paste_SetsClipboardSendsCtrlV_AndRestoresPreviousClipboard()
    {
        var clipboard = new FakeClipboard("original clipboard");
        var simulator = new FakeInputSimulator(clipboard);

        simulator.Paste("new text");

        Assert.Equal("original clipboard", clipboard.GetText());
        Assert.Equal(new[] { "new text", "original clipboard" }, clipboard.Sets);
        var combo = Assert.Single(simulator.KeyCombos);
        Assert.Equal(new[] { "Ctrl", "V" }, combo);
    }

    [Fact]
    public void Paste_WhenClipboardWasEmpty_RestoresEmptyClipboard()
    {
        var clipboard = new FakeClipboard(initial: null);
        var simulator = new FakeInputSimulator(clipboard);

        simulator.Paste("temporary");

        Assert.Equal(string.Empty, clipboard.GetText());
    }

    [Fact]
    public void Paste_RestoresClipboardEvenWhenKeyComboThrows()
    {
        var clipboard = new FakeClipboard("keep me");
        var simulator = new ThrowingKeyComboSimulator(clipboard);

        Assert.Throws<InvalidOperationException>(() => simulator.Paste("boom"));

        Assert.Equal("keep me", clipboard.GetText());
    }

    [Fact]
    public void Paste_WhenClipboardCannotBeWritten_ThrowsAndNeverSendsCtrlV()
    {
        var clipboard = new UnwritableClipboard("user secret");
        var simulator = new FakeInputSimulator(clipboard);

        var error = Assert.Throws<InvalidOperationException>(
            () => simulator.Paste("new text"));

        Assert.Contains("clipboard", error.Message, StringComparison.OrdinalIgnoreCase);
        // Ctrl+V must never fire: it would paste the user's old clipboard.
        Assert.Empty(simulator.KeyCombos);
        Assert.Empty(simulator.TypedKeys);
        Assert.Equal("user secret", clipboard.GetText());
    }

    [Fact]
    public void CanvasRect_NormalizedCenter_MapsToRectCenterAfterDpiScale()
    {
        var rect = new CanvasRect(Left: 100, Top: 50, Width: 400, Height: 300);

        var logicalCenter = rect.MapNormalized(0.5, 0.5, dpiScale: 1.0);
        var physicalCenter = rect.MapNormalized(0.5, 0.5, dpiScale: 2.0);

        Assert.Equal(new Point(300, 200), logicalCenter);
        Assert.Equal(new Point(600, 400), physicalCenter);
    }

    [Fact]
    public void CanvasRect_CornerNormalizedPoints_MapToRectBoundsWithDpi()
    {
        var rect = new CanvasRect(10, 20, 100, 200);

        Assert.Equal(new Point(10, 20), rect.MapNormalized(0, 0, dpiScale: 1.0));
        Assert.Equal(new Point(110, 220), rect.MapNormalized(1, 1, dpiScale: 1.0));

        // 1.25x DPI: logical (10, 20) -> (12.5 -> 13, 25) and
        // logical (110, 220) -> (137.5 -> 138, 275).
        Assert.Equal(new Point(13, 25), rect.MapNormalized(0, 0, dpiScale: 1.25));
        Assert.Equal(new Point(138, 275), rect.MapNormalized(1, 1, dpiScale: 1.25));
    }

    [Theory]
    [InlineData(-0.01, 0.5)]
    [InlineData(0.5, 1.01)]
    [InlineData(double.NaN, 0.5)]
    public void CanvasRect_RejectsOutOfRangeNormalizedCoordinates(double x, double y)
    {
        var rect = new CanvasRect(0, 0, 100, 100);

        Assert.Throws<ArgumentOutOfRangeException>(() => rect.MapNormalized(x, y));
    }

    [Fact]
    public void CanvasRect_ZeroSize_ReturnsFiniteOrigin_NoThrow()
    {
        var rect = new CanvasRect(10, 20, 0, 0);

        var point = rect.MapNormalized(0.5, 0.5, dpiScale: 1.25);

        Assert.Equal(new Point(13, 25), point);
    }

    [Theory]
    [InlineData(double.NaN, 0, 100, 100)]
    [InlineData(0, double.PositiveInfinity, 100, 100)]
    [InlineData(0, 0, double.NaN, 100)]
    [InlineData(0, 0, 100, double.NegativeInfinity)]
    [InlineData(0, 0, double.MaxValue, double.MaxValue)]
    public void CanvasRect_NonFiniteOrHugeRect_ReturnsFinitePoint(
        double left,
        double top,
        double width,
        double height)
    {
        var rect = new CanvasRect(left, top, width, height);

        var point = rect.MapNormalized(0.5, 0.5);

        Assert.True(int.MinValue < point.X && point.X < int.MaxValue);
        Assert.True(int.MinValue < point.Y && point.Y < int.MaxValue);
    }

    [Fact]
    public void DpiScaling_ToPhysical_ScalesAndRounds()
    {
        Assert.Equal(new Point(200, 150), DpiScaling.ToPhysical(new Point(100, 75), 2.0));
        Assert.Equal(new Point(125, 250), DpiScaling.ToPhysical(new Point(100, 200), 1.25));
    }

    [Fact]
    public async Task RecenterCanvasCoordinates_MapsToPhysicalPointAndClicks()
    {
        var simulator = new FakeInputSimulator();
        var canvas = new CanvasRect(0, 0, 800, 600);
        var invoker = new VisionCoordsInvoker(simulator, canvas, dpiScale: 2.0);
        var command = new SafeCommand
        {
            Kind = SafeCommandKind.UiClick,
            HasCanvasCoords = true,
            X = 0.5,
            Y = 0.5
        };

        var result = await invoker.InvokeAsync(command, target: null, CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal(new Point(800, 600), Assert.Single(simulator.Clicks));
    }

    [Fact]
    public void Win32InputSimulator_Click_InvokesPointerCallbackWithExactPhysicalPixels()
    {
        var events = new List<(int X, int Y, string Kind)>();
        var moves = new List<Point>();
        var downs = 0;
        var ups = 0;
        var simulator = new Win32InputSimulator(
            new InMemoryClipboard(),
            point => moves.Add(point),
            () => downs++,
            () => ups++,
            (_, _) => { })
        {
            OnPointerAction = (x, y, kind) => events.Add((x, y, kind))
        };

        simulator.Click(new Point(641, 482));

        var pointerEvent = Assert.Single(events);
        Assert.Equal((641, 482, "click"), pointerEvent);
        Assert.Equal(new Point(641, 482), Assert.Single(moves));
        Assert.Equal(1, downs);
        Assert.Equal(1, ups);
    }

    [Fact]
    public void Win32InputSimulator_Hover_InvokesPointerCallbackWithHoverKind_WithoutClick()
    {
        var events = new List<(int X, int Y, string Kind)>();
        var moves = new List<Point>();
        var downs = 0;
        var ups = 0;
        var simulator = new Win32InputSimulator(
            new InMemoryClipboard(),
            point => moves.Add(point),
            () => downs++,
            () => ups++,
            (_, _) => { })
        {
            OnPointerAction = (x, y, kind) => events.Add((x, y, kind))
        };

        simulator.Hover(new Point(641, 482));

        var pointerEvent = Assert.Single(events);
        Assert.Equal((641, 482, "hover"), pointerEvent);
        Assert.Equal(new Point(641, 482), Assert.Single(moves));
        Assert.Equal(0, downs);
        Assert.Equal(0, ups);
    }

    [Fact]
    public void Win32InputSimulator_Wheel_InvokesPointerCallbackOnlyWhenPositionPresent()
    {
        var events = new List<(int X, int Y, string Kind)>();
        var moves = new List<Point>();
        var wheelFlags = new List<uint>();
        var simulator = new Win32InputSimulator(
            new InMemoryClipboard(),
            point => moves.Add(point),
            () => { },
            () => { },
            (_, data) => wheelFlags.Add(data))
        {
            OnPointerAction = (x, y, kind) => events.Add((x, y, kind))
        };

        simulator.Wheel(-120, new Point(300, 420));
        simulator.Wheel(120, null);

        var pointerEvent = Assert.Single(events);
        Assert.Equal((300, 420, "scroll"), pointerEvent);
        Assert.Equal(new Point(300, 420), Assert.Single(moves));
        Assert.Equal(2, wheelFlags.Count);
    }

    [Fact]
    public void Win32InputSimulator_Drag_InvokesPointerCallbackWithExactPixelsAndKind()
    {
        var events = new List<(int X, int Y, string Kind)>();
        var downs = 0;
        var ups = 0;
        var simulator = new Win32InputSimulator(
            new InMemoryClipboard(),
            _ => { },
            () => downs++,
            () => ups++,
            (_, _) => { })
        {
            OnPointerAction = (x, y, kind) => events.Add((x, y, kind))
        };

        simulator.Drag(new Point(10, 20), new Point(50, 60), steps: 4);

        Assert.NotEmpty(events);
        Assert.All(events, item => Assert.Equal("drag", item.Kind));
        Assert.Equal((10, 20, "drag"), events[0]);
        Assert.Equal((50, 60, "drag"), events[^1]);
        Assert.Equal(5, events.Count);
        Assert.Equal(1, downs);
        Assert.Equal(1, ups);
    }

    [Theory]
    [InlineData("up", 0x26)]
    [InlineData("down", 0x28)]
    [InlineData("left", 0x25)]
    [InlineData("right", 0x27)]
    [InlineData("home", 0x24)]
    [InlineData("end", 0x23)]
    [InlineData("pageup", 0x21)]
    [InlineData("pagedown", 0x22)]
    [InlineData("insert", 0x2D)]
    [InlineData("delete", 0x2E)]
    public void Win32InputSimulator_KeyCombo_ExtendedArrowAndNavKeys_SetExtendedFlag(
        string key,
        int expectedVirtualKey)
    {
        var events = new List<(ushort VirtualKey, uint Flags)>();
        var simulator = CreateKeyboardSimulator(events);

        simulator.KeyCombo([key]);

        var virtualKey = (ushort)expectedVirtualKey;
        Assert.Equal(
            new (ushort VirtualKey, uint Flags)[]
            {
                (virtualKey, 0x0001u),
                (virtualKey, 0x0003u)
            },
            events);
    }

    [Fact]
    public void Win32InputSimulator_KeyCombo_NormalKeys_UseNoExtendedFlag_AndReleaseInReverseOrder()
    {
        var events = new List<(ushort VirtualKey, uint Flags)>();
        var simulator = CreateKeyboardSimulator(events);

        simulator.KeyCombo(["ctrl", "c", "enter"]);

        Assert.Equal(
            new (ushort VirtualKey, uint Flags)[]
            {
                (0x11, 0x0000u),
                (0x43, 0x0000u),
                (0x0D, 0x0000u),
                (0x0D, 0x0002u),
                (0x43, 0x0002u),
                (0x11, 0x0002u)
            },
            events);
        Assert.Equal(0x0001u, Win32InputSimulator.BuildKeyFlags(0x26, 0x0000u));
        Assert.Equal(0x0003u, Win32InputSimulator.BuildKeyFlags(0x2E, 0x0002u));
        Assert.Equal(0x0002u, Win32InputSimulator.BuildKeyFlags(0x11, 0x0002u));
    }

    [Theory]
    [InlineData("up", 0x26)]
    [InlineData("down", 0x28)]
    [InlineData("left", 0x25)]
    [InlineData("right", 0x27)]
    [InlineData("home", 0x24)]
    [InlineData("end", 0x23)]
    [InlineData("pageup", 0x21)]
    [InlineData("pagedown", 0x22)]
    [InlineData("insert", 0x2D)]
    [InlineData("delete", 0x2E)]
    [InlineData("enter", 0x0D)]
    public void Win32InputSimulator_ResolveScanCode_ReturnsNonZeroForArrowNavAndEnterKeys(
        string key,
        int virtualKey)
    {
        _ = key;

        var scanCode = Win32InputSimulator.ResolveScanCode((ushort)virtualKey);

        Assert.NotEqual((ushort)0, scanCode);
    }

    private static Win32InputSimulator CreateKeyboardSimulator(
        List<(ushort VirtualKey, uint Flags)> events)
    {
        return new Win32InputSimulator(
            new InMemoryClipboard(),
            _ => { },
            () => { },
            () => { },
            (_, _) => { },
            (virtualKey, flags) => events.Add((virtualKey, flags)));
    }

    private sealed class UnwritableClipboard : IClipboard
    {
        private string? _text;

        public UnwritableClipboard(string? initial)
        {
            _text = initial;
        }

        public string? GetText() => _text;

        public void SetText(string text) => _text = text;

        public bool TrySetText(string text) => false;
    }

    private sealed class ThrowingKeyComboSimulator : InputSimulatorBase
    {
        public ThrowingKeyComboSimulator(IClipboard clipboard)
            : base(clipboard)
        {
        }

        public override void Click(Point point)
        {
        }

        public override void Wheel(int delta, Point? at)
        {
        }

        public override void SendKeys(string keys)
        {
        }

        public override void KeyCombo(string[] keys) => throw new InvalidOperationException("simulated input failure");

        protected override void MovePointer(Point point)
        {
        }

        protected override void MouseButtonDown()
        {
        }

        protected override void MouseButtonUp()
        {
        }
    }

    [Fact]
    public void Win32InputSimulator_IsModifierVirtualKey_ReturnsTrueForModifiers()
    {
        Assert.True(Win32InputSimulator.IsModifierVirtualKey(0x11)); // ctrl
        Assert.True(Win32InputSimulator.IsModifierVirtualKey(0x12)); // alt
        Assert.True(Win32InputSimulator.IsModifierVirtualKey(0x10)); // shift
        Assert.True(Win32InputSimulator.IsModifierVirtualKey(0x5B)); // win
    }

    [Fact]
    public void Win32InputSimulator_IsModifierVirtualKey_ReturnsFalseForNonModifiers()
    {
        Assert.False(Win32InputSimulator.IsModifierVirtualKey(0x56)); // 'v'
        Assert.False(Win32InputSimulator.IsModifierVirtualKey(0x0D)); // enter
        Assert.False(Win32InputSimulator.IsModifierVirtualKey(0x43)); // 'c'
        Assert.False(Win32InputSimulator.IsModifierVirtualKey(0x20)); // space
    }

    [Fact]
    public void Win32InputSimulator_KeyCombo_CtrlV_EmitsExactDownUpSequence_Offline()
    {
        var events = new List<(ushort VirtualKey, uint Flags)>();
        var simulator = CreateKeyboardSimulator(events);

        simulator.KeyCombo(["ctrl", "v"]);

        Assert.Equal(
            new (ushort VirtualKey, uint Flags)[]
            {
                (0x11, 0x0000u), // ctrl down
                (0x56, 0x0000u), // 'v' down
                (0x56, 0x0002u), // 'v' up
                (0x11, 0x0002u)  // ctrl up
            },
            events);
    }
}
