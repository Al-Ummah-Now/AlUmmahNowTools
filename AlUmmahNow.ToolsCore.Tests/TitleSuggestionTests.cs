using System.Text.Json;
using AlUmmahNow.ToolsCore.Import;
using AlUmmahNow.ToolsCore.Import.Sources;
using Xunit;

namespace AlUmmahNow.ToolsCore.Tests;

public sealed class TitleSuggestionTests
{
    [Fact]
    public void ExcerptKeepsOpeningWhenTheFirstCaptionStartsLate()
    {
        var excerpt = CaptionTitles.Excerpt("""
            1
            00:02:15,000 --> 00:02:20,000
            <i>Opening of the Book of Zakah</i>

            2
            00:10:00,000 --> 00:10:03,000
            Summary of the obligations
            """);

        Assert.StartsWith("Opening of the Book of Zakah", excerpt);
        Assert.Contains("Summary of the obligations", excerpt);
    }

    [Fact]
    public void PlaceholderRulesMatchSharedFixtures()
    {
        using var cases = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "title-placeholders.json")));
        foreach (var pair in cases.RootElement.EnumerateArray())
        {
            var title = pair[0].GetString();
            Assert.True(pair[1].GetBoolean() == CaptionTitles.IsPlaceholder(title), title);
        }
        Assert.False(CaptionTitles.IsPlaceholder(new ImportMetadata { TitleEn = "Untitled", TitleAr = "شرح كتاب الزكاة" }));
    }

    [Fact]
    public async Task ScanUsesTheResolvedTitleAndReadsUnlabelledCaptionFiles()
    {
        var folder = Directory.CreateTempSubdirectory("title-suggestion-");
        try
        {
            await File.WriteAllBytesAsync(Path.Combine(folder.FullName, "lecture.mp4"), [1, 2, 3]);
            await File.WriteAllTextAsync(Path.Combine(folder.FullName, "lecture.info.json"), """{"title":"youtube video #7nK_LTKM_xM"}""");
            await File.WriteAllTextAsync(Path.Combine(folder.FullName, "lecture.srt"), "1\n00:00:02,000 --> 00:00:08,000\nشرح كتاب الزكاة");
            var video = Assert.Single(FolderScanner.Scan(folder.FullName, false, null).Videos);
            Assert.True(video.HasPlaceholderTitle);
            Assert.Empty(video.Captions);
            Assert.Equal("شرح كتاب الزكاة", await CaptionTitles.ReadExcerptAsync(video, SourceAccess.Default, CancellationToken.None));
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public void ExcerptsContainLatePassagesWithoutMarkupOrUnboundedText()
    {
        var srt = $"1\n00:00:00,000 --> 00:00:02,000\nFirst lesson {{quotation}} {new string('أ', 4500)}\n\n"
            + "2\n00:10:00,000 --> 00:10:04,000\n<i>A later passage</i> ⟦Q1⟧\n\n"
            + "3\n00:20:00,000 --> 00:20:10,000\nThe conclusion";
        var excerpt = CaptionTitles.Excerpt(srt);
        Assert.Contains("First lesson", excerpt);
        Assert.Contains("A later passage", excerpt);
        Assert.Contains("The conclusion", excerpt);
        Assert.DoesNotContain("quotation", excerpt);
        Assert.DoesNotContain("<i>", excerpt);
        Assert.InRange(excerpt.Length, 1, CaptionTitles.MaxExcerpt);
    }

    [Theory]
    [InlineData("زكاة الذهب", "Zakah on Gold", TitleProblem.None)]
    [InlineData(" ", "Zakah on Gold", TitleProblem.Missing)]
    [InlineData("زكاة الذهب", null, TitleProblem.Missing)]
    [InlineData("٠١٤٢", "Zakah on Gold", TitleProblem.Placeholder)]
    [InlineData("فيديو عن الزكاة", "Zakah on Gold", TitleProblem.VideoWord)]
    [InlineData("زكاة Gold", "Zakah on Gold", TitleProblem.LatinLetters)]
    [InlineData("زكاة <الذهب>", "Zakah on Gold", TitleProblem.Signs)]
    [InlineData("Zakah on Gold", "زكاة الذهب", TitleProblem.Language)]
    public void What_is_wrong_with_two_titles_agrees_with_what_is_accepted(string? ar, string? en, TitleProblem problem)
    {
        Assert.Equal(problem, CaptionTitles.ProblemOf(ar, en));
        Assert.Equal(problem == TitleProblem.None, CaptionTitles.CanAccept(new(ar ?? "", en ?? "")));
    }
}
