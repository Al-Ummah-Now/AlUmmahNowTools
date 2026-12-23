using System.Globalization;
using System.Xml.Linq;
using FluentAssertions;
using Xunit;

namespace AlUmmahNow.VisualImporterUno.Tests;

/// <summary>The words of a filled gold button are readable in every state and both themes, and there is one style that says how.</summary>
public sealed class FilledButtonTests
{
    private const string Shared = "ToolsPrimaryButton";
    private static readonly XNamespace Ui = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    private static readonly XNamespace X = "http://schemas.microsoft.com/winfx/2006/xaml";
    private static readonly string App = FindApp();
    private static readonly List<(string File, XElement Style)> Styles = Xaml().SelectMany(f => f.Root.Descendants(Ui + "Style").Select(s => (f.File, s))).ToList();

    // Focused keeps the colours of the state it is in and gets the system's ring around it
    [Theory]
    [InlineData("Default", "Normal")]
    [InlineData("Default", "PointerOver")]
    [InlineData("Default", "Pressed")]
    [InlineData("Default", "Disabled")]
    [InlineData("Light", "Normal")]
    [InlineData("Light", "PointerOver")]
    [InlineData("Light", "Pressed")]
    [InlineData("Light", "Disabled")]
    public void Its_words_have_a_contrast_of_4_5_or_more(string theme, string state)
    {
        var style = Styles.Single(s => Key(s.Style) == Shared).Style;
        var shown = style.Descendants(Ui + "VisualState").Single(s => (string?)s.Attribute(X + "Name") == state);
        string Brush(string property) =>
            (string?)shown.Descendants(Ui + "Setter").SingleOrDefault(s => (string?)s.Attribute("Target") == "Face." + property)?.Attribute("Value")
            ?? Value(style, property)!;
        Contrast(Colour(theme, Brush("Foreground")), Colour(theme, Brush("Background"))).Should().BeGreaterThanOrEqualTo(4.5);
    }

    [Fact]
    public void Every_state_but_the_resting_one_says_both_its_fill_and_its_words()
    {
        var states = Styles.Single(s => Key(s.Style) == Shared).Style.Descendants(Ui + "VisualState").ToList();
        states.Select(s => (string?)s.Attribute(X + "Name")).Should().Equal("Normal", "PointerOver", "Pressed", "Disabled");
        foreach (var state in states.Skip(1))
            state.Descendants(Ui + "Setter").Select(s => (string?)s.Attribute("Target")).Should().Contain(["Face.Background", "Face.Foreground"]);
    }

    [Fact]
    public void Every_other_filled_button_is_the_shared_one_with_other_measures()
    {
        Styles.Where(s => (string?)s.Style.Attribute("TargetType") == "Button" && IsGold(Value(s.Style, "Background"))).Select(s => Key(s.Style)).Should().Equal(Shared);
        Xaml().SelectMany(f => f.Root.Descendants(Ui + "Button")).Where(b => IsGold((string?)b.Attribute("Background"))).Should().BeEmpty();

        var based = Styles.Where(s => ((string?)s.Style.Attribute("BasedOn"))?.Contains(Shared + "}") == true).ToList();
        based.Select(s => Key(s.Style)).Should().BeEquivalentTo("ToolsDialogDefaultButton", "PrimaryAction", "SegmentSelectedButton");
        foreach (var (file, style) in based)
            foreach (var property in new[] { "Background", "Foreground", "Template" })
                Value(style, property).Should().BeNull($"{Key(style)} in {file} would no longer have the shared states");
    }

    private static bool IsGold(string? value) => value is not null && (value.Contains("FanousPrimaryBrush") || value.EndsWith("F4AE3A", StringComparison.OrdinalIgnoreCase));

    private static string? Key(XElement style) => (string?)style.Attribute(X + "Key");

    private static string? Value(XElement style, string property) => style.Elements(Ui + "Setter").SingleOrDefault(s => (string?)s.Attribute("Property") == property) is { } setter
        ? (string?)setter.Attribute("Value") ?? setter.ToString()
        : null;

    /// <summary>What a {ThemeResource FanousSomethingBrush} is in a theme.</summary>
    private static string Colour(string theme, string resource)
    {
        var name = resource.Replace("{ThemeResource ", "").TrimEnd('}');
        var themes = XDocument.Load(Path.Combine(App, "Themes", "Fawanees", "Fanous.Colors.xaml")).Descendants(Ui + "ResourceDictionary");
        var palette = themes.Single(d => Key(d) == theme);
        var brush = palette.Elements(Ui + "SolidColorBrush").Single(b => Key(b) == name);
        var colour = ((string)brush.Attribute("Color")!).Replace("{StaticResource ", "").TrimEnd('}');
        var hex = palette.Elements(Ui + "Color").Single(c => Key(c) == colour).Value;
        hex.Should().StartWith("#FF", "a colour one can see through has no contrast of its own");
        return hex[3..];
    }

    /// <summary>WCAG 2's contrast of two colours.</summary>
    private static double Contrast(string one, string other)
    {
        static double Light(string hex)
        {
            var parts = Enumerable.Range(0, 3).Select(i => int.Parse(hex.AsSpan(i * 2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture) / 255d)
                .Select(c => c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4)).ToArray();
            return 0.2126 * parts[0] + 0.7152 * parts[1] + 0.0722 * parts[2];
        }

        var (a, b) = (Light(one), Light(other));
        return (Math.Max(a, b) + 0.05) / (Math.Min(a, b) + 0.05);
    }

    private static IEnumerable<(string File, XElement Root)> Xaml() => Directory.EnumerateFiles(App, "*.xaml", SearchOption.AllDirectories)
        .Select(f => Path.GetRelativePath(App, f))
        .Where(f => !f.StartsWith("bin" + Path.DirectorySeparatorChar) && !f.StartsWith("obj" + Path.DirectorySeparatorChar))
        .Select(f => (f, XDocument.Load(Path.Combine(App, f)).Root!));

    private static string FindApp()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
        {
            var app = Path.Combine(folder.FullName, "AlUmmahNow.VisualImporterUno");
            if (File.Exists(Path.Combine(app, "Themes", "Tools.Styles.xaml"))) return app;
        }

        throw new DirectoryNotFoundException("The app's folder is not above the tests");
    }
}
