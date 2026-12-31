using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace AlUmmahNow.VisualImporterUno.Guide;

/// <summary>
/// The guide of the app: Guide/guide.json, in English and Arabic, inside the app so it works offline. A text there is either a
/// pair [English, Arabic] or "@Key", the app's own string; "{Key}" inside a text is the app's own label, shown in quotes. The
/// guide so never names a button by another name than the button has. GuideCompleteTests checks that every page, control and
/// state of the app has its entry (docs/GUIDE.md).
/// </summary>
public sealed class GuideBook
{
    private static readonly Lazy<GuideBook> Loaded = new(() => Parse(ReadOwn("Guide.guide.json"), Strings("en"), Strings("ar")));
    private static readonly Regex Token = new(@"\{([A-Za-z][\w./-]*)\}");
    private static readonly Regex Hole = new(@"\{\d+(?:[^}]*)?\}");

    private readonly Dictionary<string, GuideTopic> _byId;

    private GuideBook(GuideFile file, IReadOnlyDictionary<string, string> english, IReadOnlyDictionary<string, string> arabic)
    {
        (Sections, Topics, English, Arabic) = (file.Sections, file.Topics, english, arabic);
        _byId = Topics.GroupBy(t => t.Id).ToDictionary(g => g.Key, g => g.First());
    }

    public static GuideBook Current => Loaded.Value;

    public IReadOnlyList<GuideSection> Sections { get; }
    /// <summary>In reading order.</summary>
    public IReadOnlyList<GuideTopic> Topics { get; }

    /// <summary>The strings of the app, by key as in Resources.resw ("Import_Scan.Content").</summary>
    internal IReadOnlyDictionary<string, string> English { get; }
    internal IReadOnlyDictionary<string, string> Arabic { get; }

    public GuideTopic? Find(string id) => _byId.GetValueOrDefault(id);

    public IEnumerable<GuideTopic> In(string section) => Topics.Where(t => t.Section == section);

    /// <summary>A text of the guide in one language.</summary>
    public string Text(GuideText? text, bool arabic)
    {
        if (text is null) return "";
        // On a line of its own, also what the app says in the middle of one ("checking the file")
        if (text.Key is { } key) return Label(key, arabic) is [var first, .. var rest] ? char.ToUpperInvariant(first) + rest : "";
        return Token.Replace(arabic ? text.Arabic : text.English, m => arabic ? $"«{Label(m.Groups[1].Value, true)}»" : $"“{Label(m.Groups[1].Value, false)}”");
    }

    /// <summary>The app's own string, as the guide quotes it: a number or name it is filled with is an ellipsis; the key when there is none.</summary>
    public string Label(string key, bool arabic) => Own(key, arabic) is { } own ? Hole.Replace(own, "…").TrimEnd(':', ' ') : key;

    /// <summary>The string under its key, or for a control's x:Uid the words on that control.</summary>
    internal string? Own(string key, bool arabic)
    {
        var strings = arabic ? Arabic : English;
        foreach (var name in Names(key))
            if (strings.TryGetValue(name, out var value) && value.Length > 0) return value;
        return null;
    }

    internal static IEnumerable<string> Names(string key) =>
        [key, key.Replace('/', '.'), key + ".Text", key + ".Content", key + ".Header", key + ".Label", key + "_Other", key + ".PlaceholderText"];

    internal static GuideBook Parse(Stream json, IReadOnlyDictionary<string, string> english, IReadOnlyDictionary<string, string> arabic) =>
        new(JsonSerializer.Deserialize(json, GuideJson.Default.GuideFile) ?? throw new InvalidDataException("The guide is empty"), english, arabic);

    private static Dictionary<string, string> Strings(string language)
    {
        using var file = ReadOwn($"Strings.{language}.resw");
        return XDocument.Load(file).Root!.Elements("data").ToDictionary(d => (string)d.Attribute("name")!, d => (string?)d.Element("value") ?? "");
    }

    private static Stream ReadOwn(string name) =>
        Assembly.GetExecutingAssembly().GetManifestResourceStream(name) ?? throw new FileNotFoundException("Not in this build: " + name);
}

