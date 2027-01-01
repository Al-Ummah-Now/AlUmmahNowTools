using System.Collections.Generic;
using System.Globalization;
using System.Text;
using AlUmmahNow.ToolsCore.Import;
using Windows.ApplicationModel.Resources;

namespace AlUmmahNow.VisualImporterUno.Shell;

/// <summary>
/// Interface text and numbers in the chosen language. Strings come from Strings/{en,ar}/Resources.resw. Numbers follow
/// the platform rule (owner, 2026-11-21): Arabic uses Arabic-Indic digits, never grouped, with «٫» as the only mark;
/// English groups thousands. Counts of 1,000 or more are compact (4.8K, «٤٫٨ ألف»), cut to one decimal, never rounded up.
/// </summary>
public static class Loc
{
    public static bool IsArabic => CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "ar";

    /// <summary>The string for a resource key; the key itself when it is missing, so a gap shows up in review.</summary>
    public static string Get(string key)
    {
        try
        {
            string? value;
            lock (Strings)
                value = ResourceLoader.GetForViewIndependentUse().GetString(key);
            return string.IsNullOrEmpty(value) ? key : value;
        }
        catch (Exception)
        {
            return key;
        }
    }

    /// <summary>
    /// Uno's ResourceLoader keeps one set of strings for the whole process, and has no lock. A read in another language
    /// than the last one clears that set and loads the other language, so a read on another thread at that moment found
    /// it empty (its key came back) or in the wrong language. Work keeps the language it was started in, so two threads
    /// can read in two languages. One read at a time keeps each read's language check, load and lookup together.
    /// </summary>
    private static readonly object Strings = new();

    /// <summary>
    /// A resource string with placeholders; whole-number arguments are written as exact numbers. When the first argument is a
    /// whole number and the key has plural forms (Key_One, Key_Other, …), the form for that number is used.
    /// </summary>
    public static string Format(string key, params object?[] args)
    {
        key = PluralKey(key, args);
        var shown = args.Select(a => a switch
        {
            int i => Number(i),
            long l => Number(l),
            double d => Decimal(d),
            _ => a,
        }).ToArray();
        return string.Format(CultureInfo.CurrentUICulture, Get(key), shown);
    }

    /// <summary>A count phrase such as "3 channels" / «٣ قنوات», for use inside another string.</summary>
    public static string Plural(string key, long count) => Format(key, count);

    /// <summary>
    /// The plural category of a whole number. Arabic follows CLDR: 0 zero, 1 one, 2 two, 3–10 few and 11–99 many (by the last
    /// two digits), the rest other («١٠٠ مرئي»). English has one and other. Either language may add a Zero form.
    /// </summary>
    public static string PluralCategory(long n, bool arabic)
    {
        if (!arabic) return n == 1 ? "One" : "Other";
        var lastTwo = Math.Abs(n) % 100;
        return n switch
        {
            0 => "Zero",
            1 => "One",
            2 => "Two",
            _ when lastTwo is >= 3 and <= 10 => "Few",
            _ when lastTwo is >= 11 and <= 99 => "Many",
            _ => "Other",
        };
    }

    private static string PluralKey(string key, object?[] args)
    {
        if (args.Length == 0 || args[0] is not (int or long)) return key;
        var n = System.Convert.ToInt64(args[0]);
        string[] tries = n == 0 ? [key + "_Zero", key + "_" + PluralCategory(n, IsArabic), key + "_Other"] : [key + "_" + PluralCategory(n, IsArabic), key + "_Other"];
        foreach (var candidate in tries)
            if (Get(candidate) != candidate) return candidate;
        return key;
    }

    /// <summary>
    /// Interface text with a raw detail (an error message, a file or channel name) on a line of its own. Uno lays out a line
    /// left to right and only reverses runs of right-to-left text, so Arabic sharing a line with a Latin name comes out in
    /// the wrong order; on separate lines each reads correctly.
    /// </summary>
    public static string WithDetail(string text, string? detail) =>
        string.IsNullOrWhiteSpace(detail) ? text : text + "\n" + detail.Trim();

