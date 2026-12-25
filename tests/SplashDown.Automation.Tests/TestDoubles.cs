using System.Drawing;
using SplashDown.Core.Models;

namespace SplashDown.Automation.Tests;

internal sealed class FakeProcessLauncher : IProcessLauncher
{
    private readonly bool _shouldSucceed;

    public FakeProcessLauncher(bool shouldSucceed = true)
    {
        _shouldSucceed = shouldSucceed;
    }

    public List<string> LaunchedApps { get; } = [];

    public List<IReadOnlyList<string>> LaunchedArgLists { get; } = [];

    public List<string> OpenedFiles { get; } = [];

    public int CallCount => LaunchedApps.Count;

    public string? LastLaunchedApp => LaunchedApps.Count > 0 ? LaunchedApps[^1] : null;

    public Task<bool> OpenFileAsync(string filePath)
    {
        OpenedFiles.Add(filePath);
        return Task.FromResult(_shouldSucceed);
    }

    public Task<bool> LaunchAsync(string appName)
    {
        LaunchedApps.Add(appName);
        LaunchedArgLists.Add(Array.Empty<string>());
        return Task.FromResult(_shouldSucceed);
    }

    public Task<bool> LaunchAsync(string appName, IReadOnlyList<string> args)
    {
        LaunchedApps.Add(appName);
        LaunchedArgLists.Add(args.ToArray());
        return Task.FromResult(_shouldSucceed);
    }
}

internal sealed class FakeSystemPowerExecutor : ISystemPowerExecutor
{
    private readonly bool _shouldSucceed;

    public FakeSystemPowerExecutor(bool shouldSucceed = true)
    {
        _shouldSucceed = shouldSucceed;
    }

    public List<string> Actions { get; } = [];

    public Task<bool> ExecuteAsync(string action, CancellationToken ct)
    {
        Actions.Add(action);
        return Task.FromResult(_shouldSucceed);
    }
}

internal sealed class FakeClipboard : IClipboard
{
    private string? _text;

    public FakeClipboard(string? initial = null)
    {
        _text = initial;
    }

    public List<string> Sets { get; } = [];

    public string? GetText() => _text;

    public void SetText(string text)
    {
        _text = text;
        Sets.Add(text);
    }
}

internal sealed class FakeInputSimulator : InputSimulatorBase, ITargetFocuser
{
    public FakeInputSimulator(IClipboard? clipboard = null)
        : base(clipboard)
    {
    }

    public List<Point> PointerMoves { get; } = [];

    public List<Point> Hovers { get; } = [];

    public List<Point> Clicks { get; } = [];

    public List<(Point From, Point To, int Steps)> Drags { get; } = [];

    public List<(int Delta, Point? At)> Wheels { get; } = [];

    public List<string> TypedKeys { get; } = [];

    public List<string[]> KeyCombos { get; } = [];

    public List<UIElement?> FocusedTargets { get; } = [];

    public List<string> Events { get; } = [];

    public int MouseDownCount { get; private set; }

    public int MouseUpCount { get; private set; }

    public void FocusTarget(UIElement? target)
    {
        FocusedTargets.Add(target);
        Events.Add("focus");
    }

    public override void Click(Point point)
    {
        Events.Add("click");
        Clicks.Add(point);
    }

    public override void Wheel(int delta, Point? at)
    {
        Events.Add("wheel");
        Wheels.Add((delta, at));
    }

    public override void SendKeys(string keys)
    {
        Events.Add("sendkeys");
        TypedKeys.Add(keys);
    }

    public override void KeyCombo(string[] keys)
    {
        Events.Add("keycombo");
        KeyCombos.Add(keys.ToArray());
    }

    public override void Hover(Point point)
    {
        Events.Add("hover");
        Hovers.Add(point);
        base.Hover(point);
    }

    protected override void MovePointer(Point point) => PointerMoves.Add(point);

    protected override void MouseButtonDown() => MouseDownCount++;

    protected override void MouseButtonUp() => MouseUpCount++;
}

internal sealed class FakeUiaProbe : IUiaProbe
{
    private readonly bool _available;

    public FakeUiaProbe(bool available)
    {
        _available = available;
    }

    public List<UIElement?> Queried { get; } = [];

    public bool IsUiaAvailable(UIElement? target)
    {
        Queried.Add(target);
        return _available;
    }
}

internal sealed class FakeElementLookup : IElementLookup
{
    private readonly Dictionary<string, UIElement> _elements;

    public FakeElementLookup(params UIElement[] elements)
    {
        _elements = elements.ToDictionary(element => element.Id, StringComparer.Ordinal);
    }

    public UIElement? Find(string elementId)
    {
        return _elements.TryGetValue(elementId, out var element) ? element : null;
    }
}

internal sealed class FakeMechanismInvoker : IMechanismInvoker
{
    private readonly bool _success;

    public FakeMechanismInvoker(Mechanism mechanism, bool success = true)
    {
        Mechanism = mechanism;
        _success = success;
    }

    public Mechanism Mechanism { get; }

    public int CallCount { get; private set; }

    public List<SafeCommand> Commands { get; } = [];

    public List<UIElement?> Targets { get; } = [];

    public Task<InvocationResult> InvokeAsync(
        SafeCommand command,
        UIElement? target,
        CancellationToken ct)
    {
        CallCount++;
        Commands.Add(command);
        Targets.Add(target);

        return Task.FromResult(new InvocationResult(
            _success,
            _success ? $"ok:{Mechanism}" : $"failed:{Mechanism}"));
    }
}

internal static class TestData
{
    public static UIElement Button(string id = "btn-submit")
    {
        return new UIElement
        {
            Id = id,
            Name = "Submit",
            ControlType = "Button",
            BoundingBox = new BoundingBox { X = 10, Y = 20, Width = 100, Height = 30 }
        };
    }

    public static SafeCommand ClickCommand(string elementId = "btn-submit")
    {
        return new SafeCommand
        {
            Kind = SafeCommandKind.UiClick,
            ElementId = elementId
        };
    }

    public static SafeCommand VisionClickCommand()
    {
        return new SafeCommand
        {
            Kind = SafeCommandKind.UiClick,
            HasCanvasCoords = true,
            X = 0.5,
            Y = 0.5
        };
    }

    public static ActionIntent Intent(
        string actionType,
        string target = "",
        Dictionary<string, string>? parameters = null)
    {
        return new ActionIntent
        {
            ActionType = actionType,
            Target = target,
            Parameters = parameters ?? new Dictionary<string, string>()
        };
    }

    public static MechanismResolver Resolver(
        ExecutionCapabilities? capabilities,
        IUiaProbe probe,
        params IMechanismInvoker[] invokers)
    {
        if (invokers.Length == 0)
        {
            invokers = Enum.GetValues<Mechanism>()
                .Select(mechanism => (IMechanismInvoker)new FakeMechanismInvoker(mechanism))
                .ToArray();
        }

        return new MechanismResolver(probe, capabilities, invokers);
    }
}
