using System.Runtime.InteropServices.WindowsRuntime;
using SplashDown.Core.Models;
using SplashDown.Screen;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace SplashDown.Screen.Tests;

public class SetOfMarksAnnotatorTests
{
    private static GroundedElement Element(
        string id,
        string name,
        string controlType,
        double x,
        double y,
        double width,
        double height,
        string source = "uia")
    {
        return new GroundedElement
        {
            Id = id,
            Name = name,
            ControlType = controlType,
            BoundingBox = TestBoxes.Box(x, y, width, height),
            Confidence = 0.95,
            Source = source
        };
    }

    private static CapturedFrame Frame(
        int x = 0,
        int y = 0,
        int width = 640,
        int height = 480,
        byte[]? png = null)
    {
        return new CapturedFrame(png ?? [1, 2, 3], x, y, width, height, "notepad.exe");
    }

    [Fact]
    public void SelectTags_FiltersSmallNonFiniteAndGiantWrappers_ButKeepsGiantEdit()
    {
        var frame = Frame();
        var elements = new List<UIElement>
        {
            Element("wrapper", "Wrapper", "ControlType.Pane", 0, 0, 600, 460),
            Element("editor", "Editor", "ControlType.Edit", 0, 0, 600, 460),
            Element("tiny", "Tiny", "ControlType.Button", 10, 10, 4, 4),
            Element("nan", "NaN", "ControlType.Button", double.NaN, 10, 50, 20),
            Element("save", "Save", "ControlType.Button", 10, 100, 100, 30),
            Element("label", "Label", "ControlType.Text", 200, 200, 80, 20)
        };

        var tags = SetOfMarksAnnotator.SelectTags(frame, elements);

        Assert.DoesNotContain(tags, tag => tag.Element.Id == "wrapper");
        Assert.DoesNotContain(tags, tag => tag.Element.Id == "tiny");
        Assert.DoesNotContain(tags, tag => tag.Element.Id == "nan");
        Assert.Contains(tags, tag => tag.Element.Id == "editor");
        Assert.Contains(tags, tag => tag.Element.Id == "save");
        Assert.DoesNotContain(tags, tag => tag.Element.Id == "label");
        Assert.Equal(Enumerable.Range(1, tags.Count), tags.Select(tag => tag.Tag));
        // A real UIA text input outranks a named button; passive text is not tagged.
        Assert.Equal("editor", tags[0].Element.Id);
        Assert.Equal("save", tags[1].Element.Id);
    }

    [Fact]
    public void SelectTags_DeduplicatesNearlyIdenticalOverlappingBoxes()
    {
        var frame = Frame();
        var elements = new List<UIElement>
        {
            Element("dup-b", "Save", "ControlType.Button", 10, 10, 100, 30),
            Element("dup-a", "Save", "ControlType.Button", 10, 10, 100, 30)
        };

        var tags = SetOfMarksAnnotator.SelectTags(frame, elements);

        var tag = Assert.Single(tags);
        Assert.Equal(1, tag.Tag);
        Assert.Equal("dup-a", tag.Element.Id);
    }

    [Fact]
    public void SelectTags_CapsAtThirtySequentialTags()
    {
        var frame = Frame(0, 0, 1200, 1200);
        var elements = new List<UIElement>();
        for (var i = 0; i < 100; i++)
        {
            var column = i % 10;
            var row = i / 10;
            elements.Add(Element(
                $"btn-{i:000}",
                $"Button {i}",
                "ControlType.Button",
                20 + (column * 100),
                20 + (row * 80),
                60,
                30));
        }

        var tags = SetOfMarksAnnotator.SelectTags(frame, elements);

        Assert.Equal(30, tags.Count);
        Assert.Equal(Enumerable.Range(1, 30), tags.Select(tag => tag.Tag));
        Assert.Equal(30, tags.Select(tag => tag.Element.Id).Distinct().Count());
    }

