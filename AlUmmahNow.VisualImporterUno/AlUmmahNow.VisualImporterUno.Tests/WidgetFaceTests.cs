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

    private static readonly WidgetKind[] Kinds = Enum.GetValues<WidgetKind>();
    private static readonly WidgetSize[] Sizes = Enum.GetValues<WidgetSize>();
    /// <summary>Every answer the demo can give</summary>
    private static readonly string[] States = ["ok", "over", "quiet", "empty", "forbidden", "failed"];

    /// <summary>The same answer with one part's figures changed</summary>
    private static WidgetSnapshot With<T>(WidgetKind kind, Func<T, T> change) where T : WidgetFigures
    {
        var answer = Answer();
        var section = answer.Summary![kind]!;
        return answer with { Summary = answer.Summary.With(kind, section with { Figures = change((T)section.Figures!) }) };
    }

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
        var costs = Answer().Summary!.Figures<CostsFigures>(WidgetKind.Costs)!;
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
        var free = With<CostsFigures>(WidgetKind.Costs, c => c with { Budget = null });

        Face(WidgetKind.Costs, free).Chart.Should().BeOfType<MonthChart>().Which.Should().Match<MonthChart>(c => c.Budget == null && c.BudgetLabel == null);
        Face(WidgetKind.Costs, free, WidgetSize.Small).Meter.Should().BeNull();
        Face(WidgetKind.Costs, free).Aside!.Sign.Should().Be(WidgetSign.None);
    }

    [Fact]
    public void A_part_the_account_may_not_see_is_locked_and_the_others_are_not()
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

    /// <summary>Always when the figures are from; a sign only when they are old, held, or the connection is gone.</summary>
    [Fact]
    public void Figures_carry_their_own_time()
    {
        Face(WidgetKind.Users).Stamp!.Value.Sign.Should().Be(WidgetSign.None);
        var costs = Answer().Summary!.Figures<CostsFigures>(WidgetKind.Costs)!.AsOf;
        Face(WidgetKind.Costs).Stamp!.Value.Text.Should().Be(Loc.Time(costs.LocalDateTime)).And.NotBe(Face(WidgetKind.Users).Stamp!.Value.Text);
        Face(WidgetKind.Users, Answer() with { Problem = WidgetProblem.Offline }).Stamp!.Value.Sign.Should().Be(WidgetSign.Offline);
        var later = WidgetFaces.Of(WidgetKind.Users, WidgetSize.Medium, Answer(), ToolsEnvironmentKind.Production, Now.AddDays(2)).Stamp!.Value;
        later.Should().Be((WidgetSign.Clock, "23 Dec"));
        var summary = Answer().Summary!;
        var held = Answer() with { Summary = summary.With(WidgetKind.Users, summary[WidgetKind.Users]! with { Held = true }) };
        Face(WidgetKind.Users, held).Stamp!.Value.Sign.Should().Be(WidgetSign.Clock);
        Face(WidgetKind.Visits, held).Stamp!.Value.Sign.Should().Be(WidgetSign.None);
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
        foreach (var kind in Kinds)
            foreach (var size in Sizes)
                foreach (var state in States)
                {
                    var face = Face(kind, Answer(state), size);
                    var said = face.Spoken + string.Concat(Tips(face).Select(t => " " + t.Title + " " + string.Join(" ", t.Lines.Select(l => l.Name + " " + l.Value))));
                    Regex.Replace(said, Products, "").Should().NotMatchRegex(@"[A-Za-z0-9,%$]|\d\.\d").And.NotContain("\u066C");
                }
    }

    /// <summary>Names of companies and products, which stay as they are in every language</summary>
    private const string Products = "Cloudflare|Bunny|DeepL|Resend|Workers|Durable Objects|Containers|Queues|Browser Run|AI|KV|D1|R2|الفئة [AB]";

    private static IEnumerable<WidgetTip> Tips(WidgetFace face) =>
        face.Rows.Select(r => r.Tip).Append(face.HeadlineTip).OfType<WidgetTip>().Concat(face.Chart?.Tips ?? []);

    [Fact]
    public void A_screen_reader_hears_all_of_it()
    {
        var spoken = Face(WidgetKind.Users).Spoken;

        spoken.Should().StartWith("Users, All accounts: 12,486").And.Contain("12.4K").And.Contain("up 9%").And.Contain("Today: ");
        Face(WidgetKind.Costs, Answer("over")).Spoken.Should().Contain("Estimate").And.Contain("Budget");
        Face(WidgetKind.Attention, size: WidgetSize.Large).Spoken.Should().Contain("Videos to review 2 overdue");
    }

    /// <summary>A missing word shows its key, and a forgotten value its place.</summary>
    [Theory]
    [InlineData("en-US")]
    [InlineData("ar")]
    public void No_key_or_placeholder_is_ever_seen(string culture)
    {
        CultureInfo.CurrentUICulture = new CultureInfo(culture);
        foreach (var kind in Kinds)
            foreach (var size in Sizes)
                foreach (var face in States.Select(s => Face(kind, Answer(s), size)).Concat(Enum.GetValues<WidgetProblem>().Select(p => Face(kind, new WidgetSnapshot(null, null, p, false), size))))
                    string.Join(" ", Tips(face).SelectMany(t => t.Lines.Select(l => l.Name + l.Value).Append(t.Title)).Append(face.Spoken).Append(face.Chart?.Label).Append(face.Under?.Label)).Should().NotContain("Widget_").And.NotMatchRegex(@"\{\d\}");
    }

    [Fact]
    public void A_large_one_has_a_second_layer()
    {
        foreach (var kind in Kinds)
        {
            var (medium, large) = (Face(kind), Face(kind, size: WidgetSize.Large));
            (large.Rows.Count() + large.Stats.Count).Should().BeGreaterThan(medium.Rows.Count() + medium.Stats.Count, "{0}", kind);
            large.Rows.Should().NotBeEmpty("{0}", kind);
        }
    }

    /// <summary>A rounded headline has the exact figure beside it and under the pointer.</summary>
    [Theory]
    [InlineData(WidgetKind.Users)]
    [InlineData(WidgetKind.Visits)]
    [InlineData(WidgetKind.Playback)]
    [InlineData(WidgetKind.Videos)]
    [InlineData(WidgetKind.Content)]
    [InlineData(WidgetKind.Newsletter)]
    public void The_exact_figure_is_never_far(WidgetKind kind)
    {
        var face = Face(kind, size: WidgetSize.Large);
        face.HeadlineTip!.Lines[0].Value.Should().MatchRegex(@"^\d+,\d{3}$");
        face.Context.Should().EndWith(face.HeadlineTip.Lines[0].Value);
    }

    [Fact]
    public void Each_day_has_its_date_and_figure_under_the_pointer()
    {
        foreach (var kind in Kinds)
            foreach (var size in Sizes)
                if (Face(kind, size: size).Chart is { } chart)
                    chart.Tips.Should().HaveCount(chart switch
                    {
                        LineChart line => line.Values.Count, BarChart bars => bars.Values.Count, StackChart stack => stack.Lower.Count, StripChart strip => strip.Days.Count, MonthChart month => month.Running.Count,
                        _ => throw new InvalidOperationException(),
                    }, "{0} {1}", kind, size);
        Face(WidgetKind.Users).Chart!.Tips[^2].Title.Should().Be("Tue 22 Dec");
        Face(WidgetKind.Costs).Chart!.Tips[10].Lines.Select(l => l.Name).Should().Contain(["That day", "Cloudflare", "Bunny", "Month so far"]);
    }

    /// <summary>The comparison follows the figures: against a period with nothing in it there is no percentage to give.</summary>
    [Fact]
    public void Nothing_is_compared_with_nothing()
    {
        var first = With<VisitsFigures>(WidgetKind.Visits, v => v with { Compared = new Compared(300, 0) });
        Face(WidgetKind.Visits, first).Aside.Should().Match<Aside>(a => a.Sign == WidgetSign.None && a.Caption == "Today" && a.Figure.Length > 0);
        var less = With<PlaybackFigures>(WidgetKind.Playback, p => p with { Full = p.Full with { Errors = 5 }, Previous = p.Previous with { Errors = 10 } });
        // Fewer errors is good news although the arrow points down
        Face(WidgetKind.Playback, less, WidgetSize.Large).Rows.Single(r => r.Name == "Playback errors").Should().Match<WidgetRow>(r => r.Sign == WidgetSign.Down && r.Tone == Tone.Good && r.Note == "was 10");
    }

    /// <summary>The line under the errors' bars is theirs: today's plays there would read as today's errors.</summary>
    [Fact]
    public void Todays_plays_stand_over_their_own_chart()
    {
        var medium = Face(WidgetKind.Playback).Chart!;
        medium.To.Should().StartWith("Today: ");
        var large = Face(WidgetKind.Playback, size: WidgetSize.Large);
        large.Under!.Label.Should().Be("Errors each day");
        large.Chart!.To.Should().Be("Today");
        large.Chart.Latest.Should().Be(medium.To);
    }

    [Fact]
    public void What_is_overdue_comes_first_and_opens_its_page()
    {
        var rows = Face(WidgetKind.Attention, size: WidgetSize.Large).Rows.ToList();
        rows[0].Should().Match<WidgetRow>(r => r.Sign == WidgetSign.Warning && r.Page == "/moderation/review");
        rows.Should().OnlyContain(r => r.Page != null && r.Page.StartsWith('/'));
        Face(WidgetKind.Attention, Answer("quiet")).Message!.Title.Should().Be("All clear");
        // A queue a newer server knows and this app does not is left to the admin's own page
        var newer = With<AttentionFigures>(WidgetKind.Attention, a => a with { Rows = [new AttentionRow("something-new", 9, false, null, 0)] });
        Face(WidgetKind.Attention, newer).Message!.Title.Should().Be("All clear");
    }

    [Fact]
    public void A_private_stream_has_no_name() =>
        Face(WidgetKind.Live, size: WidgetSize.Large).Rows.Select(r => r.Name).Should().Contain("Not public");

    [Fact]
    public void What_is_down_comes_first()
    {
        var face = Face(WidgetKind.Health, Answer("over"), WidgetSize.Large);
        // One of fifteen is down: the site is not
        face.Headline!.Should().Match<Headline>(h => h.Words && h.Number == "Partly down");
        var all = With<HealthFigures>(WidgetKind.Health, h => h with { Components = h.Components.Select(c => c with { State = HealthState.Major }).ToList() });
        Face(WidgetKind.Health, all).Headline!.Number.Should().Be("Down");
        face.Rows.First().Should().Match<WidgetRow>(r => r.Sign == WidgetSign.Cross && r.Tone == Tone.Bad);
    }

    [Fact]
    public void Past_what_is_included_it_warns()
    {
        var rows = Face(WidgetKind.Cloud, Answer("over"), WidgetSize.Large).Rows.ToList();
        rows[0].Should().Match<WidgetRow>(r => r.Tone == Tone.Bad && r.Sign == WidgetSign.Warning && r.Share == 1);
        rows.Select(r => r.Share).Should().BeInDescendingOrder();
    }

    [Fact]
    public void This_computers_own_imports_are_with_the_jobs()
    {
        var face = WidgetFaces.Of(WidgetKind.Jobs, WidgetSize.Large, Answer(), ToolsEnvironmentKind.Production, Now, new LocalImports(3, 1));
        face.Context.Should().Be("3 imports on this computer");
        face.Rows.First().Should().Match<WidgetRow>(r => r.Name == "This computer" && r.Value == "3" && r.Sign == WidgetSign.Warning);
        Face(WidgetKind.Jobs, size: WidgetSize.Large).Rows.Select(r => r.Name).Should().NotContain("This computer");
    }

    [Theory]
    [InlineData(7)]
    [InlineData(30)]
    [InlineData(90)]
    public void The_words_follow_the_period(int days)
    {
        var answer = new WidgetSnapshot(WidgetSummary.Parse(WidgetDemo.Summary("ok", Now, $"visits={days}&newsletter={days}&videos={days}")), Now, WidgetProblem.None, false);
        var visits = Face(WidgetKind.Visits, answer);
        visits.Chart.Should().BeOfType<LineChart>().Which.Values.Should().HaveCount(days);
        visits.Context.Should().StartWith($"Last {days} days");
        visits.Aside!.Caption.Should().Be($"on the {days} days before");
        Face(WidgetKind.Newsletter, answer, WidgetSize.Large).Stats[1].Label.Should().Be($"{days} days");
    }

    /// <summary>Nothing may reach past the panel: around it there is shadow only.</summary>
    [Theory]
    [InlineData("en-US", 1f)]
    [InlineData("en-US", 1.5f)]
    [InlineData("en-US", 2f)]
    [InlineData("ar", 1f)]
    [InlineData("ar", 1.5f)]
    [InlineData("ar", 2f)]
    public void Every_state_draws_at_every_size_and_scale(string culture, float scale)
    {
        CultureInfo.CurrentUICulture = new CultureInfo(culture);
        var snapshots = States.Select(Answer)
            .Concat(Enum.GetValues<WidgetProblem>().Select(p => new WidgetSnapshot(null, null, p, false))).Append(WidgetSnapshot.Loading).ToList();
        foreach (var kind in Kinds)
            foreach (var size in Sizes)
                foreach (var snapshot in snapshots)
                {
                    var face = Face(kind, snapshot, size, ToolsEnvironmentKind.Qa);
                    using var picture = WidgetPainter.Render(face, new WidgetLook(true, 1), scale);
                    var (width, height) = WidgetPainter.PictureOf(size);
                    if ((picture.Width, picture.Height) != ((int)Math.Round(width * scale), (int)Math.Round(height * scale))) Assert.Fail($"{kind} {size} at {scale} is {picture.Width} x {picture.Height}");
                    using var bitmap = SKBitmap.FromImage(picture);
                    // The panel fills its middle, and outside it there is only shadow: nothing coloured
                    if (bitmap.GetPixel(bitmap.Width / 2, bitmap.Height / 2).Alpha != 255) Assert.Fail($"{kind} {size} at {scale} has a hole");
                    for (var y = 0; y < bitmap.Height; y += 2)
                        foreach (var x in new[] { 1, (int)(WidgetPainter.Halo * scale) - 2, bitmap.Width - (int)(WidgetPainter.Halo * scale) + 1, bitmap.Width - 2 })
                            if (bitmap.GetPixel(x, y) is not { Red: 0, Green: 0, Blue: 0 }) Assert.Fail($"{kind} {size} {snapshot.Problem} at {scale} draws outside its panel at {x},{y}");
                }
    }

    /// <summary>The words for every state exist in both languages; a missing one would show its key.</summary>
    [Fact]
    public void Every_word_is_there_in_both_languages()
    {
        var used = Directory.GetFiles(Path.Combine(AppFolder(), "Widgets"), "*.cs").Concat(Directory.GetFiles(Path.Combine(AppFolder(), "Views"), "Widget*.cs"))
            .SelectMany(f => Regex.Matches(File.ReadAllText(f), "\"((?:Widget|Widgets|WidgetMenu|WidgetTray)_[A-Za-z0-9_]*)\"").Select(m => m.Groups[1].Value)).Distinct().ToList();
        used.Should().NotBeEmpty();
        var (en, ar) = (Strings("en"), Strings("ar"));
        // A name that ends in "_" is the first part of several
        used.Where(k => k.EndsWith('_') ? !en.Keys.Any(e => e.StartsWith(k, StringComparison.Ordinal)) : !en.ContainsKey(k) && !en.ContainsKey(k + "_Other")).Should().BeEmpty();
        var (english, arabic) = (Ours(en), Ours(ar));
        english.Keys.Should().BeEquivalentTo(arabic.Keys);
        foreach (var (key, forms) in english)
        {
            var places = Places(forms["Other"]);
            foreach (var (form, text) in forms.Concat(arabic[key]))
                // «يومان» and "a day" are words with the number in them
                if (form is "Zero" or "One" or "Two") Places(text).Should().BeSubsetOf(places, "{0} {1}", key, form);
                else Places(text).Should().Equal(places, "{0} {1}", key, form);
        }
        foreach (var (key, forms) in arabic.Where(f => f.Value.Count > 1)) forms.Keys.Should().Contain(["One", "Two", "Few", "Many", "Other"], key);

        static List<string> Places(string text) => Regex.Matches(text, @"\{\d\}").Select(m => m.Value).Order().ToList();
        static Dictionary<string, Dictionary<string, string>> Ours(Dictionary<string, string> all) => all.Where(e => e.Key.StartsWith("Widget", StringComparison.Ordinal))
            .GroupBy(e => Regex.Replace(e.Key, "_(Zero|One|Two|Few|Many|Other)$", "")).ToDictionary(g => g.Key, g => g.ToDictionary(e => e.Key == g.Key ? "Other" : e.Key[(g.Key.Length + 1)..], e => e.Value));
    }

    private static Dictionary<string, string> Strings(string language) =>
        XDocument.Load(Path.Combine(AppFolder(), "Strings", language, "Resources.resw")).Root!.Elements("data").ToDictionary(d => (string)d.Attribute("name")!, d => (string)d.Element("value")!);

    private static string AppFolder([CallerFilePath] string here = "") => Path.Combine(Path.GetDirectoryName(here)!, "..", "AlUmmahNow.VisualImporterUno");
}