public sealed partial record GuideFile(GuideSection[] Sections, GuideTopic[] Topics);

public sealed partial record GuideSection(string Id, GuideText Title);

/// <summary>One page of the guide.</summary>
/// <remarks>Lists that may be left out have a setter: the generated reader gives every init property a value, null when there is none.</remarks>
public sealed partial record GuideTopic
{
    public required string Id { get; init; }
    public required string Section { get; init; }
    /// <summary>The code of its symbol, as "E777"</summary>
    public required string Icon { get; init; }
    public required GuideText Title { get; init; }
    public required GuideText What { get; init; }
    public GuideText? When { get; init; }
    /// <summary>Where in the app it is: <see cref="Shell.AppLink"/>s</summary>
    public string[] Opens { get; set; } = [];
    /// <summary>"super-admin" or "windows", when not everyone has it</summary>
    public string? Needs { get; init; }
    public string[] Covers { get; set; } = [];
    public required GuidePart[] Parts { get; init; }
    /// <summary>Topics to read next, by id</summary>
    public string[] See { get; set; } = [];
    /// <summary>Other words people search for, in either language</summary>
    public string[] Words { get; set; } = [];

    [JsonIgnore]
    public string Glyph => ((char)Convert.ToInt32(Icon, 16)).ToString();

    [JsonIgnore]
    public IEnumerable<GuideItem> Items => Parts.SelectMany(p => p.Items);
}

public enum GuidePartKind { Steps, Options, States, Notes, Files, Compare }

public sealed partial record GuidePart
{
    public required string Id { get; init; }
    public required GuidePartKind Kind { get; init; }
    public required GuideText Title { get; init; }
    public GuideText? Intro { get; init; }
    public required GuideItem[] Items { get; init; }
}

public sealed partial record GuideItem
{
    /// <summary>For links to it, "topic:item"</summary>
    public string? Id { get; init; }
    public GuideText? Name { get; init; }
    public GuideText? Text { get; init; }
    public GuideText? Default { get; init; }
    /// <summary>What to do about a state</summary>
    public GuideText? Do { get; init; }
    /// <summary>In a comparison: about Import, and about Channel folders</summary>
    public GuideText? A { get; init; }
    public GuideText? B { get; init; }
    /// <summary>Names of files and folders as they are typed, a line each</summary>
    public string? Code { get; init; }
    /// <summary>The messages of the app this explains, by key</summary>
    public string[] Messages { get; set; } = [];
    /// <summary>What of the app it explains besides the strings it quotes; read by GuideCompleteTests</summary>
    public string[] Covers { get; set; } = [];
}

/// <summary>["English", "Arabic"], or "@Key" for a string the app already has.</summary>
[JsonConverter(typeof(GuideTextConverter))]
public sealed partial record GuideText(string? Key, string English, string Arabic);

internal sealed class GuideTextConverter : JsonConverter<GuideText>
{
    public override GuideText Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String)
            return reader.GetString() is ['@', .. var key] ? new(key, "", "") : throw new JsonException("One language only: a text is a pair, or @Key");
        if (reader.TokenType != JsonTokenType.StartArray) throw new JsonException("A text is a pair, or @Key");
        reader.Read();
        var english = reader.GetString();
        reader.Read();
        var arabic = reader.GetString();
        reader.Read();
        if (reader.TokenType != JsonTokenType.EndArray || string.IsNullOrWhiteSpace(english) || string.IsNullOrWhiteSpace(arabic))
            throw new JsonException("A text needs both languages: " + english + arabic);
        return new(null, english, arabic);
    }

    public override void Write(Utf8JsonWriter writer, GuideText value, JsonSerializerOptions options)
    {
        if (value.Key is not null)
        {
            writer.WriteStringValue("@" + value.Key);
            return;
        }
        writer.WriteStartArray();
        writer.WriteStringValue(value.English);
        writer.WriteStringValue(value.Arabic);
        writer.WriteEndArray();
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(GuideFile))]
internal sealed partial class GuideJson : JsonSerializerContext;
