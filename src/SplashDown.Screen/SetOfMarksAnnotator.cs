using System.Globalization;
using System.Runtime.InteropServices.WindowsRuntime;
using SplashDown.Core.Models;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace SplashDown.Screen;

public sealed record TaggedElement(int Tag, UIElement Element);

public sealed record AnnotatedFrame(
    byte[] PngBytes,
    IReadOnlyList<TaggedElement> Tags,
    string MimeType = "image/png");

/// <summary>
/// Numbered Set-of-Marks overlay: selects up to 30 useful grounded elements,
/// draws high-contrast [N] badges on the captured frame, and returns the
/// annotated PNG plus the tag map. Rendering is pure C# on an RGBA buffer
/// (no WPF STA or GDI handles); PNG decoding uses Windows.Graphics.Imaging
/// with a safe fallback to the original bytes when the codec is unavailable.
/// </summary>
public static class SetOfMarksAnnotator
{
    public const int MaxTags = 30;
    public const int MaxJpegWidth = 1280;
    public const int JpegQuality = 72;

    private const int BorderThickness = 1;
    private const double GiantWrapperRatio = 0.70;

    private static readonly HashSet<string> GoalStopwords = new(StringComparer.OrdinalIgnoreCase)
    {
        "the",
        "and",
        "open",
        "click",
        "this",
        "that",
        "with",
        "from",
        "into",
        "for"
    };

    private static readonly string[] BrowserChromeGoalHints =
    [
        "tab",
        "url",
        "address",
        "bookmark",
        "back",
        "forward",
        "refresh",
        "reload"
    ];

    private static readonly string[] BrowserProcessNames =
    [
        "msedge",
        "chrome",
        "chromium",
        "firefox",
        "brave",
        "opera",
        "vivaldi",
        "arc"
    ];

    private static readonly string[] PopupControlHints =
    [
        "MenuItem",
        "Menu",
        "Popup",
        "Dialog",
        "Modal"
    ];

    private static readonly string[] TextInputHints =
    [
        "Edit",
        "Document",
        "TextBox",
        "RichEdit",
        "ComboBox"
    ];

    private static readonly string[] InteractiveControlHints =
    [
        "Button",
        "Hyperlink",
        "Link",
        "TabItem",
        "MenuItem",
        "CheckBox",
        "RadioButton",
        "Slider",
        "ListItem"
    ];

    private static readonly string[] GiantAllowedHints =
    [
        "Edit",
        "Document",
        "TextBox"
    ];

    private static readonly IReadOnlyDictionary<char, string[]> Glyphs =
        new Dictionary<char, string[]>
        {
            ['0'] = ["01110", "10001", "10011", "10101", "11001", "10001", "01110"],
            ['1'] = ["00100", "01100", "00100", "00100", "00100", "00100", "01110"],
            ['2'] = ["01110", "10001", "00001", "00010", "00100", "01000", "11111"],
            ['3'] = ["11110", "00001", "00001", "01110", "00001", "00001", "11110"],
            ['4'] = ["00010", "00110", "01010", "10010", "11111", "00010", "00010"],
            ['5'] = ["11111", "10000", "10000", "11110", "00001", "00001", "11110"],
            ['6'] = ["01110", "10000", "10000", "11110", "10001", "10001", "01110"],
            ['7'] = ["11111", "00001", "00010", "00100", "01000", "01000", "01000"],
            ['8'] = ["01110", "10001", "10001", "01110", "10001", "10001", "01110"],
            ['9'] = ["01110", "10001", "10001", "01111", "00001", "00001", "01110"],
            ['['] = ["01110", "01000", "01000", "01000", "01000", "01000", "01110"],
            [']'] = ["01110", "00010", "00010", "00010", "00010", "00010", "01110"]
        };

