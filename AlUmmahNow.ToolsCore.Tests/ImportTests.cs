using System.Collections.Concurrent;
using System.ComponentModel;
using System.Net;
using System.Security.Cryptography;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AlUmmahNow.ToolsCore.Import;
using Xunit;

namespace AlUmmahNow.ToolsCore.Tests;

internal static class Temp
{
    public static string Folder()
    {
        var dir = Path.Combine(Path.GetTempPath(), "aun-import-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    public static string Folder(string path)
    {
        Directory.CreateDirectory(path);
        return path;
    }

    public static string Write(string dir, string name, string text)
    {
        var path = Path.Combine(dir, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text, new UTF8Encoding(false));
        return path;
    }

    /// <summary>
    /// A script that is then started. Another process writes it: while this one does, a test that starts a program at that moment hands
    /// its copy the file open for writing, and until that is gone Linux starts no such script ("Text file busy").
    /// </summary>
    public static void Script(string path, string text)
    {
        var start = new System.Diagnostics.ProcessStartInfo("/bin/sh") { UseShellExecute = false };
        foreach (var a in (string[])["-c", "cat \"$1\" > \"$2\" && chmod 700 \"$2\"", "sh", Write(Folder(), "script", text), path]) start.ArgumentList.Add(a);
        using var process = System.Diagnostics.Process.Start(start)!;
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
    }

    public static string Sha(string path) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();

    public static string YtDlpInfo(string dir)
    {
        var path = Path.Combine(dir, "lesson.INFO.JSON");
        File.Copy(Path.Combine(AppContext.BaseDirectory, "fixtures", "lesson.info.json"), path);
        return path;
    }

    public static string Bytes(string dir, string name, int length, int seed = 1)
    {
        var path = Path.Combine(dir, name);
        var data = new byte[length];
        new Random(seed).NextBytes(data);
        File.WriteAllBytes(path, data);
        return path;
    }

    public static FileStream Sparse(string path, long size)
    {
        var file = File.Create(path);
        try
        {
            // NTFS needs an explicit sparse attribute before SetLength can leave a hole.
            const uint SetSparse = 0x000900C4;
            if (OperatingSystem.IsWindows() &&
                !DeviceIoControl(file.SafeFileHandle, SetSparse, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero))
                throw new Win32Exception(Marshal.GetLastPInvokeError());

            file.SetLength(size);
            return file;
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(Microsoft.Win32.SafeHandles.SafeFileHandle file, uint controlCode,
        IntPtr input, uint inputSize, IntPtr output, uint outputSize, out uint returned, IntPtr overlapped);

    /// <summary>The limit is for a condition that never comes: one save of a queue can take seconds while the disk is busy.</summary>
    public static async Task WaitUntil(Func<bool> condition, int ms = 60_000)
    {
        var until = DateTime.UtcNow.AddMilliseconds(ms);
        while (!condition())
        {
            if (DateTime.UtcNow > until) throw new TimeoutException("The condition was not met in time");
            await Task.Delay(10);
        }
    }
}

public class FolderScannerTests
{
    [Fact]
    public void Pairs_each_video_with_its_sidecars_and_merges_csv_then_json_metadata()
    {
        var dir = Temp.Folder();
        Temp.Bytes(dir, "lesson-01.mp4", 100);
        Temp.Write(dir, "lesson-01.ar.srt", "1\n00:00:00,000 --> 00:00:01,000\nالسلام عليكم\n");
        Temp.Write(dir, "lesson-01.EN.vtt", "WEBVTT\n");
        Temp.Write(dir, "lesson-01.chapters.json", "[{\"start\":0,\"title\":\"Intro\"}]");
        Temp.Bytes(dir, "lesson-01.jpg", 10);
        Temp.Write(dir, "lesson-01.json", "{\"title\":{\"en\":\"Lesson one\",\"ar\":\"الدرس الأول\"},\"tags\":[\"fiqh\",\"Fiqh\"],\"visibility\":\"Unlisted\"}");
        Temp.Bytes(dir, "talk.mp4", 50);
        Temp.Bytes(dir, "talk.part2.mov", 50);
        Temp.Write(dir, "talk.part2.en.srt", "1\n");
        Temp.Write(dir, "notes.txt", "not a sidecar");
        Temp.Write(dir, "metadata.csv",
            "File,Title,Title_AR,Tags,Visibility,Publish_At,Playlist\n" +
            "lesson-01.mp4,From CSV,,csv-tag,private,,\n" +
            "talk,\"Talk, part one\",محاضرة,\"عقيدة، توحيد\",public,2026-12-01T09:00:00Z,pl_1\n");

        var result = FolderScanner.Scan(dir, includeSubfolders: false, batchLanguage: null);

        Assert.Empty(result.Notes);
        Assert.Equal(new[] { "lesson-01.mp4", "talk.mp4", "talk.part2.mov" }, result.Videos.Select(v => v.FileName));
        var lesson = result.Videos[0];
        Assert.Equal(new[] { "ar", "en" }, lesson.Captions.Select(c => c.Language).OrderBy(l => l));
        Assert.EndsWith("lesson-01.chapters.json", lesson.ChaptersPath);
        Assert.EndsWith("lesson-01.jpg", lesson.ThumbnailPath);
        Assert.Equal("Lesson one", lesson.Metadata.Title);
        Assert.Equal("الدرس الأول", lesson.Metadata.TitleAr);
        Assert.Equal(new[] { "fiqh" }, lesson.Metadata.Tags);
        // The per-video JSON wins over the folder's CSV
        Assert.Equal("unlisted", lesson.Metadata.Visibility);
        Assert.Equal("video/mp4", lesson.MimeType);

        var talk = result.Videos[1];
        Assert.Empty(talk.Captions);
        Assert.Equal("Talk, part one", talk.Metadata.Title);
        Assert.Equal("محاضرة", talk.Metadata.TitleAr);
        Assert.Equal(new[] { "عقيدة", "توحيد" }, talk.Metadata.Tags);
        Assert.Equal("2026-12-01T09:00:00.000Z", talk.Metadata.PublishAt);
        Assert.Equal("pl_1", talk.Metadata.PlaylistId);

        // "talk.part2.en.srt" belongs to "talk.part2.mov", the longer name
        var part2 = result.Videos[2];
        Assert.Equal("en", Assert.Single(part2.Captions).Language);
        Assert.Equal("talk.part2", part2.Metadata.Title);
        Assert.Equal("video/quicktime", part2.MimeType);
    }

    [Fact]
    public void A_caption_without_a_language_takes_the_videos_then_its_texts_then_the_batchs_and_otherwise_is_noted()
    {
        var dir = Temp.Folder();
        Temp.Bytes(dir, "a.mp4", 10);
        Temp.Write(dir, "a.srt", "1\n");
        Temp.Write(dir, "a.json", "{\"language\":\"ar\"}");
        Temp.Bytes(dir, "b.mp4", 10);
        Temp.Write(dir, "b.vtt", "WEBVTT\n\n00:00 --> 00:01\nHi");
        Temp.Write(dir, "b.en.vtt", "WEBVTT\n\n00:00 --> 00:01\nHi");

        var withBatch = FolderScanner.Scan(dir, false, batchLanguage: "en");
        Assert.Equal("ar", Assert.Single(withBatch.Videos[0].Captions).Language);
        var b = withBatch.Videos[1];
        Assert.Equal("en", Assert.Single(b.Captions).Language);
        Assert.EndsWith("b.en.vtt", Assert.Single(b.Captions).Path);
        Assert.Empty(b.Notes);

        var without = FolderScanner.Scan(dir, false, batchLanguage: null);
        Assert.Contains(without.Videos[1].Notes, n => n.Code == ScanNoteCode.CaptionLanguageUnknown && n.Detail == "b.vtt");
        Assert.Equal(new[] { "b.vtt" }, without.Videos[1].UnlabelledCaptionPaths.Select(Path.GetFileName));

        // Its text before the batch's language
        Temp.Write(dir, "b.vtt", CaptionLanguageTests.ArabicSrt);
        var detected = FolderScanner.Scan(dir, false, batchLanguage: "en").Videos[1];
        Assert.Equal(new[] { ("ar", true), ("en", false) }, detected.Captions.Select(c => (c.Language, c.Detected)).OrderBy(c => c.Language));
        Assert.Empty(detected.UnlabelledCaptionPaths);
    }

    [Theory]
    [InlineData("talk.vtt", "\uFEFFWEBVTT\r\n\r\nNOTE Exported captions\r\n\r\n7\r\n00:00.000 --> 00:05.000\r\n مرحبًا \r\n", false)]
    [InlineData("talk.srt", "1\n00:00:00,000 --> 00:00:05,000\nمرحبًا\n", false)]
    [InlineData("talk.sbv", "0:00:00.000,0:00:05.000\nمرحبًا\n", false)]
    [InlineData("talk.vtt", "WEBVTT\n\n00:00.000 --> 00:05.000\nأهلًا\n", true)]
    [InlineData("talk.ar.srt", "1\n00:00:01,000 --> 00:00:05,000\nمرحبًا\n", true)]
    [InlineData("talk.vtt", "WEBVTT\n\n00:00.000 --> 00:05.000 align:start\nمرحبًا\n", true)]
    public void Prefers_the_tagged_caption_and_warns_only_when_cues_differ(string other, string content, bool conflict)
    {
        var dir = Temp.Folder();
        Temp.Bytes(dir, "talk.mp4", 10);
        // For two explicitly tagged tracks, the sorted path breaks the tie.
        var primary = other == "talk.ar.srt" ? other : "talk.ar.vtt";
        var webVtt = "WEBVTT\n\n00:00:00.000 --> 00:00:05.000\nمرحبًا\n";
        Temp.Write(dir, "talk.ar.vtt", webVtt);
        Temp.Write(dir, other, content);
        Temp.Write(dir, "talk.en.vtt", webVtt);

        var video = Assert.Single(FolderScanner.Scan(dir, false, "ar").Videos);
        Assert.Equal(primary, Path.GetFileName(Assert.Single(video.Captions, c => c.Language == "ar").Path));
        Assert.Single(video.Captions, c => c.Language == "en");
        if (conflict)
        {
            var warning = Assert.Single(video.Notes);
            Assert.Equal(ScanNoteCode.CaptionLanguageTwice, warning.Code);
            Assert.Equal(primary, warning.UsedFile);
            Assert.Equal(primary == other ? "talk.ar.vtt" : other, warning.Detail);
        }
        else Assert.Empty(video.Notes);
    }

    [Fact]
    public void Scans_a_sparse_original_larger_than_five_gibibytes()
    {
        var dir = Temp.Folder();
        const long bytes = 16L * 1024 * 1024 * 1024;
        using var file = Temp.Sparse(Path.Combine(dir, "lecture.mp4"), bytes);

        var video = Assert.Single(FolderScanner.Scan(dir, false, "ar").Videos);
        Assert.Equal(bytes, video.Size);
        Assert.Empty(video.Notes);
    }

    [Theory]
    [InlineData(".thumbs", "lesson.jpg")]
    [InlineData(".THUMBS", "LESSON.THUMBNAIL.JPEG")]
    [InlineData(".thumbs", "Lesson.Thumb.PNG")]
    [InlineData(".thumbs", "LESSON.COVER.WEBP")]
    public void Finds_thumbnails_in_the_thumbs_folder(string folder, string file)
    {
        var dir = Temp.Folder();
        Temp.Bytes(dir, "lesson.MP4", 10);
        var thumbnail = Temp.Write(dir, Path.Combine(folder, file), "image");

        var video = Assert.Single(FolderScanner.Scan(dir, false, null).Videos);

        Assert.Equal(thumbnail, video.ThumbnailPath);
    }

    [Fact]
    public void A_thumbnail_beside_the_video_wins_over_the_thumbs_folder()
    {
        var dir = Temp.Folder();
        Temp.Bytes(dir, "lesson.mp4", 10);
        var sidecar = Temp.Write(dir, "lesson.cover.webp", "sidecar");
        Temp.Write(dir, Path.Combine(".thumbs", "lesson.jpg"), "fallback");

        var video = Assert.Single(FolderScanner.Scan(dir, false, null).Videos);

        Assert.Equal(sidecar, video.ThumbnailPath);
    }

    [Fact]
    public void Only_thumbnails_are_read_from_the_thumbs_folder_when_scanning_subfolders()
    {
        var dir = Temp.Folder();
        var path = Temp.Bytes(dir, "lesson.mp4", 10);
        var thumbnail = Temp.Write(dir, Path.Combine(".THUMBS", "lesson.jpg"), "image");
        Temp.Write(dir, Path.Combine(".THUMBS", "lesson.en.srt"), "caption");
        Temp.Write(dir, Path.Combine(".THUMBS", "lesson.info.json"), """{"title":"Ignored"}""");
        Temp.Write(dir, Path.Combine(".THUMBS", "extra.mp4"), "video");
        Temp.Write(dir, Path.Combine(".THUMBS", "nested", "extra.mp4"), "video");
        Temp.Write(dir, Path.Combine(".hidden", "extra.mp4"), "video");
        Temp.Write(dir, ".hidden.mp4", "video");

        var video = Assert.Single(FolderScanner.Scan(dir, true, null).Videos);

        Assert.Equal(path, video.Path);
        Assert.Equal(thumbnail, video.ThumbnailPath);
        Assert.Empty(video.Captions);
        Assert.Null(video.MetadataPath);
        Assert.Empty(FolderScanner.Scan(Path.Combine(dir, ".THUMBS"), true, null).Videos);
    }

    [Fact]
    public void An_unreadable_thumbs_folder_does_not_stop_the_scan()
    {
        if (OperatingSystem.IsWindows()) return;
        var dir = Temp.Folder();
        Temp.Bytes(dir, "lesson.mp4", 10);
        var thumbs = Temp.Folder(Path.Combine(dir, ".thumbs"));
        Temp.Bytes(thumbs, "lesson.jpg", 10);
        var mode = File.GetUnixFileMode(thumbs);
        File.SetUnixFileMode(thumbs, UnixFileMode.None);
        try
        {
            var video = Assert.Single(FolderScanner.Scan(dir, true, null).Videos);
            Assert.Null(video.ThumbnailPath);
        }
        finally
        {
            File.SetUnixFileMode(thumbs, mode);
        }
    }

    [Fact]
    public void Reads_yt_dlp_metadata_beside_its_video_subtitles_and_thumbnail()
    {
        var dir = Temp.Folder();
        Temp.Bytes(dir, "lesson.mp4", 10);
        var metadataPath = Temp.YtDlpInfo(dir);
        var captionPath = Temp.Write(dir, "lesson.en.vtt", "WEBVTT\n");
        var thumbnailPath = Temp.Bytes(dir, "lesson.webp", 10);

        var video = Assert.Single(FolderScanner.Scan(dir, false, null).Videos);

        Assert.Empty(video.Notes);
        Assert.Equal(metadataPath, video.MetadataPath);
        Assert.Equal("A lesson on geometric proofs", video.Metadata.Title);
        Assert.Equal("A worked example with two different proofs.\nIncludes a diagram.", video.Metadata.Description);
        Assert.Equal(new[] { "Geometry", "proof" }, video.Metadata.Tags);
        Assert.Equal("2026-11-23T00:00:00.000Z", video.Metadata.PublishAt);
        Assert.Equal("en", video.Metadata.Language);
        Assert.Null(video.Metadata.Category);
        Assert.Equal(captionPath, Assert.Single(video.Captions).Path);
        Assert.Equal(thumbnailPath, video.ThumbnailPath);
    }

    [Fact]
    public void Merges_csv_then_yt_dlp_info_then_the_videos_own_json()
    {
        var dir = Temp.Folder();
        Temp.Bytes(dir, "lesson.mp4", 10);
        Temp.Write(dir, "metadata.csv", "file,title,description,tags,category,language\nlesson,CSV title,CSV description,csv-tag,geometry,fr\n");
        Temp.YtDlpInfo(dir);
        var metadataPath = Temp.Write(dir, "lesson.json", """{"title":"Edited title","language":"ar"}""");
        Temp.Write(dir, "lesson.srt", "caption");

        var video = Assert.Single(FolderScanner.Scan(dir, false, null).Videos);

        Assert.Empty(video.Notes);
        Assert.Equal(metadataPath, video.MetadataPath);
        Assert.Equal("Edited title", video.Metadata.Title);
        Assert.Equal("A worked example with two different proofs.\nIncludes a diagram.", video.Metadata.Description);
        Assert.Equal(new[] { "Geometry", "proof" }, video.Metadata.Tags);
        Assert.Equal("geometry", video.Metadata.Category);
        Assert.Equal("ar", video.Metadata.Language);
        Assert.Equal("ar", Assert.Single(video.Captions).Language);
    }

    [Fact]
    public void An_unparseable_yt_dlp_info_file_is_reported_without_stopping_the_scan()
    {
        var dir = Temp.Folder();
        Temp.Bytes(dir, "lesson.mp4", 10);
        Temp.Write(dir, "lesson.info.json", """{"title":""");
        Temp.Write(dir, "lesson.json", """{"title":"Edited title"}""");

        var video = Assert.Single(FolderScanner.Scan(dir, false, null).Videos);

        Assert.Equal("Edited title", video.Metadata.Title);
        var note = Assert.Single(video.Notes);
        Assert.Equal(ScanNoteCode.MetadataUnreadable, note.Code);
        Assert.StartsWith("lesson.info.json: ", note.Detail);
    }

    [Fact]
    public void Subfolders_are_scanned_with_their_own_csv_and_unreadable_files_are_noted_not_thrown()
    {
        var dir = Temp.Folder();
        Temp.Bytes(dir, "top.mp4", 10);
        Temp.Write(dir, "top.json", "{ not json");
        var sub = Path.Combine(dir, "Series 2");
        Directory.CreateDirectory(sub);
        Temp.Bytes(sub, "ep1.mp4", 10);
        Temp.Write(sub, "list.csv", "name,title\nep1,No file column\n");

        Assert.Single(FolderScanner.Scan(dir, includeSubfolders: false, null).Videos);
        var all = FolderScanner.Scan(dir, includeSubfolders: true, null);
        Assert.Equal(2, all.Videos.Count);
        Assert.Equal(ScanNoteCode.MetadataUnreadable, Assert.Single(all.Videos[0].Notes).Code);
        Assert.Equal(ScanNoteCode.CsvUnreadable, Assert.Single(all.Notes).Code);
        Assert.Equal("ep1", all.Videos[1].Metadata.Title);
        // Their dates are not known: neither is to be uploaded
        Assert.Equal(["info_unreadable", "table_unreadable"], all.Videos.Select(v => v.Unread));
    }

    [Theory]
    [InlineData("""{"publishAt":"31/02/2099"}""", null, "31/02/2099")]
    [InlineData("""{"publishAt":"next Friday"}""", null, "next Friday")]
    [InlineData("""{"visibility":"hidden"}""", null, "hidden")]
    [InlineData(null, "next Friday,", "next Friday")]
    [InlineData(null, ",hidden", "hidden")]
    [InlineData("""{"publishAt":"2099-01-01"}""", "next Friday,", null)]
    [InlineData("""{"visibility":"private"}""", ",hidden", null)]
    [InlineData("""{"publishAt":"next Friday"}""", "2099-01-01,private", "next Friday")]
    [InlineData("""{"publishAt":"","visibility":""}""", ",", null)]
    public void A_date_or_visibility_that_cannot_be_understood_is_said_and_not_left_out(string? json, string? row, string? unclear)
    {
        var dir = Temp.Folder();
        Temp.Bytes(dir, "lesson.mp4", 10);
        if (json is not null) Temp.Write(dir, "lesson.json", json);
        if (row is not null) Temp.Write(dir, "metadata.csv", $"file,publish_at,visibility\nlesson,{row}\n");
        var video = Assert.Single(FolderScanner.Scan(dir, false, null).Videos);
        Assert.Equal(unclear is null ? null : "value_unclear", video.Unread);
        Assert.Equal(unclear is null ? [] : new[] { new ScanNote(ScanNoteCode.ValueUnclear, unclear) }, video.Notes);
    }
}

public class FolderScannerLinkTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Links_to_the_thumbs_folder_or_to_thumbnails_are_ignored(bool linkFolder)
    {
        var outside = Temp.Folder();
        var image = Temp.Bytes(outside, "lesson.jpg", 10);
        var dir = Temp.Folder();
        Temp.Bytes(dir, "lesson.mp4", 10);
        var thumbs = Path.Combine(dir, ".thumbs");
        if (linkFolder)
            Directory.CreateSymbolicLink(thumbs, outside);
        else
            File.CreateSymbolicLink(Path.Combine(Temp.Folder(thumbs), "lesson.jpg"), image);

        var video = Assert.Single(FolderScanner.Scan(dir, true, null).Videos);

        Assert.Null(video.ThumbnailPath);
    }

    [Fact]
    public void Links_are_not_followed_as_videos_sidecars_or_folders()
    {
        var outside = Temp.Folder();
        var secret = Temp.Write(outside, "secret.txt", "not for upload");
        var dir = Temp.Folder();
        Temp.Bytes(dir, "v.mp4", 10);
        File.CreateSymbolicLink(Path.Combine(dir, "v.en.srt"), secret);
        File.CreateSymbolicLink(Path.Combine(dir, "w.mp4"), Path.Combine(dir, "v.mp4"));
        Directory.CreateSymbolicLink(Path.Combine(dir, "loop"), dir);

        var result = FolderScanner.Scan(dir, includeSubfolders: true, null);
        var video = Assert.Single(result.Videos);
        Assert.Empty(video.Captions);
    }
}

public class MetadataFileTests
{
    [Fact]
    public void Csv_reads_quotes_doubled_quotes_and_line_breaks_inside_a_field()
    {
        var csv = MetadataCsv.Parse("﻿file,description\r\n\"a.mp4\",\"Line one,\nline \"\"two\"\"\"\r\nb.mp4,plain\r\n");
        Assert.Equal(2, csv.Count);
        Assert.Equal("Line one,\nline \"two\"", csv.For("a.mp4")!.DescriptionEn);
        Assert.Equal("plain", csv.For("B.MP4")!.DescriptionEn);
        Assert.Throws<FormatException>(() => MetadataCsv.Parse("title\nx\n"));
    }

    [Fact]
    public void Json_takes_flat_or_per_language_keys_and_drops_values_it_cannot_use()
    {
        var flat = MetadataJson.Parse("{\"titleEn\":\"T\",\"titleAr\":\"ع\",\"tags\":\"a, b\",\"visibility\":\"secret\",\"publishAt\":\"soon\",\"language\":\"Arabic\"}");
        Assert.Equal("T", flat.TitleEn);
        Assert.Equal("ع", flat.TitleAr);
        Assert.Equal(new[] { "a", "b" }, flat.Tags);
        Assert.Null(flat.Visibility);
        Assert.Null(flat.PublishAt);
        Assert.Null(flat.Language);
        Assert.Throws<FormatException>(() => MetadataJson.Parse("[1]"));
    }

    [Fact]
    public void Chapters_json_becomes_the_chapter_lines()
    {
        Assert.Equal("0:00 Intro\n1:05 Wudu\n1:02:03 Questions",
            ChapterFile.FromJson("{\"chapters\":[{\"start\":0,\"title\":\"Intro\"},{\"time\":\"1:05\",\"name\":\"Wudu\"},{\"startTime\":\"1:02:03\",\"title\":\"Questions\"}]}"));
        Assert.Throws<FormatException>(() => ChapterFile.FromJson("[{\"title\":\"no start\"}]"));
        Assert.Throws<FormatException>(() => ChapterFile.FromJson("[]"));
    }
}

public class FileHasherTests
{
    [Fact]
    public async Task A_small_file_fingerprints_whole_and_a_large_one_by_its_first_and_last_mib()
    {
        var dir = Temp.Folder();
        var small = Temp.Bytes(dir, "s.mp4", 1000);
        var (sha, fingerprint) = await FileHasher.HashAsync(small, null, default);
        var expected = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(small))).ToLowerInvariant();
        Assert.Equal(expected, sha);
        Assert.Equal(expected, fingerprint);

        var large = Temp.Bytes(dir, "l.mp4", 3 * 1024 * 1024 + 7, seed: 2);
        var bytes = File.ReadAllBytes(large);
        var edges = bytes.Take(1024 * 1024).Concat(bytes.Skip(bytes.Length - 1024 * 1024)).ToArray();
        var reported = new List<double>();
        var (bigSha, bigFingerprint) = await FileHasher.HashAsync(large, new SyncProgress(reported.Add), default);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(), bigSha);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(edges)).ToLowerInvariant(), bigFingerprint);
        Assert.Equal(1, reported.Last());
    }

    private sealed class SyncProgress(Action<double> report) : IProgress<double>
    {
        public void Report(double value) => report(value);
    }
}

