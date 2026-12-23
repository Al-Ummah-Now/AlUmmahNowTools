using HarfBuzzSharp;
using SkiaSharp;

namespace AlUmmahNow.VisualImporterUno.Widgets;

internal enum TextWeight
{
    Regular,
    Medium,
    SemiBold,
}

/// <summary>
/// Shapes and draws one line of text in the app's font, IBM Plex Sans Arabic, which carries Latin and Arabic alike: HarfBuzz
/// joins the Arabic letters, <see cref="BidiRuns"/> orders the line. Used from the widgets' own thread and from the app's.
/// </summary>
internal static class WidgetText
{
    private sealed class Face
    {
        public required SKTypeface Typeface;
        public required Font Font;
        public required int UnitsPerEm;
    }

    /// <summary>One shaped line, ready to draw at any place.</summary>
    internal sealed class Line(List<(ushort Glyph, SKPoint At)> glyphs, float width, float size, TextWeight weight)
    {
        public float Width => width;

        public void Draw(SKCanvas canvas, float left, float baseline, SKPaint paint)
        {
            if (glyphs.Count == 0) return;
            using var font = SkFont(weight, size);
            using var builder = new SKTextBlobBuilder();
            builder.AddPositionedRun(glyphs.Select(g => g.Glyph).ToArray(), font, glyphs.Select(g => g.At).ToArray());
            using var blob = builder.Build();
            if (blob is not null) canvas.DrawText(blob, left, baseline, paint);
        }
    }

    private static readonly object Gate = new();
    private static readonly Dictionary<TextWeight, Face> Faces = [];

    public static Line Shape(string text, float size, TextWeight weight, bool rightToLeft)
    {
        lock (Gate)
        {
            var face = FaceOf(weight);
            var scale = size / face.UnitsPerEm;
            var glyphs = new List<(ushort, SKPoint)>(text.Length);
            var x = 0f;
            foreach (var run in BidiRuns.Order(text, rightToLeft))
            {
                using var buffer = new HarfBuzzSharp.Buffer();
                buffer.AddUtf16(text, run.Start, run.Length);
                buffer.GuessSegmentProperties();
                buffer.Direction = run.RightToLeft ? Direction.RightToLeft : Direction.LeftToRight;
                face.Font.Shape(buffer);
                var infos = buffer.GlyphInfos;
                var positions = buffer.GlyphPositions;
                for (var i = 0; i < infos.Length; i++)
                {
                    glyphs.Add(((ushort)infos[i].Codepoint, new SKPoint(x + positions[i].XOffset * scale, -positions[i].YOffset * scale)));
                    x += positions[i].XAdvance * scale;
                }
            }
            return new Line(glyphs, x, size, weight);
        }
    }

    public static float Width(string text, float size, TextWeight weight) => Shape(text, size, weight, false).Width;

    /// <summary>The text on as few lines as it needs, up to <paramref name="most"/>, of about the same length: no word is left alone on the last.</summary>
    public static List<string> Wrap(string text, float size, TextWeight weight, float width, int most)
    {
        var lines = Fill(text, size, weight, width, most);
        for (var narrower = width - 6; lines.Count > 1 && narrower > width / 2; narrower -= 6)
        {
            var tried = Fill(text, size, weight, narrower, most);
            if (tried.Count > lines.Count || tried.Any(l => Width(l, size, weight) > narrower)) break;
            lines = tried;
        }
        return lines;
    }

    private static List<string> Fill(string text, float size, TextWeight weight, float width, int most)
    {
        var lines = new List<string>();
        var line = "";
        foreach (var word in text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var longer = line.Length == 0 ? word : line + " " + word;
            if (line.Length == 0 || lines.Count == most - 1 || Width(longer, size, weight) <= width) line = longer;
            else
            {
                lines.Add(line);
                line = word;
            }
        }
        if (line.Length > 0) lines.Add(line);
        return lines;
    }

    /// <summary>Greyscale edges: the coloured ones of ClearType need an opaque background, which these windows do not have.</summary>
    private static SKFont SkFont(TextWeight weight, float size)
    {
        lock (Gate)
            return new SKFont(FaceOf(weight).Typeface, size) { Edging = SKFontEdging.Antialias, Subpixel = true, Hinting = SKFontHinting.None };
    }

    private static Face FaceOf(TextWeight weight)
    {
        if (Faces.TryGetValue(weight, out var known)) return known;
        var path = Path.Combine(AppContext.BaseDirectory, "Assets", "Fonts", $"IBMPlexSansArabic-{weight}.ttf");
        var typeface = SKTypeface.FromFile(path) ?? throw new FileNotFoundException("The widgets' font is missing", path);
        using var blob = Blob.FromFile(path);
        blob.MakeImmutable();
        var face = new HarfBuzzSharp.Face(blob, 0);
        var font = new Font(face);
        font.SetScale(typeface.UnitsPerEm, typeface.UnitsPerEm);
        font.SetFunctionsOpenType();
        return Faces[weight] = new Face { Typeface = typeface, Font = font, UnitsPerEm = typeface.UnitsPerEm };
    }
}