    /// <summary>A resource string followed by a raw detail on its own line.</summary>
    public static string GetWithDetail(string key, string? detail) => WithDetail(Get(key), detail);

    /// <summary>
    /// The last two words of each sentence and of each line joined by a no-break space, so wrapped text never leaves a
    /// lone word on a line.
    /// </summary>
    public static string KeepLastWords(string text) =>
        string.Join("\n", text.Split('\n').Select(line => LastWords.Replace(line.TrimEnd(), "\u00A0")));

    // A space before the last word of a sentence (one ending in . ! ? ؟ :) or of the line
    private static readonly System.Text.RegularExpressions.Regex LastWords = new(@"(?<=\S) (?=\S+(?:[.!?؟:](?=\s)|$))");

    /// <summary>An exact whole number: "4,887" in English, «٤٨٨٧» in Arabic.</summary>
    public static string Number(long value) =>
        IsArabic ? ToArabicDigits(value.ToString(CultureInfo.InvariantCulture)) : value.ToString("N0", CultureInfo.InvariantCulture);

    /// <summary>A number with up to <paramref name="places"/> decimals: "12.5" in English, «١٢٫٥» in Arabic.</summary>
    public static string Decimal(double value, int places = 1)
    {
        var rounded = Math.Round(value, places);
        // -0.04 rounds to -0: shown as 0
        if (rounded == 0) rounded = 0;
        var text = rounded.ToString("0." + new string('#', places), CultureInfo.InvariantCulture);
        if (!IsArabic) return text;
        return ToArabicDigits(text.Replace('.', '٫'));
    }

    /// <summary>
    /// A count standing alone (a tile, a summary), compact from 1,000 and cut, never rounded up, to one decimal:
    /// "4.8K" / «٤٫٨ ألف», "1.2M" / «١٫٢ م». Arabic thousands and billions agree with the number shown (owner decision
    /// O38, wiki guides/numbers-and-dates.md, as <c>formatCompact</c> on the web): «ألف», «ألفان», «٣ آلاف» to «١٠ آلاف»,
    /// a whole number ending in 11–99 takes the accusative («١٢ ألفًا», «١٢٠ ألفًا»), and «١٠٠ ألف», «١٫٢ ألف» stay
    /// singular; likewise «مليار», «ملياران», «٣ مليارات», «١٢ مليارًا». Millions are always «{n} م». Negatives keep their sign
    /// and always show their number. The number and its word never break apart.
    /// </summary>
    public static string Count(long value)
    {
        if (Math.Abs(value) < 1000) return Number(value);
        var abs = Math.Abs((double)value);
        var (size, english, scale) = abs switch
        {
            >= 1_000_000_000 => (1_000_000_000d, "B", ArabicBillions),
            >= 1_000_000 => (1_000_000d, "M", ArabicMillions),
            _ => (1000d, "K", ArabicThousands),
        };
        // Cut, not rounded; the small step keeps 1.2 from reading as 1.1999…
        var shown = Math.Floor(abs / size * 10 + 1e-9) / 10;
        var number = Decimal(value < 0 ? -shown : shown);
        if (!IsArabic) return number + english;
        var whole = shown == Math.Floor(shown);
        if (scale.Abbreviated) return number + "\u00A0" + scale.One;
        // One and two are the word alone, with no number
        if (value > 0 && whole && shown == 1) return scale.One;
        if (value > 0 && whole && shown == 2) return scale.Dual;
        var lastTwo = shown % 100;
        var word = whole && shown is >= 3d and <= 10d ? scale.Few
            : whole && lastTwo is >= 11d and <= 99d ? scale.Accusative
            : scale.One;
        return number + "\u00A0" + word;
    }

