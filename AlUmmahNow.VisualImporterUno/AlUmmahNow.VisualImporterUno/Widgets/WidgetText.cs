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
/// joins the Arabic letters, <see cref="BidiRuns"/> orders the line. A character it does not have (a video's title can be in any
/// language) comes from a font of the system. Used from the widgets' own thread and from the app's.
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
    internal sealed class Line(IReadOnlyList<(SKTypeface Typeface, List<ushort> Glyphs, List<SKPoint> At)> parts, float width, float size)
    {
        public float Width => width;

        public void Draw(SKCanvas canvas, float left, float baseline, SKPaint paint)
        {
            using var builder = new SKTextBlobBuilder();
            foreach (var (typeface, glyphs, at) in parts)
            {
                if (glyphs.Count == 0) continue;
                // Greyscale edges: the coloured ones of ClearType need an opaque background, which these windows do not have
                using var font = new SKFont(typeface, size) { Edging = SKFontEdging.Antialias, Subpixel = true, Hinting = SKFontHinting.None };
                builder.AddPositionedRun(glyphs.ToArray(), font, at.ToArray());
            }
            using var blob = builder.Build();
            if (blob is not null) canvas.DrawText(blob, left, baseline, paint);
        }
    }

    private static readonly object Gate = new();
    private static readonly Dictionary<TextWeight, Face> Faces = [];

    /// <summary>System fonts by name, for the characters ours does not have</summary>
    private static readonly Dictionary<string, Face?> Others = [];

    public static Line Shape(string text, float size, TextWeight weight, bool rightToLeft)
    {
        lock (Gate)
        {
            var own = FaceOf(weight);
            var parts = new List<(SKTypeface, List<ushort>, List<SKPoint>)>();
            var x = 0f;
            foreach (var run in BidiRuns.Order(text, rightToLeft))
                foreach (var (start, length, face) in ByFont(text, run, own))
                {
                    var scale = size / face.UnitsPerEm;
                    using var buffer = new HarfBuzzSharp.Buffer();
                    buffer.AddUtf16(text, start, length);
                    buffer.GuessSegmentProperties();
                    buffer.Direction = run.RightToLeft ? Direction.RightToLeft : Direction.LeftToRight;
                    face.Font.Shape(buffer);
                    var infos = buffer.GlyphInfos;
                    var positions = buffer.GlyphPositions;
                    if (parts.Count == 0 || parts[^1].Item1 != face.Typeface) parts.Add((face.Typeface, new List<ushort>(infos.Length), new List<SKPoint>(infos.Length)));
                    var (_, glyphs, at) = parts[^1];
                    for (var i = 0; i < infos.Length; i++)
                    {
                        glyphs.Add((ushort)infos[i].Codepoint);
                        at.Add(new SKPoint(x + positions[i].XOffset * scale, -positions[i].YOffset * scale));
                        x += positions[i].XAdvance * scale;
                    }
                }
            return new Line(parts, x, size);
        }
    }

    /// <summary>A run cut where another font has to take over, in the order it is drawn from left to right.</summary>
    private static List<(int Start, int Length, Face Face)> ByFont(string text, TextRun run, Face own)
    {
        var parts = new List<(int Start, int Length, Face Face)>();
        for (var i = run.Start; i < run.Start + run.Length;)
        {
            var pair = char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]);
            var letter = pair ? char.ConvertToUtf32(text[i], text[i + 1]) : text[i];
            var length = pair ? 2 : 1;
            // A mark, a joiner or a space stays with the letter before it
            var stays = parts.Count > 0 && (char.IsWhiteSpace(text[i]) || System.Globalization.CharUnicodeInfo.GetUnicodeCategory(letter) is System.Globalization.UnicodeCategory.NonSpacingMark or System.Globalization.UnicodeCategory.Format or System.Globalization.UnicodeCategory.ModifierSymbol);
            var face = stays ? parts[^1].Face : own.Typeface.ContainsGlyph(letter) || char.IsSurrogate(text[i]) && !pair ? own : Other(letter) ?? own;
            if (parts.Count > 0 && parts[^1].Face == face) parts[^1] = parts[^1] with { Length = parts[^1].Length + length };
            else parts.Add((i, length, face));
            i += length;
        }
        if (run.RightToLeft) parts.Reverse();
        return parts;
    }

    private static Face? Other(int letter)
    {
        using var found = SKFontManager.Default.MatchCharacter(letter);
        if (found is null) return null;
        var name = found.FamilyName;
        if (Others.TryGetValue(name, out var known)) return known;
        var typeface = SKFontManager.Default.MatchFamily(name) ?? SKTypeface.FromFamilyName(name);
        if (typeface?.OpenStream(out var index) is not { } stream || !typeface.ContainsGlyph(letter)) return Others[name] = null;
        using (stream)
        {
            var bytes = new byte[stream.Length];
            if (stream.Read(bytes, bytes.Length) != bytes.Length) return Others[name] = null;
            using var memory = new MemoryStream(bytes);
            using var blob = Blob.FromStream(memory);
            return Others[name] = Load(typeface, blob, index);
        }
    }

    public static float Width(string text, float size, TextWeight weight) => Shape(text, size, weight, false).Width;

    /// <summary>The text, or as much of it as there is room for and an ellipsis.</summary>
    public static string Fit(string text, float size, TextWeight weight, float room)
    {
        if (Width(text, size, weight) <= room) return text;
        var (fits, over) = (0, text.Length);
        while (over - fits > 1)
        {
            var middle = (fits + over) / 2;
            if (Width(text[..middle].TrimEnd() + "…", size, weight) <= room) fits = middle;
            else over = middle;
        }
        // Not in the middle of a character of two halves
        if (fits > 0 && char.IsHighSurrogate(text[fits - 1])) fits--;
        return text[..fits].TrimEnd() + "…";
    }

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

    private static Face FaceOf(TextWeight weight)
    {
        if (Faces.TryGetValue(weight, out var known)) return known;
        var path = Path.Combine(AppContext.BaseDirectory, "Assets", "Fonts", $"IBMPlexSansArabic-{weight}.ttf");
        var typeface = SKTypeface.FromFile(path) ?? throw new FileNotFoundException("The widgets' font is missing", path);
        using var blob = Blob.FromFile(path);
        return Faces[weight] = Load(typeface, blob, 0);
    }

    private static Face Load(SKTypeface typeface, Blob blob, int index)
    {
        blob.MakeImmutable();
        var font = new Font(new HarfBuzzSharp.Face(blob, index));
        font.SetScale(typeface.UnitsPerEm, typeface.UnitsPerEm);
        font.SetFunctionsOpenType();
        return new Face { Typeface = typeface, Font = font, UnitsPerEm = typeface.UnitsPerEm };
    }
}