    [Fact]
    public void SelectTags_ExcludesPassiveOcrAndNonInteractiveUia_ButTagsInteractiveUiaControls()
    {
        var frame = Frame();
        var elements = new List<UIElement>
        {
            Element("ocr-text", "E = mc^2", "ControlType.Text", 10, 10, 120, 20, "ocr"),
            Element("ocr-button", "Send", "ControlType.Button", 10, 50, 80, 30, "ocr"),
            Element("uia-text", "Label", "ControlType.Text", 200, 10, 100, 20),
            Element("edit", "Answer", "ControlType.Edit", 10, 100, 200, 30),
            Element("button", "Submit", "ControlType.Button", 10, 150, 80, 30),
            Element("link", "Help", "ControlType.Hyperlink", 10, 200, 80, 20)
        };

        var tags = SetOfMarksAnnotator.SelectTags(frame, elements);

        Assert.DoesNotContain(tags, tag => tag.Element.Id.Contains("ocr", StringComparison.Ordinal));
        Assert.DoesNotContain(tags, tag => tag.Element.Id == "uia-text");
        Assert.Contains(tags, tag => tag.Element.Id == "edit");
        Assert.Contains(tags, tag => tag.Element.Id == "button");
        Assert.Contains(tags, tag => tag.Element.Id == "link");
    }

    [Fact]
    public void SelectTags_SkipsOcrLabels_AndPrioritizesUiaControls()
    {
        var frame = Frame(0, 0, 1200, 1200);
        var elements = new List<UIElement>
        {
            Element("editor", "Editor", "ControlType.Edit", 400, 400, 300, 120),
            Element("send", "Send", "ControlType.Button", 720, 400, 80, 30)
        };
        for (var i = 0; i < 70; i++)
        {
            var column = i % 10;
            var row = i / 10;
            elements.Add(Element(
                $"ocr-{i:00}",
                $"label {i}",
                "ControlType.Text",
                10 + (column * 110),
                10 + (row * 40),
                40,
                12,
                "ocr"));
        }

        var tags = SetOfMarksAnnotator.SelectTags(frame, elements);

        Assert.Equal(2, tags.Count);
        Assert.Equal("editor", tags[0].Element.Id);
        Assert.Equal("send", tags[1].Element.Id);
        Assert.DoesNotContain(
            tags,
            tag => tag.Element.Id.StartsWith("ocr-", StringComparison.Ordinal));
    }

