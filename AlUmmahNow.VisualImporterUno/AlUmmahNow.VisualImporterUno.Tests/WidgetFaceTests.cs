using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using AlUmmahNow.ToolsCore;
using AlUmmahNow.ToolsCore.Widgets;
using AlUmmahNow.VisualImporterUno.Shell;
using AlUmmahNow.VisualImporterUno.Widgets;
using FluentAssertions;
using SkiaSharp;
using Xunit;

namespace AlUmmahNow.VisualImporterUno.Tests;

/// <summary>What each widget says, in both languages and every state.</summary>
[Collection("CultureSensitive")]
public sealed class WidgetFaceTests : IDisposable
{
    // Noon, so that the day is the same in every time zone the tests run in
    private static readonly DateTimeOffset Now = new(2026, 12, 23, 12, 0, 0, TimeSpan.Zero);
    private readonly CultureInfo _before = CultureInfo.CurrentUICulture;

    public WidgetFaceTests() => CultureInfo.CurrentUICulture = new CultureInfo("en-US");
    public void Dispose() => CultureInfo.CurrentUICulture = _before;

    private static WidgetSnapshot Answer(string state = "ok") => new(WidgetSummary.Parse(WidgetDemo.Summary(state, Now)), Now, WidgetProblem.None, false);

    private static WidgetFace Face(WidgetKind kind, WidgetSnapshot? snapshot = null, WidgetSize size = WidgetSize.Medium, ToolsEnvironmentKind environment = ToolsEnvironmentKind.Production) =>
        WidgetFaces.Of(kind, size, snapshot ?? Answer(), environment, Now);

    private static string Number(WidgetFace face) => face.Headline!.Before + face.Headline.Number + face.Headline.Cents + face.Headline.After;

    [Fact]
    public void Users_say_all_accounts_and_the_new_ones()
    {
        var face = Face(WidgetKind.Users);

        Number(face).Should().Be("12.4K");
        face.Headline!.After.Should().Be("K");
        face.Aside!.Sign.Should().Be(WidgetSign.Up);
        face.Chart.Should().BeOfType<BarChart>().Which.Values.Should().HaveCount(30);
        Face(WidgetKind.Users, size: WidgetSize.Small).Chart.Should().BeOfType<BarChart>().Which.Values.Should().HaveCount(14);
    }

    [Fact]
    public void Costs_follow_the_costs_page()
    {
        var costs = Answer().Summary!.Costs.Figures!;
        var face = Face(WidgetKind.Costs, size: WidgetSize.Large);

        Number(face).Should().Be(costs.MonthToDate.ToString("$0.00", CultureInfo.InvariantCulture));
        face.Context.Should().Be("December");
        face.Pill.Should().Be("Estimate");
        face.Aside!.Sign.Should().Be(WidgetSign.Check);
        face.Rows.Select(r => r.Note).Should().Contain(["Measured", "Final", "Estimate"]);
        face.Chart.Should().BeOfType<MonthChart>().Which.BudgetLabel.Should().Contain("$500");
    }

    [Fact]
    public void Past_the_budget_it_warns_with_a_sign_and_not_only_a_colour()
    {
        var face = Face(WidgetKind.Costs, Answer("over"));

        face.Aside.Should().Match<Aside>(a => a.Sign == WidgetSign.Warning && a.Tone == Tone.Bad);
        Face(WidgetKind.Costs, Answer("over"), WidgetSize.Small).Meter.Should().Match<Meter>(m => m.Over && m.Used > 1);
    }

    [Fact]
    public void Without_a_budget_nothing_is_said_about_one()
    {
        var summary = Answer().Summary!;
        var free = Answer() with { Summary = summary with { Costs = summary.Costs with { Figures = summary.Costs.Figures! with { Budget = null } } } };

        Face(WidgetKind.Costs, free).Chart.Should().BeOfType<MonthChart>().Which.Should().Match<MonthChart>(c => c.Budget == null && c.BudgetLabel == null);
        Face(WidgetKind.Costs, free, WidgetSize.Small).Meter.Should().BeNull();
        Face(WidgetKind.Costs, free).Aside!.Sign.Should().Be(WidgetSign.None);
    }

