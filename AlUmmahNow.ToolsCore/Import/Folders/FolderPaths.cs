using System.Text;

namespace AlUmmahNow.ToolsCore.Import.Folders;

public enum FolderOverlap
{
    None,
    Same,
    /// <summary>The folder is inside the other pair's</summary>
    Inside,
    /// <summary>The other pair's folder is inside this one</summary>
    Around,
}

/// <summary>Whether two folders share files, however their paths are written.</summary>
public static class FolderPaths
{
    private static readonly StringComparison Comparison = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;

    public static FolderOverlap Compare(string folder, string other, Sources.SourceAccess? source = null)
    {
        source ??= Sources.SourceAccess.Default;
        // A mapped drive and its network path are one place
        var pairs = from a in source.Candidates(folder).Select(Real) from b in source.Candidates(other).Select(Real) select CompareReal(a, b);
        return pairs.FirstOrDefault(overlap => overlap != FolderOverlap.None);
    }

    private static FolderOverlap CompareReal(string a, string b) =>
        a.Equals(b, Comparison) ? FolderOverlap.Same
        : a.StartsWith(WithEnd(b), Comparison) ? FolderOverlap.Inside
        : b.StartsWith(WithEnd(a), Comparison) ? FolderOverlap.Around
        : FolderOverlap.None;

    private static string WithEnd(string folder) => Path.EndsInDirectorySeparator(folder) ? folder : folder + Path.DirectorySeparatorChar;

    /// <summary>The folder without links on its way, and without a separator at its end.</summary>
    internal static string Real(string folder)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        var root = Path.GetPathRoot(full) ?? "";
        var real = root;
        var links = 0;
        var rest = new Queue<string>(full[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries));
        while (rest.TryDequeue(out var part))
        {
            real = Path.Combine(real, part);
            string? target = null;
            try { target = new DirectoryInfo(real).LinkTarget; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            if (target is null || ++links > 40) continue;
            var to = Path.GetFullPath(target, Path.GetDirectoryName(real)!);
            var toRoot = Path.GetPathRoot(to) ?? "";
            rest = new Queue<string>(to[toRoot.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries).Concat(rest));
            real = toRoot;
        }
        // macOS may hand out one name in two spellings
        return Path.TrimEndingDirectorySeparator(real).Normalize(NormalizationForm.FormC);
    }
}
