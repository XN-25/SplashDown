using System.Drawing;

namespace SplashDown.Automation;

/// <summary>
/// Synthesized input primitives. Coordinates are physical screen pixels;
/// callers map logical/canvas-relative points through <see cref="CanvasRect"/>
/// and <see cref="DpiScaling"/> first.
/// </summary>
public interface IInputSimulator
{
    void Click(Point point);

    /// <summary>Presses, moves smoothly through intermediate points, releases.</summary>
    void Drag(Point from, Point to, int steps);

    void Wheel(int delta, Point? at);

    void SendKeys(string keys);

    void Paste(string text);

    void KeyCombo(string[] keys);

    /// <summary>
    /// Moves the pointer over <paramref name="point"/> without pressing any
    /// mouse button so hover-only controls/menus can appear. Default no-op
    /// keeps existing test fakes compatible.
    /// </summary>
    void Hover(Point point)
    {
    }
}

/// <summary>Clipboard abstraction so paste/restore is unit-testable without OS state.</summary>
public interface IClipboard
{
    string? GetText();

    void SetText(string text);

    /// <summary>
    /// Writes <paramref name="text"/> and reports whether it actually landed on
    /// the clipboard. The default keeps existing fakes/tests working; real
    /// implementations override it so paste can abort instead of pasting the
    /// user's previous clipboard contents.
    /// </summary>
    bool TrySetText(string text)
    {
        SetText(text);
        return true;
    }
}

public sealed class InMemoryClipboard : IClipboard
{
    private string? _text;

    public InMemoryClipboard(string? initialText = null)
    {
        _text = initialText;
    }

    public string? GetText() => _text;

    public void SetText(string text) => _text = text;
}

/// <summary>Logical-to-physical pixel conversion.</summary>
public static class DpiScaling
{
    public static Point ToPhysical(Point logical, double dpiScale)
    {
        ValidateScale(dpiScale);
        return new Point(
            (int)Math.Round(logical.X * dpiScale, MidpointRounding.AwayFromZero),
            (int)Math.Round(logical.Y * dpiScale, MidpointRounding.AwayFromZero));
    }

    public static void ValidateScale(double dpiScale)
    {
        if (!double.IsFinite(dpiScale) || dpiScale <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(dpiScale), "DPI scale must be positive.");
        }
    }
}

/// <summary>
/// A logical (DIP) rectangle for a target window or 3D/WebGL canvas. Normalized
/// coordinates (0..1, 0..1) inside it map to physical screen pixels after DPI
/// scaling.
/// </summary>
public readonly record struct CanvasRect(double Left, double Top, double Width, double Height)
{
    private const double MaxCoordinateMagnitude = 1_000_000_000d;

    public Point MapNormalized(double normalizedX, double normalizedY, double dpiScale = 1.0)
    {
        if (!double.IsFinite(normalizedX) || normalizedX < 0 || normalizedX > 1)
        {
            throw new ArgumentOutOfRangeException(nameof(normalizedX));
        }

        if (!double.IsFinite(normalizedY) || normalizedY < 0 || normalizedY > 1)
        {
            throw new ArgumentOutOfRangeException(nameof(normalizedY));
        }

        DpiScaling.ValidateScale(dpiScale);

        // A zero/negative (or non-finite) extent must never produce NaN/Infinity.
        // Fall back to the finite origin for degenerate rects.
        var width = FiniteSize(Width);
        var height = FiniteSize(Height);
        var left = FiniteCoordinate(Left);
        var top = FiniteCoordinate(Top);

        var logicalX = width <= 0 ? left : left + (normalizedX * width);
        var logicalY = height <= 0 ? top : top + (normalizedY * height);
        return new Point(
            ToPixels(logicalX, dpiScale),
            ToPixels(logicalY, dpiScale));
    }

    private static double FiniteCoordinate(double value)
    {
        return double.IsFinite(value)
            ? Math.Clamp(value, -MaxCoordinateMagnitude, MaxCoordinateMagnitude)
            : 0d;
    }

    private static double FiniteSize(double value)
    {
        return double.IsFinite(value)
            ? Math.Clamp(value, 0d, MaxCoordinateMagnitude)
            : 0d;
    }

    private static int ToPixels(double logical, double dpiScale)
    {
        var scaled = logical * dpiScale;
        if (!double.IsFinite(scaled))
        {
            return 0;
        }

        var clamped = Math.Clamp(scaled, -MaxCoordinateMagnitude, MaxCoordinateMagnitude);
        return (int)Math.Round(clamped, MidpointRounding.AwayFromZero);
    }
}

/// <summary>
/// Builds the intermediate pointer positions for a smooth drag. The emitted
/// list always includes the start and end points and at least three strictly
/// intermediate positions (four segments).
/// </summary>
public static class DragPath
{
    public const int MinimumSteps = 4;
    public const int MaximumSteps = 512;

    public static IReadOnlyList<Point> Build(Point from, Point to, int steps)
    {
        steps = Math.Clamp(steps, MinimumSteps, MaximumSteps);
        var points = new List<Point>(steps + 1);

        for (var i = 0; i <= steps; i++)
        {
            var t = (double)i / steps;
            points.Add(new Point(
                (int)Math.Round(from.X + ((to.X - from.X) * t), MidpointRounding.AwayFromZero),
                (int)Math.Round(from.Y + ((to.Y - from.Y) * t), MidpointRounding.AwayFromZero)));
        }

        return points;
    }
}

/// <summary>
/// Shared simulator behavior: smooth multi-step drag and clipboard-preserving
/// paste. Platform implementations only supply pointer/button/key primitives.
/// </summary>
public abstract class InputSimulatorBase : IInputSimulator
{
    protected InputSimulatorBase(IClipboard? clipboard = null)
    {
        Clipboard = clipboard ?? new InMemoryClipboard();
    }

    protected IClipboard Clipboard { get; }

    public abstract void Click(Point point);

    public abstract void Wheel(int delta, Point? at);

    public abstract void SendKeys(string keys);

    public abstract void KeyCombo(string[] keys);

    public virtual void Hover(Point point)
    {
        MovePointer(point);
    }

    public virtual void Drag(Point from, Point to, int steps)
    {
        var path = DragPath.Build(from, to, steps);

        MovePointer(path[0]);
        MouseButtonDown();
        try
        {
            for (var i = 1; i < path.Count; i++)
            {
                MovePointer(path[i]);
            }
        }
        finally
        {
            MouseButtonUp();
        }
    }

    public virtual void Paste(string text)
    {
        ArgumentNullException.ThrowIfNull(text);

        var previous = Clipboard.GetText();
        if (!Clipboard.TrySetText(text))
        {
            // NEVER press Ctrl+V here: the clipboard still holds the user's
            // old contents (possibly a secret) and Ctrl+V would paste those.
            // Fail the action cleanly instead so the executor reports it.
            throw new InvalidOperationException(
                "Could not write text to clipboard for paste.");
        }

        try
        {
            KeyCombo(new[] { "Ctrl", "V" });

            // SendInput only posts the keystroke; the target processes it
            // asynchronously. Heavy apps like Word can take a moment to read
            // the clipboard, so wait before restoring the previous contents.
            Thread.Sleep(300);
        }
        finally
        {
            Clipboard.SetText(previous ?? string.Empty);
        }
    }

    protected abstract void MovePointer(Point point);

    protected abstract void MouseButtonDown();

    protected abstract void MouseButtonUp();
}
