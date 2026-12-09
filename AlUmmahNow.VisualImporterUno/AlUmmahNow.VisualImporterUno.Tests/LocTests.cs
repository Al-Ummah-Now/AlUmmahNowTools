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
            Loc.Number(4887).Should().NotContain(",").And.NotContain("\u066C");
            Loc.Number(4887).Should().Be(Loc.ToArabicDigits("4887"));
            Loc.Decimal(12.5).Should().Contain("٫");
            Loc.Percent(42).Should().EndWith("٪");
            Loc.Bytes(1536).Should().EndWith("كيلوبايت");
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
            Loc.Count(4899).Should().Be("٤٫٨ ألف");
            Loc.ToArabicDigits("2026-11-27 14:05").Should().Be("٢٠٢٦-١١-٢٧ ١٤:٠٥");
            Loc.Time(new DateTime(2026, 12, 9, 14, 20, 0)).Should().Contain("٢:٢٠");
            Loc.ZoneLabel(new DateTime(2026, 12, 9, 14, 20, 0), TimeZoneInfo.CreateCustomTimeZone("t", TimeSpan.FromHours(-10), "t", "t"), arabic: true)
                .Should().Be("غرينتش-١٠");
        });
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
            lines.Should().OnlyContain(l => !l.Text.Contains('\n'));
            lines[1].Text.Should().Be("talk.srt");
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
            Loc.Count(4899).Should().EndWith(" ألف");
            Loc.Count(1_290_000).Should().EndWith(" م");
            Loc.Count(2_590_000_000).Should().EndWith(" مليار");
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
