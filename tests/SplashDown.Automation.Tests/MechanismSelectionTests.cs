namespace SplashDown.Automation.Tests;

public class MechanismSelectionTests
{
    [Fact]
    public void Resolve_ApiOrComAvailable_PicksApiOrCom()
    {
        var resolver = TestData.Resolver(
            new ExecutionCapabilities(ApiOrComAvailable: true),
            new FakeUiaProbe(available: true));

        var decision = resolver.Resolve(TestData.ClickCommand(), TestData.Button());

        Assert.Equal(Mechanism.ApiOrCom, decision.Mechanism);
        Assert.Equal(Mechanism.ApiOrCom, decision.Invoker.Mechanism);
    }

    [Fact]
    public void Resolve_LaunchCommand_PicksVettedLaunchWithoutUia()
    {
        var probe = new FakeUiaProbe(available: true);
        var resolver = TestData.Resolver(new ExecutionCapabilities(), probe);
        var launch = new SafeCommand { Kind = SafeCommandKind.LaunchApp, App = "notepad.exe" };

        var decision = resolver.Resolve(launch, target: null);

        Assert.Equal(Mechanism.VettedLaunch, decision.Mechanism);
        Assert.Equal(Mechanism.VettedLaunch, decision.Invoker.Mechanism);
        Assert.Empty(probe.Queried);
    }

    [Fact]
    public void Resolve_UiaProbeTrue_PicksUia()
    {
        var target = TestData.Button();
        var resolver = TestData.Resolver(new ExecutionCapabilities(), new FakeUiaProbe(available: true));

        var decision = resolver.Resolve(TestData.ClickCommand(), target);

        Assert.Equal(Mechanism.Uia, decision.Mechanism);
        Assert.Equal(Mechanism.Uia, decision.Invoker.Mechanism);
    }

    [Fact]
    public void Resolve_UiaProbeFalse_PicksSynthesizedInput()
    {
        var target = TestData.Button();
        var resolver = TestData.Resolver(new ExecutionCapabilities(), new FakeUiaProbe(available: false));

        var decision = resolver.Resolve(TestData.ClickCommand(), target);

        Assert.Equal(Mechanism.SynthesizedInput, decision.Mechanism);
        Assert.Equal(Mechanism.SynthesizedInput, decision.Invoker.Mechanism);
    }

    [Fact]
    public void Resolve_Win32MessageAvailable_PrecedesSynthesizedInput()
    {
        var target = TestData.Button();
        var resolver = TestData.Resolver(
            new ExecutionCapabilities(Win32MessageAvailable: true),
            new FakeUiaProbe(available: false));

        var decision = resolver.Resolve(TestData.ClickCommand(), target);

        Assert.Equal(Mechanism.Win32Message, decision.Mechanism);
        Assert.Equal(Mechanism.Win32Message, decision.Invoker.Mechanism);
    }

    [Fact]
    public void Resolve_NoElementWithCanvasCoords_PicksVisionCoords()
    {
        var resolver = TestData.Resolver(new ExecutionCapabilities(), new FakeUiaProbe(available: true));

        var decision = resolver.Resolve(TestData.VisionClickCommand(), target: null);

        Assert.Equal(Mechanism.VisionCoords, decision.Mechanism);
        Assert.Equal(Mechanism.VisionCoords, decision.Invoker.Mechanism);
    }

    [Fact]
    public void Resolve_ElementPresent_NeverSelectsVisionCoords()
    {
        var target = TestData.Button();
        var resolver = TestData.Resolver(
            new ExecutionCapabilities(VisionCoordsAvailable: true, SynthesizedInputAvailable: true),
            new FakeUiaProbe(available: false));
        var command = new SafeCommand
        {
            Kind = SafeCommandKind.UiClick,
            ElementId = "btn-submit",
            HasCanvasCoords = true,
            X = 0.5,
            Y = 0.5
        };

        var decision = resolver.Resolve(command, target);

        Assert.Equal(Mechanism.SynthesizedInput, decision.Mechanism);
        Assert.NotEqual(Mechanism.VisionCoords, decision.Mechanism);
    }

    [Fact]
    public void Resolve_ElementPresent_ProbesUiaWithThatElement()
    {
        var target = TestData.Button();
        var probe = new FakeUiaProbe(available: false);
        var resolver = TestData.Resolver(new ExecutionCapabilities(), probe);

        _ = resolver.Resolve(TestData.ClickCommand(), target);

        Assert.Single(probe.Queried);
        Assert.Same(target, probe.Queried[0]);
    }

    [Fact]
    public void Resolve_TextEntryWithoutElement_UsesSynthesizedInputNotVisionCoords()
    {
        var resolver = TestData.Resolver(new ExecutionCapabilities(), new FakeUiaProbe(available: false));
        var typeCommand = new SafeCommand { Kind = SafeCommandKind.UiType, Text = "hello" };

        var decision = resolver.Resolve(typeCommand, target: null);

        Assert.Equal(Mechanism.SynthesizedInput, decision.Mechanism);
    }

    [Fact]
    public void Resolve_MissingInvoker_Throws()
    {
        var resolver = new MechanismResolver(
            new FakeUiaProbe(available: false),
            new ExecutionCapabilities(),
            new IMechanismInvoker[] { new FakeMechanismInvoker(Mechanism.VisionCoords) });

        Assert.Throws<InvalidOperationException>(
            () => resolver.Resolve(TestData.ClickCommand(), TestData.Button()));
    }

    [Fact]
    public void Resolve_DoubleClick_SkipsUiaAndWin32Message_PicksSynthesizedInput()
    {
        var target = TestData.Button();
        var probe = new FakeUiaProbe(available: true);
        var resolver = TestData.Resolver(
            new ExecutionCapabilities(Win32MessageAvailable: true),
            probe);
        var command = new SafeCommand
        {
            Kind = SafeCommandKind.UiClick,
            ElementId = "btn-submit",
            ClickCount = 2
        };

        var decision = resolver.Resolve(command, target);

        Assert.Equal(Mechanism.SynthesizedInput, decision.Mechanism);
        Assert.Equal(Mechanism.SynthesizedInput, decision.Invoker.Mechanism);
        Assert.Empty(probe.Queried);
    }

    [Fact]
    public void Resolve_AllowUiaFalse_SkipsUiaAndPicksSynthesizedInput()
    {
        var target = TestData.Button();
        var probe = new FakeUiaProbe(available: true);
        var resolver = TestData.Resolver(new ExecutionCapabilities(), probe);

        var decision = resolver.Resolve(TestData.ClickCommand(), target, allowUia: false);

        Assert.Equal(Mechanism.SynthesizedInput, decision.Mechanism);
        Assert.Equal(Mechanism.SynthesizedInput, decision.Invoker.Mechanism);
        Assert.Empty(probe.Queried);
    }

    [Fact]
    public void Resolve_OpenFileCommand_PicksVettedLaunchWithoutUia()
    {
        var probe = new FakeUiaProbe(available: true);
        var resolver = TestData.Resolver(new ExecutionCapabilities(), probe);
        var command = new SafeCommand
        {
            Kind = SafeCommandKind.OpenFile,
            FilePath = @"C:\Users\Test\Documents\report.pdf"
        };

        var decision = resolver.Resolve(command, target: null);

        Assert.Equal(Mechanism.VettedLaunch, decision.Mechanism);
        Assert.Equal(Mechanism.VettedLaunch, decision.Invoker.Mechanism);
        Assert.Empty(probe.Queried);
    }
}
