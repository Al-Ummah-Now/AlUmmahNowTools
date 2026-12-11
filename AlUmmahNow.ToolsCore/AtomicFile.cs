using System.Globalization;

namespace AlUmmahNow.ToolsCore;

/// <summary>
/// Writes a file whole or not at all: beside it first, under a name no other save has, of this process or another copy's
/// (Tools #89), then in its place. When that fails nothing is left beside it.
/// </summary>
internal static class AtomicFile
{
    private static long _saves;

    public static void Write(string path, string text) => WriteWith(path, temp => File.WriteAllText(temp, text));

    public static void WriteBytes(string path, byte[] bytes) => WriteWith(path, temp => File.WriteAllBytes(temp, bytes));

    /// <summary>
    /// Reads all bytes while allowing overlapping atomic replacements (<c>File.Move(..., overwrite: true)</c>) on Windows.
    /// Returns null if the file does not exist.
    /// </summary>
    public static byte[]? TryReadBytes(string path)
    {
        try
        {
            using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            using var buffer = new MemoryStream(stream.CanSeek && stream.Length is > 0 and <= int.MaxValue ? (int)stream.Length : 0);
            stream.CopyTo(buffer);
            return buffer.ToArray();
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }
    }

    private static void WriteWith(string path, Action<string> write)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = $"{path}.{Environment.ProcessId.ToString(CultureInfo.InvariantCulture)}-{Interlocked.Increment(ref _saves).ToString(CultureInfo.InvariantCulture)}.tmp";
        try
        {
            write(temp);
            File.Move(temp, path, overwrite: true);
        }
        catch
        {
            try { File.Delete(temp); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            throw;
        }
    }
}