    [Fact]
    public void A_part_the_account_may_not_see_is_the_only_one_locked()
    {
        var answer = Answer("forbidden");

        Face(WidgetKind.Costs, answer).Should().Match<WidgetFace>(f => f.Message!.Sign == WidgetSign.Lock && f.Message.Button == null && f.Headline == null);
        Face(WidgetKind.Users, answer).Headline.Should().NotBeNull();
        Face(WidgetKind.Visits, answer).Headline.Should().NotBeNull();
    }

    [Theory]
    [InlineData(WidgetProblem.SignedOut, nameof(WidgetAction.SignIn))]
    [InlineData(WidgetProblem.NeedsPasskey, nameof(WidgetAction.OpenInAdmin))]
    [InlineData(WidgetProblem.Offline, nameof(WidgetAction.Refresh))]
    [InlineData(WidgetProblem.Failed, nameof(WidgetAction.Refresh))]
    [InlineData(WidgetProblem.NotThere, nameof(WidgetAction.None))]
    [InlineData(WidgetProblem.NotStaff, nameof(WidgetAction.None))]
    public void Without_figures_it_says_what_to_do(WidgetProblem problem, string action)
    {
        var face = Face(WidgetKind.Users, new WidgetSnapshot(null, null, problem, false));

        face.Message!.Action.ToString().Should().Be(action);
        (face.Message.Button is null).Should().Be(action == nameof(WidgetAction.None));
        face.Loading.Should().BeFalse();
    }

    [Fact]
    public void Old_figures_carry_their_time()
    {
        Face(WidgetKind.Users).Stamp.Should().BeNull();
        Face(WidgetKind.Users, Answer() with { Problem = WidgetProblem.Offline }).Stamp!.Value.Sign.Should().Be(WidgetSign.Offline);
        WidgetFaces.Of(WidgetKind.Users, WidgetSize.Medium, Answer(), ToolsEnvironmentKind.Production, Now.AddDays(2)).Stamp!.Value.Text.Should().Be("23 Dec");
        var summary = Answer().Summary!;
        var held = Answer() with { Summary = summary with { Users = summary.Users with { Held = true } } };
        Face(WidgetKind.Users, held).Stamp.Should().NotBeNull();
        Face(WidgetKind.Visits, held).Stamp.Should().BeNull();
    }

    [Theory]
    [InlineData(ToolsEnvironmentKind.Production, null)]
    [InlineData(ToolsEnvironmentKind.Stage, "STAGE")]
    [InlineData(ToolsEnvironmentKind.Qa, "QA")]
    public void Another_environment_than_production_is_named(ToolsEnvironmentKind environment, string? badge) =>
        (Face(WidgetKind.Users, environment: environment).Environment?.ToUpperInvariant()).Should().Be(badge);

    /// <summary>Eastern Arabic digits, «٫» for the fraction, never grouped, and no Latin letter but a company's own name.</summary>
    [Fact]
    public void Arabic_is_arabic_all_through()
    {
        CultureInfo.CurrentUICulture = new CultureInfo("ar");
        Number(Face(WidgetKind.Users)).Should().Be("١٢٫٤\u00A0ألف");
        foreach (var kind in Enum.GetValues<WidgetKind>())
            foreach (var size in WidgetBoard.SizesOf(kind))
                foreach (var state in new[] { "ok", "over", "empty", "forbidden", "failed" })
                {
                    var spoken = Regex.Replace(Face(kind, Answer(state), size).Spoken, "Cloudflare|Bunny|DeepL|Resend", "");
                    spoken.Should().NotMatchRegex(@"[A-Za-z0-9,%$]|\d\.").And.NotContain("\u066C");
                }
    }

    [Fact]
    public void A_screen_reader_hears_all_of_it()
    {
        var spoken = Face(WidgetKind.Users).Spoken;

        spoken.Should().StartWith("Users, All accounts").And.Contain("12.4K").And.Contain("Today: ");
        Face(WidgetKind.Costs, Answer("over")).Spoken.Should().Contain("Estimate").And.Contain("Budget");
    }