/// <summary>admin-api and api-videos' TUS proxy, in memory.</summary>
internal sealed class FakeServer : HttpMessageHandler
{
    public readonly ConcurrentQueue<(string Method, string Path, string Body, string? Auth)> Calls = new();
    public readonly Dictionary<string, (long Length, MemoryStream Data)> Uploads = new();
    public readonly HashSet<string> Uploaded = new();
    public string? AlreadyImportedSha;
    public int OpenCount;
    public bool LoseCreateResponse;
    public bool ForgetExpiredUpload;
    private int _uploadSequence;
    /// <summary>Answer 404 to a PATCH at or after this offset (the proxy session expired), <see cref="ExpireCount"/> times</summary>
    public long? ExpireAt;
    public int ExpireCount = 1;
    /// <summary>The answer to the PATCH at this offset is lost, once; what it sent is kept or not</summary>
    public long? LoseAt;
    public bool LoseKeeps;
    public int LoseStatus = 502;
    public string? LoseBody;
    public long? RewindTo;
    public int? CompletedHeadStatus;
    public int? CompletedPatchStatus;
    /// <summary>From this offset the video is failed (api-videos' sweep): PATCH answers "Upload already completed" until the item is opened again</summary>
    public long? FailedAt;
    public bool StaysFailed;
    private bool _failed;
    public Action? BeforeHead;
    public Func<long, Action, CancellationToken, Task>? BeforePatch;
    /// <summary>Answer this to every DELETE</summary>
    public int? DeleteStatus;
    /// <summary>Answer 503 to this many DELETEs first</summary>
    public int DeleteFailures;
    /// <summary>Answer 503 to this many sidecar calls first</summary>
    public int SidecarFailures;
    public Func<string, (HttpStatusCode Status, string Outcome)>? ExistingSidecar;
    public JsonNode? LastItemBody;
    /// <summary>The answer to a video's changed tags</summary>
    public HttpStatusCode TagsStatus = HttpStatusCode.OK;
    public JsonNode? LastSidecars;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var path = request.RequestUri!.AbsolutePath;
        var body = request.Content is null ? "" : request.Method == HttpMethod.Patch && !path.StartsWith("/api/content/") ? "" : await request.Content.ReadAsStringAsync(ct);
        Calls.Enqueue((request.Method.Method, path, body, request.Headers.Authorization?.Parameter));
        HttpResponseMessage Json(HttpStatusCode status, string json) => FakeHandler.Json(status, json);

        if (path.EndsWith("/items") && request.Method == HttpMethod.Post)
        {
            var b = JsonNode.Parse(body)!;
            LastItemBody = b;
            if (b["sha256"]!.GetValue<string>() == AlreadyImportedSha)
            {
                return Json(HttpStatusCode.Conflict, "{\"success\":false,\"code\":\"already_imported\",\"error\":\"x\",\"item\":{\"id\":\"item-old\",\"batchId\":\"b0\",\"videoId\":\"vid-old\",\"state\":\"uploaded\",\"error\":null}}");
            }
            OpenCount++;
            // Opening again sets the video back to uploading (api-videos' reuseFields)
            if (!StaysFailed) _failed = false;
            // The second opening resumes: the earlier proxy upload goes on
            var resume = OpenCount > 1 && Uploads.Count > 0 ? ",\"tusUploadId\":\"" + Uploads.Keys.First() + "\",\"reused\":true" : "";
            return Json(HttpStatusCode.Created, "{\"success\":true,\"result\":{\"item\":{\"id\":\"item-1\",\"batchId\":\"b1\",\"videoId\":\"vid-1\",\"state\":\"initiated\",\"error\":null},\"upload\":{\"videoId\":\"vid-1\",\"tusSessionId\":\"sess-" + OpenCount + "\",\"chunkSize\":1000,\"resumable\":true" + resume + "}}}");
        }
        if (path == "/api/content/videos/vid-1")
        {
            if (request.Method == HttpMethod.Patch) return Json(TagsStatus, TagsStatus == HttpStatusCode.OK ? "{\"success\":true,\"result\":{}}" : "{\"success\":false,\"code\":\"refused\",\"error\":\"Refused\"}");
            var status = _failed ? "failed" : Uploads.Values.Any(up => up.Data.Length == up.Length) ? "processing" : "uploading";
            return Json(HttpStatusCode.OK, $$$"""{"success":true,"result":{"status":"{{{status}}}","isDeleted":false}}""");
        }
        if (path.EndsWith("/uploaded"))
        {
            Uploaded.Add(path.Split('/')[^2]);
            return Json(HttpStatusCode.OK, "{\"success\":true,\"result\":{\"item\":{\"id\":\"item-1\",\"batchId\":\"b1\",\"videoId\":\"vid-1\",\"state\":\"uploaded\",\"error\":null}}}");
        }
        if (path.EndsWith("/sidecars"))
        {
            LastSidecars = JsonNode.Parse(body);
            if (SidecarFailures-- > 0) return Json(HttpStatusCode.ServiceUnavailable, "{\"success\":false,\"code\":\"internal_error\",\"error\":\"down\"}");
            return Json(HttpStatusCode.Accepted, "{\"success\":true,\"result\":{\"jobId\":\"job-9\"}}");
        }
        if (path.EndsWith("/existing-sidecar") && ExistingSidecar is not null)
        {
            var input = JsonNode.Parse(body)!;
            var part = input["captions"]?[0]?["language"]?.GetValue<string>() ?? (input["publishAt"] is null ? "thumbnail" : "date");
            var (status, outcome) = ExistingSidecar(part);
            return status == HttpStatusCode.OK
                ? Json(status, outcome.StartsWith('{') ? $$"""{"success":true,"result":{{outcome}}}""" : JsonSerializer.Serialize(new { success = true, result = new { outcome } }))
                : Json(status, outcome.StartsWith('{') ? outcome : """{"success":false,"code":"internal_error","error":"Storage unavailable"}""");
        }
        if (path.EndsWith("/failed") || path.EndsWith("/errors")) return Json(HttpStatusCode.OK, "{\"success\":true,\"result\":{}}");