    /// <summary>
    /// Selects and numbers up to <see cref="MaxTags"/> useful elements.
    /// Pure and deterministic: safe to call from tests and any thread.
    /// </summary>
    public static IReadOnlyList<TaggedElement> SelectTags(
        CapturedFrame frame,
        IReadOnlyList<UIElement>? grounding,
        string? goal = null,
        IReadOnlySet<string>? newlyAppearedKeys = null)
    {
        ArgumentNullException.ThrowIfNull(frame);

        if (frame.Width <= 0 || frame.Height <= 0 || grounding is null || grounding.Count == 0)
        {
            return Array.Empty<TaggedElement>();
        }

        var goalKeywords = ExtractGoalKeywords(goal);
        var goalTargetsBrowserChrome = GoalTargetsBrowserChrome(goal);
        var isBrowserProcess = IsBrowserProcess(frame.ProcessName);
        var frameArea = (double)frame.Width * frame.Height;
        var candidates = new List<Candidate>(grounding.Count);

        foreach (var element in grounding)
        {
            if (element?.BoundingBox is not { })
            {
                continue;
            }

            if (!TryGetLocalBox(element, frame, out var localX, out var localY, out var width, out var height) ||
                width < 8 ||
                height < 8)
            {
                continue;
            }

            if (localX >= frame.Width ||
                localY >= frame.Height ||
                localX + width <= 0 ||
                localY + height <= 0)
            {
                continue;
            }

            var localBox = new BoundingBox
            {
                X = localX,
                Y = localY,
                Width = width,
                Height = height
            };

            var area = width * height;
            if (area > frameArea * GiantWrapperRatio && !AllowsGiantWrapper(element.ControlType))
            {
                continue;
            }

            // Passive OCR text and non-interactive UIA panes remain in the
            // grounding list for lookup, but are never stamped with visual
            // [N] badges that would cover page text and equations.
            if (IsOcr(element) || !IsVisualTagControl(element.ControlType))
            {
                continue;
            }

            var priority = 0;
            if (ContainsAny(element.ControlType, TextInputHints))
            {
                priority += 6;
            }
            else if (ContainsAny(element.ControlType, InteractiveControlHints))
            {
                priority += 4;
            }

            if (!string.IsNullOrWhiteSpace(element.Name))
            {
                priority += 1;
            }

            if (goalKeywords.Count > 0 &&
                (MatchesGoalKeywords(element.Name, goalKeywords) ||
                 MatchesGoalKeywords(GetHelpText(element), goalKeywords) ||
                 MatchesGoalKeywords(element.Id, goalKeywords)))
            {
                priority += 10;
            }

            if (ContainsAny(element.ControlType, PopupControlHints) ||
                UiRegionClassifier.IsActiveMenuOrPopup(element))
            {
                priority += 15;
            }

            // Dialog action buttons (OK, Close, Yes, No, Cancel, Continue,
            // Dismiss, Retry, "Don't save") must never be pushed out of the
            // top tags by background items when a modal/popup is blocking the
            // screen. Give them an extra boost so they stay visible to the
            // planner even on crowded frames.
            if (string.Equals(element.ControlType, "Button", StringComparison.OrdinalIgnoreCase) &&
                IsDialogActionButton(element.Name))
            {
                priority += 20;
            }

            if (newlyAppearedKeys is not null &&
                newlyAppearedKeys.Count > 0 &&
                newlyAppearedKeys.Contains(UiElementIdentity.Key(element)))
            {
                priority += 12;
            }

            if (isBrowserProcess &&
                !goalTargetsBrowserChrome &&
                localY + height <= 95)
            {
                priority -= 8;
            }

            candidates.Add(new Candidate(element, localBox, priority, area));
        }

        var ordered = candidates
            .OrderByDescending(candidate => candidate.Priority)
            .ThenBy(candidate => candidate.Area)
            .ThenBy(candidate => candidate.LocalBox.Y)
            .ThenBy(candidate => candidate.LocalBox.X)
            .ThenBy(candidate => candidate.Element.Id, StringComparer.Ordinal)
            .ToList();

        var selected = new List<SelectedCandidate>(Math.Min(MaxTags, ordered.Count));
        foreach (var candidate in ordered)
        {
            if (selected.Count >= MaxTags)
            {
                break;
            }

            var duplicate = false;
            foreach (var existing in selected)
            {
                if (ComputeIoU(existing.Candidate.LocalBox, candidate.LocalBox) >= 0.90)
                {
                    duplicate = true;
                    break;
                }
            }

            if (duplicate)
            {
                continue;
            }

            selected.Add(new SelectedCandidate(selected.Count + 1, candidate));
        }

        return selected
            .Select(item => new TaggedElement(item.Tag, item.Candidate.Element))
            .ToArray();
    }

