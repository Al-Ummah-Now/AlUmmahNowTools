using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AlUmmahNow.ToolsCore.Tenancy;

/// <summary>
/// One brand (a tenant of the platform) that staff can import for. Al Ummah Now is <see cref="DefaultId"/>; its files and
/// sign-in stay where they were before there were brands, and every other brand has its own place beside them.
/// </summary>
public sealed class ToolsBrand
{
    public const string DefaultId = "default";

    public ToolsBrand(string id, string nameEn, string nameAr, IReadOnlyList<ToolsEnvironment> environments)
    {
        Id = id;
        NameEn = nameEn;
        NameAr = nameAr;
        Environments = environments;
    }

    public string Id { get; }
    public string NameEn { get; }
    public string NameAr { get; }
    /// <summary>Only those the brand has every host and a sign-in client for; another brand's are never used in their place</summary>
    public IReadOnlyList<ToolsEnvironment> Environments { get; }

    public bool IsDefault => Id == DefaultId;

    public string Name(string language) => language == "ar" ? NameAr : NameEn;

    public ToolsEnvironment? Find(ToolsEnvironmentKind kind) => Environments.FirstOrDefault(e => e.Kind == kind);

    /// <summary>The environment asked for, or the brand's first when it has none of that kind.</summary>
    public ToolsEnvironment Open(ToolsEnvironmentKind kind) => Find(kind) ?? Environments[0];

    /// <summary>
    /// Where this brand keeps <paramref name="path"/>: Al Ummah Now's is the path itself, another brand's is
    /// <c>aun-tenants/&lt;id&gt;/</c> beside it (the layout of aun-core).
    /// </summary>
    public static string PathFor(string brandId, string path)
    {
        if (brandId == DefaultId) return path;
        if (!IsId(brandId)) throw new ArgumentException("Not a brand's ID", nameof(brandId));
        return Path.Combine(Path.GetDirectoryName(path) ?? "", "aun-tenants", brandId, Path.GetFileName(path));
    }

    /// <summary>The registry's rule; safe as a folder's name.</summary>
    public static bool IsId(string? id) => id is not null && Regex.IsMatch(id, @"\A[a-z][a-z0-9-]{1,30}\z", RegexOptions.CultureInvariant);
}

/// <summary>
/// The platform's brands, from <c>brands/brands.json</c> (a checked copy of AlUmmahNow's <c>packages/tenancy/brands.json</c>,
/// scripts/brands.mjs) and this app's sign-in clients, <c>brands/&lt;id&gt;/tools.json</c>.
/// </summary>
public static class ToolsBrands
{
    /// <summary>The shape of brands.json this app reads</summary>
    private const int Version = 1;

    /// <summary>The brands staff can open, Al Ummah Now first. One without a sign-in client here is not among them.</summary>
    public static IReadOnlyList<ToolsBrand> All { get; } = Parse(Resource("brands/brands.json")!, id => Resource($"brands/{id}/tools.json"));

    public static ToolsBrand Default { get; } = All[0];

    /// <summary>
    /// Choosing a brand, and naming the open one, wait for the approved design. Until this is on, the app opens Al Ummah Now
    /// only and looks as it did, however many brands the list has.
    /// </summary>
    public static bool ChooserApproved => false;

    /// <summary>What the app offers now.</summary>
    public static IReadOnlyList<ToolsBrand> Offered => ChooserApproved ? All : [Default];

    internal static IReadOnlyList<ToolsBrand> Parse(string brandsJson, Func<string, string?> toolsJson)
    {
        using var file = JsonDocument.Parse(brandsJson);
        var version = file.RootElement.GetProperty("version").GetInt32();
        if (version != Version) throw new InvalidDataException($"brands.json has shape {version}; this app reads {Version}");
        var brands = new List<ToolsBrand>();
        var owners = new Dictionary<string, string>();
        foreach (var entry in file.RootElement.GetProperty("brands").EnumerateArray())
        {
            var id = entry.GetProperty("id").GetString();
            if (!ToolsBrand.IsId(id)) throw new InvalidDataException($"brands.json: \"{id}\" is not a brand's ID");
            if (brands.Any(b => b.Id == id)) throw new InvalidDataException($"brands.json has {id} twice");
            var clients = Clients(toolsJson(id!));
            var environments = new List<ToolsEnvironment>();
            foreach (var kind in Enum.GetValues<ToolsEnvironmentKind>())
            {
                var name = kind.ToString().ToLowerInvariant();
                if (!entry.GetProperty("environments").TryGetProperty(name, out var environment)) continue;
                var hosts = environment.GetProperty("hosts");
                if (Host("auth") is not { } auth || Host("adminApi") is not { } admin || Host("api") is not { } api) continue;
                if (!clients.TryGetValue(name, out var client)) continue;
                environments.Add(new ToolsEnvironment(id!, kind, auth, client, admin, api) { AdminSite = Host("admin"), VideosSite = Host("web") });

                Uri? Host(string key)
                {
                    if (!hosts.TryGetProperty(key, out var value) || value.GetString() is not { Length: > 0 } host) return null;
                    if (!Uri.TryCreate("https://" + host, UriKind.Absolute, out var uri) || uri.Host != host || !uri.IsDefaultPort)
                        throw new InvalidDataException($"brands.json: {id} {name} {key} is not a host name");
                    // One brand's sign-in must never reach another's server
                    if (!owners.TryAdd(host, id!) && owners[host] != id) throw new InvalidDataException($"brands.json: {host} belongs to both {owners[host]} and {id}");
                    return uri;
                }
            }
            if (environments.Count > 0)
                brands.Add(new ToolsBrand(id!, Name("en"), Name("ar"), environments));

            string Name(string language) => entry.GetProperty("name").GetProperty(language).GetString() is { Length: > 0 } text ? text : throw new InvalidDataException($"brands.json: {id} has no {language} name");
        }
        var first = brands.Find(b => b.IsDefault) ?? throw new InvalidDataException("brands.json has no default brand this app can open");
        return brands.OrderBy(b => b != first).ToList();
    }

    private static Dictionary<string, string> Clients(string? json)
    {
        if (json is null) return [];
        using var file = JsonDocument.Parse(json);
        return file.RootElement.GetProperty("clients").EnumerateObject()
            .Where(c => Guid.TryParse(c.Value.GetString(), out _))
            .ToDictionary(c => c.Name, c => c.Value.GetString()!);
    }

    private static string? Resource(string name)
    {
        var assembly = Assembly.GetExecutingAssembly();
        // On Windows the build writes a folder's name with a backslash
        var found = assembly.GetManifestResourceNames().FirstOrDefault(n => n.Replace('\\', '/') == name);
        if (found is null) return null;
        using var reader = new StreamReader(assembly.GetManifestResourceStream(found)!);
        return reader.ReadToEnd();
    }
}
