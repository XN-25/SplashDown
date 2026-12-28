using SplashDown.Automation;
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
    public void Ground_PreservesHelpTextAndStateSummary()
    {
        var source = new FakeUiaSource(new GroundedElement
        {
            Id = "edit-name",
            Name = "Full name",
            ControlType = "ControlType.Edit",
            BoundingBox = TestBoxes.Box(10, 20, 200, 30),
            Confidence = 0.98,
            Source = "uia",
            HelpText = "Enter your legal name",
            StateSummary = "Value: Ada Lovelace"
        });

        var element = Assert.Single(new UiaGrounder(source).Ground(new IntPtr(11)));

        var grounded = Assert.IsType<GroundedElement>(element);
        Assert.Equal("Enter your legal name", grounded.HelpText);
        Assert.Equal("Value: Ada Lovelace", grounded.StateSummary);
        Assert.Equal("Full name", grounded.Name);
        Assert.Equal("ControlType.Edit", grounded.ControlType);
    }

    [Fact]
    public void ToGroundedElement_MapsUiaNodeSemanticsSafely()
    {
        var grounded = UiaGrounder.ToGroundedElement(new UiaNode
        {
            Id = "chk-news",
            Name = "Newsletter",
            ControlType = "ControlType.CheckBox",
            BoundingBox = TestBoxes.Box(5, 6, 180, 24),
            HelpText = "  Weekly\r\n digest   of updates  ",
            StateSummary = "On"
        });

        Assert.Equal("chk-news", grounded.Id);
        Assert.Equal("Weekly digest of updates", grounded.HelpText);
        Assert.Equal("On", grounded.StateSummary);
        Assert.Equal(1d, grounded.Confidence);
        Assert.Equal("uia", grounded.Source);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("   \t\r\n ", null)]
    [InlineData("  Press   to save\tnow  ", "Press to save now")]
    public void NormalizeHelpText_TrimsCollapsesWhitespaceAndNullsEmpty(
        string? raw,
        string? expected)
    {
        Assert.Equal(expected, UiaSemantics.NormalizeHelpText(raw));
    }

    [Fact]
    public void NormalizeHelpText_CapsAt45Characters()
    {
        var raw = new string('H', 80);

        var normalized = UiaSemantics.NormalizeHelpText(raw);

        Assert.NotNull(normalized);
        Assert.Equal(UiaSemantics.MaxHelpTextLength, normalized!.Length);
        Assert.Equal(45, normalized.Length);
    }

    [Fact]
    public void BuildStateSummary_DisabledWinsOverEverything()
    {
        var summary = UiaSemantics.BuildStateSummary(
            isEnabled: false,
            "ControlType.CheckBox",
            toggleState: "On",
            expandCollapseState: "Expanded",
            value: "ignored");

        Assert.Equal("Disabled", summary);
    }

    [Theory]
    [InlineData("On", "On")]
    [InlineData("Off", "Off")]
    public void BuildStateSummary_ToggleState(string raw, string expected)
    {
        var summary = UiaSemantics.BuildStateSummary(
            isEnabled: true,
            "ControlType.CheckBox",
            toggleState: raw);

        Assert.Equal(expected, summary);
    }

    [Theory]
    [InlineData("Expanded", "Expanded")]
    [InlineData("Collapsed", "Collapsed")]
    public void BuildStateSummary_ExpandCollapseState(string raw, string expected)
    {
        var summary = UiaSemantics.BuildStateSummary(
            isEnabled: true,
            "ControlType.Button",
            expandCollapseState: raw);

        Assert.Equal(expected, summary);
    }

    [Theory]
    [InlineData("ControlType.Edit")]
    [InlineData("ControlType.ComboBox")]
    public void BuildStateSummary_EditAndComboBox_ValuePreviewCappedAt25(
        string controlType)
    {
        var shortSummary = UiaSemantics.BuildStateSummary(
            isEnabled: true,
            controlType,
            value: "  hello   world  ");
        Assert.Equal("Value: hello world", shortSummary);

        var longSummary = UiaSemantics.BuildStateSummary(
            isEnabled: true,
            controlType,
            value: "123456789012345678901234567890");
        Assert.NotNull(longSummary);
        Assert.Equal(25, longSummary!.Length);
        Assert.Equal("Value: 123456789012345678", longSummary);
    }

    [Fact]
    public void BuildStateSummary_NonValueControlOrEmptyValue_ReturnsNull()
    {
        Assert.Null(UiaSemantics.BuildStateSummary(true, "ControlType.Text", value: "hello"));
        Assert.Null(UiaSemantics.BuildStateSummary(true, "ControlType.Edit", value: "   "));
        Assert.Null(UiaSemantics.BuildStateSummary(true, "ControlType.Button"));
    }

    [Fact]
    public void BuildStateSummary_SelectedTabItem()
    {
        Assert.Equal(
            "Selected",
            UiaSemantics.BuildStateSummary(
                isEnabled: true,
                "ControlType.TabItem",
                isSelected: true));
        Assert.Equal(
            "Selected",
            UiaSemantics.BuildStateSummary(
                isEnabled: true,
                "ControlType.TabItem",
                toggleState: "Off",
                isSelected: true));
        Assert.Null(
            UiaSemantics.BuildStateSummary(
                isEnabled: true,
                "ControlType.TabItem",
                isSelected: false));
        Assert.Equal(
            "Disabled",
            UiaSemantics.BuildStateSummary(
                isEnabled: false,
                "ControlType.TabItem",
                isSelected: true));
        Assert.Null(
            UiaSemantics.BuildStateSummary(
                isEnabled: true,
                "ControlType.Button",
                isSelected: true));
    }

    [Fact]
    public void ToGroundedElement_PreservesSelectedTabStateSummary()
    {
        var grounded = UiaGrounder.ToGroundedElement(new UiaNode
        {
            Id = "tab-2",
            Name = "Example",
            ControlType = "ControlType.TabItem",
            BoundingBox = TestBoxes.Box(10, 0, 120, 28),
            StateSummary = "Selected"
        });

        Assert.Equal("Selected", grounded.StateSummary);
    }

    [Fact]
    public void Ground_DisambiguatesDuplicateAutomationIds_AndPreservesUniqueIds()
    {
        static GroundedElement Node(string id, string name, double x) => new()
        {
            Id = id,
            Name = name,
            ControlType = "ControlType.TabItem",
            BoundingBox = TestBoxes.Box(x, 0, 90, 28),
            Confidence = 1d,
            Source = "uia"
        };

        var source = new FakeUiaSource(
            Node("view_24", "New tab", 400),
            Node("btn-save", "Save", 10),
            Node("view_24", "Tab 2", 500),
            Node("view_24", "Tab 3", 600));

        var elements = new UiaGrounder(source).Ground(new IntPtr(14));

        Assert.Equal(
            new[] { "view_24#1", "btn-save", "view_24#2", "view_24#3" },
            elements.Select(element => element.Id).ToArray());

        var catalog = new SafeCatalog();
        foreach (var id in new[] { "view_24#1", "view_24#2", "view_24#3", "btn-save" })
        {
            Assert.True(
                catalog.TryResolve(
                    new ActionIntent
                    {
                        ActionType = "click_element",
                        Target = id
                    },
                    out var command),
                $"SafeCatalog rejected '{id}'.");
            Assert.Equal(id, command.ElementId);
        }
    }

    [Fact]
    public void Ground_DisambiguatesDuplicateAutomationIds_CaseInsensitive()
    {
        var source = new FakeUiaSource(
            new GroundedElement
            {
                Id = "view_24",
                Name = "Tab 1",
                ControlType = "ControlType.TabItem",
                BoundingBox = TestBoxes.Box(0, 0, 80, 24),
                Confidence = 1d,
                Source = "uia"
            },
            new GroundedElement
            {
                Id = "VIEW_24",
                Name = "Tab 2",
                ControlType = "ControlType.TabItem",
                BoundingBox = TestBoxes.Box(90, 0, 80, 24),
                Confidence = 1d,
                Source = "uia"
            });

        var elements = new UiaGrounder(source).Ground(new IntPtr(15));

        Assert.Equal(new[] { "view_24#1", "VIEW_24#2" }, elements.Select(element => element.Id).ToArray());
        Assert.Equal("Tab 1", elements[0].Name);
        Assert.Equal("Tab 2", elements[1].Name);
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

    [Fact]
    public void Win32UiaSource_RespectsMaxElementsCapWithoutThrowing()
    {
        const int total = 500;
        var adapter = new FakeUiaTreeAdapter(
            id => id + 1 < total ? new[] { id + 1 } : Array.Empty<int>(),
            offscreen: null);
        var source = new Win32UiaSource(
            adapter,
            maxElements: 25,
            maxElapsedMs: 5000,
            elapsedMilliseconds: () => 0);

        var elements = source.Ground(new IntPtr(42));

        Assert.Equal(25, elements.Count);
        Assert.Equal(
            Enumerable.Range(0, 25).Select(index => $"node-{index}"),
            elements.Select(element => element.Id));
    }

    [Fact]
    public void Win32UiaSource_SkipsOffscreenSubtree()
    {
        var adapter = new FakeUiaTreeAdapter(
            id => id == 0 ? new[] { 1, 2 } : Array.Empty<int>(),
            offscreen: new HashSet<int> { 1 });
        var source = new Win32UiaSource(
            adapter,
            maxElements: 10,
            maxElapsedMs: 5000,
            elapsedMilliseconds: () => 0);

        var elements = source.Ground(new IntPtr(43));

        Assert.Equal(new[] { "node-0", "node-2" }, elements.Select(element => element.Id));
        Assert.DoesNotContain(adapter.ReadIds, id => id == 3);
    }

    [Fact]
    public void Ground_PreservesAcceleratorKey_AndNormalizesLength()
    {
        var grounded = UiaGrounder.ToGroundedElement(new UiaNode
        {
            Id = "btn-save",
            Name = "Save",
            ControlType = "ControlType.Button",
            BoundingBox = TestBoxes.Box(10, 20, 80, 30),
            AcceleratorKey = "  Ctrl+S  "
        });

        Assert.Equal("Ctrl+S", grounded.AcceleratorKey);
        Assert.Null(UiaSemantics.NormalizeAcceleratorKey("   "));
        var longKey = UiaSemantics.NormalizeAcceleratorKey(new string('K', 40));
        Assert.NotNull(longKey);
        Assert.Equal(UiaSemantics.MaxAcceleratorKeyLength, longKey!.Length);
    }

    [Fact]
    public void FindElements_MatchesTokensAcrossNameAndHelpText_NormalizesCoords_AndUsesFallback()
    {
        var frame = new CapturedFrame([1, 2, 3], X: 100, Y: 200, Width: 1000, Height: 500, ProcessName: "msedge");
        var source = new FakeUiaSource(
            new GroundedElement
            {
                Id = "btn-dl",
                Name = "Export file",
                HelpText = "Download PDF copy",
                ControlType = "ControlType.Button",
                BoundingBox = TestBoxes.Box(550, 400, 100, 100),
                Confidence = 1d,
                Source = "uia"
            },
            new GroundedElement
            {
                Id = "btn-other",
                Name = "Cancel",
                ControlType = "ControlType.Button",
                BoundingBox = TestBoxes.Box(100, 200, 50, 50),
                Confidence = 1d,
                Source = "uia"
            });

        var fallback = new List<UIElement>
        {
            new GroundedElement
            {
                Id = "ocr-dl",
                Name = "Download all",
                ControlType = "ControlType.Text",
                BoundingBox = TestBoxes.Box(200, 250, 80, 20),
                Confidence = 0.8,
                Source = "ocr"
            }
        };

        var matches = new UiaGrounder(source).FindElements(
            new IntPtr(77),
            "download",
            fallback,
            frame);

        Assert.Equal(2, matches.Count);
        Assert.Equal("btn-dl", matches[0].Id);
        // Center = (600, 450), relative to (100, 200) = (500, 250) / (1000, 500) = (0.5, 0.5)
        Assert.Equal(0.5, matches[0].X);
        Assert.Equal(0.5, matches[0].Y);
        Assert.Equal("ocr-dl", matches[1].Id);
    }

    [Fact]
    public void Win32UiaSource_DeepWalkRespectsMaxElements2000()
    {
        const int total = 2500;
        var adapter = new FakeUiaTreeAdapter(
            id => id + 1 < total ? new[] { id + 1 } : Array.Empty<int>());
        var source = new Win32UiaSource(
            adapter,
            maxElements: Win32UiaSource.DefaultMaxElements,
            maxElapsedMs: 5000,
            elapsedMilliseconds: () => 0);

        var deep = source.Walk(
            new IntPtr(99),
            UiaGrounder.DeepSearchMaxElements,
            UiaGrounder.DeepSearchMaxElapsedMs);

        Assert.Equal(2000, UiaGrounder.DeepSearchMaxElements);
        Assert.Equal(2000, deep.Count);
    }

    private sealed class FakeUiaTreeAdapter : IUiaElementAdapter
    {
        private readonly Func<int, int[]> _children;
        private readonly HashSet<int>? _offscreen;

        public List<int> ReadIds { get; } = [];

        public FakeUiaTreeAdapter(
            Func<int, int[]> children,
            HashSet<int>? offscreen = null)
        {
            _children = children;
            _offscreen = offscreen;
        }

        public object? GetRoot(IntPtr hwnd) => 0;

        public bool TryReadNode(
            object element,
            int index,
            out UiaNode? node,
            out bool skipSubtree)
        {
            node = null;
            skipSubtree = false;
            if (element is not int id)
            {
                return false;
            }

            ReadIds.Add(id);
            if (_offscreen is not null && _offscreen.Contains(id))
            {
                skipSubtree = true;
                return false;
            }

            node = new UiaNode
            {
                Id = $"node-{id}",
                ControlType = "ControlType.Pane"
            };
            return true;
        }

        public IEnumerable<object?> GetChildren(object element)
        {
            if (element is int id && _children is not null)
            {
                foreach (var child in _children(id))
                {
                    yield return child;
                }
            }
        }
    }
}
