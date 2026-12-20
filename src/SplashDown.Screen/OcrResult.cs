namespace SplashDown.Screen;

public record OcrResult
{
    public string Text { get; init; } = string.Empty;
    public OcrBoundingBox BoundingBox { get; init; } = new();
    public double Confidence { get; init; }

    public record OcrBoundingBox
    {
        public double X { get; init; }
        public double Y { get; init; }
        public double Width { get; init; }
        public double Height { get; init; }
    }
}
