using System.Globalization;
using System.Text.RegularExpressions;
using AlUmmahNow.ToolsCore.Import.Sources;
using SkiaSharp;

namespace AlUmmahNow.ToolsCore.Import;

/// <summary>
/// YouTube's older pictures are 4:3 and hold a wide video's picture between black bars; the server takes only a picture with the
/// video's shape. The bars alone are cut, from the copy that is sent: when it is not certain that they are bars, nothing is.
/// </summary>
internal static class ThumbnailBars
{
    /// <summary>The server's (api-videos lib/thumbnail/shape.ts)</summary>
    private const double Tolerance = 0.05;
    private const long MaxPixels = 50_000_000;

    /// <summary>A step's <see cref="StepState.SidecarOutcome"/>: the picture has another shape than the video and was not used.</summary>
    public const string OtherShape = "other_shape";

    /// <summary>The same, refused by the server when an older app sent it with its bars: worth sending once more.</summary>
    public const string RefusedShape = "refused_shape";

    public static bool SameShape((int Width, int Height) a, (int Width, int Height) b)
    {
        var (ra, rb) = ((double)a.Width / a.Height, (double)b.Width / b.Height);
        return Math.Max(ra, rb) / Math.Min(ra, rb) <= 1 + Tolerance;
    }

    /// <summary>Null: no picture that can be read here.</summary>
    public static (int Width, int Height)? Size(byte[] picture)
    {
        using var data = SKData.CreateCopy(picture);
        using var codec = SKCodec.Create(data);
        return codec?.Info is { Width: > 0, Height: > 0 } info ? (info.Width, info.Height) : null;
    }

    /// <summary>The picture without its bars, in the video's shape; null when it cannot be had by cutting bars alone.</summary>
    public static (byte[] Bytes, string MimeType, int Width, int Height)? Cut(byte[] picture, (int Width, int Height) video)
    {
        using var data = SKData.CreateCopy(picture);
        using var codec = SKCodec.Create(data);
        // A turned picture is left alone: its bars are at other edges than its bytes say
        if (codec is null || codec.EncodedOrigin != SKEncodedOrigin.TopLeft || (long)codec.Info.Width * codec.Info.Height is 0 or > MaxPixels) return null;
        using var srgb = SKColorSpace.CreateSrgb();
        using var bitmap = new SKBitmap(new SKImageInfo(codec.Info.Width, codec.Info.Height, SKColorType.Rgba8888, SKAlphaType.Unpremul, srgb));
        if (codec.GetPixels(bitmap.Info, bitmap.GetPixels()) != SKCodecResult.Success) return null;

        var ratio = (double)video.Width / video.Height;
        var rows = (double)bitmap.Width / bitmap.Height < ratio;
        var length = rows ? bitmap.Height : bitmap.Width;
        var content = rows ? bitmap.Width / ratio : bitmap.Height * ratio;
        var expected = (length - content) / 2;
        if (expected < 1) return null;
        if (Bar(bitmap, rows, fromEnd: false, expected, content) is not { } first || Bar(bitmap, rows, fromEnd: true, expected, content) is not { } last) return null;

        var area = rows
            ? new SKRectI(0, first, bitmap.Width, bitmap.Height - last)
            : new SKRectI(first, 0, bitmap.Width - last, bitmap.Height);
        if (area.Width < 1 || area.Height < 1 || !SameShape((area.Width, area.Height), video)) return null;
        using var cut = new SKBitmap();
        if (!bitmap.ExtractSubset(cut, area)) return null;
        var png = codec.EncodedFormat == SKEncodedImageFormat.Png;
        using var sent = cut.Encode(png ? SKEncodedImageFormat.Png : SKEncodedImageFormat.Jpeg, 92);
        return sent is null || sent.Size > AttachStep.MaxThumbnailBytes ? null : (sent.ToArray(), png ? "image/png" : "image/jpeg", area.Width, area.Height);
    }

