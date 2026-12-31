using System.Text.RegularExpressions;
using AlUmmahNow.VisualImporterUno.Guide;
using FluentAssertions;
using Xunit;

namespace AlUmmahNow.VisualImporterUno.Tests;

/// <summary>The words of the guide, in both languages.</summary>
public sealed class GuideTextTests
{
    private static readonly GuideBook Book = GuideBook.Current;
    private static readonly Regex Token = new(@"\{([^{}]*)\}");

    [Fact]
    public void Names_are_used_once_and_sections_are_known()
    {
        Book.Topics.Select(t => t.Id).Should().OnlyHaveUniqueItems();
        Book.Topics.Select(t => t.Section).Distinct().Should().BeEquivalentTo(Book.Sections.Select(s => s.Id));
        foreach (var topic in Book.Topics)
        {
            topic.Parts.Select(p => p.Id).Should().OnlyHaveUniqueItems("of " + topic.Id);
            topic.Items.Select(i => i.Id).OfType<string>().Should().OnlyHaveUniqueItems("of " + topic.Id);
            (topic.Needs is null or "windows" or "super-admin").Should().BeTrue();
        }
    }

    [Fact]
    public void Every_label_it_quotes_is_there_in_both_languages()
    {
        var keys = Book.Topics.SelectMany(t => GuideCompleteTests.Texts(t).SelectMany(GuideCompleteTests.KeysOf).Concat(t.Items.SelectMany(i => i.Messages))).Distinct();
        keys.Where(k => Book.Own(k, false) is null || Book.Own(k, true) is null).Should().BeEmpty();
    }

    [Fact]
    public void Both_languages_quote_the_same_labels()
    {
        foreach (var text in Book.Topics.SelectMany(GuideCompleteTests.Texts).Where(t => t.Key is null))
            Quoted(text.Arabic).Should().BeEquivalentTo(Quoted(text.English), text.English);

        static IEnumerable<string> Quoted(string text) => Token.Matches(text).Select(m => m.Groups[1].Value);
    }

    /// <summary>Some of the app's strings are the middle of a line there ("checking the file").</summary>
    [Fact]
    public void Titles_and_names_start_with_a_capital()
    {
        Book.Topics.SelectMany(t => t.Items.Select(i => i.Name).Append(t.Title)).OfType<GuideText>()
            .Select(t => Book.Text(t, false)).Where(t => char.IsLower(t[0])).Should().BeEmpty();
    }

    /// <summary>Latin words and digits come out in the wrong order in an Arabic line, and Arabic numbers are never grouped.</summary>
    [Fact]
    public void Arabic_lines_are_all_Arabic()
    {
        var lines = Book.Topics.SelectMany(GuideCompleteTests.Texts).Concat(Book.Sections.Select(s => s.Title)).Where(t => t.Key is null).ToList();
        lines.Where(t => Regex.IsMatch(Token.Replace(t.Arabic, ""), "[A-Za-z0-9]|[٠-٩][,،٬][٠-٩]")).Select(t => t.Arabic).Should().BeEmpty();
        lines.Where(t => !Regex.IsMatch(t.Arabic, @"\p{IsArabic}") || Regex.IsMatch(t.English, @"\p{IsArabic}")).Select(t => t.English).Should().BeEmpty();
    }

    [Fact]
    public void Every_state_says_what_to_do_or_that_there_is_nothing_to_do_by_its_text()
    {
        foreach (var topic in Book.Topics)
            foreach (var part in topic.Parts)
            {
                part.Items.Should().NotBeEmpty(topic.Id + ":" + part.Id);
                foreach (var item in part.Items)
                    (item.Text ?? item.A).Should().NotBeNull($"{topic.Id}:{part.Id}:{item.Id} says something");
                if (part.Kind is GuidePartKind.Options or GuidePartKind.States or GuidePartKind.Files)
                    part.Items.Should().OnlyContain(i => i.Id != null && i.Name != null, "search and links lead to entries of " + topic.Id);
            }
    }

    [Theory]
    [InlineData("first check", "folder-checks")]
    [InlineData("الفحص الأول", "folder-checks")]
    [InlineData("فحص اول", "folder-checks")]
    [InlineData("difference", "import-or-folders")]
    [InlineData("الفرق", "import-or-folders")]
    [InlineData("full recheck", "folder-checks")]
    [InlineData("ENCODING", "encoding")]
    [InlineData("ترميز", "encoding")]
    [InlineData("ffmpeg", "video-tools")]
    [InlineData("password", "sign-in")]
    [InlineData("captions missing", "problems-speech")]
    public void Search_finds_it_in_either_window(string words, string topic)
    {
        var search = new GuideSearch(Book);
        foreach (var arabic in new[] { false, true })
            search.Find(words, arabic).Take(4).Select(h => h.Topic.Id).Should().Contain(topic);
    }

    [Fact]
    public void Search_finds_a_message_by_its_own_words()
    {
        var search = new GuideSearch(Book);
        foreach (var (topic, item, message) in Book.Topics.SelectMany(t => t.Items.Where(i => i.Id != null).SelectMany(i => i.Messages.Select(m => (t, i, m)))))
            foreach (var arabic in new[] { false, true })
                search.Find(Book.Label(message, arabic), arabic).Should().Contain(h => h.Item == item, "{0} is explained there", message);
    }

    [Fact]
    public void Search_finds_nothing_for_nothing()
    {
        var search = new GuideSearch(Book);
        search.Find("  ", false).Should().BeEmpty();
        search.Find(null, true).Should().BeEmpty();
        search.Find("zebra", false).Should().BeEmpty();
    }
}
