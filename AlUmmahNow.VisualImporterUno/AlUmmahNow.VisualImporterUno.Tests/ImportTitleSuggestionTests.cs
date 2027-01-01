using AlUmmahNow.ToolsCore.Import;
using AlUmmahNow.VisualImporterUno.Shell;
using AlUmmahNow.VisualImporterUno.ViewModels;
using Xunit;

namespace AlUmmahNow.VisualImporterUno.Tests;

public sealed class ImportTitleSuggestionTests
{
    private static ReviewRow Row(string title) =>
        new(new ScannedVideo(title + ".mp4", 12, 0, "video/mp4", [], null, null, null, new ImportMetadata { FallbackTitle = title }, []));

    private static readonly TitleSuggestion Pair = new("شرح كتاب الزكاة", "Explanation of the Book of Zakah");

    [Theory]
    [InlineData("captions_unavailable", 409, "NoCaptions", false)]
    [InlineData("captions_no_speech", 409, "NoSpeech", false)]
    [InlineData("title_suggestion_unusable", 422, "Unusable", false)]
    [InlineData("invalid_excerpt", 400, "InvalidExcerpt", false)]
    [InlineData("daily_limit", 429, "DailyLimit", false)]
    [InlineData("budget_spent", 503, "BudgetSpent", false)]
    [InlineData("translation_paused", 503, "Paused", false)]
    [InlineData("translation_failed", 502, "Failed", true)]
    public void TitleErrorsHaveAnActionableStatus(string code, int status, string resource, bool retry)
    {
        var row = Row("Untitled");
        row.SetTitleError(new ImportApiException(status, code, "fixture"));

        Assert.Equal(Loc.RightToLeftLine(Loc.Get("ImportTitle_" + resource)), row.TitleStatus);
        Assert.Equal(retry, row.TitleFailed);
    }

    [Fact]
    public void TheReviewRowShowsTheStrongestTitleAndTheOtherLanguageUnderIt()
    {
        var metadata = new ImportMetadata { TitleEn = "Zakah" }.Merge(new ImportMetadata { TitleAr = "شرح كتاب الزكاة" });
        var row = new ReviewRow(new ScannedVideo("/v/a.mp4", 10, 0, "video/mp4", [], null, null, null, metadata, []));
        Assert.Equal(("شرح كتاب الزكاة", "Zakah"), (row.Title, row.OtherTitle));
    }

    [Fact]
    public void EditingTheProposalNeedsAnExplicitAccept()
    {
        var row = Row("video 12");
        row.ShowSuggestion(Pair, null, "channel-a");
        row.SuggestedTitleEn = "Zakah: An Introduction";
        Assert.Equal("video 12", row.ForQueue("channel-a").Video.Metadata.Title);

        row.AcceptTitleCommand.Execute(null);
        Assert.Equal("Zakah: An Introduction", row.ForQueue("channel-a").Video.Metadata.Title);
        Assert.Equal(Pair.Ar, row.ForQueue("channel-a").Video.Metadata.TitleAr);
        Assert.Equal("video 12", row.ForQueue("channel-b").Video.Metadata.Title);
    }

    [Fact]
    public void BulkAcceptUsesOnlyValidProposalsForTheChosenChannelAndKeepsLiveTargets()
    {
        var uploaded = Row("Untitled");
        var target = new ExistingPlaceholderTitle("item", "video", "video 62", "version");
        uploaded.ShowSuggestion(Pair, target, "channel-a");
        var other = Row("video 2");
        other.ShowSuggestion(Pair, null, "channel-b");
        var invalid = Row("video 3");
        invalid.ShowSuggestion(Pair, null, "channel-a");
        invalid.SuggestedTitleAr = "";
        var existing = Row("How to calculate Zakah");
        existing.ShowSuggestion(Pair, null, "channel-a");

        BulkImportViewModel.AcceptTitles([uploaded, other, invalid, existing], "channel-a");

        Assert.Equal(target, uploaded.ForQueue("channel-a").Target);
        Assert.Equal(Pair.En, uploaded.ForQueue("channel-a").Video.Metadata.Title);
        Assert.Equal("video 2", other.ForQueue("channel-b").Video.Metadata.Title);
        Assert.Equal("video 3", invalid.ForQueue("channel-a").Video.Metadata.Title);
        Assert.Equal("How to calculate Zakah", existing.ForQueue("channel-a").Video.Metadata.Title);
    }

    [Fact]
    public void WithoutASuggestionATitleCanBeTypedInOneLanguageAndTakenBack()
    {
        var row = Row("video 12");
        row.SetTitleStatus("ImportTitle_NoCaptions");
        Assert.Equal((true, true, false), (row.ShowTitleFields, row.ShowTitleButton, row.AcceptTitleCommand.CanExecute(null)));
        row.SuggestedTitleEn = "20260114";
        Assert.False(row.AcceptTitleCommand.CanExecute(null));
        Assert.Equal(Loc.KeepLastWords(Loc.Get("ImportTitle_TypeRefused")), row.TitleHint);
        row.SuggestedTitleEn = "Zakah on Gold";
        // It was not suggested, so "Use all suggested titles" leaves it alone
        Assert.Equal(0, BulkImportViewModel.AcceptTitles([row], null));
        row.ToggleTitleCommand.Execute(null);
        Assert.Equal(("Zakah on Gold", "", Loc.Get("ImportTitle_Accepted")), (row.Title, row.TitleHint, row.TitleStatus));
        // Typed for the video, whatever its channel
        Assert.Equal(("Zakah on Gold", null), (row.ForQueue("channel-a").Video.Metadata.TitleEn, row.ForQueue("channel-a").Video.Metadata.TitleAr));
        row.ToggleTitleCommand.Execute(null);
        Assert.Equal(("video 12", Loc.Get("ImportTitle_NoCaptions")), (row.ForQueue("channel-a").Video.Metadata.Title, row.TitleStatus));
    }

    [Fact]
    public void AVideoThatIsUpAlreadyIsNotOfferedFieldsForATitleItWouldNotGet()
    {
        var row = Row("video 12");
        row.SetTitleStatus("ImportTitle_LiveTitleKept");
        Assert.False(row.ShowTitleFields);
        row.SetTitleError(new ImportApiException(409, "captions_no_speech", "fixture"), type: false);
        Assert.False(row.ShowTitleFields);
    }

    [Fact]
    public void WhatWasTypedGoesWithTheVideoToItsNextRow()
    {
        var before = Row("video 12");
        before.SetTitleStatus("ImportTitle_Failed", failed: true);
        before.SuggestedTitleAr = "زكاة الذهب";
        before.AcceptTitleCommand.Execute(null);
        var after = Row("video 12");
        after.TakeChoices(before);
        Assert.Equal((true, true, "زكاة الذهب"), (after.HasTypedTitle, after.TitleAccepted, after.ForQueue("c").Video.Metadata.TitleAr));
    }

    [Fact]
    public void ASuggestionForAnotherChannelIsNotLeftInTheFieldsToType()
    {
        var row = Row("video 12");
        row.ShowSuggestion(Pair, null, "channel-a");
        row.AcceptTitleCommand.Execute(null);
        row.SetTitleStatus("ImportTitle_Loading");
        row.SetTitleStatus("ImportTitle_DailyLimit");
        Assert.Equal((true, false, "", "video 12"), (row.TypesTitle, row.TitleAccepted, row.SuggestedTitleEn, row.ForQueue("channel-b").Video.Metadata.Title));
    }
}