    /// <summary>
    /// Annotates the captured frame. Any decode/encode failure returns the
    /// original PNG bytes together with the selected tag map.
    /// </summary>
    public static Task<AnnotatedFrame> AnnotateAsync(
        CapturedFrame frame,
        IReadOnlyList<UIElement>? grounding,
        CancellationToken ct = default)
    {
        return AnnotateAsync(frame, grounding, goal: null, newlyAppearedKeys: null, ct);
    }

    public static Task<AnnotatedFrame> AnnotateAsync(
        CapturedFrame frame,
        IReadOnlyList<UIElement>? grounding,
        string? goal,
        CancellationToken ct = default)
    {
        return AnnotateAsync(frame, grounding, goal, newlyAppearedKeys: null, ct);
    }

    public static async Task<AnnotatedFrame> AnnotateAsync(
        CapturedFrame frame,
        IReadOnlyList<UIElement>? grounding,
        string? goal,
        IReadOnlySet<string>? newlyAppearedKeys,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(frame);
        ct.ThrowIfCancellationRequested();

        var tags = SelectTags(frame, grounding, goal, newlyAppearedKeys);
        if (frame.PngBytes is null or { Length: 0 } || tags.Count == 0)
        {
            return new AnnotatedFrame(frame.PngBytes ?? Array.Empty<byte>(), tags);
        }

        byte[]? annotated = null;
        try
        {
            annotated = await TryAnnotatePngAsync(frame.PngBytes, frame, tags).ConfigureAwait(false);
        }
        catch
        {
            // Headless hosts and synthetic test bytes may not have a usable
            // WIC/PNG codec. Keep the original frame and the tag map.
            annotated = null;
        }

        ct.ThrowIfCancellationRequested();
        return new AnnotatedFrame(annotated ?? frame.PngBytes, tags);
    }

    /// <summary>
    /// Annotates the captured frame and encodes it as compact JPEG (max 1280px
    /// wide, quality 72) for the Live session and REST planners. Decode/encode
    /// failures fall back to the annotated PNG, then to the original bytes.
    /// </summary>
    public static Task<AnnotatedFrame> AnnotateToJpegAsync(
        CapturedFrame frame,
        IReadOnlyList<UIElement>? grounding,
        CancellationToken ct = default)
    {
        return AnnotateToJpegAsync(frame, grounding, goal: null, newlyAppearedKeys: null, ct);
    }

    public static Task<AnnotatedFrame> AnnotateToJpegAsync(
        CapturedFrame frame,
        IReadOnlyList<UIElement>? grounding,
        string? goal,
        CancellationToken ct = default)
    {
        return AnnotateToJpegAsync(frame, grounding, goal, newlyAppearedKeys: null, ct);
    }

    public static async Task<AnnotatedFrame> AnnotateToJpegAsync(
        CapturedFrame frame,
        IReadOnlyList<UIElement>? grounding,
        string? goal,
        IReadOnlySet<string>? newlyAppearedKeys,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(frame);
        ct.ThrowIfCancellationRequested();

        var tags = SelectTags(frame, grounding, goal, newlyAppearedKeys);
        if (frame.PngBytes is null or { Length: 0 } || tags.Count == 0)
        {
            return new AnnotatedFrame(frame.PngBytes ?? Array.Empty<byte>(), tags);
        }

        byte[]? jpeg = null;
        try
        {
            jpeg = await TryAnnotateJpegAsync(frame.PngBytes, frame, tags).ConfigureAwait(false);
        }
        catch
        {
            // Headless hosts and synthetic test bytes may not have a usable
            // WIC codec; fall through to the PNG path.
            jpeg = null;
        }

        ct.ThrowIfCancellationRequested();
        if (jpeg is { Length: > 0 })
        {
            return new AnnotatedFrame(jpeg, tags, "image/jpeg");
        }

        byte[]? png = null;
        try
        {
            png = await TryAnnotatePngAsync(frame.PngBytes, frame, tags).ConfigureAwait(false);
        }
        catch
        {
            png = null;
        }

        ct.ThrowIfCancellationRequested();
        return new AnnotatedFrame(png ?? frame.PngBytes, tags, "image/png");
    }