    /// <summary>
    /// How many lines the bar at one edge has: lines of one flat black, which end where a bar of the video's shape ends. Black that
    /// goes on beyond that place, or stops well before it, is the picture's own.
    /// </summary>
    private static int? Bar(SKBitmap bitmap, bool rows, bool fromEnd, double expected, double content)
    {
        const double black = 20;
        var length = rows ? bitmap.Height : bitmap.Width;
        var near = 2 + content * 0.02;
        var level = Line(0, 0).Mean;
        if (level > black) return null;
        var bar = 0;
        while (bar < length && Line(bar, level) is var line && Math.Abs(line.Mean - level) <= 3 && line.Off <= 0.01) bar++;
        // JPEG blurs the picture's edge into the bar's last lines, back to the start of the 16-pixel block the edge is in
        var edge = fromEnd ? length - expected : expected;
        var clean = fromEnd ? length - Math.Min(length, Math.Ceiling(edge / 16) * 16) : Math.Floor(edge / 16) * 16;
        if (bar < Math.Min(clean, expected - near) || bar > expected + near) return null;
        while (bar < (int)Math.Round(expected) && Line(bar, level).Mean <= level + 10) bar++;
        return bar;

        // The mean of each pixel's brightest channel, and the share of pixels that are not the bar's black
        (double Mean, double Off) Line(int at, double from)
        {
            var place = fromEnd ? length - 1 - at : at;
            var count = rows ? bitmap.Width : bitmap.Height;
            var pixels = bitmap.GetPixelSpan();
            long sum = 0;
            var off = 0;
            for (var i = 0; i < count; i++)
            {
                var p = pixels.Slice(rows ? place * bitmap.RowBytes + i * 4 : i * bitmap.RowBytes + place * 4, 4);
                int value = p[3] < 255 ? 255 : Math.Max(p[0], Math.Max(p[1], p[2]));
                sum += value;
                if (Math.Abs(value - from) > 16) off++;
            }
            return ((double)sum / count, (double)off / count);
        }
    }

    /// <summary>The size the server gave for the video when it refused the picture ("… the video's shape (1920x1080); …").</summary>
    public static (int Width, int Height)? VideoSize(ImportApiException refused) =>
        Regex.Match(refused.Message, @"\(([1-9][0-9]{0,4})x([1-9][0-9]{0,4})\)", RegexOptions.CultureInvariant) is { Success: true } m
            ? (int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture), int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture))
            : null;

    /// <summary>The size the file's video is shown at; null when that cannot be told here (the server then decides).</summary>
    public static async Task<(int Width, int Height)?> VideoSizeAsync(ScannedVideo video, IMediaTools? media, SourceAccess source, IStepContext context, CancellationToken ct)
    {
        if (media is null || string.IsNullOrWhiteSpace(video.Path)) return null;
        try
        {
            var info = await source.ProbeAsync(media, video.Path, context, ct).ConfigureAwait(false);
            if (info.Width <= 0 || info.Height <= 0) return null;
            return Math.Abs(info.Rotation) % 180 == 90 ? (info.Height, info.Width) : (info.Width, info.Height);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <summary>What is sent for a video of this size; null when the picture has another shape and no bars to cut.</summary>
    public static ThumbnailSidecar? Fit(byte[] bytes, string mimeType, (int Width, int Height)? video, IStepContext context)
    {
        if (video is not { } shape || Size(bytes) is not { } size || SameShape(size, shape)) return new ThumbnailSidecar(Convert.ToBase64String(bytes), mimeType);
        if (Cut(bytes, shape) is not { } cut) return null;
        context.Log(LogLevel.Info, "thumbnail_bars_cut", string.Create(CultureInfo.InvariantCulture,
            $"Black bars removed from the thumbnail before sending ({size.Width}x{size.Height} is now {cut.Width}x{cut.Height}); the file is unchanged"));
        return new ThumbnailSidecar(Convert.ToBase64String(cut.Bytes), cut.MimeType);
    }

    public const string LeftOutText = "The thumbnail file has a different shape from the video, so the video's current picture stays. Choose one on the video's page.";

    /// <summary>Not a failure of the video: a line in its log and a note on its row.</summary>
    public static void LeftOut(StepState? step, IStepContext context)
    {
        if (step is not null) step.SidecarOutcome = OtherShape;
        context.Log(LogLevel.Warning, "sidecar_thumbnail_outcome", LeftOutText, OtherShape);
    }
}
