namespace SplashDown.Screen.Tests;

public class ScreenMapperTests
{
    [Fact]
    public async Task GetElementsAsync_MapsOcrResultsAndPassesCapturedBytes()
    {
        var expectedBytes = new byte[] { 1, 2, 3, 4 };
        var capture = new FakeScreenCapture(expectedBytes);
        var ocr = new FakeOcrProcessor(
        [
            new OcrResult
            {
                Text = "SUBMIT",
                BoundingBox = new OcrResult.OcrBoundingBox { X = 10, Y = 20, Width = 100, Height = 32 },
                Confidence = 0.98
            },
            new OcrResult
            {
                Text = "Welcome to SplashDown",
                BoundingBox = new OcrResult.OcrBoundingBox { X = 10, Y = 80, Width = 300, Height = 24 },
                Confidence = 0.95
            }
        ]);

        var mapper = new ScreenMapper(capture, ocr);
        var elements = await mapper.GetElementsAsync();

        Assert.Same(expectedBytes, ocr.LastReceivedBytes);
        Assert.Equal(2, elements.Count);

        Assert.Equal("SUBMIT", elements[0].Name);
        Assert.Equal("Button", elements[0].ControlType);
        Assert.False(string.IsNullOrWhiteSpace(elements[0].Id));
        Assert.Equal(10, elements[0].BoundingBox.X);
        Assert.Equal(20, elements[0].BoundingBox.Y);
        Assert.Equal(100, elements[0].BoundingBox.Width);
        Assert.Equal(32, elements[0].BoundingBox.Height);

        Assert.Equal("Welcome to SplashDown", elements[1].Name);
        Assert.Equal("TextBlock", elements[1].ControlType);
        Assert.False(string.IsNullOrWhiteSpace(elements[1].Id));
        Assert.Equal(10, elements[1].BoundingBox.X);
        Assert.Equal(80, elements[1].BoundingBox.Y);
        Assert.Equal(300, elements[1].BoundingBox.Width);
        Assert.Equal(24, elements[1].BoundingBox.Height);
    }

    [Fact]
    public async Task GetElementsAsync_GeneratesStableDeterministicIds()
    {
        var sampleResult = new OcrResult
        {
            Text = "OK",
            BoundingBox = new OcrResult.OcrBoundingBox { X = 50, Y = 60, Width = 80, Height = 30 },
            Confidence = 0.99
        };

        var mapper1 = new ScreenMapper(new FakeScreenCapture([1]), new FakeOcrProcessor([sampleResult]));
        var mapper2 = new ScreenMapper(new FakeScreenCapture([2]), new FakeOcrProcessor([sampleResult]));
        var mapperDifferentPos = new ScreenMapper(
            new FakeScreenCapture([1]),
            new FakeOcrProcessor([sampleResult with { BoundingBox = sampleResult.BoundingBox with { X = 51 } }]));

        var id1 = (await mapper1.GetElementsAsync())[0].Id;
        var id2 = (await mapper2.GetElementsAsync())[0].Id;
        var idDifferent = (await mapperDifferentPos.GetElementsAsync())[0].Id;

        Assert.Equal(id1, id2);
        Assert.NotEqual(id1, idDifferent);
    }

    [Theory]
    [InlineData("OK", "Button")]
    [InlineData("CANCEL", "Button")]
    [InlineData("SAVE FILE", "Button")]
    [InlineData("Submit", "TextBlock")]
    [InlineData("Hello World", "TextBlock")]
    [InlineData("12345", "TextBlock")]
    [InlineData("   ", "TextBlock")]
    [InlineData("THIS UPPERCASE SENTENCE IS WAY TOO LONG TO BE A BUTTON", "TextBlock")]
    public async Task GetElementsAsync_AppliesControlTypeHeuristic(string text, string expectedControlType)
    {
        var mapper = new ScreenMapper(
            new FakeScreenCapture([]),
            new FakeOcrProcessor([new OcrResult { Text = text }]));

        var elements = await mapper.GetElementsAsync();

        Assert.Single(elements);
        Assert.Equal(expectedControlType, elements[0].ControlType);
    }

    [Fact]
    public async Task GetElementsAsync_EmptyOcrResults_ReturnsEmptyList()
    {
        var mapper = new ScreenMapper(new FakeScreenCapture([9, 9]), new FakeOcrProcessor([]));

        var elements = await mapper.GetElementsAsync();

        Assert.Empty(elements);
    }

    [Fact]
    public async Task GetElementsAsync_NonFiniteOcrMeasurements_EmitFiniteBoxAndClampedConfidence()
    {
        var mapper = new ScreenMapper(
            new FakeScreenCapture([1]),
            new FakeOcrProcessor(
            [
                new OcrResult
                {
                    Text = "BROKEN",
                    BoundingBox = new OcrResult.OcrBoundingBox
                    {
                        X = double.NaN,
                        Y = double.PositiveInfinity,
                        Width = double.NaN,
                        Height = -10
                    },
                    Confidence = double.NaN
                },
                new OcrResult
                {
                    Text = "OVER",
                    BoundingBox = new OcrResult.OcrBoundingBox { X = 1, Y = 2, Width = 3, Height = 4 },
                    Confidence = 7.5
                }
            ]));

        var elements = await mapper.GetElementsAsync();

        Assert.Equal(2, elements.Count);
        Assert.All(elements, element =>
        {
            Assert.True(double.IsFinite(element.BoundingBox.X));
            Assert.True(double.IsFinite(element.BoundingBox.Y));
            Assert.True(double.IsFinite(element.BoundingBox.Width));
            Assert.True(double.IsFinite(element.BoundingBox.Height));
            Assert.True(element.BoundingBox.Width >= 0);
            Assert.True(element.BoundingBox.Height >= 0);
            Assert.InRange(element.GetConfidence(), 0d, 1d);
        });
        Assert.Equal(0d, elements[0].GetConfidence());
        Assert.Equal(1d, elements[1].GetConfidence());
    }

    private sealed class FakeScreenCapture(byte[] bytes) : IScreenCapture
    {
        public Task<byte[]> CaptureScreenAsync() => Task.FromResult(bytes);
    }

    private sealed class FakeOcrProcessor(List<OcrResult> results) : IOcrProcessor
    {
        public byte[]? LastReceivedBytes { get; private set; }

        public Task<List<OcrResult>> ProcessAsync(byte[] imageBytes)
        {
            LastReceivedBytes = imageBytes;
            return Task.FromResult(results);
        }
    }
}