    private static async Task<(byte[] Rgba, int Width, int Height)?> TryDecodePngAsync(
        byte[] pngBytes)
    {
        if (!HasPngSignature(pngBytes))
        {
            return null;
        }

        using var input = new InMemoryRandomAccessStream();
        using (var writer = new DataWriter(input.GetOutputStreamAt(0)))
        {
            writer.WriteBytes(pngBytes);
            await writer.StoreAsync();
            await writer.FlushAsync();
            writer.DetachStream();
        }

        input.Seek(0);

        var decoder = await BitmapDecoder.CreateAsync(input);
        var pixelData = await decoder.GetPixelDataAsync(
            BitmapPixelFormat.Rgba8,
            BitmapAlphaMode.Straight,
            new BitmapTransform(),
            ExifOrientationMode.IgnoreExifOrientation,
            ColorManagementMode.DoNotColorManage);

        var rgba = pixelData.DetachPixelData();
        var pixelWidth = (int)decoder.PixelWidth;
        var pixelHeight = (int)decoder.PixelHeight;
        if (pixelWidth <= 0 ||
            pixelHeight <= 0 ||
            rgba.Length < checked(pixelWidth * pixelHeight * 4))
        {
            return null;
        }

        return (rgba, pixelWidth, pixelHeight);
    }

    private static async Task<byte[]?> TryAnnotatePngAsync(
        byte[] pngBytes,
        CapturedFrame frame,
        IReadOnlyList<TaggedElement> tags)
    {
        var decoded = await TryDecodePngAsync(pngBytes).ConfigureAwait(false);
        if (decoded is null)
        {
            return null;
        }

        var (rgba, pixelWidth, pixelHeight) = decoded.Value;
        DrawTags(rgba, pixelWidth, pixelHeight, frame, tags);
        return PngEncoder.EncodeRgba(rgba, pixelWidth, pixelHeight);
    }

    private static async Task<byte[]?> TryAnnotateJpegAsync(
        byte[] pngBytes,
        CapturedFrame frame,
        IReadOnlyList<TaggedElement> tags)
    {
        var decoded = await TryDecodePngAsync(pngBytes).ConfigureAwait(false);
        if (decoded is null)
        {
            return null;
        }

        var (rgba, pixelWidth, pixelHeight) = decoded.Value;
        DrawTags(rgba, pixelWidth, pixelHeight, frame, tags);

        var scaled = DownscaleRgba(rgba, pixelWidth, pixelHeight, MaxJpegWidth);
        using var bitmap = SoftwareBitmap.CreateCopyFromBuffer(
            scaled.Rgba.AsBuffer(),
            BitmapPixelFormat.Rgba8,
            scaled.Width,
            scaled.Height,
            BitmapAlphaMode.Straight);

        using var output = new InMemoryRandomAccessStream();
        var properties = new List<KeyValuePair<string, BitmapTypedValue>>
        {
            new(
                "ImageQuality",
                new BitmapTypedValue(JpegQuality / 100f, PropertyType.Single))
        };
        var encoder = await BitmapEncoder.CreateAsync(
            BitmapEncoder.JpegEncoderId,
            output,
            properties);
        encoder.SetSoftwareBitmap(bitmap);
        await encoder.FlushAsync();

        var size = output.Size;
        if (size == 0 || size > int.MaxValue)
        {
            return null;
        }

        output.Seek(0);
        var bytes = new byte[(int)size];
        using var reader = new DataReader(output.GetInputStreamAt(0));
        await reader.LoadAsync((uint)size);
        reader.ReadBytes(bytes);
        return bytes;
    }

