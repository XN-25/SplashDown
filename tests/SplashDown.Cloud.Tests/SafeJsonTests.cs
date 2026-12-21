using System.Text.Json;
using SplashDown.Cloud;
using SplashDown.Core.Models;

namespace SplashDown.Cloud.Tests;

public class SafeJsonTests
{
    [Fact]
    public void Finite_MapsNonFiniteToFallback_AndKeepsFiniteValues()
    {
        Assert.Equal(0d, SafeJson.Finite(double.NaN));
        Assert.Equal(0d, SafeJson.Finite(double.PositiveInfinity));
        Assert.Equal(0d, SafeJson.Finite(double.NegativeInfinity));
        Assert.Equal(-1d, SafeJson.Finite(double.NaN, fallback: -1d));
        Assert.Equal(2.5d, SafeJson.Finite(2.5d));
    }

    [Fact]
    public void Serialize_PayloadWithNaNAndInfinity_ProducesFiniteValidJson()
    {
        var json = SafeJson.Serialize(new
        {
            nan = double.NaN,
            positive = double.PositiveInfinity,
            negative = double.NegativeInfinity,
            values = new[] { double.NaN, 2.0, double.PositiveInfinity },
            finite = 1.5
        });

        Assert.DoesNotContain("NaN", json, StringComparison.Ordinal);
        Assert.DoesNotContain("Infinity", json, StringComparison.Ordinal);

        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        Assert.Equal(0d, root.GetProperty("nan").GetDouble());
        Assert.Equal(0d, root.GetProperty("positive").GetDouble());
        Assert.Equal(0d, root.GetProperty("negative").GetDouble());
        Assert.Equal(1.5d, root.GetProperty("finite").GetDouble());
        Assert.All(
            root.GetProperty("values").EnumerateArray(),
            value => Assert.True(double.IsFinite(value.GetDouble())));
    }

    [Fact]
    public void Serialize_DeeplyNestedNonFiniteDoubles_DoesNotThrow()
    {
        var json = SafeJson.Serialize(new
        {
            grounding = new[]
            {
                new
                {
                    id = "btn",
                    box = new BoundingBox
                    {
                        X = double.NaN,
                        Y = double.PositiveInfinity,
                        Width = double.NegativeInfinity,
                        Height = 10
                    }
                }
            }
        });

        using var document = JsonDocument.Parse(json);
        var box = document.RootElement.GetProperty("grounding")[0].GetProperty("box");
        Assert.True(double.IsFinite(box.GetProperty("x").GetDouble()));
        Assert.True(double.IsFinite(box.GetProperty("y").GetDouble()));
        Assert.True(double.IsFinite(box.GetProperty("width").GetDouble()));
        Assert.Equal(10d, box.GetProperty("height").GetDouble());
    }

    [Fact]
    public void Sanitize_PlannerRequest_MakesGroundingBoxesFinite()
    {
        var dirty = TestSupport.Request() with
        {
            Grounding =
            [
                new UIElement
                {
                    Id = "broken",
                    Name = "Broken",
                    ControlType = "Button",
                    BoundingBox = new BoundingBox
                    {
                        X = double.NaN,
                        Y = double.PositiveInfinity,
                        Width = double.NaN,
                        Height = -5
                    }
                }
            ]
        };

        var clean = SafeJson.Sanitize(dirty);
        var box = clean.Grounding[0].BoundingBox;

        Assert.Equal(0d, box.X);
        Assert.Equal(0d, box.Y);
        Assert.Equal(0d, box.Width);
        Assert.Equal(0d, box.Height);
        Assert.DoesNotContain("NaN", SafeJson.Serialize(clean.Grounding), StringComparison.Ordinal);
    }

    [Fact]
    public void Sanitize_Element_PreservesIdentityAndMakesBoxFinite()
    {
        var element = new UIElement
        {
            Id = "el-1",
            Name = "Save",
            ControlType = "TextBlock",
            BoundingBox = new BoundingBox
            {
                X = double.NegativeInfinity,
                Y = 4,
                Width = double.NaN,
                Height = 8
            }
        };

        var safe = SafeJson.Sanitize(element);

        Assert.Equal("el-1", safe.Id);
        Assert.Equal("Save", safe.Name);
        Assert.Equal("TextBlock", safe.ControlType);
        Assert.Equal(0d, safe.BoundingBox.X);
        Assert.Equal(4d, safe.BoundingBox.Y);
        Assert.Equal(0d, safe.BoundingBox.Width);
        Assert.Equal(8d, safe.BoundingBox.Height);
    }
}
