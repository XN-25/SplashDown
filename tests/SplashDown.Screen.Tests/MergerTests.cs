using SplashDown.Core.Models;

namespace SplashDown.Screen.Tests;

public class MergerTests
{
    private readonly GroundingMerger _merger = new();

    private static GroundedElement Uia(
        string id,
        string name,
        string controlType,
        BoundingBox box,
        double confidence = 0.98)
    {
        return new GroundedElement
        {
            Id = id,
            Name = name,
            ControlType = controlType,
            BoundingBox = box,
            Confidence = confidence,
            Source = "uia"
        };
    }

    private static GroundedElement Ocr(
        string text,
        BoundingBox box,
        double confidence = 0.72)
    {
        return new GroundedElement
        {
            Id = "ocr-" + text.ToLowerInvariant().Replace(' ', '-'),
            Name = text,
            ControlType = "TextBlock",
            BoundingBox = box,
            Confidence = confidence,
            Source = "ocr"
        };
    }

    [Fact]
    public void Merge_Overlap_UiaWins_PreservesUiaNameBoxControlTypeAndConfidence()
    {
        var uia = Uia(
            "uia-save",
            "Save",
            "ControlType.Button",
            TestBoxes.Box(10, 10, 100, 40),
            0.97);
        var ocr = Ocr(
            "Save",
            TestBoxes.Box(12, 12, 96, 36),
            0.71);

        var merged = _merger.Merge([uia], [ocr]);

        var single = Assert.Single(merged);
        Assert.Equal("uia-save", single.Id);
        Assert.Equal("Save", single.Name);
        Assert.Equal("ControlType.Button", single.ControlType);
        Assert.Equal(uia.BoundingBox, single.BoundingBox);
        Assert.Equal(0.97, single.GetConfidence());
        Assert.Equal("uia", single.GetSource());
    }

    [Fact]
    public void Merge_PreservesDisambiguatedDuplicateAutomationIds()
    {
        var first = Uia(
            "view_24#1",
            "New tab",
            "ControlType.TabItem",
            TestBoxes.Box(400, 0, 90, 28));
        var second = Uia(
            "view_24#2",
            "Other tab",
            "ControlType.TabItem",
            TestBoxes.Box(500, 0, 90, 28));
        var ocr = Ocr("Other tab", TestBoxes.Box(502, 2, 86, 24));

        var merged = _merger.Merge([first, second], [ocr]);

        Assert.Equal(
            new[] { "view_24#1", "view_24#2" },
            merged.Select(element => element.Id).ToArray());
    }

    [Fact]
    public void Merge_Overlap_EmptyUiaName_AdoptsOcrText_KeepingUiaMeasurements()
    {
        var uia = Uia(
            "uia-edit",
            string.Empty,
            "ControlType.Edit",
            TestBoxes.Box(0, 0, 200, 30),
            0.95);
        var ocr = Ocr(
            "Type here",
            TestBoxes.Box(2, 2, 192, 26),
            0.68);

        var merged = _merger.Merge([uia], [ocr]);

        var single = Assert.Single(merged);
        Assert.Equal("Type here", single.Name);
        Assert.Equal("uia-edit", single.Id);
        Assert.Equal("ControlType.Edit", single.ControlType);
        Assert.Equal(uia.BoundingBox, single.BoundingBox);
        Assert.Equal(0.95, single.GetConfidence());
        Assert.Equal("uia", single.GetSource());
    }

    [Fact]
    public void Merge_Overlap_EmptyUiaName_AdoptsOcrText_KeepingSemanticsMetadata()
    {
        var uia = Uia(
            "uia-edit",
            string.Empty,
            "ControlType.Edit",
            TestBoxes.Box(0, 0, 200, 30),
            0.95) with
        {
            HelpText = "Search the document",
            StateSummary = "Value: draft"
        };
        var ocr = Ocr("Draft query", TestBoxes.Box(2, 2, 192, 26), 0.68);

        var merged = _merger.Merge([uia], [ocr]);

        var mergedElement = Assert.IsType<GroundedElement>(Assert.Single(merged));
        Assert.Equal("Draft query", mergedElement.Name);
        Assert.Equal("Search the document", mergedElement.HelpText);
        Assert.Equal("Value: draft", mergedElement.StateSummary);
    }

    [Fact]
    public void Merge_Overlap_NonEmptyUiaName_IsNeverReplacedByOcrText()
    {
        var uia = Uia(
            "uia-1",
            "Submit Button",
            "ControlType.Button",
            TestBoxes.Box(0, 0, 100, 30),
            0.99);
        var ocr = Ocr("Submit", TestBoxes.Box(1, 1, 98, 28), 0.60);

        var merged = _merger.Merge([uia], [ocr]);

        Assert.Equal("Submit Button", Assert.Single(merged).Name);
    }

    [Fact]
    public void Merge_NoOverlap_KeepsOcrOnlyWithOcrBoxAndConfidence()
    {
        var uia = Uia("uia-1", "OK", "ControlType.Button", TestBoxes.Box(0, 0, 50, 20), 0.99);
        var ocr = Ocr("Welcome to the app", TestBoxes.Box(200, 200, 180, 24), 0.66);

        var merged = _merger.Merge([uia], [ocr]);

        Assert.Equal(2, merged.Count);
        Assert.Same(uia, merged[0]);
        Assert.Same(ocr, merged[1]);
        Assert.Equal("Welcome to the app", merged[1].Name);
        Assert.Equal("TextBlock", merged[1].ControlType);
        Assert.Equal(TestBoxes.Box(200, 200, 180, 24), merged[1].BoundingBox);
        Assert.Equal(0.66, merged[1].GetConfidence());
        Assert.Equal("ocr", merged[1].GetSource());
    }