    /// <summary>
    /// Box-filter downscale so the annotated frame sent to models never exceeds
    /// <paramref name="maxWidth"/> pixels wide. Pure and testable offline.
    /// </summary>
    internal static (byte[] Rgba, int Width, int Height) DownscaleRgba(
        byte[] rgba,
        int sourceWidth,
        int sourceHeight,
        int maxWidth)
    {
        ArgumentNullException.ThrowIfNull(rgba);
        if (sourceWidth <= 0 || sourceHeight <= 0 || maxWidth <= 0)
        {
            return (rgba, sourceWidth, sourceHeight);
        }

        if (sourceWidth <= maxWidth)
        {
            return (rgba, sourceWidth, sourceHeight);
        }

        var targetWidth = maxWidth;
        var targetHeight = Math.Max(
            1,
            (int)Math.Round(
                sourceHeight * (double)maxWidth / sourceWidth,
                MidpointRounding.AwayFromZero));
        var target = new byte[checked(targetWidth * targetHeight * 4)];

        for (var dy = 0; dy < targetHeight; dy++)
        {
            var y0 = (int)((long)dy * sourceHeight / targetHeight);
            var y1 = (int)(((long)(dy + 1) * sourceHeight + targetHeight - 1) / targetHeight);
            y0 = Math.Clamp(y0, 0, sourceHeight - 1);
            y1 = Math.Clamp(Math.Max(y1, y0 + 1), 0, sourceHeight);

            for (var dx = 0; dx < targetWidth; dx++)
            {
                var x0 = (int)((long)dx * sourceWidth / targetWidth);
                var x1 = (int)(((long)(dx + 1) * sourceWidth + targetWidth - 1) / targetWidth);
                x0 = Math.Clamp(x0, 0, sourceWidth - 1);
                x1 = Math.Clamp(Math.Max(x1, x0 + 1), 0, sourceWidth);

                int red = 0, green = 0, blue = 0, alpha = 0;
                var count = 0;
                for (var sy = y0; sy < y1; sy++)
                {
                    for (var sx = x0; sx < x1; sx++)
                    {
                        var sourceOffset = ((sy * sourceWidth) + sx) * 4;
                        red += rgba[sourceOffset];
                        green += rgba[sourceOffset + 1];
                        blue += rgba[sourceOffset + 2];
                        alpha += rgba[sourceOffset + 3];
                        count++;
                    }
                }

                if (count == 0)
                {
                    continue;
                }

                var targetOffset = ((dy * targetWidth) + dx) * 4;
                target[targetOffset] = (byte)(red / count);
                target[targetOffset + 1] = (byte)(green / count);
                target[targetOffset + 2] = (byte)(blue / count);
                target[targetOffset + 3] = (byte)(alpha / count);
            }
        }

        return (target, targetWidth, targetHeight);
    }

    /// <summary>
    /// Draws the 2px border and [N] badge for every tag onto an RGBA buffer.
    /// Internal so offline tests can exercise the renderer without WinRT.
    /// </summary>
    internal static void DrawTags(
        byte[] rgba,
        int pixelWidth,
        int pixelHeight,
        CapturedFrame frame,
        IReadOnlyList<TaggedElement> tags)
    {
        ArgumentNullException.ThrowIfNull(rgba);
        ArgumentNullException.ThrowIfNull(frame);
        if (tags is null ||
            tags.Count == 0 ||
            pixelWidth <= 0 ||
            pixelHeight <= 0 ||
            frame.Width <= 0 ||
            frame.Height <= 0 ||
            rgba.Length < checked(pixelWidth * pixelHeight * 4))
        {
            return;
        }

        var scaleX = pixelWidth / (double)frame.Width;
        var scaleY = pixelHeight / (double)frame.Height;
        var fontScale = Math.Min(pixelWidth, pixelHeight) >= 720 ? 2 : 1;

        foreach (var tagged in tags)
        {
            if (tagged?.Element is not { } element ||
                IsOcr(element) ||
                !IsVisualTagControl(element.ControlType) ||
                !TryGetLocalBox(element, frame, out var localX, out var localY, out var width, out var height))
            {
                continue;
            }

            var left = (int)Math.Round(localX * scaleX, MidpointRounding.AwayFromZero);
            var top = (int)Math.Round(localY * scaleY, MidpointRounding.AwayFromZero);
            var right = (int)Math.Round((localX + width) * scaleX, MidpointRounding.AwayFromZero) - 1;
            var bottom = (int)Math.Round((localY + height) * scaleY, MidpointRounding.AwayFromZero) - 1;

            left = Math.Clamp(left, 0, pixelWidth - 1);
            top = Math.Clamp(top, 0, pixelHeight - 1);
            right = Math.Clamp(right, 0, pixelWidth - 1);
            bottom = Math.Clamp(bottom, 0, pixelHeight - 1);
            if (right < left || bottom < top)
            {
                continue;
            }

            DrawBorder(rgba, pixelWidth, pixelHeight, left, top, right, bottom);

            var label = "[" + tagged.Tag.ToString(CultureInfo.InvariantCulture) + "]";
            DrawBadge(
                rgba,
                pixelWidth,
                pixelHeight,
                left,
                top,
                right,
                bottom,
                label,
                fontScale,
                anchorTopRight: ContainsAny(element.ControlType, TextInputHints));
        }
    }

