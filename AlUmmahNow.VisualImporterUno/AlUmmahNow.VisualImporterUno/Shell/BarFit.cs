namespace AlUmmahNow.VisualImporterUno.Shell;

/// <summary>Which buttons of a bar stay in it and which go in its More menu.</summary>
internal static class BarFit
{
    /// <summary>
    /// How many of the <paramref name="extras"/>, from the first, stay in the bar. All of them when they take no more rows
    /// than the buttons that always stay and a More button would; otherwise as many as fit beside those without a further row.
    /// </summary>
    internal static int Shown(IReadOnlyList<double> always, IReadOnlyList<double> extras, double more, double width, double spacing)
    {
        if (extras.Count == 0) return 0;
        var fewest = Rows([.. always, more], width, spacing);
        if (Rows([.. always, .. extras], width, spacing) <= fewest) return extras.Count;
        for (var shown = extras.Count - 1; shown > 0; shown--)
            if (Rows([.. always, .. extras.Take(shown), more], width, spacing) <= fewest) return shown;
        return 0;
    }

    /// <summary>The rows a <see cref="WrapRow"/> makes of buttons this wide.</summary>
    internal static int Rows(IReadOnlyList<double> buttons, double width, double spacing)
    {
        var rows = 0;
        double x = 0;
        foreach (var button in buttons)
        {
            if (rows == 0 || x + button > width + 0.5)
            {
                rows++;
                x = 0;
            }
            x += button + spacing;
        }
        return rows;
    }
}