    [Fact]
    public void Merge_LowOverlapBelowThreshold_KeepsBothElements()
    {
        // Intersection 60*100 = 6000; union 10000+10000-6000 = 14000; IoU ~= 0.4286.
        var uiaBox = TestBoxes.Box(0, 0, 100, 100);
        var ocrBox = TestBoxes.Box(40, 0, 100, 100);
        Assert.True(GroundingMerger.ComputeIoU(uiaBox, ocrBox) is > 0.42 and < 0.44);

        var uia = Uia("uia-1", "Panel", "ControlType.Pane", uiaBox);
        var ocr = Ocr("Text", ocrBox);

        var merged = _merger.Merge([uia], [ocr]);

        Assert.Equal(2, merged.Count);
    }

    [Fact]
    public void Merge_MultipleOcrOverlappingSameUia_DedupesToOneUiaElement()
    {
        var uia = Uia("uia-1", string.Empty, "ControlType.Button", TestBoxes.Box(0, 0, 100, 40), 0.99);
        var ocr1 = Ocr("Save", TestBoxes.Box(2, 2, 95, 35), 0.70);
        var ocr2 = Ocr("Save", TestBoxes.Box(3, 3, 93, 33), 0.65);

        var merged = _merger.Merge([uia], [ocr1, ocr2]);

        var single = Assert.Single(merged);
        Assert.Equal("Save", single.Name);
        Assert.Equal("uia-1", single.Id);
        Assert.Equal(0.99, single.GetConfidence());
    }

    [Fact]
    public void Merge_DuplicateOcrOnlyElements_AreDeduped()
    {
        var ocr1 = Ocr("Hello", TestBoxes.Box(10, 10, 100, 20), 0.8);
        var ocr2 = Ocr("Hello", TestBoxes.Box(11, 11, 98, 19), 0.7);

        var merged = _merger.Merge([], [ocr1, ocr2]);

        Assert.Single(merged);
        Assert.Equal(0.8, merged[0].GetConfidence());
    }

    [Fact]
    public void Merge_PreservesBoxesVerbatimForEverySource()
    {
        var uiaBox = TestBoxes.Box(1.5, 2.5, 100.25, 40.75);
        var ocrMatchedBox = TestBoxes.Box(2, 3, 99, 39);
        var ocrOnlyBox = TestBoxes.Box(500.5, 600.25, 250, 30);
        var uia = Uia("uia-1", "Button", "ControlType.Button", uiaBox, 0.91);
        var ocrMatched = Ocr("Button", ocrMatchedBox, 0.61);
        var ocrOnly = Ocr("Footer text", ocrOnlyBox, 0.55);

        var merged = _merger.Merge([uia], [ocrMatched, ocrOnly]);

        Assert.Equal(2, merged.Count);
        Assert.Equal(uiaBox, merged[0].BoundingBox);
        Assert.Equal(ocrOnlyBox, merged[1].BoundingBox);
        Assert.Equal(0.91, merged[0].GetConfidence());
        Assert.Equal(0.55, merged[1].GetConfidence());
    }

    [Fact]
    public void ComputeIoU_IdenticalBoxes_ReturnsOne_DisjointReturnsZero()
    {
        var box = TestBoxes.Box(10, 10, 100, 50);

        Assert.Equal(1.0, GroundingMerger.ComputeIoU(box, box), 6);
        Assert.Equal(0.0, GroundingMerger.ComputeIoU(box, TestBoxes.Box(500, 500, 10, 10)));
    }

    [Fact]
    public void ComputeIoU_ZeroAreaBoxes_ReturnsZero_NotNaN()
    {
        var zeroA = TestBoxes.Box(10, 10, 0, 0);
        var zeroB = TestBoxes.Box(10, 10, 0, 0);

        var iou = GroundingMerger.ComputeIoU(zeroA, zeroB);

        Assert.False(double.IsNaN(iou));
        Assert.False(double.IsInfinity(iou));
        Assert.Equal(0.0, iou);
    }

    [Fact]
    public void ComputeIoU_NonFiniteBox_ReturnsZero_NotNaN()
    {
        var finite = TestBoxes.Box(0, 0, 100, 100);
        var nan = TestBoxes.Box(double.NaN, 0, 10, 10);
        var infinite = TestBoxes.Box(0, double.PositiveInfinity, 10, 10);

        Assert.Equal(0.0, GroundingMerger.ComputeIoU(nan, finite));
        Assert.Equal(0.0, GroundingMerger.ComputeIoU(finite, nan));
        Assert.Equal(0.0, GroundingMerger.ComputeIoU(infinite, finite));
        Assert.Equal(0.0, GroundingMerger.ComputeIoU(TestBoxes.Box(0, 0, double.MaxValue, double.MaxValue), finite));
    }

    [Fact]
    public void Merge_ZeroAreaOcrBox_StillMergesWithoutNaN()
    {
        var merger = new GroundingMerger();
        var uia = new List<UIElement> { Uia("uia-1", "A", "ControlType.Button", TestBoxes.Box(0, 0, 0, 0)) };
        var ocr = new List<UIElement> { Ocr("B", TestBoxes.Box(0, 0, 0, 0)) };

        var merged = merger.Merge(uia, ocr);

        Assert.Equal(2, merged.Count);
        Assert.All(merged, element =>
        {
            Assert.True(double.IsFinite(element.BoundingBox.X));
            Assert.True(double.IsFinite(element.BoundingBox.Y));
            Assert.True(double.IsFinite(element.BoundingBox.Width));
            Assert.True(double.IsFinite(element.BoundingBox.Height));
        });
    }
}
