using AlUmmahNow.ToolsCore.Import;
using Xunit;

namespace AlUmmahNow.ToolsCore.Tests;

public sealed class DubDetectionTests
{
    [Theory]
    [InlineData("x.en-US.mp4", "en-US")]
    [InlineData("x.EN-us.mkv", "en-US")]
    [InlineData("x.pt_BR.m4a", "pt-BR")]
    [InlineData("x.ar.mp4", "ar")]
    [InlineData("x.part2.mp4", null)]
    [InlineData("x.final.mp4", null)]
    [InlineData("x.v2.mp4", null)]
    [InlineData("x.1080p.mp4", null)]
    public void DetectsCultureTags(string name, string? expected)
    {
        var folder = Temp.Folder();
        try
        {
            Temp.Write(folder, "x.mp4", "");
            Temp.Write(folder, name, "");
            var scan = FolderScanner.Scan(folder, false, null);
            if (expected is null)
            {
                Assert.Equal(2, scan.Videos.Count);
                Assert.All(scan.Videos, video => Assert.Empty(video.Dubs));
                return;
            }

            var dub = Assert.Single(Assert.Single(scan.Videos).Dubs);
            Assert.Equal(expected, dub.Language);
            Assert.Equal(name, Path.GetFileName(dub.Path));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void UsesTheLongestOwnerAndKeepsCaptions()
    {
        var folder = Temp.Folder();
        try
        {
            foreach (var name in new[] { "x.mp4", "x.part2.mp4", "x.part2.en-US.mp4", "x.part2.en-US.wav", "x.part2.en-US.srt", "orphan.ar.mp4" })
                Temp.Write(folder, name, "");

            var scan = FolderScanner.Scan(folder, false, null);
            var owner = Assert.Single(scan.Videos, video => video.FileName == "x.part2.mp4");
            Assert.Equal("x.part2.en-US.mp4", Path.GetFileName(Assert.Single(owner.Dubs).Path));
            Assert.Equal("en-us", Assert.Single(owner.Captions).Language);
            Assert.Contains(owner.Notes, note => note.Code == ScanNoteCode.DubLanguageTwice);
            Assert.Contains(Assert.Single(scan.Videos, video => video.FileName == "orphan.ar.mp4").Notes,
                note => note.Code == ScanNoteCode.DubWithoutVideo);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void SkipsADubMatchingTheOriginalLanguage()
    {
        var folder = Temp.Folder();
        try
        {
            Temp.Write(folder, "x.mp4", "");
            Temp.Write(folder, "x.json", """{ "language": "en-us" }""");
            Temp.Write(folder, "x.en-US.mp4", "");
            var owner = Assert.Single(FolderScanner.Scan(folder, false, null).Videos);
            Assert.Empty(owner.Dubs);
            Assert.Contains(owner.Notes, note => note.Code == ScanNoteCode.DubMatchesOriginal);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }
}