        if (path == "/api/videos/tus" && request.Method == HttpMethod.Post)
        {
            var id = "up" + ++_uploadSequence;
            Uploads[id] = (long.Parse(request.Headers.GetValues("Upload-Length").First()), new MemoryStream());
            if (LoseCreateResponse)
            {
                LoseCreateResponse = false;
                throw new HttpRequestException("Response lost");
            }
            var created = new HttpResponseMessage(HttpStatusCode.Created);
            created.Headers.Location = new Uri("/api/videos/tus/" + id, UriKind.Relative);
            return created;
        }
        if (path.StartsWith("/api/videos/tus/"))
        {
            var id = path["/api/videos/tus/".Length..];
            if (!Uploads.TryGetValue(id, out var up)) return new HttpResponseMessage(HttpStatusCode.NotFound);
            var answer = new HttpResponseMessage(HttpStatusCode.NoContent);
            if (request.Method == HttpMethod.Delete)
            {
                if (DeleteStatus is { } refused) return new HttpResponseMessage((HttpStatusCode)refused);
                if (DeleteFailures-- > 0) return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                Uploads.Remove(id);
                return answer;
            }
            if (request.Method == HttpMethod.Head)
            {
                BeforeHead?.Invoke();
                if (CompletedHeadStatus is { } status && up.Data.Length == up.Length)
                    return new HttpResponseMessage((HttpStatusCode)status);
                answer = new HttpResponseMessage(HttpStatusCode.OK);
            }
            else if (request.Method == HttpMethod.Patch)
            {
                var offset = long.Parse(request.Headers.GetValues("Upload-Offset").First());
                if (ExpireAt is { } at && offset >= at && ExpireCount > 0)
                {
                    ExpireCount--;
                    if (ForgetExpiredUpload) Uploads.Remove(id);
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                }
                if (FailedAt is { } failedAt && offset >= failedAt && OpenCount == 1) _failed = true;
                if (_failed) return Json(HttpStatusCode.Conflict, "{\"error\":\"Upload already completed\"}");
                if (offset != up.Data.Length) return new HttpResponseMessage(HttpStatusCode.Conflict);
                var chunk = await request.Content!.ReadAsByteArrayAsync(ct);
                var lost = LoseAt == offset;
                void Commit()
                {
                    up.Data.Position = offset;
                    up.Data.Write(chunk);
                }
                if (BeforePatch is { } beforePatch) await beforePatch(offset, Commit, ct);
                if (!lost || LoseKeeps) Commit();
                if (lost && RewindTo is { } rewind) up.Data.SetLength(rewind);
                if (CompletedPatchStatus is { } completed && up.Data.Length == up.Length)
                    return new HttpResponseMessage((HttpStatusCode)completed);
                if (lost)
                {
                    LoseAt = null;
                    return LoseBody is { } payload
                        ? Json((HttpStatusCode)LoseStatus, payload)
                        : new HttpResponseMessage((HttpStatusCode)LoseStatus);
                }
            }
            answer.Headers.Add("Upload-Offset", up.Data.Length.ToString());
            return answer;
        }
        return Json(HttpStatusCode.NotFound, "{\"success\":false,\"code\":\"not_found\",\"error\":\"" + path + "\"}");
    }
}

internal sealed class RecordingContext : IStepContext
{
    public readonly List<(LogLevel Level, string Text, string Code)> Lines = new();
    public readonly List<(LogLevel Level, string Code, string Text, string[] Args)> Entries = new();
    public int Saves;
    public double LastProgress;
    public void Log(LogLevel level, string code, string text, params string[] args)
    {
        Lines.Add((level, text, code));
        Entries.Add((level, code, text, args));
    }
    public Action<double>? OnProgress;
    public void Progress(double fraction)
    {
        LastProgress = fraction;
        OnProgress?.Invoke(fraction);
    }
    public void Save() => Saves++;
    public TimeSpan? LaterDelay;
    public void Later(TimeSpan delay) => LaterDelay = delay;
    public StepWait Wait;
    public void Waiting(StepWait wait) => Wait = wait;
    /// <summary>Why the encode began again</summary>
    public string? Restarted;
    void IStepContext.Restarted(string why) => Restarted = why;
    public Action<bool>? OnCopying;
    public void Copying(bool copying) => OnCopying?.Invoke(copying);
}

public class ImportApiClientTests
{
    private static readonly Uri Admin = new("https://admin.api.example");

    [Fact]
    public async Task Opens_a_file_with_its_metadata_and_the_bearer_token()
    {
        var server = new FakeServer();
        var api = new ImportApiClient(Admin, _ => Task.FromResult<string?>("tok"), server);
        var meta = new ImportMetadata { TitleEn = "Lesson", TitleAr = "درس", DescriptionAr = "وصف", Tags = new[] { "a", "b" }, Category = "fiqh", Visibility = "unlisted", FallbackTitle = "lesson" };
        var opened = await api.OpenItemAsync("b1", new ItemUploadRequest(new string('a', 64), "lesson.mp4", 10, "video/mp4", new UploadFingerprint("lesson.mp4", 10, 5, new string('c', 64)), meta));

        Assert.Equal("vid-1", opened.Upload.VideoId);
        Assert.Equal("sess-1", opened.Upload.TusSessionId);
        var body = server.LastItemBody!;
        Assert.Equal("Lesson", body["title"]!.GetValue<string>());
        Assert.Equal("درس", body["titleLocalized"]!["ar"]!.GetValue<string>());
        Assert.Equal("وصف", body["description"]!.GetValue<string>());
        Assert.Equal("a,b", body["tags"]!.GetValue<string>());
        Assert.Equal("unlisted", body["visibility"]!.GetValue<string>());
        Assert.Equal(new string('c', 64), body["fingerprint"]!["hash"]!.GetValue<string>());
        Assert.All(server.Calls, c => Assert.Equal("tok", c.Auth));
    }

    [Fact]
    public async Task An_already_imported_file_and_server_refusals_come_back_as_their_own_errors()
    {
        var server = new FakeServer { AlreadyImportedSha = new string('a', 64) };
        var api = new ImportApiClient(Admin, _ => Task.FromResult<string?>("tok"), server);
        var request = new ItemUploadRequest(new string('a', 64), "x.mp4", 1, "video/mp4", new UploadFingerprint("x.mp4", 1, 0, new string('c', 64)), new ImportMetadata { FallbackTitle = "x" });
        var already = await Assert.ThrowsAsync<AlreadyImportedException>(() => api.OpenItemAsync("b1", request));
        Assert.Equal("vid-old", already.Item.VideoId);

        var busy = new FakeHandler { Answer = _ => { var r = FakeHandler.Json(HttpStatusCode.ServiceUnavailable, "{\"success\":false,\"code\":\"busy\",\"error\":\"retry\"}"); r.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(3)); return r; } };
        var refused = await Assert.ThrowsAsync<ImportApiException>(() => new ImportApiClient(Admin, _ => Task.FromResult<string?>("tok"), busy).CreateBatchAsync("ch1", null));
        Assert.True(refused.IsRetryable);
        Assert.Equal(TimeSpan.FromSeconds(3), refused.RetryAfter);

        var signedOut = await Assert.ThrowsAsync<ImportApiException>(() => new ImportApiClient(Admin, _ => Task.FromResult<string?>(null), busy).CreateBatchAsync("ch1", null));
        Assert.Equal(401, signedOut.Status);
        Assert.False(signedOut.IsRetryable);
    }

    [Fact]
    public async Task Lists_channels_by_name_from_the_admin_content_list()
    {
        var handler = new FakeHandler { Answer = _ => FakeHandler.Json(HttpStatusCode.OK, "{\"success\":true,\"result\":{\"items\":[{\"id\":\"ch1\",\"name\":\"Al-Azhar\",\"nameLocalized\":{\"en\":\"Al-Azhar\",\"ar\":\"الأزهر\"},\"handle\":\"azhar\",\"ownerEmail\":\"o@example.org\"}],\"total\":1,\"page\":1,\"pageSize\":20,\"indexComplete\":true}}") };
        var channels = await new ImportApiClient(Admin, _ => Task.FromResult<string?>("tok"), handler).ListChannelsAsync("azhar ");
        var channel = Assert.Single(channels);
        Assert.Equal("Al-Azhar", channel.Name);
        Assert.Equal("Al-Azhar", channel.NameFor(arabic: false));
        Assert.Equal("الأزهر", channel.NameFor(arabic: true));
        Assert.Equal("/api/content/channels?page=1&pageSize=20&sort=name&q=azhar", handler.Requests[0].RequestUri!.PathAndQuery);
    }

    [Fact]
    public async Task Creates_a_channel_with_bilingual_name_and_description()
    {
        string? captured = null;
        var handler = new FakeHandler
        {
            Answer = req =>
            {
                captured = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                return FakeHandler.Json(HttpStatusCode.Created, "{\"success\":true,\"result\":{\"channel\":{\"id\":\"ch2\",\"name\":\"Fiqh Academy\",\"nameLocalized\":{\"en\":\"Fiqh Academy\",\"ar\":\"أكاديمية الفقه\"},\"handle\":\"fiqh\"}}}");
            },
        };
        var api = new ImportApiClient(Admin, _ => Task.FromResult<string?>("tok"), handler);
        var created = await api.CreateChannelAsync("  Fiqh Academy  ", "  أكاديمية الفقه  ", "@fiqh", "Weekly lessons", "دروس أسبوعية");

        Assert.Equal("ch2", created.Id);
        Assert.Equal("أكاديمية الفقه", created.NameFor(arabic: true));
        Assert.Equal("/api/admin/import/channels", handler.Requests[0].RequestUri!.AbsolutePath);
        var body = JsonNode.Parse(captured!)!;
        Assert.Equal("Fiqh Academy", body["name"]!.GetValue<string>());
        Assert.Equal("Fiqh Academy", body["nameLocalized"]!["en"]!.GetValue<string>());
        Assert.Equal("أكاديمية الفقه", body["nameLocalized"]!["ar"]!.GetValue<string>());
        Assert.Equal("fiqh", body["handle"]!.GetValue<string>());
        Assert.Equal("Weekly lessons", body["description"]!.GetValue<string>());
        Assert.Equal("Weekly lessons", body["descriptionLocalized"]!["en"]!.GetValue<string>());
        Assert.Equal("دروس أسبوعية", body["descriptionLocalized"]!["ar"]!.GetValue<string>());
    }

    [Fact]
    public async Task Sends_a_description_in_one_language_as_it_is_and_omits_empty_ones()
    {
        string? captured = null;
        var handler = new FakeHandler
        {
            Answer = req =>
            {
                captured = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                return FakeHandler.Json(HttpStatusCode.Created, "{\"success\":true,\"result\":{\"channel\":{\"id\":\"ch3\",\"name\":\"Seerah\",\"nameLocalized\":{\"en\":\"Seerah\",\"ar\":\"السيرة\"}}}}");
            },
        };
        var api = new ImportApiClient(Admin, _ => Task.FromResult<string?>("tok"), handler);
        await api.CreateChannelAsync("Seerah", "السيرة", null, null, null);

        var body = JsonNode.Parse(captured!)!.AsObject();
        Assert.False(body.ContainsKey("description"));
        Assert.False(body.ContainsKey("descriptionLocalized"));
        Assert.False(body.ContainsKey("handle"));

        // One language goes as the plain description: admin-api refuses a descriptionLocalized without both
        foreach (var (en, ar, sent) in new[] { ("English only", (string?)null, "English only"), (null, " عربي فقط ", "عربي فقط") })
        {
            await api.CreateChannelAsync("Seerah", "السيرة", null, en, ar);
            body = JsonNode.Parse(captured!)!.AsObject();
            Assert.Equal(sent, body["description"]!.GetValue<string>());
            Assert.False(body.ContainsKey("descriptionLocalized"));
        }
    }

    [Fact]
    public async Task Translates_fields_through_admin_api_and_handles_quran_refusal_and_errors()
    {
        string? captured = null;
        var handler = new FakeHandler
        {
            Answer = req =>
            {
                captured = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                return FakeHandler.Json(HttpStatusCode.OK, "{\"success\":true,\"result\":{\"items\":[{\"text\":\"أكاديمية الفقه\",\"cached\":false}],\"provider\":\"workers-ai\",\"machineTranslation\":true}}");
            },
        };
        var api = new ImportApiClient(Admin, _ => Task.FromResult<string?>("tok"), handler);
        var item = await api.TranslateFieldAsync("en", "ar", "Fiqh Academy", "channels.name");
        Assert.Equal("أكاديمية الفقه", item.Text);
        Assert.Null(item.Refused);
        Assert.Equal("/api/translate/fields", handler.Requests[0].RequestUri!.AbsolutePath);
        var body = JsonNode.Parse(captured!)!;
        Assert.Equal("en", body["from"]!.GetValue<string>());
        Assert.Equal("ar", body["to"]!.GetValue<string>());
        Assert.Equal("channels.name", body["field"]!.GetValue<string>());
        Assert.Equal("Fiqh Academy", body["texts"]![0]!.GetValue<string>());

        var quranHandler = new FakeHandler
        {
            Answer = _ => FakeHandler.Json(HttpStatusCode.OK, "{\"success\":true,\"result\":{\"items\":[{\"text\":\"\",\"refused\":\"quran\",\"quran\":[{\"range\":\"2:255\",\"label\":\"Al-Baqarah 2:255\"}],\"cached\":false}]}}"),
        };
        var refused = await new ImportApiClient(Admin, _ => Task.FromResult<string?>("tok"), quranHandler).TranslateFieldAsync("ar", "en", "آية", "channels.description");
        Assert.Equal("quran", refused.Refused);
        Assert.Equal("Al-Baqarah 2:255", Assert.Single(refused.Quran!).Label);

        var limitedHandler = new FakeHandler
        {
            Answer = _ => FakeHandler.Json(HttpStatusCode.TooManyRequests, "{\"success\":false,\"code\":\"daily_limit\",\"error\":\"daily_limit\"}"),
        };
        var ex = await Assert.ThrowsAsync<ImportApiException>(() => new ImportApiClient(Admin, _ => Task.FromResult<string?>("tok"), limitedHandler).TranslateFieldAsync("en", "ar", "Test", "channels.name"));
        Assert.Equal(429, ex.Status);
        Assert.Equal("daily_limit", ex.Code);
    }

    [Fact]
    public void ChannelValidation_requires_both_languages_for_the_name_and_takes_a_description_in_one()
    {
        var empty = ChannelValidation.Validate("", "", null, null);
        Assert.True(empty.HasErrors);
        Assert.Equal("required", empty.NameEn);
        Assert.Equal("required", empty.NameAr);
        Assert.Null(empty.DescriptionEn);
        Assert.Null(empty.DescriptionAr);

        var enOnly = ChannelValidation.Validate("Fiqh", "   ", null, null);
        Assert.Null(enOnly.NameEn);
        Assert.Equal("required", enOnly.NameAr);

        var arOnly = ChannelValidation.Validate(" ", "الفقه", null, null);
        Assert.Equal("required", arOnly.NameEn);
        Assert.Null(arOnly.NameAr);

        var halfDesc = ChannelValidation.Validate("Fiqh", "الفقه", "English only", "");
        Assert.False(halfDesc.HasErrors);

        var halfDescAr = ChannelValidation.Validate("Fiqh", "الفقه", "", "وصف فقط");
        Assert.False(halfDescAr.HasErrors);

        var tooLongAlone = ChannelValidation.Validate("Fiqh", "الفقه", "", new string('و', 5001));
        Assert.Equal("too_long", tooLongAlone.DescriptionAr);
        Assert.Null(tooLongAlone.DescriptionEn);

        var tooLong = ChannelValidation.Validate(new string('a', 101), "الفقه", new string('b', 5001), "وصف");
        Assert.Equal("too_long", tooLong.NameEn);
        Assert.Equal("too_long", tooLong.DescriptionEn);

        var validNoDesc = ChannelValidation.Validate("Fiqh", "الفقه", "", "");
        Assert.False(validNoDesc.HasErrors);

        var validWithDesc = ChannelValidation.Validate("Fiqh", "الفقه", "Lessons", "دروس");
        Assert.False(validWithDesc.HasErrors);
    }
}

public class UploadStepTests
{
    private static (QueueItem Item, string Path) Item(int bytes, string? sha = null)
    {
        var dir = Temp.Folder();
        var path = Temp.Bytes(dir, "lesson.mp4", bytes);
        var scan = FolderScanner.Scan(dir, false, null).Videos[0];
        var item = QueueItem.For(scan, "b1", "ch1", DateTimeOffset.UtcNow);
        item.Sha256 = sha ?? Temp.Sha(path);
        item.FingerprintHash = new string('c', 64);
        return (item, path);
    }

    private static UploadStep Step(FakeServer server) => new(
        new ImportApiClient(new Uri("https://admin.api.example"), _ => Task.FromResult<string?>("tok"), server),
        new TusClient(server),
        new Uri("https://videos.api.example"),
        _ => Task.FromResult<string?>("tok"));

