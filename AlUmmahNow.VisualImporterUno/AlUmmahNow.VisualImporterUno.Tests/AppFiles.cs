using System.Xml.Linq;

namespace AlUmmahNow.VisualImporterUno.Tests;

/// <summary>The app's own XAML, for tests of what is in it.</summary>
internal static class AppFiles
{
    private static readonly Lazy<string> Folder = new(() =>
    {
        for (var up = new DirectoryInfo(AppContext.BaseDirectory); up is not null; up = up.Parent)
            if (Path.Combine(up.FullName, "AlUmmahNow.VisualImporterUno") is var app && File.Exists(Path.Combine(app, "App.xaml"))) return app;
        throw new DirectoryNotFoundException("The app's folder");
    });

    private static readonly Lazy<IReadOnlyList<(string Name, XElement Root)>> Files = new(() =>
        new[] { "Views", "Shell", "Guide" }
            .SelectMany(folder => Directory.EnumerateFiles(Path.Combine(Folder.Value, folder), "*.xaml"))
            .Order(StringComparer.Ordinal)
            .Select(file => (Path.GetFileNameWithoutExtension(file), XDocument.Load(file).Root!)).ToList());

    public static IReadOnlyList<(string Name, XElement Root)> Xaml() => Files.Value;

    public static IEnumerable<(string Name, string Text)> Code() =>
        new[] { "Views", "Shell", "Guide", "Widgets" }
            .SelectMany(folder => Directory.EnumerateFiles(Path.Combine(Folder.Value, folder), "*.cs"))
            .Select(file => (Path.GetFileName(file), File.ReadAllText(file)));
}
