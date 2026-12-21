using SplashDown.Core.Models;

namespace SplashDown.Screen.Tests;

public class UiaGrounderTests
{
    [Fact]
    public void Ground_PreservesRawControlTypeBoxConfidenceAndName()
    {
        var hwnd = new IntPtr(1234);
        var source = new FakeUiaSource(
            new GroundedElement
            {
                Id = "btn-save",
                Name = "Save as",
                ControlType = "ControlType.Button",
                BoundingBox = TestBoxes.Box(10, 20, 80, 30),
                Confidence = 0.93,
                Source = "uia"
            },
            new GroundedElement
            {
                Id = "edit-1",
                Name = string.Empty,
                ControlType = "ControlType.Edit",
                BoundingBox = TestBoxes.Box(10, 60, 260, 24),
                Confidence = 0.88,
                Source = "uia"
            });

        var grounder = new UiaGrounder(source);

        var elements = grounder.Ground(hwnd);

        Assert.Equal(hwnd, Assert.Single(source.Calls));
        Assert.Equal(2, elements.Count);

        var button = elements[0];
        Assert.Equal("btn-save", button.Id);
        Assert.Equal("Save as", button.Name);
        Assert.Equal("ControlType.Button", button.ControlType);
        Assert.NotEqual("Button", button.ControlType);
        Assert.Equal(10, button.BoundingBox.X);
        Assert.Equal(20, button.BoundingBox.Y);
        Assert.Equal(80, button.BoundingBox.Width);
        Assert.Equal(30, button.BoundingBox.Height);
        Assert.Equal(0.93, button.GetConfidence());
        Assert.Equal("uia", button.GetSource());

        var edit = elements[1];
        Assert.Equal("ControlType.Edit", edit.ControlType);
        Assert.Equal(string.Empty, edit.Name);
        Assert.Equal(260, edit.BoundingBox.Width);
        Assert.Equal(0.88, edit.GetConfidence());
    }

    [Theory]
    [InlineData("ControlType.Custom")]
    [InlineData("ControlType.Document")]
    [InlineData("ControlType.Pane")]
    public void Ground_DoesNotInventRoles_RawControlTypePassesThrough(string rawControlType)
    {
        var source = new FakeUiaSource(new GroundedElement
        {
            Id = "e1",
            Name = "RAW TEXT",
            ControlType = rawControlType,
            BoundingBox = TestBoxes.Box(0, 0, 50, 20),
            Confidence = 0.75,
            Source = "uia"
        });

        var elements = new UiaGrounder(source).Ground(new IntPtr(99));

        Assert.Single(elements);
        Assert.Equal(rawControlType, elements[0].ControlType);
        Assert.Equal("RAW TEXT", elements[0].Name);
        Assert.Equal(0.75, elements[0].GetConfidence());
    }

    [Fact]
    public void Ground_PlainUIElementFromSource_IsWrappedAsMeasuredGroundedElement()
    {
        var source = new FakeUiaSource(new UIElement
        {
            Id = "list-1",
            Name = "Items",
            ControlType = "ControlType.List",
            BoundingBox = TestBoxes.Box(5, 6, 300, 200)
        });

        var element = Assert.Single(new UiaGrounder(source).Ground(new IntPtr(5)));

        var grounded = Assert.IsType<GroundedElement>(element);
        Assert.Equal("ControlType.List", grounded.ControlType);
        Assert.Equal(5, grounded.BoundingBox.X);
        Assert.Equal(200, grounded.BoundingBox.Height);
        Assert.Equal(1d, grounded.Confidence);
        Assert.Equal("uia", grounded.Source);
    }

    [Fact]
    public void Ground_SourceMissingElement_SkipsNullSafely()
    {
        var source = new FakeUiaSource(
            new GroundedElement
            {
                Id = "ok",
                Name = "OK",
                ControlType = "ControlType.Button",
                BoundingBox = TestBoxes.Box(0, 0, 10, 10),
                Confidence = 1d,
                Source = "uia"
            },
            null!);

        var elements = new UiaGrounder(source).Ground(new IntPtr(7));

        Assert.Single(elements);
        Assert.Equal("ok", elements[0].Id);
    }

    [Fact]
    public void Ground_EmptySource_ReturnsEmptyList()
    {
        var elements = new UiaGrounder(new FakeUiaSource()).Ground(new IntPtr(8));
        Assert.Empty(elements);
    }

    [Fact]
    public void Win32UiaSource_ZeroHwnd_ReturnsEmptyWithoutTouchingDesktop()
    {
        var source = new Win32UiaSource();
        Assert.Empty(source.Ground(IntPtr.Zero));
    }
}