    [Fact]
    public async Task Resumes_a_sparse_upload_beyond_five_gibibytes_from_the_saved_queue()
    {
        const long offset = (5L << 30) + 1024;
        const long length = offset + 512;
        var dir = Temp.Folder();
        var path = Path.Combine(dir, "large.mp4");
        using (var file = Temp.Sparse(path, length))
        {
            file.Position = offset;
            file.WriteByte(23);
        }
        var item = QueueItem.For(Assert.Single(FolderScanner.Scan(dir, false, null).Videos), "b1", "ch1", DateTimeOffset.UtcNow);
        (item.Sha256, item.FingerprintHash) = await FileHasher.HashAsync(path, null, default);
        item.ServerItemId = "item-1";
        item.VideoId = "vid-1";
        item.TusSessionId = "session";
        item.UploadUrl = "https://videos.api.example/api/videos/tus/one";
        item.UploadOffset = offset;
        item.ChunkSize = 1024;
        item.VideoChecked = item.VideoProbed = true;

        var state = Path.Combine(dir, "queue.json");
        using (var queue = new ImportQueue(state, [])) queue.Add([item]);
        using var reopened = new ImportQueue(state, []);
        item = Assert.Single(reopened.Items);
        Assert.Equal(offset, item.UploadOffset);

        var server = new LargeUploadServer(offset, length);
        var step = new UploadStep(new ImportApiClient(new Uri("https://admin.api.example"), _ => Task.FromResult<string?>("tok"), server),
            new TusClient(server), new Uri("https://videos.api.example"), _ => Task.FromResult<string?>("tok"));
        var context = new RecordingContext();
        Assert.Equal(StepResult.Done, await step.RunAsync(item, context, default));
        Assert.True(server.Completed);
        Assert.Equal(length, item.UploadOffset);
        Assert.Equal(1, context.LastProgress);
    }