    private sealed record ArabicScale(string One, string Dual, string Few, string Accusative, bool Abbreviated = false);

    private static readonly ArabicScale ArabicThousands = new("ألف", "ألفان", "آلاف", "ألفًا");
    private static readonly ArabicScale ArabicMillions = new("م", "م", "م", "م", Abbreviated: true);
    private static readonly ArabicScale ArabicBillions = new("مليار", "ملياران", "مليارات", "مليارًا");

    /// <summary>
    /// US dollars: "$1,204.50" / «١٢٠٤٫٥٠ دولار». Whole ones, for forecasts and budgets, are rounded and take their plural in
    /// Arabic («٥٠٠ دولار», «١٢ دولارًا»).
    /// </summary>
    public static string Dollars(double value, bool cents)
    {
        var (before, number, part, after) = DollarParts(value, cents);
        return before + number + part + after;
    }

    /// <summary>The same in parts, for a figure whose unit and cents are drawn smaller: what is before the number, its whole part, its cents, and what is after it.</summary>
    public static (string Before, string Number, string Cents, string After) DollarParts(double value, bool cents)
    {
        var rounded = Math.Round(Math.Abs(value), cents ? 2 : 0, MidpointRounding.AwayFromZero);
        var whole = (long)Math.Floor(rounded);
        var part = cents ? ((int)Math.Round((rounded - whole) * 100)).ToString("00", CultureInfo.InvariantCulture) : "";
        var sign = value < 0 && rounded > 0 ? "-" : "";
        if (!IsArabic) return (sign + "$", Number(whole), cents ? "." + part : "", "");
        var unit = cents ? "دولار" : PluralCategory(whole, arabic: true) switch { "Few" => "دولارات", "Many" => "دولارًا", _ => "دولار" };
        return (sign, Number(whole), cents ? "٫" + ToArabicDigits(part) : "", "\u00A0" + unit);
    }

    /// <summary>A percentage of 0 to 100: "42%" / «٤٢٪».</summary>
    public static string Percent(double value) => IsArabic ? Decimal(value, 0) + "٪" : Decimal(value, 0) + "%";

    /// <summary>Languages in a list: "Arabic, English" / «العربية والإنجليزية» (Arabic joins with «و», so «،» is left to separate groups).</summary>
    public static string Languages(IEnumerable<string> names) => string.Join(IsArabic ? " و" : ", ", names);

    /// <summary>Groups on one line: "captions: Arabic, English · chapters" / «ترجمات: العربية والإنجليزية؛ فصول».</summary>
    /// <summary>A short list ("5 sources · 2 need attention" / «٥ مصادر، بحاجة إلى نظر: ٢»): the Arabic comma, not «؛».</summary>
    public static string Commas(IEnumerable<string> parts) => string.Join(IsArabic ? "، " : "\u00A0· ", parts);

    public static string Groups(IEnumerable<string> groups) => string.Join(IsArabic ? "؛ " : "\u00A0· ", groups);

    /// <summary>A time of day in the device's zone: "2:05 PM" / «٢:٠٥ م».</summary>
    public static string Time(DateTime local)
    {
        var text = local.ToString("t", CultureInfo.CurrentUICulture).Replace('\u202F', '\u00A0');
        return IsArabic ? ToArabicDigits(text) : text;
    }

    /// <summary>
    /// The device's zone at that moment as the admin pages name it (Intl's short zone name, as on admin
    /// Costs): "EST" / "EDT" and the other US zones' names in English, else "GMT+3" / "GMT-3:30"; Arabic
    /// always «غرينتش-٥» (Arabic digits, a hyphen), all Arabic so the line keeps its order. UTC is in the
    /// tooltip (<see cref="UtcText"/>).
    /// </summary>
    public static string ZoneLabel(DateTime local) => ZoneLabel(local, TimeZoneInfo.Local, IsArabic);

