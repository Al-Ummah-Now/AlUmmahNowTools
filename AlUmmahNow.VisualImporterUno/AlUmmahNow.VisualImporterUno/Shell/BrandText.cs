namespace AlUmmahNow.VisualImporterUno.Shell;

/// <summary>The open brand's name in what the app says, once there is a choice of brand; without one every text stays as it is.</summary>
internal static class BrandText
{
    public static string With(string text, string? brand) => brand is null ? text : Loc.Format("Brand_For", text, brand);

    /// <summary>Every question names the brand it is about, on a line of its own above what happens.</summary>
    public static ConfirmRequest With(ConfirmRequest request, string? brand) =>
        brand is null ? request : request with { Lines = [Loc.Format("Brand_Open", brand), .. request.Lines] };
}