    private static void DrawBorder(
        byte[] rgba,
        int pixelWidth,
        int pixelHeight,
        int left,
        int top,
        int right,
        int bottom)
    {
        // Bright cyan reads on both light and dark app surfaces.
        const byte red = 0;
        const byte green = 229;
        const byte blue = 255;

        for (var thickness = 0; thickness < BorderThickness; thickness++)
        {
            var x1 = left + thickness;
            var y1 = top + thickness;
            var x2 = right - thickness;
            var y2 = bottom - thickness;
            if (x1 > x2 || y1 > y2)
            {
                break;
            }

            for (var x = x1; x <= x2; x++)
            {
                SetPixel(rgba, pixelWidth, pixelHeight, x, y1, red, green, blue, 255);
                SetPixel(rgba, pixelWidth, pixelHeight, x, y2, red, green, blue, 255);
            }

            for (var y = y1; y <= y2; y++)
            {
                SetPixel(rgba, pixelWidth, pixelHeight, x1, y, red, green, blue, 255);
                SetPixel(rgba, pixelWidth, pixelHeight, x2, y, red, green, blue, 255);
            }
        }
    }

    private static void DrawBadge(
        byte[] rgba,
        int pixelWidth,
        int pixelHeight,
        int boxLeft,
        int boxTop,
        int boxRight,
        int boxBottom,
        string label,
        int fontScale,
        bool anchorTopRight)
    {
        const int glyphWidth = 5;
        const int glyphHeight = 7;
        const int gapPixels = 1;

        var textWidth = label.Length * glyphWidth * fontScale +
                        Math.Max(0, label.Length - 1) * gapPixels * fontScale;
        var textHeight = glyphHeight * fontScale;
        var padding = fontScale + 1;
        var badgeWidth = textWidth + (padding * 2);
        var badgeHeight = textHeight + (padding * 2);

        var imageMaxX = Math.Max(0, pixelWidth - badgeWidth);
        var imageMaxY = Math.Max(0, pixelHeight - badgeHeight);

        // Keep every badge inside its own element's bounds. Placing a badge
        // above a control makes it bleed into the stacked row above (for
        // example To/Subject/Body form fields) and causes mis-clicks. Input
        // badges anchor to the top-right inside the field so left-side labels
        // stay readable.
        var minX = Math.Min(Math.Clamp(boxLeft, 0, imageMaxX), imageMaxX);
        var maxX = Math.Max(
            minX,
            Math.Min(Math.Max(boxLeft, boxRight - badgeWidth + 1), imageMaxX));
        var desiredX = anchorTopRight ? boxRight - badgeWidth - 2 : boxLeft;
        var badgeX = Math.Clamp(desiredX, minX, maxX);

        var minY = Math.Min(Math.Clamp(boxTop, 0, imageMaxY), imageMaxY);
        var maxY = Math.Max(
            minY,
            Math.Min(Math.Max(boxTop, boxBottom - badgeHeight), imageMaxY));
        var desiredY = anchorTopRight ? boxTop + 2 : boxTop;
        var badgeY = Math.Clamp(desiredY, minY, maxY);

        // Solid dark pill background for high contrast.
        FillRoundedRect(
            rgba,
            pixelWidth,
            pixelHeight,
            badgeX,
            badgeY,
            badgeWidth,
            badgeHeight,
            Math.Min(badgeHeight / 2, 6 * fontScale),
            18,
            22,
            30,
            255);

        var textX = badgeX + padding;
        var textY = badgeY + padding;
        foreach (var character in label)
        {
            if (!Glyphs.TryGetValue(character, out var rows))
            {
                textX += (glyphWidth + gapPixels) * fontScale;
                continue;
            }

            for (var row = 0; row < glyphHeight; row++)
            {
                var bits = rows[row];
                for (var column = 0; column < glyphWidth && column < bits.Length; column++)
                {
                    if (bits[column] != '1')
                    {
                        continue;
                    }

                    for (var dy = 0; dy < fontScale; dy++)
                    {
                        for (var dx = 0; dx < fontScale; dx++)
                        {
                            SetPixel(
                                rgba,
                                pixelWidth,
                                pixelHeight,
                                textX + (column * fontScale) + dx,
                                textY + (row * fontScale) + dy,
                                255,
                                255,
                                255,
                                255);
                        }
                    }
                }
            }

            textX += (glyphWidth + gapPixels) * fontScale;
        }
    }