    /// <summary>The label for a given zone (tests pin the zone and the language).</summary>
    public static string ZoneLabel(DateTime local, TimeZoneInfo zone, bool arabic)
    {
        var offset = zone.GetUtcOffset(local);
        if (!arabic && UsZoneName(zone, local) is { } us) return us;
        if (IsUtc(zone)) return arabic ? "غرينتش" : "UTC";
        var name = arabic ? "غرينتش" : "GMT";
        if (offset == TimeSpan.Zero) return name;
        var number = OffsetNumber(offset);
        return name + (offset < TimeSpan.Zero ? "-" : "+") + (arabic ? ToArabicDigits(number) : number);
    }

    private static string OffsetNumber(TimeSpan offset)
    {
        var hours = Math.Abs(offset.Hours).ToString(CultureInfo.InvariantCulture);
        return offset.Minutes == 0 ? hours : hours + ":" + Math.Abs(offset.Minutes).ToString("00", CultureInfo.InvariantCulture);
    }

    // The zones Intl names in English (en-US short names); every other zone shows its offset
    private static readonly Dictionary<string, (string Standard, string Daylight)> UsZones = new(StringComparer.Ordinal)
    {
        ["America/New_York"] = ("EST", "EDT"), ["America/Detroit"] = ("EST", "EDT"), ["America/Toronto"] = ("EST", "EDT"),
        ["America/Indiana/Indianapolis"] = ("EST", "EDT"), ["America/Kentucky/Louisville"] = ("EST", "EDT"),
        ["America/Chicago"] = ("CST", "CDT"), ["America/Winnipeg"] = ("CST", "CDT"),
        ["America/Denver"] = ("MST", "MDT"), ["America/Edmonton"] = ("MST", "MDT"), ["America/Boise"] = ("MST", "MDT"),
        ["America/Phoenix"] = ("MST", "MST"),
        ["America/Los_Angeles"] = ("PST", "PDT"), ["America/Vancouver"] = ("PST", "PDT"),
        ["America/Anchorage"] = ("AKST", "AKDT"),
        ["Pacific/Honolulu"] = ("HST", "HST"),
    };

    private static string IanaId(TimeZoneInfo zone) =>
        zone.HasIanaId ? zone.Id : TimeZoneInfo.TryConvertWindowsIdToIanaId(zone.Id, out var iana) ? iana : zone.Id;

    private static bool IsUtc(TimeZoneInfo zone) => IanaId(zone) is "UTC" or "Etc/UTC" or "Etc/UCT" or "Etc/Universal" or "Etc/Zulu";

    private static string? UsZoneName(TimeZoneInfo zone, DateTime local) =>
        UsZones.TryGetValue(IanaId(zone), out var names) ? (zone.IsDaylightSavingTime(local) ? names.Daylight : names.Standard) : null;

    /// <summary>A time of day with the device's zone: "2:05 PM EST" / «٢:٠٥ م غرينتش-٥».</summary>
    public static string TimeWithZone(DateTime local) => Time(local) + " " + ZoneLabel(local);

    public static bool LogSpansDays(IReadOnlyList<LogLine> lines) =>
        lines.Count > 1 && lines.Any(line => line.At.LocalDateTime.Date != lines[0].At.LocalDateTime.Date);

    public static string LogTime(DateTimeOffset at, bool showDate)
    {
        var local = at.LocalDateTime;
        var time = Time(local) + " " + ZoneLabel(local, TimeZoneInfo.Local, IsArabic);
        if (!showDate) return time;
        return Format("When_Date", LogDate(local), time);
    }

    private static string LogDate(DateTime local)
    {
        var date = local.ToString("d MMM yyyy", CultureInfo.CurrentUICulture);
        return IsArabic ? ToArabicDigits(date) : date;
    }