    [Fact]
    public void DrawTags_RendersCrispBordersAndWhiteDigitsOnRealRgbaImage()
    {
        const int width = 320;
        const int height = 200;
        var rgba = new byte[width * height * 4];
        Array.Fill(rgba, (byte)255);
        var frame = Frame(0, 0, width, height, PngEncoder.EncodeRgba(rgba, width, height));
        var tagged = new TaggedElement(
            12,
            Element("save", "Save", "ControlType.Button", 20, 20, 100, 40));

        SetOfMarksAnnotator.DrawTags(rgba, width, height, frame, [tagged]);

        // Border at the right edge and bottom-left away from the badge.
        AssertPixel(rgba, width, 119, 20, 0, 229, 255, 255);
        AssertPixel(rgba, width, 20, 59, 0, 229, 255, 255);

        // The badge sits inside the element's own top-left corner with dark
        // fill and white bitmap digits; it never spills above the top edge.
        var hasDarkBadgePixel = false;
        var hasWhiteGlyphPixel = false;
        for (var y = 20; y <= 30; y++)
        {
            for (var x = 20; x <= 48; x++)
            {
                var offset = ((y * width) + x) * 4;
                var red = rgba[offset];
                var green = rgba[offset + 1];
                var blue = rgba[offset + 2];
                if (red == 18 && green == 22 && blue == 30)
                {
                    hasDarkBadgePixel = true;
                }

                if (red == 255 && green == 255 && blue == 255)
                {
                    hasWhiteGlyphPixel = true;
                }
            }
        }

        Assert.True(hasDarkBadgePixel);
        Assert.True(hasWhiteGlyphPixel);
        for (var y = 0; y < 20; y++)
        {
            for (var x = 0; x < 140; x++)
            {
                var offset = ((y * width) + x) * 4;
                Assert.False(
                    rgba[offset] == 18 && rgba[offset + 1] == 22 && rgba[offset + 2] == 30,
                    $"Badge spilled above the element at ({x},{y}).");
            }
        }

        var encoded = PngEncoder.EncodeRgba(rgba, width, height);
        Assert.NotEmpty(encoded);
        Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47 }, encoded[..4]);
    }

    [Fact]
    public void DrawTags_StackedFormFields_KeepInputBadgesInsideTheirOwnBounds()
    {
        const int width = 640;
        const int height = 480;
        var rgba = new byte[width * height * 4];
        Array.Fill(rgba, (byte)255);
        var frame = Frame(0, 0, width, height);
        var to = new TaggedElement(
            1,
            Element("to", "To", "ControlType.Edit", 100, 100, 200, 30));
        var subject = new TaggedElement(
            2,
            Element("subject", "Subject", "ControlType.Edit", 100, 132, 200, 30));

        SetOfMarksAnnotator.DrawTags(rgba, width, height, frame, [to, subject]);

        // Subject's badge must stay strictly inside y=132..161, anchored near
        // its right edge (x=100..299), never spilling into the To row above.
        var minX = int.MaxValue;
        var maxX = int.MinValue;
        var minY = int.MaxValue;
        var maxY = int.MinValue;
        var darkPixels = 0;
        for (var y = 132; y <= 161; y++)
        {
            for (var x = 250; x <= 299; x++)
            {
                var offset = ((y * width) + x) * 4;
                if (rgba[offset] == 18 &&
                    rgba[offset + 1] == 22 &&
                    rgba[offset + 2] == 30)
                {
                    darkPixels++;
                    minX = Math.Min(minX, x);
                    maxX = Math.Max(maxX, x);
                    minY = Math.Min(minY, y);
                    maxY = Math.Max(maxY, y);
                }
            }
        }

        Assert.True(darkPixels > 0);
        Assert.True(minY >= 132);
        Assert.True(maxY <= 161);
        Assert.True(minX > 200);

        // Only To's badge may exist in the gap row before Subject starts.
        for (var y = 113; y < 132; y++)
        {
            for (var x = 250; x <= 299; x++)
            {
                var offset = ((y * width) + x) * 4;
                Assert.False(
                    rgba[offset] == 18 &&
                    rgba[offset + 1] == 22 &&
                    rgba[offset + 2] == 30,
                    $"Subject badge spilled above its top edge at ({x},{y}).");
            }
        }
    }

    [Fact]
    public void DrawTags_UsesScreenBoundsForUia_AndSkipsPassiveOcrTags()
    {
        const int width = 640;
        const int height = 480;
        var rgba = new byte[width * height * 4];
        Array.Fill(rgba, (byte)255);
        var frame = Frame(100, 200, width, height);

        // UIA: screen (250, 330) -> local (150, 130).
        var uia = new TaggedElement(
            1,
            Element("uia", "UIA", "ControlType.Button", 250, 330, 60, 30, "uia"));
        // OCR: already frame-local at (400, 300) but passive, so not drawn.
        var ocr = new TaggedElement(
            2,
            Element("ocr", "OCR", "ControlType.Button", 400, 300, 60, 30, "ocr"));

        SetOfMarksAnnotator.DrawTags(rgba, width, height, frame, [uia, ocr]);

        AssertPixel(rgba, width, 150, 130, 0, 229, 255, 255);
        // Passive OCR tags must not get a border or badge overlay.
        AssertPixel(rgba, width, 400, 300, 255, 255, 255, 255);
        AssertPixel(rgba, width, 459, 329, 255, 255, 255, 255);
        AssertPixel(rgba, width, 400, 288, 255, 255, 255, 255);
    }

    [Fact]
    public async Task AnnotateAsync_WithRealPng_RendersAndEncodesAnnotatedFrame()
    {
        const int width = 320;
        const int height = 200;
        var rgba = new byte[width * height * 4];
        Array.Fill(rgba, (byte)255);
        var png = PngEncoder.EncodeRgba(rgba, width, height);
        var frame = Frame(0, 0, width, height, png);
        var elements = new List<UIElement>
        {
            Element("save", "Save", "ControlType.Button", 20, 20, 100, 40)
        };

        var annotated = await SetOfMarksAnnotator.AnnotateAsync(frame, elements);

        var tag = Assert.Single(annotated.Tags);
        Assert.Equal(1, tag.Tag);
        Assert.Equal("save", tag.Element.Id);
        Assert.NotEmpty(annotated.PngBytes);
        Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47 }, annotated.PngBytes[..4]);
        Assert.False(png.AsSpan().SequenceEqual(annotated.PngBytes));
    }

    [Fact]
    public async Task AnnotateAsync_InvalidPng_FallsBackToOriginalBytesAndTags()
    {
        var synthetic = new byte[] { 1, 2, 3 };
        var frame = Frame(png: synthetic);
        var elements = new List<UIElement>
        {
            Element("save", "Save", "ControlType.Button", 10, 10, 100, 30)
        };

        var annotated = await SetOfMarksAnnotator.AnnotateAsync(frame, elements);

        Assert.Same(synthetic, annotated.PngBytes);
        Assert.Equal("save", Assert.Single(annotated.Tags).Element.Id);
    }

    [Fact]
    public async Task AnnotateToJpegAsync_WithRealPng_ReturnsJpegAndTags()
    {
        const int width = 320;
        const int height = 200;
        var rgba = new byte[width * height * 4];
        Array.Fill(rgba, (byte)255);
        var png = PngEncoder.EncodeRgba(rgba, width, height);
        var frame = Frame(0, 0, width, height, png);
        var elements = new List<UIElement>
        {
            Element("save", "Save", "ControlType.Button", 20, 20, 100, 40)
        };

        var annotated = await SetOfMarksAnnotator.AnnotateToJpegAsync(frame, elements);

        var tag = Assert.Single(annotated.Tags);
        Assert.Equal(1, tag.Tag);
        Assert.Equal("save", tag.Element.Id);
        Assert.Equal("image/jpeg", annotated.MimeType);
        Assert.True(annotated.PngBytes.Length > 3);
        Assert.Equal(new byte[] { 0xFF, 0xD8, 0xFF }, annotated.PngBytes[..3]);
        Assert.False(png.AsSpan().SequenceEqual(annotated.PngBytes));
    }

    [Fact]
    public async Task AnnotateToJpegAsync_WidePng_DownscalesToMax1280Width()
    {
        const int width = 1600;
        const int height = 100;
        var rgba = new byte[width * height * 4];
        Array.Fill(rgba, (byte)255);
        var png = PngEncoder.EncodeRgba(rgba, width, height);
        var frame = Frame(0, 0, width, height, png);
        var elements = new List<UIElement>
        {
            Element("save", "Save", "ControlType.Button", 20, 20, 100, 40)
        };

        var annotated = await SetOfMarksAnnotator.AnnotateToJpegAsync(frame, elements);

        Assert.Equal("image/jpeg", annotated.MimeType);
        var dimensions = await DecodeDimensionsAsync(annotated.PngBytes);
        Assert.Equal((uint)1280, dimensions.Width);
        Assert.Equal((uint)80, dimensions.Height);
    }

    [Fact]
    public async Task AnnotateToJpegAsync_InvalidPng_FallsBackToOriginalPngBytes()
    {
        var synthetic = new byte[] { 1, 2, 3 };
        var frame = Frame(png: synthetic);
        var elements = new List<UIElement>
        {
            Element("save", "Save", "ControlType.Button", 10, 10, 100, 30)
        };

        var annotated = await SetOfMarksAnnotator.AnnotateToJpegAsync(frame, elements);

        Assert.Same(synthetic, annotated.PngBytes);
        Assert.Equal("image/png", annotated.MimeType);
        Assert.Equal("save", Assert.Single(annotated.Tags).Element.Id);
    }

    [Fact]
    public void DownscaleRgba_BoxAveragesPixelsAndKeepsAspectRatio()
    {
        // 4x2 image: left half red, right half blue.
        var source = new byte[4 * 2 * 4];
        for (var y = 0; y < 2; y++)
        {
            for (var x = 0; x < 4; x++)
            {
                var offset = ((y * 4) + x) * 4;
                source[offset] = x < 2 ? (byte)255 : (byte)0;
                source[offset + 1] = 0;
                source[offset + 2] = x < 2 ? (byte)0 : (byte)255;
                source[offset + 3] = 255;
            }
        }

        var (scaled, width, height) = SetOfMarksAnnotator.DownscaleRgba(source, 4, 2, 2);

        Assert.Equal(2, width);
        Assert.Equal(1, height);
        Assert.Equal(255, scaled[0]);
        Assert.Equal(0, scaled[2]);
        Assert.Equal(0, scaled[4]);
        Assert.Equal(255, scaled[6]);
    }

    private static async Task<(uint Width, uint Height)> DecodeDimensionsAsync(byte[] bytes)
    {
        using var stream = new InMemoryRandomAccessStream();
        using (var writer = new DataWriter(stream.GetOutputStreamAt(0)))
        {
            writer.WriteBytes(bytes);
            await writer.StoreAsync();
            await writer.FlushAsync();
            writer.DetachStream();
        }

        stream.Seek(0);
        var decoder = await BitmapDecoder.CreateAsync(stream);
        return (decoder.PixelWidth, decoder.PixelHeight);
    }

    private static void AssertPixel(
        byte[] rgba,
        int width,
        int x,
        int y,
        byte red,
        byte green,
        byte blue,
        byte alpha)
    {
        var offset = ((y * width) + x) * 4;
        Assert.Equal(red, rgba[offset]);
        Assert.Equal(green, rgba[offset + 1]);
        Assert.Equal(blue, rgba[offset + 2]);
        Assert.Equal(alpha, rgba[offset + 3]);
    }

    [Fact]
    public void SelectTags_DialogActionButtonStaysAboveBackgroundItems_OnCrowdedScreen()
    {
        var frame = Frame();
        // Many background elements that would normally outrank a plain button.
        var elements = new List<UIElement>
        {
            Element("bg1", "Background text", "ControlType.Text", 0, 0, 640, 480),
            Element("bg2", "Another pane", "ControlType.Pane", 0, 0, 600, 460),
            Element("bg3", "List item", "ControlType.ListItem", 300, 300, 100, 30),
            Element("ok", "OK", "ControlType.Button", 10, 10, 80, 30),
            Element("bg4", "More text", "ControlType.Text", 100, 100, 200, 50)
        };

        var tags = SetOfMarksAnnotator.SelectTags(frame, elements);

        // The dialog OK button must be in the top tags despite background items.
        Assert.Contains(tags, tag => tag.Element.Id == "ok");
        // It should rank ahead of non-dialog background buttons/panes.
        var tagList = tags.ToList();
        var okIndex = tagList.FindIndex(tag => tag.Element.Id == "ok");
        var bgIndex = tagList.FindIndex(tag => tag.Element.Id == "bg3");
        Assert.True(okIndex >= 0);
        if (bgIndex >= 0)
        {
            Assert.True(okIndex < bgIndex);
        }
    }
}
