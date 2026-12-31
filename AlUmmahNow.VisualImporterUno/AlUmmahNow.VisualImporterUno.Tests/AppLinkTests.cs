using System.Text.RegularExpressions;
using System.Xml.Linq;
using AlUmmahNow.VisualImporterUno.Guide;
using AlUmmahNow.VisualImporterUno.Shell;
using FluentAssertions;
using Xunit;

namespace AlUmmahNow.VisualImporterUno.Tests;

/// <summary>Every link inside the app leads to a page that is there, and to a part that is on that page.</summary>
public sealed class AppLinkTests
{
    private static readonly XNamespace X = "http://schemas.microsoft.com/winfx/2006/xaml";

    [Fact]
    public void Links_of_the_pages_lead_somewhere()
    {
        var links = AppFiles.Xaml().SelectMany(f => f.Root.Descendants().Attributes("Opens").Select(a => (f.Name, a.Value))).ToList();
        links.Should().HaveCountGreaterThan(10);
        links.Where(l => !LeadsSomewhere(AppLink.Parse(l.Value))).Should().BeEmpty();
    }

    [Fact]
    public void Help_leads_to_a_topic_and_to_an_entry_in_it()
    {
        var links = AppFiles.Xaml().SelectMany(f => f.Root.Descendants().Attributes("Topic").Select(a => (f.Name, a.Value))).ToList();
        links.Should().HaveCountGreaterThan(15);
        links.Where(l => !LeadsSomewhere(new(AppLink.Guide, l.Value))).Should().BeEmpty();
    }

    [Fact]
    public void Links_made_in_code_lead_somewhere()
    {
        var links = AppFiles.Code().SelectMany(f => Regex.Matches(f.Text, """(?:new AppLink|AppLink\.Parse|Opens = )\(?"([^"]+)"(?:, "([^"]+)")?""").Select(m => (f.Name, Link: m.Groups[2].Success ? new(m.Groups[1].Value, m.Groups[2].Value) : AppLink.Parse(m.Groups[1].Value)))).ToList();
        links.Where(l => !LeadsSomewhere(l.Link)).Should().BeEmpty();
    }

    [Fact]
    public void Links_of_the_guide_lead_somewhere()
    {
        var book = GuideBook.Current;
        book.Topics.SelectMany(t => t.Opens.Select(o => (t.Id, o))).Where(l => !LeadsSomewhere(AppLink.Parse(l.o))).Should().BeEmpty();
        book.Topics.SelectMany(t => t.See.Select(s => (t.Id, s))).Where(l => l.Id == l.s || book.Find(l.s) is null).Should().BeEmpty();
    }

    internal static bool LeadsSomewhere(AppLink link)
    {
        var page = WorkspaceView.Pages.FirstOrDefault(p => p.Key == link.Page).Page;
        if (page is null) return false;
        if (link.Part is not { } part) return true;
        if (link.Page == AppLink.Guide) return InGuide(part);
        return AppFiles.Xaml().Single(f => f.Name == page.Name).Root.Descendants().Any(e => (string?)e.Attribute(X + "Name") == part);
    }

    private static bool InGuide(string part)
    {
        var book = GuideBook.Current;
        if (part.StartsWith(GuideView.SectionPrefix)) return book.Sections.Any(s => GuideView.SectionPrefix + s.Id == part);
        return part.Split(':') switch
        {
            [var topic] => book.Find(topic) is not null,
            [var topic, var entry] => book.Find(topic) is { } found && (found.Items.Any(i => i.Id == entry) || found.Parts.Any(p => p.Id == entry)),
            _ => false,
        };
    }
}