    public static (string Date, string Clock, string Minute, string Period, string Zone, string Offset) LogTimeParts(DateTimeOffset at, bool showDate)
    {
        var local = at.LocalDateTime;
        var (date, time, period, zone, offset) = TimePartsWithZone(local, showDate ? LogDate(local) : "");
        if (!IsArabic) return (date, time, "", period, zone, offset);

        // Uno can swap both sides of the Arabic clock's colon inside a popup. Display them in separate runs.
        var hour = ArabicNumericRun(local.ToString("%h", CultureInfo.InvariantCulture));
        var minute = ArabicNumericRun(local.ToString("mm", CultureInfo.InvariantCulture));
        return (date, hour, minute, period, zone, offset);
    }

    /// <summary>The same moment in UTC, with its date, for a time's tooltip: "Nov 22, 2026, 7:05 PM UTC" / «٢٢ نوفمبر ٢٠٢٦، ٧:٠٥ م غرينتش».</summary>
    public static string UtcText(DateTimeOffset at)
    {
        var utc = at.UtcDateTime;
        var text = Format("When_Date", utc.ToString("d MMM yyyy", CultureInfo.CurrentUICulture), utc.ToString("t", CultureInfo.CurrentUICulture)) + " " + (IsArabic ? "غرينتش" : "UTC");
        return IsArabic ? ToArabicDigits(text) : text;
    }

    /// <summary>A date and time in the device's zone, digits per language.</summary>
    public static string When(DateTime local) => When(local, Time(local));

    public static (string Date, string Time, string Period, string Zone, string Offset) WhenPartsWithZone(DateTime local) =>
        TimePartsWithZone(local, When(local, "").TrimEnd());

    private static (string Date, string Time, string Period, string Zone, string Offset) TimePartsWithZone(DateTime local, string date)
    {
        if (!IsArabic) return (date, Time(local), "", ZoneLabel(local), "");

        var clock = local.ToString("h:mm", CultureInfo.InvariantCulture);
        var period = local.ToString("tt", CultureInfo.CurrentUICulture);
        var offset = TimeZoneInfo.Local.GetUtcOffset(local);
        // In the RTL row the signed offset follows the zone name. Put the sign nearest the name.
        var zoneOffset = offset == TimeSpan.Zero ? "" : ArabicNumericRun(OffsetNumber(offset) + (offset < TimeSpan.Zero ? "−" : "+"));
        return (date, ArabicNumericRun(clock), period, ZoneLabel(local, TimeZoneInfo.Utc, arabic: true), zoneOffset);
    }

    // In logical order: Uno 6.5's Skia text (HarfBuzz runs) draws Arabic-Indic digits left to right as they are stored.
    private static string ArabicNumericRun(string text) => "\u202D" + Convert(text) + "\u202C";

    public static string ExactVersion(string? version) =>
        string.IsNullOrEmpty(version) || version.StartsWith('v') ? version ?? string.Empty : "v" + version;

    private static string When(DateTime local, string time)
    {
        var today = DateTime.Today;
        var date = local.ToString(local.Year == today.Year ? "d MMM" : "d MMM yyyy", CultureInfo.CurrentUICulture);
        return local.Date == today ? Format("When_Today", time)
            : local.Date == today.AddDays(-1) ? Format("When_Yesterday", time)
            : local.Date == today.AddDays(1) ? Format("When_Tomorrow", time)
            : Format("When_Date", IsArabic ? ToArabicDigits(date) : date, time);
    }

    /// <summary>A file size: "1.4 GB" / «١٫٤ غيغابايت».</summary>
    public static string Bytes(long bytes)
    {
        string[] en = { "B", "KB", "MB", "GB", "TB" };
        string[] ar = { "بايت", "كيلوبايت", "ميغابايت", "غيغابايت", "تيرابايت" };
        double size = bytes;
        var unit = 0;
        while (size >= 1024 && unit < en.Length - 1)
        {
            size /= 1024;
            unit++;
        }
        return Decimal(size) + " " + (IsArabic ? ar[unit] : en[unit]);
    }

