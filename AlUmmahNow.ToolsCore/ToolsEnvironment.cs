using AlUmmahNow.ToolsCore.Tenancy;

namespace AlUmmahNow.ToolsCore;

/// <summary>Where the app signs in and which admin API it talks to.</summary>
public enum ToolsEnvironmentKind
{
    Production,
    Stage,
    Qa,
}

/// <summary>
/// One environment of one brand: the Auth issuer, the Admin Tools (desktop) client registered there (wiki
/// TOOLS-ADMIN TA-2; a public PKCE client on a loopback redirect), the admin API, and the videos API whose TUS
/// endpoint (<c>/api/videos/tus</c>) takes the files of an import. The hosts are brands/brands.json's.
/// </summary>
public sealed record ToolsEnvironment(string BrandId, ToolsEnvironmentKind Kind, Uri Issuer, string ClientId, Uri AdminApi, Uri VideosApi)
{
    /// <summary>The admin website, for "Open in admin"; null when the brand has none.</summary>
    public Uri? AdminSite { get; init; }

    /// <summary>The public videos site, for the pictures of public videos; null when the brand has none.</summary>
    public Uri? VideosSite { get; init; }

    // Al Ummah Now's. Production and stage share the client row (the same Auth migration), QA has its own.
    public static ToolsEnvironment Production => For(ToolsEnvironmentKind.Production);
    public static ToolsEnvironment Stage => For(ToolsEnvironmentKind.Stage);
    public static ToolsEnvironment Qa => For(ToolsEnvironmentKind.Qa);

    public static IReadOnlyList<ToolsEnvironment> All => ToolsBrands.Default.Environments;

    /// <summary>Al Ummah Now's environment, whose app this is; a brand's is <see cref="ToolsBrand.Find"/>.</summary>
    public static ToolsEnvironment For(ToolsEnvironmentKind kind) => All.First(e => e.Kind == kind);

    /// <summary>Each environment of each brand keeps its own tokens: a QA account never signs in to production.</summary>
    public string StoreName => (BrandId == ToolsBrand.DefaultId ? "tools-" : "tools-" + BrandId + "-") + Kind.ToString().ToLowerInvariant();
}