    private static void FillRoundedRect(
        byte[] rgba,
        int pixelWidth,
        int pixelHeight,
        int x,
        int y,
        int width,
        int height,
        int radius,
        byte red,
        byte green,
        byte blue,
        byte alpha)
    {
        if (width <= 0 || height <= 0)
        {
            return;
        }

        var clampedRadius = Math.Clamp(radius, 0, Math.Min(width, height) / 2);
        var radiusSquared = clampedRadius * clampedRadius;

        for (var yy = 0; yy < height; yy++)
        {
            for (var xx = 0; xx < width; xx++)
            {
                if (clampedRadius > 0)
                {
                    var dx = 0;
                    if (xx < clampedRadius)
                    {
                        dx = clampedRadius - xx;
                    }
                    else if (xx >= width - clampedRadius)
                    {
                        dx = xx - (width - clampedRadius - 1);
                    }

                    var dy = 0;
                    if (yy < clampedRadius)
                    {
                        dy = clampedRadius - yy;
                    }
                    else if (yy >= height - clampedRadius)
                    {
                        dy = yy - (height - clampedRadius - 1);
                    }

                    if ((dx * dx) + (dy * dy) > radiusSquared)
                    {
                        continue;
                    }
                }

                SetPixel(rgba, pixelWidth, pixelHeight, x + xx, y + yy, red, green, blue, alpha);
            }
        }
    }

    private static void SetPixel(
        byte[] rgba,
        int pixelWidth,
        int pixelHeight,
        int x,
        int y,
        byte red,
        byte green,
        byte blue,
        byte alpha)
    {
        if (x < 0 || y < 0 || x >= pixelWidth || y >= pixelHeight)
        {
            return;
        }

        var offset = ((y * pixelWidth) + x) * 4;
        rgba[offset] = red;
        rgba[offset + 1] = green;
        rgba[offset + 2] = blue;
        rgba[offset + 3] = alpha;
    }

    private static bool IsOcr(UIElement element)
    {
        return string.Equals(
            element.GetSource(),
            "ocr",
            StringComparison.OrdinalIgnoreCase);
    }

    private static string GetHelpText(UIElement element)
    {
        return element is GroundedElement grounded ? grounded.HelpText ?? string.Empty : string.Empty;
    }

    private static HashSet<string> ExtractGoalKeywords(string? goal)
    {
        var keywords = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(goal))
        {
            return keywords;
        }

        var start = -1;
        for (var index = 0; index <= goal.Length; index++)
        {
            var isWord = index < goal.Length && char.IsLetterOrDigit(goal[index]);
            if (isWord)
            {
                if (start < 0)
                {
                    start = index;
                }

                continue;
            }

            if (start < 0)
            {
                continue;
            }

            var token = goal.Substring(start, index - start);
            start = -1;
            if (token.Length >= 3 && !GoalStopwords.Contains(token))
            {
                keywords.Add(token);
            }
        }