    /// <summary>Nothing may reach past the panel: around it there is shadow only.</summary>
    [Theory]
    [InlineData("en-US")]
    [InlineData("ar")]
    public void Every_state_draws_at_every_size_and_scale(string culture)
    {
        CultureInfo.CurrentUICulture = new CultureInfo(culture);
        var snapshots = new[] { "ok", "over", "empty", "forbidden", "failed" }.Select(Answer)
            .Concat(Enum.GetValues<WidgetProblem>().Select(p => new WidgetSnapshot(null, null, p, false))).Append(WidgetSnapshot.Loading).ToList();
        foreach (var kind in Enum.GetValues<WidgetKind>())
            foreach (var size in WidgetBoard.SizesOf(kind))
                foreach (var snapshot in snapshots)
                    foreach (var scale in new[] { 1f, 1.5f, 2f })
                    {
                        var face = Face(kind, snapshot, size, ToolsEnvironmentKind.Qa);
                        using var picture = WidgetPainter.Render(face, new WidgetLook(true, 1), scale);
                        var (width, height) = WidgetPainter.PictureOf(size);
                        (picture.Width, picture.Height).Should().Be(((int)Math.Round(width * scale), (int)Math.Round(height * scale)));
                        using var bitmap = SKBitmap.FromImage(picture);
                        // The panel fills its middle, and outside it there is only shadow: nothing coloured
                        bitmap.GetPixel(bitmap.Width / 2, bitmap.Height / 2).Alpha.Should().Be(255);
                        for (var y = 0; y < bitmap.Height; y += 2)
                            foreach (var x in new[] { 1, (int)(WidgetPainter.Halo * scale) - 2, bitmap.Width - (int)(WidgetPainter.Halo * scale) + 1, bitmap.Width - 2 })
                                (bitmap.GetPixel(x, y) is { Red: 0, Green: 0, Blue: 0 }).Should().BeTrue("{0} {1} {2} at {3} has only shadow at {4},{5}", kind, size, snapshot.Problem, scale, x, y);
                    }
    }

    /// <summary>The words for every state exist in both languages; a missing one would show its key.</summary>
    [Fact]
    public void Every_word_is_there_in_both_languages()
    {
        var used = Directory.GetFiles(Path.Combine(AppFolder(), "Widgets"), "*.cs").Concat(Directory.GetFiles(Path.Combine(AppFolder(), "Views"), "Widget*.cs"))
            .SelectMany(f => Regex.Matches(File.ReadAllText(f), "\"((?:Widget|Widgets|WidgetMenu|WidgetTray)_[A-Za-z0-9_]*[A-Za-z0-9])\"").Select(m => m.Groups[1].Value)).Distinct().ToList();
        used.Should().NotBeEmpty();
        var (en, ar) = (Strings("en"), Strings("ar"));
        used.Should().BeSubsetOf(en.Keys);
        en.Keys.Where(k => k.StartsWith("Widget", StringComparison.Ordinal)).Should().BeEquivalentTo(ar.Keys.Where(k => k.StartsWith("Widget", StringComparison.Ordinal)));
        foreach (var (key, text) in en.Where(e => e.Key.StartsWith("Widget", StringComparison.Ordinal)))
            Regex.Matches(ar[key], @"\{\d\}").Select(m => m.Value).Order().Should().Equal(Regex.Matches(text, @"\{\d\}").Select(m => m.Value).Order(), key);
    }

    private static Dictionary<string, string> Strings(string language) =>
        XDocument.Load(Path.Combine(AppFolder(), "Strings", language, "Resources.resw")).Root!.Elements("data").ToDictionary(d => (string)d.Attribute("name")!, d => (string)d.Element("value")!);

    private static string AppFolder([CallerFilePath] string here = "") => Path.Combine(Path.GetDirectoryName(here)!, "..", "AlUmmahNow.VisualImporterUno");
}
