using System.Globalization;
using AlUmmahNow.VisualImporterUno.Shell;
using FluentAssertions;
using Xunit;

namespace AlUmmahNow.VisualImporterUno.Tests;

[CollectionDefinition("CultureSensitive", DisableParallelization = true)]
public sealed class CultureSensitiveCollection { }

[Collection("CultureSensitive")]
public sealed class LocTests
{
    private static void WithCulture(string cultureName, Action test)
    {
        var original = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = new CultureInfo(cultureName);
            test();
        }
        finally
        {
            CultureInfo.CurrentUICulture = original;
        }
    }

    [Theory]
    [InlineData(0, false, "Other")]
    [InlineData(1, false, "One")]
    [InlineData(2, false, "Other")]
    [InlineData(15, false, "Other")]
    [InlineData(0, true, "Zero")]
    [InlineData(1, true, "One")]
    [InlineData(2, true, "Two")]
    [InlineData(3, true, "Few")]
    [InlineData(10, true, "Few")]
    [InlineData(11, true, "Many")]
    [InlineData(99, true, "Many")]
    [InlineData(100, true, "Other")]
    [InlineData(103, true, "Few")]
    [InlineData(111, true, "Many")]
    public void PluralCategory_FollowsEnglishAndArabicCldrRules(long count, bool arabic, string expected)
    {
        Loc.PluralCategory(count, arabic).Should().Be(expected);
    }

    [Fact]
    public void NumberAndDecimal_FormatEnglishWithGrouping_AndArabicWithIndicDigits()
    {
        WithCulture("en-US", () =>
        {
            Loc.IsArabic.Should().BeFalse();
            Loc.Number(4887).Should().Be("4,887");
            Loc.Decimal(12.5).Should().Be("12.5");
            Loc.Percent(42).Should().Be("42%");
            Loc.Bytes(1536).Should().Be("1.5 KB");
        });

        WithCulture("ar", () =>
        {
            Loc.IsArabic.Should().BeTrue();
            // Arabic numbers are never thousands-grouped and use Arabic-Indic digits + U+066B decimal separator
            Loc.Number(4887).Should().Be("٤٨٨٧");
            Loc.Decimal(12.5).Should().Be("١٢٫٥");
            Loc.Percent(42).Should().Be("٤٢٪");
            Loc.Bytes(1536).Should().Be("١٫٥ كيلوبايت");
        });
    }

    /// <summary>
    /// Arabic numbers are stored in logical order, the order Uno 6.5 draws them in. They used to be stored back to front
    /// for Uno 6.3, which since 6.5 showed 1.2 GB as «٢٫١» and 2:20 PM as «٠٢:٢ م» (#149).
    /// </summary>
    [Fact]
    public void ArabicNumbers_AreInLogicalOrder()
    {
        WithCulture("ar", () =>
        {
            Loc.Number(4887).Should().Be("٤٨٨٧");
            Loc.Number(720).Should().Be("٧٢٠");
            Loc.Decimal(12.5).Should().Be("١٢٫٥");
            Loc.Bytes(1_288_490_189).Should().Be("١٫٢ غيغابايت");
            Loc.Bytes(966_367_641).Should().Be("٩٢١٫٦ ميغابايت");
            Loc.Bytes(4_831_838_208).Should().Be("٤٫٥ غيغابايت");
            Loc.Percent(38).Should().Be("٣٨٪");
            Loc.Count(4899).Should().Be("٤٫٨\u00A0ألف");
            Loc.ToArabicDigits("2026-11-27 14:05").Should().Be("٢٠٢٦-١١-٢٧ ١٤:٠٥");
            Loc.ZoneLabel(new DateTime(2026, 12, 9, 14, 20, 0), TimeZoneInfo.CreateCustomTimeZone("t", TimeSpan.FromHours(-10), "t", "t"), arabic: true)
                .Should().Be("غرينتش-١٠");
            Loc.ZoneLabel(new DateTime(2026, 12, 9, 14, 20, 0), TimeZoneInfo.CreateCustomTimeZone("t", TimeSpan.FromHours(3), "t", "t"), arabic: true)
                .Should().Be("غرينتش+٣");
            Loc.ZoneLabel(new DateTime(2026, 12, 9, 14, 20, 0), TimeZoneInfo.CreateCustomTimeZone("t", new TimeSpan(-3, -30, 0), "t", "t"), arabic: true)
                .Should().Be("غرينتش-٣:٣٠");
        });
    }

    /// <summary>The time shown on a row, exactly: the clock and the offset in logical order, each kept whole.</summary>
    [Fact]
    public void ArabicTimeParts_AreExact()
    {
        WithCulture("ar", () =>
        {
            var at = new DateTime(2020, 12, 9, 14, 20, 0, DateTimeKind.Local);
            var (date, time, period, zone, offset) = Loc.WhenPartsWithZone(at);
            time.Should().Be("\u202D٢:٢٠\u202C");
            period.Should().Be("م");
            zone.Should().Be("غرينتش");
            date.Should().Contain("٢٠٢٠").And.Contain("٩");
            var utcOffset = TimeZoneInfo.Local.GetUtcOffset(at);
            var expected = utcOffset == TimeSpan.Zero ? ""
                : "\u202D" + Loc.ToArabicDigits(Math.Abs(utcOffset.Hours) + (utcOffset.Minutes == 0 ? "" : ":" + Math.Abs(utcOffset.Minutes).ToString("00"))) + (utcOffset < TimeSpan.Zero ? "−" : "+") + "\u202C";
            offset.Should().Be(expected);
        });
    }

    [Fact]
    public void Durations()
    {
        WithCulture("ar", () =>
        {
            Loc.Duration(new TimeSpan(1, 5, 0)).Should().Be("١ س ٥ د");
            Loc.Duration(new TimeSpan(0, 12, 30)).Should().Be("١٢ د ٣٠ ث");
            Loc.Duration(TimeSpan.FromSeconds(40)).Should().Be("٤٠ ث");
            Loc.Duration(TimeSpan.FromSeconds(-3)).Should().Be("٠ ث");
        });
        WithCulture("en-US", () => Loc.Duration(new TimeSpan(26, 5, 0)).Should().Be(Loc.Format("Duration_HoursMinutes", 26, 5)));
    }

    [Fact]
    public void Negatives_KeepTheirSign()
    {
        WithCulture("ar", () =>
        {
            Loc.Number(-4887).Should().Be("-٤٨٨٧");
            Loc.Decimal(-12.5).Should().Be("-١٢٫٥");
            Loc.Decimal(-0.04).Should().Be("٠");
            Loc.Count(-4899).Should().Be("-٤٫٨\u00A0ألف");
            Loc.Count(-1000).Should().Be("-١\u00A0ألف");
            Loc.Count(-2000).Should().Be("-٢\u00A0ألف");
            Loc.Count(-12_000).Should().Be("-١٢\u00A0ألفًا");
        });
        WithCulture("en-US", () =>
        {
            Loc.Number(-4887).Should().Be("-4,887");
            Loc.Decimal(-0.04).Should().Be("0");
            Loc.Count(-4899).Should().Be("-4.8K");
        });
    }

    /// <summary>Arabic compact counts agree with the number shown (O38, as formatCompact on the web).</summary>
    [Theory]
    [InlineData(999L, "٩٩٩")]
    [InlineData(1000L, "ألف")]
    [InlineData(1099L, "ألف")]
    [InlineData(1200L, "١٫٢\u00A0ألف")]
    [InlineData(2000L, "ألفان")]
    [InlineData(2500L, "٢٫٥\u00A0ألف")]
    [InlineData(3000L, "٣\u00A0آلاف")]
    [InlineData(10_000L, "١٠\u00A0آلاف")]
    [InlineData(11_000L, "١١\u00A0ألفًا")]
    [InlineData(12_000L, "١٢\u00A0ألفًا")]
    [InlineData(11_500L, "١١٫٥\u00A0ألف")]
    [InlineData(100_000L, "١٠٠\u00A0ألف")]
    [InlineData(120_000L, "١٢٠\u00A0ألفًا")]
    [InlineData(999_999L, "٩٩٩٫٩\u00A0ألف")]
    [InlineData(1_000_000L, "١\u00A0م")]
    [InlineData(2_000_000L, "٢\u00A0م")]
    [InlineData(15_000_000L, "١٥\u00A0م")]
    [InlineData(1_000_000_000L, "مليار")]
    [InlineData(1_200_000_000L, "١٫٢\u00A0مليار")]
    [InlineData(2_000_000_000L, "ملياران")]
    [InlineData(3_000_000_000L, "٣\u00A0مليارات")]
    [InlineData(12_000_000_000L, "١٢\u00A0مليارًا")]
    public void ArabicCounts_AgreeWithTheNumber(long value, string expected)
    {
        WithCulture("ar", () => Loc.Count(value).Should().Be(expected));
    }

    [Theory]
    [InlineData(null, "")]
    [InlineData("", "")]
    [InlineData("1.2.3", "v1.2.3")]
    [InlineData("v2026.11.30.7", "v2026.11.30.7")]
    public void ExactVersion_StartsWithV(string? version, string expected)
    {
        Loc.ExactVersion(version).Should().Be(expected);
    }

    [Theory]
    [InlineData("a\r\nb", new[] { "a", "b" })]
    [InlineData("a\rb", new[] { "a", "b" })]
    [InlineData("a\n", new[] { "a" })]
    [InlineData("a\r\n", new[] { "a" })]
    [InlineData("a\n\nb", new[] { "a", "", "b" })]
    [InlineData("", new string[0])]
    [InlineData("\n", new string[0])]
    public void Lines_SplitAtEveryKindOfBreak(string text, string[] expected)
    {
        AlUmmahNow.VisualImporterUno.ViewModels.ShownLine.Of(text).Select(l => l.Text).Should().Equal(expected);
    }

    /// <summary>A review row's note is split into lines for LinesText: the Arabic sentence, then the file name (#148).</summary>
    [Fact]
    public void ReviewNotes_AreShownALineAtATime()
    {
        WithCulture("ar", () =>
        {
            var video = new AlUmmahNow.ToolsCore.Import.ScannedVideo("/media/talk.mp4", 1, 0, "video/mp4", [], null, null, null,
                new AlUmmahNow.ToolsCore.Import.ImportMetadata { FallbackTitle = "talk" },
                [new AlUmmahNow.ToolsCore.Import.ScanNote(AlUmmahNow.ToolsCore.Import.ScanNoteCode.CaptionLanguageUnknown, "talk.srt")]);
            // What LinesText shows: a TextBlock per line
            var lines = AlUmmahNow.VisualImporterUno.ViewModels.ShownLine.Of(new AlUmmahNow.VisualImporterUno.ViewModels.ReviewRow(video).Notes);
            lines.Should().HaveCount(2);
            lines[0].Text.Replace('\u00A0', ' ').Should().Be("ملف ترجمة لا يذكر اسمه لغة، ولم يتضح من نصه أهو بالعربية أم بالإنجليزية. اختر لغته أدناه، وإلا بقي خارج الاستيراد:");
            lines[0].Direction.Should().Be(Microsoft.UI.Xaml.FlowDirection.RightToLeft);
            lines[1].Text.Should().Be("talk.srt");
            lines[1].Direction.Should().Be(Microsoft.UI.Xaml.FlowDirection.LeftToRight);
        });
    }

    [Fact]
    public void Count_TruncatesToOneDecimalWithoutRoundingUp()
    {
        WithCulture("en-US", () =>
        {
            Loc.Count(999).Should().Be("999");
            Loc.Count(4899).Should().Be("4.8K");
            Loc.Count(1_290_000).Should().Be("1.2M");
            Loc.Count(2_590_000_000).Should().Be("2.5B");
        });

        WithCulture("ar", () =>
        {
            Loc.Count(4899).Should().Be("٤٫٨\u00A0ألف");
            Loc.Count(1_290_000).Should().Be("١٫٢\u00A0م");
            Loc.Count(2_590_000_000).Should().Be("٢٫٥\u00A0مليار");
        });
    }

    [Fact]
    public void LanguagesAndGroups_UseLanguageSpecificSeparators()
    {
        WithCulture("en-US", () =>
        {
            Loc.Languages(new[] { "Arabic", "English" }).Should().Be("Arabic, English");
            Loc.Groups(new[] { "captions", "chapters" }).Should().Be("captions\u00A0· chapters");
        });

        WithCulture("ar", () =>
        {
            Loc.Languages(new[] { "العربية", "الإنجليزية" }).Should().Be("العربية والإنجليزية");
            Loc.Groups(new[] { "ترجمات", "فصول" }).Should().Be("ترجمات؛ فصول");
        });
    }

    [Fact]
    public void KeepLastWords_JoinsLastTwoWordsWithNoBreakSpace()
    {
        Loc.KeepLastWords("First sentence here. Second line").Should().Be("First sentence\u00A0here. Second\u00A0line");
        Loc.KeepLastWords("OneWord").Should().Be("OneWord");
    }

    [Fact]
    public void WithDetail_PlacesRawDetailOnItsOwnLineWhenPresent()
    {
        Loc.WithDetail("Import failed", null).Should().Be("Import failed");
        Loc.WithDetail("Import failed", "   ").Should().Be("Import failed");
        Loc.WithDetail("Import failed", "  disk full  ").Should().Be("Import failed\ndisk full");
    }

    [Fact]
    public void ZoneLabel_FormatsUtcUsAndOffsetZonesInBothLanguages()
    {
        var winter = new DateTime(2026, 1, 15, 12, 0, 0, DateTimeKind.Unspecified);
        var summer = new DateTime(2026, 7, 15, 12, 0, 0, DateTimeKind.Unspecified);
        var utc = TimeZoneInfo.Utc;
        var eastern = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
        var customPlus3 = TimeZoneInfo.CreateCustomTimeZone("Custom/Plus3", TimeSpan.FromHours(3), "Plus3", "Plus3");

        Loc.ZoneLabel(winter, utc, arabic: false).Should().Be("UTC");
        Loc.ZoneLabel(winter, utc, arabic: true).Should().Be("غرينتش");

        Loc.ZoneLabel(winter, eastern, arabic: false).Should().Be("EST");
        Loc.ZoneLabel(summer, eastern, arabic: false).Should().Be("EDT");
        Loc.ZoneLabel(winter, eastern, arabic: true).Should().Be("غرينتش-٥");

        Loc.ZoneLabel(winter, customPlus3, arabic: false).Should().Be("GMT+3");
        Loc.ZoneLabel(winter, customPlus3, arabic: true).Should().Be("غرينتش+٣");
    }
}