    private sealed class LargeUploadServer(long offset, long length) : HttpMessageHandler
    {
        public bool Completed { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method == HttpMethod.Head)
            {
                var response = new HttpResponseMessage(HttpStatusCode.OK);
                response.Headers.Add("Upload-Offset", offset.ToString());
                return response;
            }
            if (request.Method == HttpMethod.Patch)
            {
                Assert.Equal(offset.ToString(), Assert.Single(request.Headers.GetValues("Upload-Offset")));
                var bytes = await request.Content!.ReadAsByteArrayAsync(ct);
                Assert.Equal(length - offset, bytes.Length);
                Assert.Equal(23, bytes[0]);
                var response = new HttpResponseMessage(HttpStatusCode.NoContent);
                response.Headers.Add("Upload-Offset", length.ToString());
                return response;
            }
            Assert.EndsWith("/uploaded", request.RequestUri!.AbsolutePath);
            Completed = true;
            return FakeHandler.Json(HttpStatusCode.OK, "{\"success\":true,\"result\":{\"id\":\"item-1\",\"batchId\":\"b1\",\"videoId\":\"vid-1\",\"state\":\"uploaded\"}}");
        }
    }

    [Fact]
    public async Task Sends_the_whole_file_in_the_servers_chunks_then_marks_it_uploaded()
    {
        var server = new FakeServer();
        var (item, path) = Item(2500);
        var context = new RecordingContext();
        Assert.Equal(StepResult.Done, await Step(server).RunAsync(item, context, default));

        var upload = Assert.Single(server.Uploads).Value;
        Assert.Equal(File.ReadAllBytes(path), upload.Data.ToArray());
        Assert.Equal(3, server.Calls.Count(c => c.Method == "PATCH"));
        Assert.Contains("item-1", server.Uploaded);
        Assert.Equal(2500, item.UploadOffset);
        Assert.Equal(1, context.LastProgress);
        Assert.True(context.Saves >= 4, "the offset is saved after every chunk");
    }

    [Fact]
    public async Task An_expired_session_is_opened_again_and_the_upload_continues_from_the_servers_offset()
    {
        var server = new FakeServer { ExpireAt = 2000 };
        var (item, path) = Item(2500);
        var context = new RecordingContext();
        await Step(server).RunAsync(item, context, default);

        Assert.Equal(2, server.OpenCount);
        Assert.Equal(File.ReadAllBytes(path), Assert.Single(server.Uploads).Value.Data.ToArray());
        Assert.Contains(context.Lines, l => l.Code == "session_ended");
    }

    [Fact]
    public async Task Lost_create_response_survives_queue_reload_without_creating_another_upload()
    {
        var server = new FakeServer { LoseCreateResponse = true };
        var (item, path) = Item(2500);
        await Assert.ThrowsAsync<TusException>(() => Step(server).RunAsync(item, new RecordingContext(), default));
        item = JsonSerializer.Deserialize<QueueItem>(JsonSerializer.Serialize(item))!;
        Assert.True(item.UploadCreatePending);
        Assert.Equal(StepResult.Done, await Step(server).RunAsync(item, new RecordingContext(), default));
        Assert.Equal(File.ReadAllBytes(path), Assert.Single(server.Uploads).Value.Data.ToArray());
        Assert.Single(server.Calls, c => c is { Method: "POST", Path: "/api/videos/tus" });
    }

    [Fact]
    public async Task A_restored_upload_with_an_offset_but_no_url_reopens_its_existing_upload()
    {
        var server = new FakeServer { LoseAt = 1000, LoseStatus = 503 };
        var (item, path) = Item(2500);
        var step = Step(server);
        await Assert.ThrowsAsync<TusException>(() => step.RunAsync(item, new RecordingContext(), default));
        Assert.Equal(1000, item.UploadOffset);
        item.UploadUrl = null;
        item = JsonSerializer.Deserialize<QueueItem>(JsonSerializer.Serialize(item))!;

        Assert.Equal(StepResult.Done, await step.RunAsync(item, new RecordingContext(), default));

        Assert.Equal(2, server.OpenCount);
        Assert.Single(server.Calls, call => call is { Method: "POST", Path: "/api/videos/tus" });
        Assert.Equal(File.ReadAllBytes(path), Assert.Single(server.Uploads).Value.Data.ToArray());
    }

    [Theory]
    [InlineData(412)]
    [InlineData(503)]
    public async Task Contention_leaves_the_same_upload_for_a_queue_retry(int status)
    {
        var server = new FakeServer { LoseAt = 1000, LoseStatus = status };
        var (item, path) = Item(2500);
        var error = await Assert.ThrowsAsync<TusException>(() => Step(server).RunAsync(item, new RecordingContext(), default));
        Assert.True(error.IsRetryable);
        Assert.Equal(1000, item.UploadOffset);
        item = JsonSerializer.Deserialize<QueueItem>(JsonSerializer.Serialize(item))!;
        Assert.Equal(StepResult.Done, await Step(server).RunAsync(item, new RecordingContext(), default));
        Assert.Equal(1, server.OpenCount);
        Assert.Equal(File.ReadAllBytes(path), Assert.Single(server.Uploads).Value.Data.ToArray());
    }

    [Theory]
    [InlineData(1000, "{\"error\":{\"code\":\"offset_mismatch\"}}")]
    [InlineData(2000, "{\"code\":\"conflict\",\"error\":\"Upload already completed\"}")]
    public async Task A_patch_conflict_resumes_from_head_without_resending_stored_bytes(int at, string body)
    {
        var server = new FakeServer { LoseAt = at, LoseKeeps = true, LoseStatus = 409, LoseBody = body };
        var (item, path) = Item(2500);

        Assert.Equal(StepResult.Done, await Step(server).RunAsync(item, new RecordingContext(), default));

        Assert.Equal(File.ReadAllBytes(path), Assert.Single(server.Uploads).Value.Data.ToArray());
        Assert.Equal(3, server.Calls.Count(c => c.Method == "PATCH"));
        Assert.Equal(2, server.Calls.Count(c => c.Method == "HEAD"));
        Assert.Contains("item-1", server.Uploaded);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(500)]
    [InlineData(1000)]
    public async Task A_patch_conflict_rewinds_to_the_server_offset(long rewind)
    {
        var server = new FakeServer { LoseAt = 2000, LoseStatus = 409, RewindTo = rewind };
        var (item, path) = Item(2500);

        Assert.Equal(StepResult.Done, await Step(server).RunAsync(item, new RecordingContext(), default));

        Assert.Equal(File.ReadAllBytes(path), Assert.Single(server.Uploads).Value.Data.ToArray());
        Assert.Equal(1, server.OpenCount);
        Assert.Contains("item-1", server.Uploaded);
    }

    [Fact]
    public async Task Rewinding_verifies_the_saved_prefix_before_resending_even_past_the_new_offset()
    {
        var server = new FakeServer { LoseAt = 2000, LoseStatus = 503, RewindTo = 500 };
        var (item, path) = Item(2500);
        await Assert.ThrowsAsync<TusException>(() => Step(server).RunAsync(item, new RecordingContext(), default));
        Assert.Equal(2000, item.SentTo);
        item = JsonSerializer.Deserialize<QueueItem>(JsonSerializer.Serialize(item))!;
        var modified = File.GetLastWriteTimeUtc(path);
        var bytes = File.ReadAllBytes(path);
        bytes[1500] ^= 0xff;
        File.WriteAllBytes(path, bytes);
        File.SetLastWriteTimeUtc(path, modified);
        var patchCount = server.Calls.Count(c => c.Method == "PATCH");

        var error = await Assert.ThrowsAsync<StepFailedException>(() => Step(server).RunAsync(item, new RecordingContext(), default));

        Assert.Equal("content_changed", error.Code);
        Assert.Equal(patchCount, server.Calls.Count(c => c.Method == "PATCH"));
        Assert.Empty(server.Uploaded);
    }

    [Fact]
    public async Task A_conflict_at_the_same_offset_is_retried_without_waiting_for_the_queue()
    {
        var server = new FakeServer { LoseAt = 1000, LoseStatus = 409 };
        var (item, path) = Item(2500);

        Assert.Equal(StepResult.Done, await Step(server).RunAsync(item, new RecordingContext(), default));
        Assert.Equal(File.ReadAllBytes(path), Assert.Single(server.Uploads).Value.Data.ToArray());
        Assert.Equal(4, server.Calls.Count(c => c.Method == "PATCH"));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1000)]
    public async Task A_video_failed_while_it_waited_is_opened_again_and_the_upload_goes_on(long at)
    {
        // The server refused every PATCH with "Upload already completed" while HEAD had less than the file
        var server = new FakeServer { FailedAt = at };
        var (item, path) = Item(2500);
        var context = new RecordingContext();

        Assert.Equal(StepResult.Done, await Step(server).RunAsync(item, context, default));

        Assert.Equal(2, server.OpenCount);
        Assert.Single(server.Calls, c => c is { Method: "POST", Path: "/api/videos/tus" });
        Assert.Equal(File.ReadAllBytes(path), Assert.Single(server.Uploads).Value.Data.ToArray());
        Assert.Contains(context.Lines, l => l.Code == "upload_not_taken");
        Assert.DoesNotContain(context.Lines, l => l.Code == "upload_restarted");
        Assert.Contains("item-1", server.Uploaded);
    }

    [Fact]
    public async Task A_video_still_failed_after_opening_again_is_left_for_a_queue_retry()
    {
        var server = new FakeServer { FailedAt = 1000, StaysFailed = true };
        var (item, _) = Item(2500);

        var error = await Assert.ThrowsAsync<TusException>(() => Step(server).RunAsync(item, new RecordingContext(), default));

        Assert.Equal("upload_completed", error.Code);
        Assert.True(ImportQueue.IsRetryable(error));
        Assert.Equal(2, server.OpenCount);
        Assert.Equal(1000, item.UploadOffset);
        Assert.False(item.UploadPatchPending);
        Assert.Empty(server.Uploaded);
    }

    [Theory]
    [InlineData(409, null)]
    [InlineData(409, 404)]
    [InlineData(409, 410)]
    [InlineData(404, 404)]
    [InlineData(410, 410)]
    public async Task An_uncertain_final_patch_checks_video_state_before_finishing(int patchStatus, int? headStatus)
    {
        var server = new FakeServer { CompletedPatchStatus = patchStatus, CompletedHeadStatus = headStatus };
        var (item, _) = Item(2500);

        Assert.Equal(StepResult.Done, await Step(server).RunAsync(item, new RecordingContext(), default));

        Assert.Equal(2500, item.UploadOffset);
        Assert.Equal(1, server.OpenCount);
        Assert.Single(server.Calls, c => c.Path == "/api/content/videos/vid-1");
        Assert.Contains("item-1", server.Uploaded);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Resume_waits_for_a_chunk_that_can_commit_after_the_request_ends(bool pause)
    {
        var server = new FakeServer();
        var (item, path) = Item(2500);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Action? commit = null;
        server.BeforePatch = async (offset, store, ct) =>
        {
            Assert.Equal(0, offset);
            server.BeforePatch = null;
            commit = store;
            entered.SetResult();
            if (pause) await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            throw new TaskCanceledException("The HTTP request timed out");
        };
        var step = Step(server);
        using var stop = new CancellationTokenSource();
        var run = step.RunAsync(item, new RecordingContext(), stop.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (pause)
        {
            stop.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        }
        else await Assert.ThrowsAsync<TusException>(() => run);

        // A restarted process knows that the previous request had an uncertain outcome.
        item = JsonSerializer.Deserialize<QueueItem>(JsonSerializer.Serialize(item))!;
        var heads = 0;
        server.BeforeHead = () =>
        {
            if (++heads == 2) commit!();
        };
        Assert.Equal(StepResult.Done, await Step(server).RunAsync(item, new RecordingContext(), default));

        Assert.True(heads >= 2);
        Assert.Equal(3, server.Calls.Count(c => c.Method == "PATCH"));
        Assert.Equal(File.ReadAllBytes(path), Assert.Single(server.Uploads).Value.Data.ToArray());
    }

    [Fact]
    public async Task Lost_upload_restarts_once_even_across_queue_attempts()
    {
        var server = new FakeServer { ExpireAt = 1000, ExpireCount = 2, ForgetExpiredUpload = true };
        var (item, _) = Item(2500);
        var context = new RecordingContext();
        await Assert.ThrowsAsync<TusGoneException>(() => Step(server).RunAsync(item, context, default));
        item = JsonSerializer.Deserialize<QueueItem>(JsonSerializer.Serialize(item))!;
        var error = await Assert.ThrowsAsync<StepFailedException>(() => Step(server).RunAsync(item, context, default));
        Assert.False(error.Retryable);
        Assert.Single(context.Lines, l => l.Code == "upload_restarted");
        Assert.Equal(2, server.Calls.Count(c => c is { Method: "POST", Path: "/api/videos/tus" }));
    }

    [Fact]
    public async Task A_second_lost_session_in_one_run_is_left_to_the_queue_and_the_next_run_resumes_without_opening_again()
    {
        var server = new FakeServer { ExpireAt = 1000, ExpireCount = 2 };
        var (item, path) = Item(2500);
        await Assert.ThrowsAsync<TusGoneException>(() => Step(server).RunAsync(item, new RecordingContext(), default));
        Assert.Equal(1000, item.UploadOffset);
        Assert.Equal(2, server.OpenCount);

        await Step(server).RunAsync(item, new RecordingContext(), default);
        Assert.Equal(2, server.OpenCount);
        Assert.Equal(File.ReadAllBytes(path), Assert.Single(server.Uploads).Value.Data.ToArray());
    }

    [Fact]
    public async Task A_file_the_channel_already_has_is_not_uploaded_again()
    {
        var server = new FakeServer { AlreadyImportedSha = new string('a', 64) };
        var (item, _) = Item(100, new string('a', 64));
        Assert.Equal(StepResult.AlreadyUploaded, await Step(server).RunAsync(item, new RecordingContext(), default));
        Assert.True(item.AlreadyImported);
        Assert.Equal("vid-old", item.VideoId);
        Assert.Empty(server.Uploads);
    }

    [Fact]
    public async Task A_second_folder_run_attaches_missing_sidecars_and_retries_only_the_failed_language_after_reopening()
    {
        var server = new FakeServer { AlreadyImportedSha = new string('a', 64) };
        var unavailable = true;
        server.ExistingSidecar = part => part switch
        {
            "ar" when unavailable => (HttpStatusCode.ServiceUnavailable, ""),
            "en" => (HttpStatusCode.OK, "differs"),
            _ => (HttpStatusCode.OK, "added"),
        };
        var api = new ImportApiClient(new Uri("https://admin.api.example"), _ => Task.FromResult<string?>("t"), server);
        var steps = new IImportStep[] { Step(server), new ExistingSidecarStep(api, ImportStepKind.ExistingThumbnail), new ExistingSidecarStep(api, ImportStepKind.ExistingCaption) };
        var (item, path) = Item(100, server.AlreadyImportedSha);
        var dir = Path.GetDirectoryName(path)!;
        var name = Path.GetFileNameWithoutExtension(path);
        Temp.Write(dir, Path.Combine(".thumbs", name + ".jpg"), "image");
        Temp.Write(dir, name + ".ar.vtt", "WEBVTT\n");
        Temp.Write(dir, name + ".en.vtt", "WEBVTT\n");
        item.Video = Assert.Single(FolderScanner.Scan(dir, false, null).Videos);
        foreach (var step in item.Steps.Where(s => s.Kind is ImportStepKind.Hash or ImportStepKind.Encode)) step.Status = StepStatus.Skipped;
        var state = Path.Combine(dir, "queue.json");
        using (var queue = new ImportQueue(state, steps))
        {
            queue.Settings.MaxAttempts = 1;
            queue.Add([item]);
            await RunUntil(queue, () => item.Phase == ItemPhase.Failed);
            Assert.True(item.CanRetry);
            Assert.Equal("ar", item.CurrentStep!.CaptionLanguage);
            Assert.Equal("differs", item.Steps.Single(s => s.CaptionLanguage == "en").SidecarOutcome);
        }

        unavailable = false;
        using var resumed = new ImportQueue(state, steps);
        item = Assert.Single(resumed.Items);
        resumed.Retry(item.Id);
        await RunUntil(resumed, () => item.Phase == ItemPhase.Done);
        Assert.True(item.AlreadyImported);
        Assert.Equal(2, item.Steps.Count(s => s.SidecarOutcome == "added"));
        Assert.Equal(4, server.Calls.Count(c => c.Path == "/api/admin/import/items/item-old/existing-sidecar"));
        Assert.Empty(server.Uploads);
        Assert.DoesNotContain(server.Calls, c => c.Path.Contains("/tus", StringComparison.Ordinal));
        var log = resumed.LogLines(item.Id);
        Assert.Contains(log, l => l.Code == "started" && l.Args is ["ExistingCaption:ar"]);
        Assert.Contains(log, l => l.Code == "failed" && l.Args is ["ExistingCaption:ar", ..]);
        Assert.Contains(log, l => l.Code == "retry" && l.Args is ["ExistingCaption:ar"]);
        Assert.Contains(log, l => l.Code == "done" && l.Args is ["ExistingCaption:en"]);
        Assert.Contains(log, l => l.Code == "sidecar_sending_thumbnail" && l.Args is ["5"]);
        Assert.Contains(log, l => l.Code == "sidecar_thumbnail_outcome" && l.Args is ["added"]);
        Assert.Contains(log, l => l.Code == "sidecar_sending_caption" && l.Args is ["en", "7"]);
        Assert.Contains(log, l => l.Code == "sidecar_caption_outcome" && l.Args is ["en", "differs"]);
        Assert.Contains(log, l => l.Code == "sidecar_caption_outcome" && l.Args is ["ar", "added"]);

        static Task RunUntil(ImportQueue queue, Func<bool> done) => Temp.WaitUntil(() =>
        {
            queue.Pump();
            return done();
        });
    }

    [Theory]
    [InlineData("added")]
    [InlineData("unchanged")]
    [InlineData("kept")]
    public async Task A_second_folder_run_sends_the_original_date_of_a_file_the_channel_already_has(string outcome)
    {
        var server = new FakeServer { AlreadyImportedSha = new string('a', 64), ExistingSidecar = _ => (HttpStatusCode.OK, outcome) };
        var api = new ImportApiClient(new Uri("https://admin.api.example"), _ => Task.FromResult<string?>("t"), server);
        var (item, path) = Item(100, server.AlreadyImportedSha);
        var dir = Path.GetDirectoryName(path)!;
        Temp.Write(dir, Path.GetFileNameWithoutExtension(path) + ".info.json", """{"title":"Lesson","upload_date":"20190304"}""");
        item.Video = Assert.Single(FolderScanner.Scan(dir, false, null).Videos);
        foreach (var step in item.Steps.Where(s => s.Kind is ImportStepKind.Hash or ImportStepKind.Encode)) step.Status = StepStatus.Skipped;
        using var queue = new ImportQueue(Path.Combine(dir, "queue.json"), [Step(server), new ExistingSidecarStep(api, ImportStepKind.ExistingDate)]);
        queue.Add([item]);
        await Temp.WaitUntil(() => { queue.Pump(); return item.Phase == ItemPhase.Done; });

        var call = Assert.Single(server.Calls, c => c.Path == "/api/admin/import/items/item-old/existing-sidecar");
        var body = JsonNode.Parse(call.Body)!.AsObject();
        Assert.Equal(["operationId", "publishAt"], body.Select(p => p.Key).Order());
        Assert.Equal("2019-03-04T00:00:00.000Z", body["publishAt"]!.GetValue<string>());
        Assert.Equal(outcome, item.Steps.Single(s => s.Kind == ImportStepKind.ExistingDate).SidecarOutcome);
        Assert.Contains(queue.LogLines(item.Id), l => l.Code == "sidecar_date_outcome" && l.Args is [var logged] && logged == outcome);
        Assert.Empty(server.Uploads);
    }

    [Theory]
    [InlineData("2019-03-04T00:00:00.000Z", true)]
    [InlineData("2999-01-01T00:00:00.000Z", false)]
    [InlineData("1999-01-01T00:00:00.000Z", false)]
    [InlineData(null, false)]
    public async Task A_past_date_is_the_original_one_and_a_coming_date_a_schedule(string? date, bool original)
    {
        var (item, _) = Item(100, new string('a', 64));
        item.Video = item.Video with { Metadata = new ImportMetadata { PublishAt = date } };
        Assert.Equal(original, item.Video.Metadata.HasOriginalDate);
        item.AttachToExisting();
        Assert.Equal(original ? StepStatus.Pending : StepStatus.Skipped, item.Steps.Single(s => s.Kind == ImportStepKind.ExistingDate).Status);
        if (date is null) return;

        item.ServerItemId = "item-1";
        var context = new RecordingContext();
        var server = new FakeServer();
        await new AttachStep(new ImportApiClient(new Uri("https://admin.api.example"), _ => Task.FromResult<string?>("t"), server)).RunAsync(item, context, default);
        Assert.Equal(date, server.LastSidecars!["publishAt"]!.GetValue<string>());
        Assert.Contains(original ? "original_date" : "publish_date", context.Lines.Single(l => l.Code == "sent").Text);
    }

    [Fact]
    public void Yt_dlp_s_exact_time_is_used_before_its_day()
    {
        var dir = Temp.Folder();
        Temp.Bytes(dir, "v.mp4", 10);
        Temp.Write(dir, "v.info.json", """{"title":"Lesson","upload_date":"20190304","timestamp":1551693045}""");
        Assert.Equal("2019-03-04T09:50:45.000Z", Assert.Single(FolderScanner.Scan(dir, false, null).Videos).Metadata.PublishAt);
    }

    [Fact]
    public async Task Existing_sidecar_validation_distinguishes_empty_and_oversized_files_with_actual_size()
    {
        var server = new FakeServer { AlreadyImportedSha = new string('a', 64) };
        var api = new ImportApiClient(new Uri("https://admin.api.example"), _ => Task.FromResult<string?>("t"), server);
        var (item, path) = Item(100, server.AlreadyImportedSha);
        item.AlreadyImported = true;
        item.ServerItemId = "item-old";
        var dir = Path.GetDirectoryName(path)!;
        var name = Path.GetFileNameWithoutExtension(path);

        // Empty (0-byte) caption
        var emptyCaption = Temp.Write(dir, name + ".en.srt", "");
        item.Video = item.Video with { Captions = [new CaptionFile("en", emptyCaption)] };
        item.Steps = [new StepState { Kind = ImportStepKind.ExistingCaption, CaptionLanguage = "en", Status = StepStatus.Running }];
        var emptyErr = await Assert.ThrowsAsync<StepFailedException>(() =>
            new ExistingSidecarStep(api, ImportStepKind.ExistingCaption).RunAsync(item, new RecordingContext(), default));
        Assert.Equal("invalid_caption", emptyErr.Code);
        Assert.Equal("The caption file is empty", emptyErr.Message);
        Assert.False(emptyErr.Retryable);

        // Whitespace-only caption
        Temp.Write(dir, name + ".en.srt", "   \r\n\t  ");
        var blankErr = await Assert.ThrowsAsync<StepFailedException>(() =>
            new ExistingSidecarStep(api, ImportStepKind.ExistingCaption).RunAsync(item, new RecordingContext(), default));
        Assert.Equal("invalid_caption", blankErr.Code);
        Assert.Equal("The caption file is empty", blankErr.Message);

        // Oversized caption at limit + 1 (exact bytes shown when rounding would hide overage)
        var limitPlusOneCaption = new byte[CaptionText.MaxBytes + 1];
        Array.Fill(limitPlusOneCaption, (byte)'a');
        File.WriteAllBytes(emptyCaption, limitPlusOneCaption);
        var limitPlusOneCaptionErr = await Assert.ThrowsAsync<StepFailedException>(() =>
            new ExistingSidecarStep(api, ImportStepKind.ExistingCaption).RunAsync(item, new RecordingContext(), default));
        Assert.Equal("invalid_caption", limitPlusOneCaptionErr.Code);
        Assert.Equal("The captions are 1,048,577 UTF-8 bytes (limit 1,048,576 bytes)", limitPlusOneCaptionErr.Message);
        Assert.False(limitPlusOneCaptionErr.Retryable);

        // Oversized caption (2.5 MiB)
        var bigCaptionBytes = new byte[2_621_440]; // 2.5 MiB
        Array.Fill(bigCaptionBytes, (byte)'a');
        File.WriteAllBytes(emptyCaption, bigCaptionBytes);
        var bigCaptionErr = await Assert.ThrowsAsync<StepFailedException>(() =>
            new ExistingSidecarStep(api, ImportStepKind.ExistingCaption).RunAsync(item, new RecordingContext(), default));
        Assert.Equal("invalid_caption", bigCaptionErr.Code);
        Assert.Equal("The captions are 2,621,440 UTF-8 bytes (limit 1,048,576 bytes)", bigCaptionErr.Message);
        Assert.False(bigCaptionErr.Retryable);

        // Oversized caption above UTF-32 + BOM early byte guard (limit + 4 bytes)
        var hugeCaptionBytes = new byte[(long)CaptionText.MaxBytes * 4 + 8];
        Array.Fill(hugeCaptionBytes, (byte)'a');
        File.WriteAllBytes(emptyCaption, hugeCaptionBytes);
        var hugeCaptionErr = await Assert.ThrowsAsync<StepFailedException>(() =>
            new ExistingSidecarStep(api, ImportStepKind.ExistingCaption).RunAsync(item, new RecordingContext(), default));
        Assert.Equal("invalid_caption", hugeCaptionErr.Code);
        Assert.Equal("The caption file is 4,194,312 bytes on disk and exceeds the 1 MiB UTF-8 limit", hugeCaptionErr.Message);
        Assert.False(hugeCaptionErr.Retryable);

        // Oversized thumbnail at limit + 1 (exact bytes shown when rounding would hide overage)
        var limitPlusOneThumb = Temp.Bytes(dir, name + ".jpg", (int)AttachStep.MaxThumbnailBytes + 1);
        item.Video = item.Video with { ThumbnailPath = limitPlusOneThumb };
        item.Steps = [new StepState { Kind = ImportStepKind.ExistingThumbnail, Status = StepStatus.Running }];
        var limitPlusOneThumbErr = await Assert.ThrowsAsync<StepFailedException>(() =>
            new ExistingSidecarStep(api, ImportStepKind.ExistingThumbnail).RunAsync(item, new RecordingContext(), default));
        Assert.Equal("thumbnail_unreadable", limitPlusOneThumbErr.Code);
        Assert.Equal("The thumbnail is 6,291,457 bytes (limit 6,291,456 bytes)", limitPlusOneThumbErr.Message);
        Assert.False(limitPlusOneThumbErr.Retryable);

        // Oversized thumbnail at 6.1 MiB (6,343,885 bytes)
        var overSixOneThumb = Temp.Bytes(dir, name + ".jpg", 6_343_885);
        item.Video = item.Video with { ThumbnailPath = overSixOneThumb };
        var overSixOneThumbErr = await Assert.ThrowsAsync<StepFailedException>(() =>
            new ExistingSidecarStep(api, ImportStepKind.ExistingThumbnail).RunAsync(item, new RecordingContext(), default));
        Assert.Equal("thumbnail_unreadable", overSixOneThumbErr.Code);
        Assert.Equal("The thumbnail is 6.1 MiB (limit 6 MiB)", overSixOneThumbErr.Message);
        Assert.False(overSixOneThumbErr.Retryable);

        // Oversized thumbnail (7 MiB)
        var bigThumb = Temp.Bytes(dir, name + ".jpg", 7_340_032); // 7 MiB
        item.Video = item.Video with { ThumbnailPath = bigThumb };
        var bigThumbErr = await Assert.ThrowsAsync<StepFailedException>(() =>
            new ExistingSidecarStep(api, ImportStepKind.ExistingThumbnail).RunAsync(item, new RecordingContext(), default));
        Assert.Equal("thumbnail_unreadable", bigThumbErr.Code);
        Assert.Equal("The thumbnail is 7 MiB (limit 6 MiB)", bigThumbErr.Message);
        Assert.False(bigThumbErr.Retryable);
    }

    [Fact]
    public async Task Existing_caption_allows_bom_encoded_utf32_right_at_utf8_byte_limit()
    {
        var server = new FakeServer { ExistingSidecar = _ => (HttpStatusCode.OK, "added") };
        var api = new ImportApiClient(new Uri("https://admin.api.example"), _ => Task.FromResult<string?>("t"), server);
        var (item, path) = Item(100, new string('a', 64));
        item.AlreadyImported = true;
        item.ServerItemId = "item-old";
        var dir = Path.GetDirectoryName(path)!;
        var name = Path.GetFileNameWithoutExtension(path);
        var utf32Path = Path.Combine(dir, name + ".en.srt");
        var utf32WithBom = new UTF32Encoding(bigEndian: false, byteOrderMark: true);
        using (var writer = new StreamWriter(utf32Path, append: false, utf32WithBom))
            writer.Write(new string('a', CaptionText.MaxBytes));
        Assert.Equal((long)CaptionText.MaxBytes * 4 + 4, new FileInfo(utf32Path).Length);

        item.Video = item.Video with { Captions = [new CaptionFile("en", utf32Path)] };
        item.Steps = [new StepState { Kind = ImportStepKind.ExistingCaption, CaptionLanguage = "en", Status = StepStatus.Running }];
        var ctx = new RecordingContext();
        Assert.Equal(StepResult.Done, await new ExistingSidecarStep(api, ImportStepKind.ExistingCaption).RunAsync(item, ctx, default));
        Assert.Equal("added", item.Steps[0].SidecarOutcome);
        Assert.Contains(ctx.Entries, l => l.Code == "sidecar_sending_caption" && l.Args is ["en", "4194308"]);
        Assert.Contains(ctx.Entries, l => l.Code == "sidecar_caption_outcome" && l.Args is ["en", "added"]);
    }

    [Theory]
    [InlineData("added", "Thumbnail added to the existing video", "Captions (en) added to the existing video")]
    [InlineData("unchanged", "Thumbnail already matches the existing video", "Captions (en) already match the existing video")]
    [InlineData("differs", "Existing thumbnail was kept; the local file differs", "Existing captions (en) were kept; the local file differs")]
    [InlineData("kept", "Existing thumbnail was kept", "Existing captions (en) were kept")]
    public async Task Existing_sidecar_logs_sending_size_and_server_outcome(string outcome, string expectedThumb, string expectedCaption)
    {
        var server = new FakeServer { ExistingSidecar = _ => (HttpStatusCode.OK, outcome) };
        var api = new ImportApiClient(new Uri("https://admin.api.example"), _ => Task.FromResult<string?>("t"), server);
        var (item, path) = Item(100, new string('a', 64));
        item.AlreadyImported = true;
        item.ServerItemId = "item-old";
        var dir = Path.GetDirectoryName(path)!;
        var name = Path.GetFileNameWithoutExtension(path);
        var thumb = Temp.Bytes(dir, name + ".jpg", 131_072); // 128 KiB
        var caption = Temp.Write(dir, name + ".en.srt", new string('a', 43_008)); // 42 KiB
        item.Video = item.Video with { ThumbnailPath = thumb, Captions = [new CaptionFile("en", caption)] };

        item.Steps = [new StepState { Kind = ImportStepKind.ExistingThumbnail, Status = StepStatus.Running }];
        var thumbCtx = new RecordingContext();
        Assert.Equal(StepResult.Done, await new ExistingSidecarStep(api, ImportStepKind.ExistingThumbnail).RunAsync(item, thumbCtx, default));
        Assert.Contains(thumbCtx.Entries, l => l.Code == "sidecar_sending_thumbnail" && l.Text == "Sending thumbnail (128 KiB)" && l.Args is ["131072"]);
        Assert.Contains(thumbCtx.Entries, l => l.Code == "sidecar_thumbnail_outcome" && l.Text == expectedThumb && l.Args is [var o] && o == outcome);

        item.Steps = [new StepState { Kind = ImportStepKind.ExistingCaption, CaptionLanguage = "en", Status = StepStatus.Running }];
        var captionCtx = new RecordingContext();
        Assert.Equal(StepResult.Done, await new ExistingSidecarStep(api, ImportStepKind.ExistingCaption).RunAsync(item, captionCtx, default));
        Assert.Contains(captionCtx.Entries, l => l.Code == "sidecar_sending_caption" && l.Text == "Sending captions (en, 42 KiB)" && l.Args is ["en", "43008"]);
        Assert.Contains(captionCtx.Entries, l => l.Code == "sidecar_caption_outcome" && l.Text == expectedCaption && l.Args is ["en", var o] && o == outcome);
    }

    [Theory]
    [InlineData("""{"outcome":"added","machineTrackKept":true}""", "added_beside", "Captions (en) added; the automatic ones stay")]
    [InlineData("""{"outcome":"differs","pending":true}""", "pending", "Captions (en) differ from the creator's; the creator chooses in Studio which to keep")]
    [InlineData("""{"outcome":"differs","pending":false}""", "differs", "Existing captions (en) were kept; the local file differs")]
    public async Task Existing_caption_outcomes_say_what_happened_to_the_other_track(string result, string outcome, string text)
    {
        var server = new FakeServer { ExistingSidecar = _ => (HttpStatusCode.OK, result) };
        var api = new ImportApiClient(new Uri("https://admin.api.example"), _ => Task.FromResult<string?>("t"), server);
        var (item, path) = Item(100, new string('a', 64));
        item.AlreadyImported = true;
        item.ServerItemId = "item-old";
        var caption = Temp.Write(Path.GetDirectoryName(path)!, "lesson.en.srt", "1");
        item.Video = item.Video with { Captions = [new CaptionFile("en", caption)] };
        item.Steps = [new StepState { Kind = ImportStepKind.ExistingCaption, CaptionLanguage = "en", Status = StepStatus.Running }];

        var ctx = new RecordingContext();
        Assert.Equal(StepResult.Done, await new ExistingSidecarStep(api, ImportStepKind.ExistingCaption).RunAsync(item, ctx, default));
        Assert.Equal(outcome, item.Steps[0].SidecarOutcome);
        Assert.Contains(ctx.Entries, l => l.Code == "sidecar_caption_outcome" && l.Text == text && l.Args is ["en", var o] && o == outcome);
    }

    /// <summary>The rows and the tests ask while the queue starts the step: it is never taken for done in between.</summary>
    [Fact]
    public async Task A_file_the_channel_has_never_reads_done_while_its_step_starts()
    {
        var (item, _) = Item(100);
        item.AlreadyImported = true;
        var step = new StepState { Kind = ImportStepKind.ExistingCaption, CaptionLanguage = "en" };
        item.Steps = [step];
        using var stop = new CancellationTokenSource();
        var queue = Task.Run(() =>
        {
            while (!stop.IsCancellationRequested)
            {
                step.Status = StepStatus.Running;
                Thread.SpinWait(20);
                step.Status = StepStatus.Pending;
                Thread.SpinWait(20);
            }
        });
        var done = 0;
        for (var i = 0; i < 300_000; i++) if (item.Phase == ItemPhase.Done) done++;
        await stop.CancelAsync();
        await queue;
        Assert.Equal(0, done);
    }

    /// <summary>The same while the file is found to be on the channel, and only its date and captions are still to be sent.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_file_found_on_the_channel_never_reads_done_before_the_rest_is_sent(bool captions)
    {
        var (item, _) = Item(100, new string('a', 64));
        item.AlreadyImported = true;
        item.Video = item.Video with { Metadata = new ImportMetadata { PublishAt = captions ? null : "2019-03-04T00:00:00.000Z" }, Captions = captions ? [new CaptionFile("en", "a.srt")] : [] };
        using var stop = new CancellationTokenSource();
        var queue = Task.Run(() =>
        {
            while (!stop.IsCancellationRequested)
            {
                item.AttachToExisting();
                foreach (var step in item.Steps) step.Status = StepStatus.Pending;
            }
        });
        var done = 0;
        for (var i = 0; i < 100_000; i++) if (item.Phase == ItemPhase.Done) done++;
        await stop.CancelAsync();
        await queue;
        Assert.Equal(0, done);
        item.AttachToExisting();
        Assert.Equal(captions ? ImportStepKind.ExistingCaption : ImportStepKind.ExistingDate, Assert.Single(item.Steps, s => s.Status == StepStatus.Pending && s.Kind != ImportStepKind.Dub).Kind);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Long_existing_caption_can_retry_unchanged_after_the_server_is_fixed(bool persistedFailure)
    {
        const string oldRejection = "Invalid subtitle file: Text too long for cue 1: 10904 characters (max 10000)";
        var (item, path) = Item(100);
        var captionPath = Temp.Write(Path.GetDirectoryName(path)!, "long.en.srt",
            "1\n00:00:01,000 --> 00:10:00,000\n" + string.Concat(Enumerable.Repeat("word ", 2181)).TrimEnd());
        item.Video = item.Video with { Captions = [new CaptionFile("en", captionPath)] };
        item.AlreadyImported = true;
        item.ServerItemId = "item-old";
        item.Steps = [new StepState { Kind = ImportStepKind.ExistingCaption, CaptionLanguage = "en" }];
        var step = item.Steps[0];
        var oldServer = true;
        var server = new FakeServer
        {
            ExistingSidecar = _ => oldServer
                ? (HttpStatusCode.UnprocessableEntity, JsonSerializer.Serialize(new { code = "invalid_caption", error = oldRejection }))
                : (HttpStatusCode.OK, "added"),
        };
        var api = new ImportApiClient(new Uri("https://admin.api.example"), _ => Task.FromResult<string?>("t"), server);
        var caption = new ExistingSidecarStep(api, ImportStepKind.ExistingCaption);
        if (persistedFailure)
        {
            step.Status = StepStatus.Failed;
            step.Attempts = 1;
            step.Retryable = false;
            step.LastErrorCode = "invalid_caption";
            step.LastError = oldRejection;
            step.FailedFile = new AlUmmahNow.ToolsCore.Import.Sources.SourceStat(new FileInfo(captionPath).Length, 1000);
        }

        using var queue = new ImportQueue(Path.Combine(Path.GetDirectoryName(path)!, "queue.json"), [caption], new RecordingSink());
        queue.Add([item]);
        queue.Start();
        await Temp.WaitUntil(() => item.Phase == ItemPhase.Failed, 20_000);
        Assert.Equal(1, step.Attempts);
        Assert.False(item.NeedsOtherFile);
        Assert.True(item.CanRetry);
        if (!persistedFailure) Assert.Null(step.FailedFile);

        oldServer = false;
        queue.Retry(item.Id);
        await Temp.WaitUntil(() => item.Phase == ItemPhase.Done, 20_000);
        Assert.Equal("added", step.SidecarOutcome);
        Assert.Null(step.FailedFile);
        Assert.Equal(persistedFailure ? 1 : 2, server.Calls.Count(c => c.Path.EndsWith("/existing-sidecar")));
        await queue.StopAsync();
    }

    [Fact]
    public async Task Unreadable_existing_caption_fails_once_without_error_report_continues_batch_and_retries_only_after_file_changes()
    {
        var server = new FakeServer { AlreadyImportedSha = new string('b', 64) };
        var badCaptionCalls = 0;
        var rejectAr = true;
        server.ExistingSidecar = part => part switch
        {
            "ar" when rejectAr => (HttpStatusCode.UnprocessableEntity, JsonSerializer.Serialize(new
            {
                success = false,
                code = "invalid_caption",
                error = "Invalid subtitle file: Invalid timing for cue 1: start=5s, end=2s",
            })),
            _ => (HttpStatusCode.OK, "added"),
        };
        var api = new ImportApiClient(new Uri("https://admin.api.example"), _ => Task.FromResult<string?>("t"), server);
        using var reporter = new ErrorReporter(api.ReportErrorsAsync, "1", () => "en", TimeSpan.FromHours(1));
        var sink = new ServerFailureSink(api, reporter);
        var steps = new IImportStep[]
        {
            Step(server),
            new ExistingSidecarStep(api, ImportStepKind.ExistingThumbnail),
            new ExistingSidecarStep(api, ImportStepKind.ExistingCaption),
        };

        var dir = Temp.Folder();
        var video1Path = Temp.Bytes(dir, "lesson-01.mp4", 100);
        var badArPath = Temp.Write(dir, "lesson-01.ar.srt", "1\n00:00:05,000 --> 00:00:02,000\nمرحبا\n");
        Temp.Write(dir, "lesson-01.en.srt", "1\n00:00:01,000 --> 00:00:02,000\nHello\n");

        var video2Path = Temp.Bytes(dir, "lesson-02.mp4", 100);
        Temp.Write(dir, "lesson-02.en.srt", "1\n00:00:01,000 --> 00:00:02,000\nSecond video\n");

        var scanned = FolderScanner.Scan(dir, false, null).Videos;
        var item1 = QueueItem.For(scanned.Single(v => v.Path == video1Path), "b1", "ch1", DateTimeOffset.UtcNow);
        var item2 = QueueItem.For(scanned.Single(v => v.Path == video2Path), "b1", "ch1", DateTimeOffset.UtcNow.AddSeconds(1));
        foreach (var item in new[] { item1, item2 })
        {
            item.Sha256 = server.AlreadyImportedSha;
            item.FingerprintHash = new string('f', 64);
            foreach (var step in item.Steps.Where(s => s.Kind is ImportStepKind.Hash or ImportStepKind.Encode))
                step.Status = StepStatus.Skipped;
        }

        using var look = new SemaphoreSlim(0);
        using var queue = new ImportQueue(Path.Combine(dir, "queue.json"), steps, sink)
        {
            LookAtFile = async (p, ct) =>
            {
                await look.WaitAsync(ct);
                return await AlUmmahNow.ToolsCore.Import.Sources.SourceAccess.Default.LookAsync(p, ct);
            },
        };
        queue.Add([item1, item2]);
        queue.Start();

        await Temp.WaitUntil(() => item1.Phase == ItemPhase.Failed && item2.Phase == ItemPhase.Done, 20_000);

        // The unreadable caption failed once, did not spam the Errors page, and let both the sibling caption and the next video finish.
        var failedStep = item1.Steps.Single(s => s.Kind == ImportStepKind.ExistingCaption && s.CaptionLanguage == "ar");
        Assert.Equal(StepStatus.Failed, failedStep.Status);
        Assert.Equal(1, failedStep.Attempts);
        Assert.Equal("invalid_caption", failedStep.LastErrorCode);
        Assert.Contains("Invalid timing for cue 1", failedStep.LastError);
        Assert.NotNull(failedStep.FailedFile);
        Assert.Equal("added", item1.Steps.Single(s => s.Kind == ImportStepKind.ExistingCaption && s.CaptionLanguage == "en").SidecarOutcome);
        Assert.Equal("added", item2.Steps.Single(s => s.Kind == ImportStepKind.ExistingCaption && s.CaptionLanguage == "en").SidecarOutcome);
        Assert.Equal(0, reporter.Waiting);
        Assert.DoesNotContain(server.Calls, c => c.Path.EndsWith("/errors"));

        // Unchanged broken file cannot be retried repeatedly.
        Assert.True(item1.NeedsOtherFile);
        Assert.False(item1.CanRetry);
        badCaptionCalls = server.Calls.Count(c => c.Path.EndsWith("/existing-sidecar") && c.Body.Contains("\"language\":\"ar\""));
        Assert.Equal(1, badCaptionCalls);
        queue.Retry(item1.Id);
        Assert.Equal(ItemPhase.Failed, item1.Phase);

        // Once the caption file is fixed on disk, LookAtFiles enables Retry and only the failed caption step re-runs.
        rejectAr = false;
        File.WriteAllText(badArPath, "1\n00:00:01,000 --> 00:00:04,000\nمرحبا بكم في الدرس\n");
        look.Release(10);
        await Temp.WaitUntil(() => item1.CanRetry, 40_000);
        queue.Retry(item1.Id);
        await Temp.WaitUntil(() => item1.Phase == ItemPhase.Done, 20_000);
        Assert.Equal("added", failedStep.SidecarOutcome);
        Assert.Null(failedStep.FailedFile);
        Assert.Equal(1, server.Calls.Count(c => c.Path.EndsWith("/existing-sidecar") && c.Body.Contains("\"language\":\"en\"") && c.Body.Contains("Hello")));
        await queue.StopAsync();
    }

    [Fact]
    public async Task A_file_changed_since_the_scan_is_refused_without_retrying()
    {
        var (item, path) = Item(100);
        File.AppendAllText(path, "more");
        var failure = await Assert.ThrowsAsync<StepFailedException>(() => Step(new FakeServer()).RunAsync(item, new RecordingContext(), default));
        Assert.False(failure.Retryable);
        Assert.Equal("file_changed", ImportQueue.ErrorCode(failure));
    }
}

public class AttachStepTests
{
    [Fact]
    public async Task Arabic_legacy_track_survives_a_bad_duplicate_and_chunked_attachment()
    {
        var dir = Temp.Folder();
        Temp.Bytes(dir, "talk.mp4", 10);
        Temp.Write(dir, "talk.ar_EG.srt", "");
        var vtt = "WEBVTT\n\n00:00.000 --> 00:01.000\nمرحبا بكم";
        File.WriteAllBytes(Path.Combine(dir, "talk.ar_EG.vtt"), CodePagesEncodingProvider.Instance.GetEncoding(1256)!.GetBytes(vtt));
        for (var i = 0; i < 20; i++) Temp.Write(dir, $"talk.en-{i:D2}.vtt", vtt);
        var video = Assert.Single(FolderScanner.Scan(dir, false, null).Videos);
        Assert.Equal(21, video.Captions.Count);
        Assert.EndsWith(".vtt", Assert.Single(video.Captions, c => c.Language == "ar-eg").Path);
        var server = new FakeServer();
        var api = new ImportApiClient(new Uri("https://admin.api.example"), _ => Task.FromResult<string?>("t"), server);
        var item = QueueItem.For(video, "b1", "ch1", DateTimeOffset.UtcNow);
        item.ServerItemId = "item-1";
        var step = new AttachStep(api);
        await step.RunAsync(item, new RecordingContext(), default);
        await step.RunAsync(item, new RecordingContext(), default);
        Assert.Equal(2, item.AttachJobs.Count);
        var batches = server.Calls.Select(c => JsonNode.Parse(c.Body)!["captions"]!.AsArray()).ToList();
        Assert.Equal([20, 1], batches.Select(b => b.Count));
        Assert.All(batches.SelectMany(b => b), c => Assert.Equal(vtt, c!["content"]!.GetValue<string>()));
    }

    [Theory]
    [InlineData(null, null, "0:00 Introduction\n1:13 The second proof")]
    [InlineData("lesson.chapters.txt", "0:00 Edited chapter", "0:00 Edited chapter")]
    [InlineData("lesson.chapters.json", """[{"start":0,"title":"Edited chapter"}]""", "0:00 Edited chapter")]
    public async Task Attaches_yt_dlp_chapters_after_reopening_the_queue_unless_a_chapter_sidecar_exists(
        string? chapterFile, string? chapterContents, string expected)
    {
        var dir = Temp.Folder();
        Temp.Bytes(dir, "lesson.mp4", 10);
        var metadataPath = Temp.YtDlpInfo(dir);
        if (chapterFile is not null)
            Temp.Write(dir, chapterFile, chapterContents!);
        var video = Assert.Single(FolderScanner.Scan(dir, false, null).Videos);
        var queuePath = Path.Combine(dir, "queue.json");
        using (var queue = new ImportQueue(queuePath, []))
            queue.Add([QueueItem.For(video, "b1", "ch1", DateTimeOffset.UtcNow)]);
        File.Delete(metadataPath);
        using var reopened = new ImportQueue(queuePath, []);
        var item = Assert.Single(reopened.Items);

        var payload = await AttachStep.BuildAsync(item.Video, AlUmmahNow.ToolsCore.Import.Sources.SourceAccess.Default, new RecordingContext(), default);

        Assert.Equal(expected, payload.Chapters);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Sends_captions_chapters_thumbnail_playlist_and_date_and_leaves_out_what_it_cannot_read(bool unfinished)
    {
        var root = Temp.Folder();
        var dir = unfinished ? Temp.Folder(Path.Combine(root, "v.download")) : root;
        Temp.Bytes(dir, "v.mp4", 10);
        Temp.Write(dir, "v.ar.srt", "1\n00:00:00,000 --> 00:00:01,000\nنص\n");
        Temp.Write(dir, "v.en.vtt", "  ");
        Temp.Write(dir, "v.chapters.json", "{ broken");
        var thumbnail = unfinished
            ? Temp.Bytes(Temp.Folder(Path.Combine(dir, ".thumbs")), "V.THUMB.PNG", 20)
            : Temp.Bytes(dir, "v.png", 20);
        Temp.Write(dir, "v.json", "{\"playlistId\":\"pl_9\",\"publishAt\":\"2026-12-24 08:00\"}");
        var scan = FolderScanner.Scan(root, true, null);
        var video = Assert.Single(unfinished ? scan.Unfinished : scan.Videos);
        var context = new RecordingContext();

        var payload = await AttachStep.BuildAsync(video, AlUmmahNow.ToolsCore.Import.Sources.SourceAccess.Default, context, default);

        Assert.Equal("ar", Assert.Single(payload.Captions!).Language);
        Assert.Null(payload.Chapters);
        Assert.Equal("image/png", payload.Thumbnail!.MimeType);
        Assert.Equal(Convert.ToBase64String(File.ReadAllBytes(thumbnail)), payload.Thumbnail.Data);
        Assert.Equal("pl_9", payload.PlaylistId);
        Assert.Equal("2026-12-24T08:00:00.000Z", payload.PublishAt);
        Assert.Equal(2, context.Lines.Count(l => l.Level == LogLevel.Warning));
    }

    [Fact]
    public async Task Nothing_to_attach_is_skipped_without_a_call()
    {
        var dir = Temp.Folder();
        Temp.Bytes(dir, "v.mp4", 10);
        var item = QueueItem.For(FolderScanner.Scan(dir, false, null).Videos[0], "b1", "ch1", DateTimeOffset.UtcNow);
        item.ServerItemId = "item-1";
        var server = new FakeServer();
        var step = new AttachStep(new ImportApiClient(new Uri("https://admin.api.example"), _ => Task.FromResult<string?>("t"), server));
        Assert.Equal(StepResult.Skipped, await step.RunAsync(item, new RecordingContext(), default));
        Assert.Empty(server.Calls);
    }
}

internal sealed class ScriptedStep : IImportStep
{
    private readonly Func<QueueItem, IStepContext, CancellationToken, Task<StepResult>> _run;
    public int Runs;
    public int Running;
    public int MostAtOnce;

    public ScriptedStep(ImportStepKind kind, Func<QueueItem, IStepContext, CancellationToken, Task<StepResult>>? run = null)
    {
        Kind = kind;
        _run = run ?? ((_, _, _) => Task.FromResult(StepResult.Done));
    }

    public ImportStepKind Kind { get; }

    public async Task<StepResult> RunAsync(QueueItem item, IStepContext context, CancellationToken ct)
    {
        Interlocked.Increment(ref Runs);
        var now = Interlocked.Increment(ref Running);
        MostAtOnce = Math.Max(MostAtOnce, now);
        try
        {
            return await _run(item, context, ct);
        }
        finally
        {
            Interlocked.Decrement(ref Running);
        }
    }
}

internal sealed class RecordingSink : IImportFailureSink
{
    public readonly List<(string Item, ImportStepKind Step, string Reference)> Failed = new();

    public Task ItemFailedAsync(QueueItem item, StepState step, Exception error, string reference, CancellationToken ct)
    {
        lock (Failed) Failed.Add((item.Id, step.Kind, reference));
        return Task.CompletedTask;
    }
}

public class ImportQueueTests
{
    private static ScannedVideo Video(string name = "a.mp4") =>
        new(Path.Combine(Path.GetTempPath(), name), 10, 0, "video/mp4", Array.Empty<CaptionFile>(), null, null, null, new ImportMetadata { FallbackTitle = name }, Array.Empty<ScanNote>());

    private static string QueuePath() => Path.Combine(Temp.Folder(), "queue.json");

    /// <summary>Every step, done at once, except the ones given.</summary>
    internal static IImportStep[] All(params ScriptedStep[] given) =>
        Enum.GetValues<ImportStepKind>().Select(k => (IImportStep?)given.FirstOrDefault(g => g.Kind == k) ?? new ScriptedStep(k)).ToArray();

    private static StepState S(QueueItem item, ImportStepKind kind) => item.Steps.Single(s => s.Kind == kind);

    private static async Task Drain(ImportQueue queue, Func<bool> done)
    {
        await Temp.WaitUntil(() =>
        {
            queue.Pump();
            return done();
        });
    }

    [Fact]
    public async Task Runs_each_files_steps_in_order_and_skips_the_rest_when_a_step_says_so()
    {
        var order = new ConcurrentQueue<string>();
        Func<ImportStepKind, ScriptedStep> step = k => new ScriptedStep(k, (item, _, _) =>
        {
            order.Enqueue($"{item.Video.FileName}:{k}");
            return Task.FromResult(k == ImportStepKind.Upload && item.Video.FileName == "b.mp4" ? StepResult.SkipRest : StepResult.Done);
        });
        using var queue = new ImportQueue(QueuePath(), Enum.GetValues<ImportStepKind>().Select(step));
        var a = QueueItem.For(Video("a.mp4"), "b1", "ch1", DateTimeOffset.UtcNow);
        var b = QueueItem.For(Video("b.mp4"), "b1", "ch1", DateTimeOffset.UtcNow.AddSeconds(1));
        queue.Add(new[] { a, b });

        await Drain(queue, () => queue.Items.All(i => i.Phase == ItemPhase.Done));

        Assert.Equal(new[] { "a.mp4:Hash", "a.mp4:Encode", "a.mp4:Upload", "a.mp4:Attach", "a.mp4:Transcribe", "a.mp4:Check", "a.mp4:Translate" }, order.Where(o => o.StartsWith("a")));
        Assert.DoesNotContain("b.mp4:Attach", order);
        Assert.Equal(StepStatus.Skipped, queue.Items[1].Steps.Single(s => s.Kind == ImportStepKind.Attach).Status);
        Assert.Contains("Finished", queue.LogText(a.Id));
    }

    [Fact]
    public async Task A_retryable_failure_waits_and_tries_again_then_fails_for_good_with_a_reported_reference()
    {
        var sink = new RecordingSink();
        var hash = new ScriptedStep(ImportStepKind.Hash, (_, _, _) => throw new ImportApiException(503, "internal_error", "down"));
        using var queue = new ImportQueue(QueuePath(), new IImportStep[] { hash }, sink, backoff: _ => TimeSpan.Zero);
        queue.Settings.MaxAttempts = 3;
        var item = QueueItem.For(Video(), "b1", "ch1", DateTimeOffset.UtcNow);
        queue.Add(new[] { item });

        await Drain(queue, () => queue.Items[0].Phase == ItemPhase.Failed);
        await Temp.WaitUntil(() => sink.Failed.Count == 1);

        Assert.Equal(3, hash.Runs);
        var step = queue.Items[0].Steps[0];
        Assert.Equal(StepStatus.Failed, step.Status);
        Assert.Equal("down (503 internal_error)", step.LastError);
        Assert.Equal("server", step.LastErrorCode);
        var failedLine = queue.LogLines(item.Id).Last(l => l.Code == "failed");
        Assert.Equal(new[] { "Hash", "3", "server", sink.Failed[0].Reference, "down (503 internal_error)" }, failedLine.Args);
        var log = queue.LogText(item.Id);
        Assert.Contains("attempt 1 failed", log);
        Assert.Contains(sink.Failed[0].Reference, log);
        Assert.Matches("^ERR-[0-9A-Z]{4}-[0-9A-Z]{4}$", sink.Failed[0].Reference);

        // Retry starts the step again with its attempts counted from zero
        queue.Retry(item.Id);
        Assert.Equal(StepStatus.Pending, queue.Items[0].Steps[0].Status);
        Assert.Equal(0, queue.Items[0].Steps[0].Attempts);
    }

    [Theory]
    [InlineData("{\"error\":{\"code\":\"offset_mismatch\"}}", "upload_offset_conflict")]
    [InlineData("{\"code\":\"conflict\",\"error\":\"Upload already completed\"}", "upload_already_complete")]
    [InlineData("Not JSON", "upload_offset_conflict")]
    public async Task A_patch_conflict_without_progress_uses_queue_backoff_and_can_be_retried(string body, string code)
    {
        var requests = new List<HttpMethod>();
        var handler = new FakeHandler
        {
            Answer = request =>
            {
                requests.Add(request.Method);
                if (request.Method == HttpMethod.Patch) return FakeHandler.Json(HttpStatusCode.Conflict, body);
                var reply = new HttpResponseMessage(HttpStatusCode.OK);
                reply.Headers.Add("Upload-Offset", "0");
                return reply;
            },
        };
        var tus = new TusClient(handler);
        var step = new ScriptedStep(ImportStepKind.Hash, async (_, _, ct) =>
        {
            await tus.PatchAsync(new Uri("https://videos.example/api/videos/tus/upload"), "token", new byte[10], 0, ct);
            return StepResult.Done;
        });
        var now = new ManualImportTime();
        using var queue = new ImportQueue(QueuePath(), [step], time: now, backoff: _ => TimeSpan.FromSeconds(10));
        queue.Settings.MaxAttempts = 2;
        var item = QueueItem.For(Video(), "b1", "ch1", now.GetUtcNow());
        queue.Add([item]);

        await Drain(queue, () => item.Phase == ItemPhase.RetryWaiting);
        Assert.Equal(new[] { HttpMethod.Patch, HttpMethod.Head }, requests);
        Assert.Equal(now.GetUtcNow().AddSeconds(10), item.CurrentStep!.NextAttemptAt);
        Assert.Equal(code, Assert.Single(item.Log, l => l.Code == "attempt_failed").Args![2]);
        Assert.Equal(0, queue.Pump());

        now.Now = now.Now.AddSeconds(10);
        await Drain(queue, () => item.Phase == ItemPhase.Failed);
        Assert.Equal(code, item.CurrentStep.LastErrorCode);
        Assert.Contains("Try again", item.CurrentStep.LastError);
        Assert.DoesNotContain("PATCH failed with 409", queue.LogText(item.Id));
        Assert.True(item.CurrentStep.CanTryAgain);
        queue.Retry(item.Id);
        Assert.Equal(StepStatus.Pending, item.CurrentStep.Status);
    }

    [Fact]
    public async Task Pause_resume_and_retry_keep_one_runner_for_an_item_and_its_duplicate()
    {
        var unwinding = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var upload = new ScriptedStep(ImportStepKind.Upload, async (_, _, ct) =>
        {
            if (!unwinding.Task.IsCompleted)
            {
                using var registration = ct.Register(() => unwinding.TrySetResult());
                await release.Task;
                ct.ThrowIfCancellationRequested();
            }
            return StepResult.Done;
        });
        using var queue = new ImportQueue(QueuePath(), [upload]);
        queue.SetParallel(ImportStepKind.Upload, 2);
        var first = QueueItem.For(Video(), "b1", "ch1", DateTimeOffset.UtcNow);
        var duplicate = QueueItem.For(Video("copy.mp4"), "b2", "ch1", first.CreatedAt.AddSeconds(1));
        foreach (var item in new[] { first, duplicate })
        {
            item.Sha256 = new string('a', 64);
            item.Steps.RemoveAll(s => s.Kind != ImportStepKind.Upload);
        }
        queue.Add([first]);
        try
        {
            Assert.Equal(1, queue.Pump());
            await Temp.WaitUntil(() => upload.Running == 1);
            queue.PauseAll();
            await unwinding.Task.WaitAsync(TimeSpan.FromSeconds(5));
            queue.Add([duplicate]);
            queue.ResumeAll();
            queue.Retry(first.Id);
            Assert.Equal(0, queue.Pump());
        }
        finally
        {
            release.TrySetResult();
        }
        await Drain(queue, () => first.Phase == ItemPhase.Done && duplicate.Phase == ItemPhase.Done);
        Assert.Equal(3, upload.Runs);
        Assert.Equal(1, upload.MostAtOnce);
    }

    internal sealed class ManualImportTime : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 11, 28, 18, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_removed_or_cleared_entry_has_no_log_and_readding_the_file_starts_a_new_log(bool clearDone)
    {
        var path = QueuePath();
        var when = new ManualImportTime();
        var initial = QueueItem.For(Video(), "b1", "ch1", when.Now);
        var live = QueueItem.For(Video("other.mp4"), "b1", "ch1", when.Now);
        string newId;
        using (var queue = new ImportQueue(path, All(), time: when))
        {
            queue.Add([initial, live]);
            queue.Pause(live.Id);
            if (clearDone)
            {
                await Drain(queue, () => initial.Phase == ItemPhase.Done);
                Assert.Equal(1, queue.ClearDone());
            }
            else
            {
                queue.Pause(initial.Id);
                queue.Remove(initial.Id);
            }
            Assert.Empty(initial.Log);
            Assert.Empty(queue.LogLines(initial.Id));
            Assert.Empty(queue.LogLines(initial));

            when.Now = when.Now.AddDays(1);
            var added = QueueItem.For(initial.Video, "b2", initial.ChannelId, when.Now);
            newId = added.Id;
            added.Log.Add(new LogLine(initial.CreatedAt, LogLevel.Info, "Old entry's event"));
            queue.Add([added]);
            Assert.Equal("added", Assert.Single(queue.LogLines(newId)).Code);
            Assert.DoesNotContain("Old entry's event", DiagnosticLog.Build(added, "v1", lines: queue.LogLines(added)).Content);
        }

        using var restarted = new ImportQueue(path, []);
        Assert.Null(restarted.Find(initial.Id));
        Assert.Empty(restarted.LogLines(initial.Id));
        Assert.Equal(new[] { "added", "paused" }, restarted.LogLines(live.Id).Select(l => l.Code));
        Assert.Equal(when.Now, Assert.Single(restarted.LogLines(newId)).At);
    }

    [Fact]
    public void Startup_prunes_the_history_before_a_reused_entry_was_added_again()
    {
        var path = QueuePath();
        var when = new ManualImportTime();
        var item = QueueItem.For(Video(), "b1", "ch1", when.Now);
        item.Log.Add(new LogLine(when.Now, LogLevel.Info, "Added", "added"));
        item.Log.Add(new LogLine(when.Now, LogLevel.Info, "Paused", "paused"));
        when.Now = when.Now.AddDays(1);
        item.Log.Add(new LogLine(when.Now, LogLevel.Info, "Added again", "added"));
        item.Log.Add(new LogLine(when.Now.AddMinutes(1), LogLevel.Info, "Resumed", "resumed"));
        var options = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web);
        File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(new { Settings = new QueueSettings(), Items = new[] { item } }, options));

        using var migrated = new ImportQueue(path, []);
        Assert.Equal(new[] { "added", "resumed" }, migrated.LogLines(item.Id).Select(l => l.Code));
        using var reopened = new ImportQueue(path, []);
        Assert.Equal(new[] { "added", "resumed" }, reopened.LogLines(item.Id).Select(l => l.Code));
    }

    [Fact]
    public void Each_failure_has_a_code_for_the_apps_words()
    {
        Assert.Equal("admin_unreachable", ImportQueue.ErrorCode(new ImportApiException(0, "unreachable", "x")));
        Assert.Equal("signed_out", ImportQueue.ErrorCode(new ImportApiException(401, "signed_out", "x")));
        Assert.Equal("server", ImportQueue.ErrorCode(new ImportApiException(409, "channel_suspended", "x")));
        Assert.Equal("videos_unreachable", ImportQueue.ErrorCode(new TusException(0, "x")));
        Assert.Equal("upload_refused", ImportQueue.ErrorCode(new TusException(413, "x")));
        Assert.Equal("upload_gone", ImportQueue.ErrorCode(new TusGoneException("x")));
        Assert.Equal("server_unreachable", ImportQueue.ErrorCode(new HttpRequestException("Socket closed")));
        Assert.Equal("file_missing", ImportQueue.ErrorCode(new FileNotFoundException("x")));
        Assert.Equal("file_denied", ImportQueue.ErrorCode(new UnauthorizedAccessException("x")));
        Assert.Equal("file_read", ImportQueue.ErrorCode(new IOException("x")));
        Assert.Equal("not_hashed", ImportQueue.ErrorCode(new StepFailedException("not_hashed", "x", false)));
        Assert.Equal("unexpected", ImportQueue.ErrorCode(new InvalidOperationException("x")));
    }

    [Fact]
    public async Task A_failure_retrying_cannot_fix_fails_at_once()
    {
        var hash = new ScriptedStep(ImportStepKind.Hash, (_, _, _) => throw new FileNotFoundException("gone"));
        using var queue = new ImportQueue(QueuePath(), new IImportStep[] { hash }, new RecordingSink(), backoff: _ => TimeSpan.Zero);
        queue.Add(new[] { QueueItem.For(Video(), "b1", "ch1", DateTimeOffset.UtcNow) });
        await Drain(queue, () => queue.Items[0].Phase == ItemPhase.Failed);
        Assert.Equal(1, hash.Runs);
    }

    [Fact]
    public async Task A_retry_waits_for_its_time_and_honours_the_servers_retry_after()
    {
        var calls = 0;
        var hash = new ScriptedStep(ImportStepKind.Hash, (_, _, _) => ++calls == 1 ? throw new ImportApiException(429, "rate_limited", "slow down", TimeSpan.FromMinutes(5)) : Task.FromResult(StepResult.Done));
        using var queue = new ImportQueue(QueuePath(), new IImportStep[] { hash }, backoff: _ => TimeSpan.FromSeconds(1));
        var item = QueueItem.For(Video(), "b1", "ch1", DateTimeOffset.UtcNow);
        queue.Add(new[] { item });
        await Drain(queue, () => queue.Items[0].Phase == ItemPhase.RetryWaiting);

        var next = queue.Items[0].NextAttemptAt!.Value;
        Assert.InRange(next - DateTimeOffset.UtcNow, TimeSpan.FromMinutes(4), TimeSpan.FromMinutes(5));
        Assert.Equal(0, queue.Pump());
        // Retry does not wait
        queue.Retry(item.Id);
        await Drain(queue, () => queue.Items[0].Steps[0].Status == StepStatus.Done);
    }

    [Fact]
    public async Task Each_step_runs_at_most_its_parallel_setting_at_once()
    {
        var gate = new TaskCompletionSource();
        var upload = new ScriptedStep(ImportStepKind.Upload, async (_, _, _) => { await gate.Task; return StepResult.Done; });
        using var queue = new ImportQueue(QueuePath(), ImportQueueTests.All(upload));
        queue.SetParallel(ImportStepKind.Upload, 2);
        queue.SetParallel(ImportStepKind.Hash, 99);
        Assert.Equal(8, queue.Settings.ParallelFor(ImportStepKind.Hash));
        queue.SetParallel(ImportStepKind.Upload, 9);
        Assert.Equal(QueueSettings.MaxUploads, queue.Settings.ParallelFor(ImportStepKind.Upload));
        queue.SetParallel(ImportStepKind.Upload, 2);
        queue.Add(Enumerable.Range(0, 5).Select(i => QueueItem.For(Video($"{i}.mp4"), "b1", "ch1", DateTimeOffset.UtcNow.AddSeconds(i))));

        await Drain(queue, () => upload.Running == 2 && queue.Items.Count(i => S(i, ImportStepKind.Upload).Status == StepStatus.Pending && S(i, ImportStepKind.Encode).Status == StepStatus.Done) == 3);
        queue.Pump();
        Assert.Equal(2, upload.Running);
        gate.SetResult();
        await Drain(queue, () => queue.Items.All(i => i.Phase == ItemPhase.Done));
        Assert.Equal(2, upload.MostAtOnce);
    }

    [Fact]
    public async Task Pausing_stops_the_running_step_without_counting_the_attempt_and_resume_runs_it_again()
    {
        var started = new TaskCompletionSource();
        var runs = 0;
        var upload = new ScriptedStep(ImportStepKind.Upload, async (_, _, ct) =>
        {
            if (++runs == 1)
            {
                started.SetResult();
                await Task.Delay(Timeout.Infinite, ct);
            }
            return StepResult.Done;
        });
        using var queue = new ImportQueue(QueuePath(), ImportQueueTests.All(upload));
        var item = QueueItem.For(Video(), "b1", "ch1", DateTimeOffset.UtcNow);
        queue.Add(new[] { item });
        var pump = Drain(queue, () => started.Task.IsCompleted);
        await pump;

        queue.Pause(item.Id);
        // It reads Paused at once; the step itself stops a moment later
        Assert.Equal(ItemPhase.Paused, queue.Items[0].Phase);
        await Temp.WaitUntil(() => S(queue.Items[0], ImportStepKind.Upload).Status == StepStatus.Pending);
        Assert.Equal(0, S(queue.Items[0], ImportStepKind.Upload).Attempts);
        Assert.Equal(0, queue.Pump());

        queue.Resume(item.Id);
        await Drain(queue, () => queue.Items[0].Phase == ItemPhase.Done);
        Assert.Equal(2, runs);

        // Pause all holds every file
        queue.Add(new[] { QueueItem.For(Video("b.mp4"), "b1", "ch1", DateTimeOffset.UtcNow) });
        queue.PauseAll();
        Assert.Equal(0, queue.Pump());
        queue.ResumeAll();
        await Drain(queue, () => queue.Items.All(i => i.Phase == ItemPhase.Done));
    }

    [Fact]
    public async Task The_queue_survives_a_restart_and_a_step_that_was_running_starts_again()
    {
        var path = QueuePath();
        var hold = new TaskCompletionSource<StepResult>();
        var first = new ImportQueue(path, new IImportStep[] { new ScriptedStep(ImportStepKind.Hash, (i, _, _) => { i.Sha256 = "abc"; return Task.FromResult(StepResult.Done); }), new ScriptedStep(ImportStepKind.Encode), new ScriptedStep(ImportStepKind.Upload, (i, ctx, _) => { i.UploadOffset = 42; ctx.Save(); return hold.Task; }) });
        var item = QueueItem.For(Video(), "b1", "ch1", DateTimeOffset.UtcNow);
        first.Add(new[] { item });
        await Drain(first, () => first.Items[0].UploadOffset == 42);

        // The app closes mid-upload: the saved file still says Running
        var second = new ImportQueue(path, new IImportStep[] { new ScriptedStep(ImportStepKind.Upload), new ScriptedStep(ImportStepKind.Attach), new ScriptedStep(ImportStepKind.Transcribe), new ScriptedStep(ImportStepKind.Check), new ScriptedStep(ImportStepKind.Translate) });
        var restored = Assert.Single(second.Items);
        Assert.Equal("abc", restored.Sha256);
        Assert.Equal(42, restored.UploadOffset);
        Assert.Equal(StepStatus.Done, S(restored, ImportStepKind.Hash).Status);
        Assert.Equal(StepStatus.Pending, S(restored, ImportStepKind.Upload).Status);
        Assert.Contains("Upload: started", second.LogText(restored.Id));
        await Drain(second, () => second.Items[0].Phase == ItemPhase.Done);
        hold.SetResult(StepResult.Done);
        first.Dispose();
        second.Dispose();
    }

    [Fact]
    public async Task Remove_and_clear_done_take_files_out_of_the_queue()
    {
        using var queue = new ImportQueue(QueuePath(), ImportQueueTests.All());
        var a = QueueItem.For(Video("a.mp4"), "b1", "ch1", DateTimeOffset.UtcNow);
        var b = QueueItem.For(Video("b.mp4"), "b1", "ch1", DateTimeOffset.UtcNow);
        queue.Add(new[] { a, b });
        queue.Pause(b.Id);
        await Drain(queue, () => queue.Items.First(i => i.Id == a.Id).Phase == ItemPhase.Done);
        Assert.Equal(1, queue.ClearDone());
        queue.Remove(b.Id);
        Assert.Empty(queue.Items);
    }
}

public class ErrorReportingTests
{
    [Fact]
    public async Task Reports_wait_while_the_server_is_away_and_go_once_it_answers()
    {
        var sent = new List<ErrorReport>();
        var up = false;
        using var reporter = new ErrorReporter((batch, _) =>
        {
            if (!up) throw new ImportApiException(0, "unreachable", "away");
            sent.AddRange(batch);
            return Task.CompletedTask;
        }, "1.2.3", () => "ar", TimeSpan.FromHours(1));

        Exception thrown;
        try { throw new InvalidOperationException("boom"); } catch (Exception ex) { thrown = ex; }
        var reference = reporter.Report("unhandled", thrown, "boom", route: "/import");
        Assert.Matches("^ERR-[0-9A-Z]{4}-[0-9A-Z]{4}$", reference);
        await reporter.FlushAsync();
        Assert.Equal(1, reporter.Waiting);

        up = true;
        await reporter.FlushAsync();
        var report = Assert.Single(sent);
        Assert.Equal(reference, report.Ref);
        Assert.Equal("1.2.3", report.Release);
        Assert.Equal("ar", report.Locale);
        Assert.NotNull(report.Stack);
        Assert.Equal(0, reporter.Waiting);
    }

    [Fact]
    public async Task A_report_the_server_refuses_is_dropped_and_batches_hold_at_most_twenty()
    {
        var batches = new List<int>();
        using var reporter = new ErrorReporter((batch, _) =>
        {
            batches.Add(batch.Count);
            if (batches.Count == 1) throw new ImportApiException(400, "invalid_request", "No valid reports");
            return Task.CompletedTask;
        }, "1", () => "en", TimeSpan.FromHours(1));
        for (var i = 0; i < 45; i++) reporter.Report("upload", new IOException("x"), "x");
        await reporter.FlushAsync();
        Assert.Equal(new[] { 20, 20, 5 }, batches);
        Assert.Equal(0, reporter.Waiting);
    }

    [Fact]
    public async Task A_file_that_failed_for_good_marks_its_server_item_failed_and_reports_the_same_reference()
    {
        var server = new FakeServer();
        var api = new ImportApiClient(new Uri("https://admin.api.example"), _ => Task.FromResult<string?>("t"), server);
        using var reporter = new ErrorReporter(api.ReportErrorsAsync, "1", () => "en", TimeSpan.FromHours(1));
        var item = QueueItem.For(new ScannedVideo("/x/a.mp4", 10, 0, "video/mp4", Array.Empty<CaptionFile>(), null, null, null, new ImportMetadata(), Array.Empty<ScanNote>()), "b1", "ch1", DateTimeOffset.UtcNow);
        item.ServerItemId = "item-7";
        var step = item.Steps.Single(s => s.Kind == ImportStepKind.Upload);
        step.Attempts = 6;

        await new ServerFailureSink(api, reporter).ItemFailedAsync(item, step, new TusException(503, "PATCH failed with 503"), "ERR-AAAA-BBBB", default);

        var failed = server.Calls.Single(c => c.Path.EndsWith("/items/item-7/failed"));
        Assert.Contains("ERR-AAAA-BBBB", failed.Body);
        var report = JsonNode.Parse(server.Calls.Single(c => c.Path.EndsWith("/errors")).Body)!["events"]![0]!;
        Assert.Equal("upload", report["kind"]!.GetValue<string>());
        Assert.Equal("ERR-AAAA-BBBB", report["ref"]!.GetValue<string>());
        Assert.Equal(503, report["status"]!.GetValue<int>());
        Assert.Equal("Upload", report["extra"]!["step"]!.GetValue<string>());
        Assert.DoesNotContain("a.mp4", report.ToJsonString());
    }

    [Theory]
    [InlineData("not_video", false)]
    [InlineData("content_changed", false)]
    [InlineData("file_changed", false)]
    [InlineData("file_writing", false)]
    [InlineData("file_missing", false)]
    [InlineData("file_link", false)]
    [InlineData("not_hashed", true)]
    [InlineData("upload_left", true)]
    [InlineData("file_read", true)]
    public async Task What_was_found_out_about_a_file_is_no_error_report_and_still_marks_its_server_item(string code, bool reported)
    {
        var server = new FakeServer();
        var api = new ImportApiClient(new Uri("https://admin.api.example"), _ => Task.FromResult<string?>("t"), server);
        using var reporter = new ErrorReporter(api.ReportErrorsAsync, "1", () => "en", TimeSpan.FromHours(1));
        var item = QueueItem.For(new ScannedVideo("/x/a.mp4", 10, 0, "video/mp4", Array.Empty<CaptionFile>(), null, null, null, new ImportMetadata(), Array.Empty<ScanNote>()), "b1", "ch1", DateTimeOffset.UtcNow);
        item.ServerItemId = "item-7";
        var step = item.Steps.Single(s => s.Kind == ImportStepKind.Upload);
        await new ServerFailureSink(api, reporter).ItemFailedAsync(item, step, new StepFailedException(code, "What happened", retryable: false), "ERR-AAAA-BBBB", default);
        Assert.Equal(reported, server.Calls.Any(c => c.Path.EndsWith("/errors")));
        var failed = server.Calls.Single(c => c.Path.EndsWith("/items/item-7/failed"));
        Assert.Contains("What happened", failed.Body);
        Assert.Equal(reported, failed.Body.Contains("ERR-AAAA-BBBB"));
    }
}