    /// <summary>A binary file size for limit-sensitive logs: "5.7 MiB" / «٥٫٧ ميغابايت».</summary>
    public static string BinaryBytes(long bytes)
    {
        string[] en = { "B", "KiB", "MiB", "GiB", "TiB" };
        string[] ar = { "بايت", "كيلوبايت", "ميغابايت", "غيغابايت", "تيرابايت" };
        double size = bytes;
        var unit = 0;
        while (size >= 1024 && unit < en.Length - 1)
        {
            size /= 1024;
            unit++;
        }
        return Decimal(size) + " " + (IsArabic ? ar[unit] : en[unit]);
    }

    /// <summary>A duration such as "1h 5m" / «١ س ٥ د».</summary>
    public static string Duration(TimeSpan span)
    {
        if (span.TotalHours >= 1) return Format("Duration_HoursMinutes", (int)span.TotalHours, span.Minutes);
        if (span.TotalMinutes >= 1) return Format("Duration_MinutesSeconds", span.Minutes, span.Seconds);
        return Format("Duration_Seconds", Math.Max(0, span.Seconds));
    }

    private static readonly System.Text.RegularExpressions.Regex NeutralBreak = new(@"(\s*(?:[:;!?…()\[\]–—|/]|[.\-](?!(?<=[@#][\w.\-]*)\w))+\s*)");

    /// <summary>
    /// An Arabic line (a title) shown in the English interface. Uno's Skia text lays the line out in the window's direction,
    /// whatever the element's own FlowDirection, and breaks an Arabic line into pieces at punctuation such as ": ", so in an
    /// English window «فقه الصيام: النية» shows with its halves swapped. The pieces are stored in reverse order so they land
    /// the right way round. Arabic windows and Windows draw text natively and need nothing.
    /// </summary>
    public static string RightToLeftLine(string text) => IsArabic ? text : Reordered(text);

    /// <summary>
    /// A line of a dialog or a list that opens over the page. Uno 6.3 drew popups outside the window's right-to-left
    /// layout, so an Arabic line in a dialog broke into swapped pieces even in the Arabic interface and was stored in
    /// reverse order. Uno 6.5 lays a popup's text out in the popup's own direction, which is the interface's, so a
    /// reversed line showed its full stop at the start («.لن تُرفع»). Now a popup line is put in order only where a page
    /// line is: an Arabic line in the English interface (<see cref="RightToLeftLine"/>).
    /// </summary>
    public static string PopupLine(string text) => RightToLeftLine(text);

    private static string Reordered(string text)
    {
#if HAS_UNO
        if (text.FirstOrDefault(char.IsLetter) is >= '\u0600' and <= '\u06FF')
        {
            // The punctuation between pieces is mirrored too, so ": " sits after the first half as it does natively
            var pieces = NeutralBreak.Split(text).Where(p => p.Length > 0).Reverse()
                .Select(p => NeutralBreak.IsMatch(p) && p.Trim().Length > 0 && NeutralBreak.Match(p).Length == p.Length ? new string(p.Reverse().ToArray()) : p);
            return string.Concat(pieces);
        }
#endif
        return text;
    }

    /// <summary>Western digits to Arabic-Indic; digits already Arabic-Indic are left as they are.</summary>
    /// <remarks>
    /// Numbers are stored in logical order on every platform. Uno 6.3's Skia text flipped Arabic-Indic digit runs, so they
    /// used to be stored back to front; from Uno 6.5 (HarfBuzz runs) the digits are drawn as stored, and the old flip showed
    /// 1.2 GB as «٢٫١» and 2:20 PM as «٠٢:٢ م» (#149).
    /// </remarks>
    public static string ToArabicDigits(string text) => Convert(text);

    private static string Convert(string text)
    {
        var builder = new StringBuilder(text.Length);
        foreach (var c in text) builder.Append(c is >= '0' and <= '9' ? (char)('٠' + (c - '0')) : c);
        return builder.ToString();
    }
}
