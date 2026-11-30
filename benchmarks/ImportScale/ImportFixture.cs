namespace ImportScale;

internal static class ImportFixture
{
    public static void Create(string folder, int count)
    {
        var thumbs = Directory.CreateDirectory(Path.Combine(folder, ".thumbs")).FullName;
        // Valid 1×1 PNG, shared across fixtures. The video payloads deliberately require no codec.
        var image = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+a75cAAAAASUVORK5CYII=");
        for (var index = 0; index < count; index++)
        {
            var name = $"video-{index:D6}";
            var path = Path.Combine(folder, name);
            File.WriteAllText(path + ".mp4", name);
            File.WriteAllText(path + ".en.vtt", "WEBVTT\n\n00:00.000 --> 00:01.000\nCaption\n");
            File.WriteAllText(path + ".chapters.txt", "0:00 Introduction");
            File.WriteAllText(path + ".json", """{"title":"Fixture"}""");
            File.WriteAllText(path + ".info.json", """{"description":"Fixture"}""");
            File.WriteAllBytes(Path.Combine(thumbs, name + ".png"), image);
        }
    }
}
