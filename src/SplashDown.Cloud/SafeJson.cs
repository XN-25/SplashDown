using System.Text.Json;
using System.Text.Json.Serialization;
using SplashDown.Core.Models;

namespace SplashDown.Cloud;

/// <summary>
/// JSON boundary for provider request payloads. Screen measurements can
/// occasionally be non-finite (NaN/Infinity from a zero denominator), and
/// <see cref="JsonSerializer"/> throws on those values. Every outbound payload
/// goes through <see cref="Serialize{T}"/>, whose options write a finite
/// fallback for any non-finite double/float, and grounding elements are
/// sanitized up-front via <see cref="Sanitize(PlannerRequest)"/>.
/// </summary>
public static class SafeJson
{
    private static readonly JsonSerializerOptions Options = CreateOptions();

    /// <summary>Returns <paramref name="value"/> when finite, else the fallback.</summary>
    public static double Finite(double value, double fallback = 0d)
    {
        return double.IsFinite(value) ? value : fallback;
    }

    /// <summary>Sanitizes a box so every emitted coordinate/extent is finite.</summary>
    public static BoundingBox FiniteBox(BoundingBox? box)
    {
        if (box is null)
        {
            return new BoundingBox();
        }

        return new BoundingBox
        {
            X = Finite(box.X),
            Y = Finite(box.Y),
            Width = Finite(Math.Max(0d, box.Width)),
            Height = Finite(Math.Max(0d, box.Height))
        };
    }

    /// <summary>
    /// Returns the element with a finite bounding box, preserving its runtime
    /// type (for example <c>GroundedElement</c> confidence/provenance).
    /// </summary>
    public static UIElement Sanitize(UIElement element)
    {
        ArgumentNullException.ThrowIfNull(element);
        return element with { BoundingBox = FiniteBox(element.BoundingBox) };
    }

    /// <summary>Sanitizes every grounding element of a planner request.</summary>
    public static PlannerRequest Sanitize(PlannerRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Grounding is null || request.Grounding.Count == 0)
        {
            return request;
        }

        return request with { Grounding = request.Grounding.Select(Sanitize).ToList() };
    }

    /// <summary>
    /// Serializes a payload without ever throwing on non-finite numbers. Any
    /// NaN/Infinity double or float is written as its finite fallback (0).
    /// </summary>
    public static string Serialize<T>(T value)
    {
        return JsonSerializer.Serialize(value, Options);
    }

    private static JsonSerializerOptions CreateOptions()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            PropertyNameCaseInsensitive = true
        };
        options.Converters.Add(new FiniteDoubleConverter());
        options.Converters.Add(new FiniteFloatConverter());
        return options;
    }

    private sealed class FiniteDoubleConverter : JsonConverter<double>
    {
        public override double Read(
            ref Utf8JsonReader reader,
            Type typeToConvert,
            JsonSerializerOptions options)
        {
            return reader.GetDouble();
        }

        public override void Write(
            Utf8JsonWriter writer,
            double value,
            JsonSerializerOptions options)
        {
            writer.WriteNumberValue(Finite(value));
        }
    }

    private sealed class FiniteFloatConverter : JsonConverter<float>
    {
        public override float Read(
            ref Utf8JsonReader reader,
            Type typeToConvert,
            JsonSerializerOptions options)
        {
            return reader.GetSingle();
        }

        public override void Write(
            Utf8JsonWriter writer,
            float value,
            JsonSerializerOptions options)
        {
            writer.WriteNumberValue(float.IsFinite(value) ? value : 0f);
        }
    }
}