        return keywords;
    }

    private static bool MatchesGoalKeywords(string? value, HashSet<string> keywords)
    {
        if (string.IsNullOrWhiteSpace(value) || keywords.Count == 0)
        {
            return false;
        }

        foreach (var keyword in keywords)
        {
            if (value.Contains(keyword, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool GoalTargetsBrowserChrome(string? goal)
    {
        if (string.IsNullOrWhiteSpace(goal))
        {
            return false;
        }

        return BrowserChromeGoalHints.Any(hint =>
            goal.Contains(hint, StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsBrowserProcess(string? processName)
    {
        if (string.IsNullOrWhiteSpace(processName))
        {
            return false;
        }

        var normalized = processName.Trim();
        return BrowserProcessNames.Any(name =>
            normalized.Contains(name, StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsVisualTagControl(string? controlType)
    {
        return ContainsAny(controlType, TextInputHints) ||
               ContainsAny(controlType, InteractiveControlHints);
    }

    private static bool ContainsAny(string? value, string[] hints)
    {
        if (string.IsNullOrEmpty(value))
        {
            return false;
        }

        foreach (var hint in hints)
        {
            if (value.Contains(hint, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsDialogActionButton(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        var n = name.Trim();
        return string.Equals(n, "OK", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(n, "Close", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(n, "Yes", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(n, "No", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(n, "Cancel", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(n, "Continue", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(n, "Dismiss", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(n, "Retry", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(n, "Don't save", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(n, "Do not save", StringComparison.OrdinalIgnoreCase);
    }

    private static bool AllowsGiantWrapper(string? controlType)
    {
        return ContainsAny(controlType, GiantAllowedHints);
    }

    private static bool TryGetLocalBox(
        UIElement element,
        CapturedFrame frame,
        out double x,
        out double y,
        out double width,
        out double height)
    {
        x = 0;
        y = 0;
        width = 0;
        height = 0;

        if (element?.BoundingBox is not { } box ||
            !double.IsFinite(box.X) ||
            !double.IsFinite(box.Y) ||
            !double.IsFinite(box.Width) ||
            !double.IsFinite(box.Height))
        {
            return false;
        }

        // UIA boxes are screen physical pixels; OCR boxes are frame-local.
        var isOcr = string.Equals(
            element.GetSource(),
            "ocr",
            StringComparison.OrdinalIgnoreCase);
        x = isOcr ? box.X : box.X - frame.X;
        y = isOcr ? box.Y : box.Y - frame.Y;
        width = box.Width;
        height = box.Height;
        return double.IsFinite(x) && double.IsFinite(y);
    }

    private static double ComputeIoU(BoundingBox first, BoundingBox second)
    {
        var left = Math.Max(first.X, second.X);
        var top = Math.Max(first.Y, second.Y);
        var right = Math.Min(first.X + first.Width, second.X + second.Width);
        var bottom = Math.Min(first.Y + first.Height, second.Y + second.Height);

        var intersectionWidth = Math.Max(0d, right - left);
        var intersectionHeight = Math.Max(0d, bottom - top);
        var intersection = intersectionWidth * intersectionHeight;
        if (!double.IsFinite(intersection) || intersection <= 0)
        {
            return 0;
        }

        var union = (first.Width * first.Height) + (second.Width * second.Height) - intersection;
        return double.IsFinite(union) && union > 0 ? intersection / union : 0;
    }

    private static bool HasPngSignature(byte[] bytes)
    {
        return bytes.Length >= 8 &&
               bytes[0] == 0x89 &&
               bytes[1] == 0x50 &&
               bytes[2] == 0x4E &&
               bytes[3] == 0x47 &&
               bytes[4] == 0x0D &&
               bytes[5] == 0x0A &&
               bytes[6] == 0x1A &&
               bytes[7] == 0x0A;
    }

    private sealed record Candidate(
        UIElement Element,
        BoundingBox LocalBox,
        int Priority,
        double Area);

    private sealed record SelectedCandidate(int Tag, Candidate Candidate);
}
