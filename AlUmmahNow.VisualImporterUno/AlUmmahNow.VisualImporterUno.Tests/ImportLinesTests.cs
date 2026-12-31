using System.Globalization;
using System.IO;
using AlUmmahNow.ToolsCore.Import.Sources;
using AlUmmahNow.ToolsCore.Import;
using AlUmmahNow.VisualImporterUno.Shell;
using AlUmmahNow.VisualImporterUno.ViewModels;
using FluentAssertions;
using Microsoft.UI.Xaml;
using Xunit;
using LogLevel = AlUmmahNow.ToolsCore.Import.LogLevel;

namespace AlUmmahNow.VisualImporterUno.Tests;

/// <summary>The lines of a log entry and of a failure, each in its own direction, and with no mark Uno draws as a box.</summary>
[Collection("CultureSensitive")]
public sealed class ImportLinesTests
{
    private static void WithCulture(string cultureName, Action test)
    {
        var original = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = new CultureInfo(cultureName);
            test();
        }
        finally
        {
            CultureInfo.CurrentUICulture = original;
        }
    }

    [Theory]
    [InlineData("en-US", "the server’s check: checking the server again")]
    [InlineData("ar", "فحص الخادم: إعادة التحقق من الخادم")]
    public void A_manual_recheck_uses_the_localized_step_and_message(string culture, string expected) => WithCulture(culture, () =>
    {
        var line = new LogLine(DateTimeOffset.UnixEpoch, LogLevel.Info, "", "recheck", ["Check"]);
        Assert.Equal(expected, BulkImportViewModel.LogText(line));
    });

    [Theory]
    [InlineData("en-US", "Sent original date; the server attaches them", "The existing video now has its original date")]
    [InlineData("ar", "أُرسل: تاريخ النشر الأصلي، ويُلحقه الخادم", "أصبح للمرئي الموجود تاريخ نشره الأصلي")]
    public void An_original_date_is_named_as_one_and_not_as_a_schedule(string culture, string sent, string added) => WithCulture(culture, () =>
    {
        Assert.Equal(sent, BulkImportViewModel.LogText(new LogLine(DateTimeOffset.UnixEpoch, LogLevel.Info, "", "sent", ["job", "original_date"])));
        Assert.Equal(added, BulkImportViewModel.LogText(new LogLine(DateTimeOffset.UnixEpoch, LogLevel.Info, "", "sidecar_date_outcome", ["added"])));
    });

    [Theory]
    [InlineData("en-US", "The existing video kept its date: it has another original date, or someone chose its date")]
    [InlineData("ar", "بقي تاريخ المرئي الموجود كما هو: له تاريخ أصلي آخر، أو اختار شخص تاريخه")]
    public void A_video_that_kept_its_date_says_so_in_its_row_and_its_log(string culture, string kept) => WithCulture(culture, () =>
    {
        var video = new ScannedVideo("/videos/lesson.mp4", 100, 0, "video/mp4", [], null, null, null, new ImportMetadata { FallbackTitle = "lesson" }, []);
        var step = new StepState { Kind = ImportStepKind.ExistingDate, Status = StepStatus.Done, SidecarOutcome = "kept" };
        var item = new QueueItem { AlreadyImported = true, Video = video, Steps = [step] };
        var row = new QueueRow(item.Id, video.FileName, "Lesson");
        row.Update(item, null);
        Assert.Equal((true, kept), (row.ShowNote, row.Note.Replace('\u00A0', ' ')));
        Assert.Equal(Loc.Get("ImportPhase_AlreadyImported"), row.Status);
        Assert.DoesNotContain(Loc.Get("ImportPart_original_date"), row.Status);
        Assert.Equal(kept, BulkImportViewModel.LogText(new LogLine(DateTimeOffset.UnixEpoch, LogLevel.Info, "", "sidecar_date_outcome", ["kept"])).Replace('\u00A0', ' '));

        step.SidecarOutcome = "added";
        row.Update(item, null);
        Assert.False(row.ShowNote);
        Assert.Contains(Loc.Get("ImportPart_original_date"), row.Status);
    });

    [Theory]
    [InlineData("en-US", "27 Nov 2026", "28 Nov 2026")]
    [InlineData("ar", "27 نوفمبر 2026", "28 نوفمبر 2026")]
    public void The_open_and_copied_log_include_local_dates_when_the_lines_span_days(string culture, string previous, string today)
    {
        WithCulture(culture, () =>
        {
            DateTimeOffset Local(int day, int hour, int minute) => new(new DateTime(2026, 11, day, hour, minute, 0, DateTimeKind.Local));
            var first = new LogLine(Local(27, 23, 58), LogLevel.Info, "one");
            var next = new LogLine(Local(28, 0, 1), LogLevel.Info, "two");
            var later = new LogLine(Local(28, 0, 2), LogLevel.Info, "three");
            var row = new QueueRow("id", "video.mp4", "Video");
            row.SetLog([first]);
            row.LogEntries[0].Time.Should().Be(Loc.TimeWithZone(first.At.LocalDateTime));
            row.SetLog([first, next]);
            row.LogEntries[0].Time.Should().Contain(Loc.IsArabic ? Loc.ToArabicDigits(previous) : previous);
            row.LogEntries[1].Time.Should().Contain(Loc.IsArabic ? Loc.ToArabicDigits(today) : today);
            var copied = ImportQueueLogs.FormatLog(row.FileName, [first, next]).Split('\n');
            copied[1].Should().StartWith(Loc.IsArabic ? "٢٧ نوفمبر ٢٠٢٦" : previous);
            copied[2].Should().StartWith(Loc.IsArabic ? "٢٨ نوفمبر ٢٠٢٦" : today);

            // A capped log replaces old lines without changing its count.
            row.SetLog([next, later]);
            row.LogEntries[0].Time.Should().Be(Loc.TimeWithZone(next.At.LocalDateTime));
            row.LogEntries[1].Lines.Should().Equal("three");
            row.SetLog([]);
            row.LogEntries.Should().BeEmpty();
        });
    }

    [Theory]
    [InlineData("en-US", "Earlier attempts (2)")]
    [InlineData("ar", "المحاولات السابقة (٢)")]
    public void The_earlier_attempt_count_uses_the_interface_language(string culture, string label) => WithCulture(culture, () =>
    {
        var row = new QueueRow("id", "video.mp4", "Video");
        row.SetLog(new[] { "added", "started", "attempt", "resumed" }
            .Select(code => new LogLine(DateTimeOffset.UnixEpoch, LogLevel.Info, code, code)).ToArray());

        row.EarlierAttemptsLabel.Should().Be(label);
    });

    [Theory]
    [InlineData("en-US", "server", "Try again")]
    [InlineData("ar", "الخادم", "أعد المحاولة")]
    public void Upload_conflicts_explain_how_to_retry_in_the_apps_language(string culture, string server, string retry)
    {
        WithCulture(culture, () =>
        {
            foreach (var code in new[] { "upload_offset_conflict", "upload_already_complete", "upload_refused" })
            {
                BulkImportViewModel.ErrorText(code, "PATCH failed with 409").Should().Contain(server).And.Contain(retry)
                    .And.NotContain("PATCH failed with 409");
            }
        });
    }

    [Theory]
    [InlineData("en-US", "removed the video", "no longer on the site", "to a new one")]
    [InlineData("ar", "أزال الخادم", "على الموقع", "إلى مرئي جديد")]
    public void A_video_gone_from_the_server_is_said_in_the_apps_language(string culture, string twice, string removed, string replaced) => WithCulture(culture, () =>
    {
        BulkImportViewModel.ErrorText("video_gone", "x").Should().Contain(twice);
        BulkImportViewModel.ErrorText("video_removed", "No such video").Should().Contain(removed).And.NotContain("No such video");
        BulkImportViewModel.LogText(new LogLine(DateTimeOffset.UnixEpoch, LogLevel.Warning, "x", "video_replaced")).Should().Contain(replaced);
    });

    private const string Share = @"\\nas\media\a.mp4";
    private const string System59 = "An unexpected network error occurred";

    private static IEnumerable<LogLine> Lines()
    {
        LogLine L(string code, params string[] args) => new(DateTimeOffset.UtcNow, LogLevel.Info, "x", code, args);
        yield return L("share_path", Share);
        yield return L("share_chosen", @"Y:\a.mp4");
        yield return L("share_tool", System59);
        yield return L("share_back", "123456");
        yield return L("hash_resumed", "123456");
        yield return L("sent_check", "123456");
        yield return L("video_unchecked");
        yield return L("video_undecided");
        yield return L("upload_kept", "409");
        yield return L("cloud_download");
        yield return L("read_failed", "share_lost", "Windows", "59", System59, "123456", Share);
        yield return L("attempt_failed", "Hash", "1", "share_lost", "10", "x", "Windows", "59", System59, "123456");
        yield return L("failed", "Hash", "6", "share_damaged", "ERR-AAAA-BBBB", "x", "Windows", "59", System59, "123456");
    }

    [Theory]
    [InlineData("en-US")]
    [InlineData("ar")]
    public void No_line_holds_a_direction_mark_and_paths_and_system_words_stand_alone(string culture) => WithCulture(culture, () =>
    {
        foreach (var line in Lines())
        {
            var text = BulkImportViewModel.LogText(line);
            text.Should().NotMatchRegex("[\u200E\u200F\u202A-\u202E\u2066-\u2069]");
            var lines = text.Split('\n');
            if (line.Code is "share_path" or "read_failed") lines.Should().Contain(Share);
            if (line.Args!.Contains(System59)) lines.Should().Contain(System59);
        }
        BulkImportViewModel.ErrorText("share_lost", "x", new ReadError("Windows", 59, System59, 123_456)).Should().NotMatchRegex("[\u2066-\u2069]");
    });

    [Fact]
    public void An_arabic_reference_stands_on_its_own_line() => WithCulture("ar", () =>
        BulkImportViewModel.LogText(Lines().Single(l => l.Code == "failed")).Split('\n')[^1].Should().Be("ERR-AAAA-BBBB"));

    [Theory]
    [InlineData(@"\\nas\media\a.mp4", true)]
    [InlineData(@"Y:\a.mp4", true)]
    [InlineData("/Volumes/Media/a.mp4", true)]
    [InlineData(System59, false)]
    [InlineData("Windows error 59", false)]
    [InlineData("a: b", false)]
    [InlineData("a", false)]
    public void A_path_line_is_known_as_one(string text, bool path)
    {
        var line = new ShownLine(text);
        line.IsPath.Should().Be(path);
        line.IsText.Should().Be(!path);
        line.Path.Should().Be(path ? text : null);
    }

    [Fact]
    public void On_an_arabic_page_the_apps_words_run_right_to_left_and_the_systems_left_to_right()
    {
        WithCulture("ar", () =>
        {
            new ShownLine("توقفت القراءة عند البايت ٥").Direction.Should().Be(FlowDirection.RightToLeft);
            var system = new ShownLine(System59);
            system.Direction.Should().Be(FlowDirection.LeftToRight);
            system.Align.Should().Be(HorizontalAlignment.Left);
            system.TextAlign.Should().Be(TextAlignment.Right, "a Latin line that wraps keeps the Arabic lines' right edge");
            new ShownLine("توقفت القراءة عند البايت ٥").TextAlign.Should().Be(TextAlignment.Left, "Left is the start edge, the right in Arabic");
        });
        WithCulture("en-US", () =>
        {
            new ShownLine(System59).Align.Should().Be(HorizontalAlignment.Stretch);
            new ShownLine(System59).TextAlign.Should().Be(TextAlignment.Left);
        });
        ShownLine.Of("").Should().BeEmpty();
    }

    [Fact]
    public void Arabic_lines_share_a_selectable_block_with_explicit_breaks()
    {
        const string text = "أعد المحاولة للمتابعة.\n\nالمرجع:";
        WithCulture("ar", () =>
        {
            var block = ShownLine.Of("أعد المحاولة للمتابعة.\nالمرجع:").Should().ContainSingle().Which;
            var inlines = new List<string>();
            SelectableLines.WriteInlines(block.Text, inlines.Add, () => inlines.Add("\n"));
            inlines.Should().Equal("أعد المحاولة للمتابعة.", "\n", "المرجع:");
            inlines.Clear();
            SelectableLines.WriteInlines(text, inlines.Add, () => inlines.Add("\n"));
            inlines.Should().Equal("أعد المحاولة للمتابعة.", "\n", "\n", "المرجع:");
        });
    }

    private const string ServerDetail = "The caption file could not be read (422 invalid_caption)\nReference ERR-X4Q9-2PZA";

    [Fact]
    public void An_English_error_and_log_entry_each_form_one_selectable_block() => WithCulture("en", () =>
    {
        var detail = "The server refused the request.\n" + ServerDetail;
        var row = new QueueRow("id", "video.mp4", "Video") { Detail = detail };
        row.DetailLines.Should().ContainSingle().Which.Text.Should().Be(detail);
        new LogEntry("", "", detail.Split('\n'), true).Shown.Should().Equal(row.DetailLines);
    });

    [Fact]
    public void An_Arabic_error_keeps_the_server_message_and_reference_together() => WithCulture("ar", () =>
    {
        var lines = ShownLine.Of("رفض الخادم الطلب.\n" + ServerDetail);
        lines.Select(line => line.Text).Should().Equal("رفض الخادم الطلب.", ServerDetail);
        lines.Select(line => line.Direction).Should().Equal(FlowDirection.RightToLeft, FlowDirection.LeftToRight);
    });

    [Fact]
    public void Paths_remain_individual_blocks_between_selectable_text()
    {
        var paths = new[] { Share, @"C:\media\a.mp4", "/media/a.mp4" };
        var lines = ShownLine.Of("Before\n" + string.Join("\n", paths) + "\nAfter\nReference");
        lines.Select(line => line.Text).Should().Equal("Before", paths[0], paths[1], paths[2], "After\nReference");
        lines.Where(line => line.IsPath).Select(line => line.Path).Should().Equal(paths);
    }

    [Fact]
    public void Copy_error_preserves_the_full_detail_and_feedback_tracks_changes()
    {
        var row = new QueueRow("id", "video.mp4", "Video") { Detail = "The server refused the\u00A0request.\n" + ServerDetail };
        BulkImportViewModel.ErrorTextFor(row).Should().Be("The server refused the request.\n" + ServerDetail);
        row.ErrorCopied = true;
        row.Detail = row.Detail;
        row.ErrorCopied.Should().BeTrue();
        row.Detail = "Another error";
        row.ErrorCopied.Should().BeFalse();
    }

    private sealed class RefuseUpload(string code) : IImportStep
    {
        public ImportStepKind Kind => ImportStepKind.Upload;
        public Task<StepResult> RunAsync(QueueItem item, IStepContext context, CancellationToken ct) =>
            throw new StepFailedException(code, "The server refused the upload", retryable: false);
    }

    [Theory]
    [InlineData("server")]
    [InlineData("not_video")]
    public async Task Copy_uses_the_current_queue_failure_or_the_replacement_notice(string code)
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            using var queue = new ImportQueue(Path.Combine(dir.FullName, "queue.json"), [new RefuseUpload(code)])
            {
                LookAtFile = (_, _) => Task.FromResult<SourceStat?>(new SourceStat(25, 4)),
            };
            var item = new QueueItem
            {
                Video = new ScannedVideo("/a.mp4", 1, 0, "video/mp4", [], null, null, null, new ImportMetadata(), []),
                Steps = [new StepState { Kind = ImportStepKind.Upload }],
            };
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            queue.Changed += _ =>
            {
                if (item.Phase == ItemPhase.Failed && item.CanRetry) ready.TrySetResult();
            };
            queue.Add([item]);
            queue.Start();
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var row = new QueueRow(item.Id, "a.mp4", "Video");
            var history = queue.RecentLog(item.Id).Lines;
            row.Update(item, null, history);
            var copied = BulkImportViewModel.ErrorTextFor(row);
            if (code == "server")
            {
                var reference = history.Single(l => l.Code == "failed").Args![3];
                reference.Should().StartWith("ERR-");
                copied.Should().EndWith(BulkImportViewModel.Reference(reference).Replace('\u00A0', ' '));
            }
            else
            {
                copied.Should().Be(Loc.Get("Import_FileChangedNow"));
                row.ErrorCopied = true;
                row.Update(item, null, history);
                row.ErrorCopied.Should().BeTrue();
            }
        }
        finally
        {
            dir.Delete(true);
        }
    }

    [Theory]
    [InlineData("server", "The server could not be reached", "server_unreachable")]
    [InlineData("server_unreachable", "socket error 42", "server_unreachable")]
    [InlineData("server", "Unrecognized server response ABC123", "upload_refused")]
    [InlineData("upload_refused", "PATCH failed with 409", "upload_offset_conflict")]
    [InlineData("future_code", "Raw failure ABC123", "unexpected")]
    [InlineData("not_video", "Raw failure ABC123", "not_video")]
    public void Queue_rows_show_one_catalogue_reason_and_keep_diagnostics_for_copy(string code, string raw, string reason)
    {
        foreach (var language in new[] { "en", "ar" })
        {
            WithCulture(language, () =>
            {
                var step = new StepState
                {
                    Kind = ImportStepKind.Upload,
                    Status = StepStatus.Failed,
                    LastErrorCode = code,
                    LastError = raw,
                    ReadError = new ReadError("Windows", 59, "System read error", 100),
                };
                var item = new QueueItem { Steps = [step] };
                item.Log.Add(new LogLine(DateTimeOffset.UtcNow, LogLevel.Error, "", "failed",
                    ["Upload", "0", code, "ERR-83WB-2TDV", raw]));
                var row = new QueueRow(item.Id, "lesson.mp4", "Lesson");
                row.Update(item, null);

                row.Detail.Replace('\u00A0', ' ').Should().Be(Loc.Get("ImportError_" + reason));
                if (language == "ar") row.Detail.Should().NotMatchRegex("[A-Za-z0-9]");
                BulkImportViewModel.ErrorTextFor(row).Should().Contain(raw).And.Contain("System read error").And.Contain("ERR-83WB-2TDV");
            });
        }
    }

    [Fact]
    public void An_identical_failure_on_a_fast_manual_retry_can_be_copied_again()
    {
        // A manual retry resets the attempt number to one. The row sees only the two failures.
        var step = new StepState
        {
            Kind = ImportStepKind.Upload,
            Status = StepStatus.Failed,
            Attempts = 1,
            LastErrorCode = "server",
            LastError = "Same message"
        };
        var item = new QueueItem { Steps = [step] };
        var row = new QueueRow(item.Id, "a.mp4", "Video");
        var failed = new LogLine(DateTimeOffset.UnixEpoch, LogLevel.Error, "", "failed", ["Upload", "1", "server", "", "Same message"]);
        item.Log.Add(failed);
        row.Update(item, null);
        var firstDetail = row.Detail;
        row.ErrorCopied = true;
        item.Log.Add(new(failed.At.AddSeconds(1), LogLevel.Info, "", "retry", ["Upload"]));
        item.Log.Add(failed with { At = failed.At.AddSeconds(2) });
        row.Update(item, null);
        row.Detail.Should().Be(firstDetail);
        row.ErrorCopied.Should().BeFalse();
    }

    [Fact]
    public void A_reference_already_in_the_message_is_copied_once_and_never_carried_to_a_later_attempt()
    {
        const string reference = "ERR-X4Q9-2PZA";
        var step = new StepState
        {
            Kind = ImportStepKind.Upload,
            Status = StepStatus.Failed,
            Attempts = 1,
            LastErrorCode = "server",
            LastError = "Refused: " + reference
        };
        var item = new QueueItem { Steps = [step] };
        item.Log.Add(new(DateTimeOffset.UnixEpoch, LogLevel.Error, "", "failed", ["Upload", "1", "server", reference, step.LastError]));
        var row = new QueueRow(item.Id, "a.mp4", "Video");
        row.Update(item, null);
        BulkImportViewModel.ErrorTextFor(row).Split(reference).Should().HaveCount(2);
        step.LastError = "Another refusal";
        item.Log.Add(new(DateTimeOffset.UtcNow, LogLevel.Error, "", "failed", ["Upload", "1", "server", reference, step.LastError]));
        row.Update(item, null);
        BulkImportViewModel.ErrorTextFor(row).Should().Contain(reference);
        item.Log.Add(new(DateTimeOffset.UtcNow, LogLevel.Info, "", "retry", ["Upload"]));
        item.Log.Add(new(DateTimeOffset.UtcNow, LogLevel.Error, "", "failed", ["Upload", "1", "server", "", step.LastError]));
        row.Update(item, null);
        BulkImportViewModel.ErrorTextFor(row).Should().NotContain(reference);
    }

    [Theory]
    [InlineData("en", "No video", "1 no video", "This file has no video track and wasn’t sent to the server.", "No video track found; not sent to the server")]
    [InlineData("ar", "لا يوجد مرئي", "بلا مرئي: ١", "لا يحتوي هذا الملف على مسار مرئي، ولم يُرسل إلى الخادم.", "لم يُعثر على مسار مرئي؛ لم يُرسل الملف إلى الخادم")]
    public void A_no_video_row_and_its_summary_use_neutral_localized_text(
        string language, string status, string summary, string note, string log) => WithCulture(language, () =>
    {
        var item = new QueueItem { NoVideo = true, ServerEncodes = true };
        var row = new QueueRow(item.Id, "sound.mp4", "Sound");
        row.Update(item, null);
        row.IsNoVideo.Should().BeTrue();
        row.IsFailed.Should().BeFalse();
        row.HasDetail.Should().BeFalse();
        row.Status.Should().Be(status);
        row.Note.Replace(' ', ' ').Should().Be(note);
        row.ShowNote.Should().BeTrue();
        row.ShowProblemNote.Should().BeFalse();
        row.RemoveFirst.Should().BeTrue();
        BulkImportViewModel.Summary([item]).Replace(' ', ' ').Should().Be(summary);
        BulkImportViewModel.LogText(new LogLine(DateTimeOffset.UtcNow, LogLevel.Info, "", "no_video")).Should().Be(log);
    });

    [Fact]
    public void An_already_uploaded_row_names_added_parts_and_counts_separately() => WithCulture("en", () =>
    {
        var item = new QueueItem { AlreadyImported = true };
        var row = new QueueRow(item.Id, "lesson.mp4", "Lesson");
        row.Update(item, null);
        row.Status.Should().Be("Already uploaded — nothing new");
        item.Steps.AddRange([
            new StepState { Kind = ImportStepKind.ExistingThumbnail, Status = StepStatus.Done, SidecarOutcome = "added" },
            new StepState { Kind = ImportStepKind.ExistingCaption, Status = StepStatus.Done, CaptionLanguage = "ar", SidecarOutcome = "added" },
            new StepState { Kind = ImportStepKind.ExistingCaption, Status = StepStatus.Done, CaptionLanguage = "en", SidecarOutcome = "added" },
            new StepState { Kind = ImportStepKind.ExistingCaption, Status = StepStatus.Done, CaptionLanguage = "fr", SidecarOutcome = "differs" },
            new StepState { Kind = ImportStepKind.ExistingCaption, Status = StepStatus.Done, CaptionLanguage = "ur", SidecarOutcome = "pending" },
        ]);
        row.Update(item, null);
        row.Status.Should().Be("Already uploaded — added thumbnail, captions ar, en");
        row.ShowNote.Should().BeTrue();
        row.Note.Replace('\u00A0', ' ').Should().Be("Existing captions for fr were kept. The local file differs.\nCaptions for ur differ from the creator’s. The creator chooses in Studio which to keep.");
        BulkImportViewModel.Summary([item, new QueueItem()]).Replace('\u00A0', ' ').Should().Be("1 finished · 1 already uploaded");
    });

    [Fact]
    public void A_pasted_folder_loses_its_quotes() => BulkImportViewModel.CleanFolder(" \"\\\\nas\\media\\Lessons\" ").Should().Be(@"\\nas\media\Lessons");

    [Fact]
    public void Encoded_renditions_go_up_as_files_not_short_pieces()
    {
        // Since #150 the server takes one file per quality plus the sound (a playlist beside each), not hundreds of pieces
        var line = new LogLine(DateTimeOffset.UtcNow, LogLevel.Info, "Sending the renditions", "renditions_staged", new[] { "8", "734003200" });
        WithCulture("en-US", () => BulkImportViewModel.LogText(line).Should().Be("Sending the encoded video (700 MB) as 8 files, the form the server plays"));
        WithCulture("ar", () => BulkImportViewModel.LogText(line).Should().Be("إرسال المرئي المرمّز (٧٠٠ ميغابايت) في ملفات عددها ٨، بالشكل الذي يعرضه الخادم"));
    }

    [Theory]
    [InlineData("en", true, "The thumbnail file has a different shape from the video, so the video’s current picture stays. You can choose one on the video’s page.", "Black bars removed from the thumbnail before sending")]
    [InlineData("en", false, "The thumbnail file has a different shape from the video, so the video’s current picture stays. You can choose one on the video’s page.", "Black bars removed from the thumbnail before sending")]
    [InlineData("ar", true, "شكل ملف الصورة المصغرة يختلف عن شكل المرئي، فبقيت صورة المرئي الحالية. يمكنك اختيار صورة من صفحة المرئي.", "أزيلت الأشرطة السوداء من الصورة المصغرة قبل إرسالها")]
    [InlineData("ar", false, "شكل ملف الصورة المصغرة يختلف عن شكل المرئي، فبقيت صورة المرئي الحالية. يمكنك اختيار صورة من صفحة المرئي.", "أزيلت الأشرطة السوداء من الصورة المصغرة قبل إرسالها")]
    public void A_picture_of_another_shape_is_a_note_on_an_uploaded_row(string language, bool existing, string note, string cut) => WithCulture(language, () =>
    {
        var item = new QueueItem
        {
            AlreadyImported = existing,
            ServerItemId = "item",
            Video = new ScannedVideo("/v/lesson.mp4", 1, 1, "video/mp4", [], null, "/v/lesson.jpg", null, new ImportMetadata(), []),
            Steps = [new StepState { Kind = existing ? ImportStepKind.ExistingThumbnail : ImportStepKind.Attach, Status = StepStatus.Done, SidecarOutcome = "other_shape" }],
        };
        var row = new QueueRow(item.Id, "lesson.mp4", "Lesson");
        row.Update(item, null);
        row.IsDone.Should().BeTrue();
        (row.IsFailed || row.HasDetail || row.CanRetry).Should().BeFalse();
        row.Note.Replace('\u00A0', ' ').Should().Be(note);
        row.ShowProblemNote.Should().BeTrue();
        row.ShowNote.Should().BeFalse();
        row.CanResendThumbnail.Should().Be(existing);
        BulkImportViewModel.Summary([item]).Should().NotContain("stopped");
        foreach (var outcome in new[] { "other_shape", "refused_shape" })
            BulkImportViewModel.LogText(new LogLine(DateTimeOffset.UtcNow, LogLevel.Warning, "x", "sidecar_thumbnail_outcome", [outcome])).Should().Be(note);
        BulkImportViewModel.LogText(new LogLine(DateTimeOffset.UtcNow, LogLevel.Info, "x", "thumbnail_bars_cut")).Should().Be(cut);
    });

    /// <summary>The importer says which caption version it made: the number in the line, the id on its own under it (AUN-940).</summary>
    [Theory]
    [InlineData("en-US", "transcript_sent", "12", "The transcript is with the server as version 12 of the Arabic captions, for a person to check:")]
    [InlineData("en-US", "transcript_sent", "", "The transcript is with the server. It becomes Arabic captions for a person to check.")]
    [InlineData("en-US", "translation_requested", "3", "Translation into Arabic requested. It becomes version 3, for a person to check:")]
    [InlineData("en-US", "translation_requested", "", "Translation into Arabic requested. It becomes captions for a person to check.")]
    [InlineData("ar", "transcript_sent", "12", "التفريغ عند الخادم، وهو النسخة ١٢ من الترجمة باللغة العربية، يراجعها شخص:")]
    [InlineData("ar", "transcript_sent", "", "التفريغ عند الخادم، ويصير ترجمةً باللغة العربية يراجعها شخص.")]
    [InlineData("ar", "translation_requested", "3", "طُلبت الترجمة إلى العربية، وهي النسخة ٣، يراجعها شخص حين تجهز:")]
    [InlineData("ar", "translation_requested", "", "طُلبت الترجمة إلى العربية، ويراجعها شخص حين تجهز.")]
    public void Log_lines_name_the_caption_version(string culture, string code, string number, string text) => WithCulture(culture, () =>
    {
        const string id = "cv_01JGCAPT10NSV3RS10N0000003";
        LogLine L(params string[] args) => new(DateTimeOffset.UtcNow, LogLevel.Info, "fallback", code, args);
        BulkImportViewModel.LogText(L("ar", number, id)).Should().Be(text + "\n" + id);
        // A log from before versions has the language alone
        if (number.Length == 0) BulkImportViewModel.LogText(L("ar")).Should().Be(text);
    });

    [Theory]
    [InlineData("en-US")]
    [InlineData("ar")]
    public void An_encode_that_begins_again_says_why_and_one_that_goes_on_says_from_where(string culture) => WithCulture(culture, () =>
    {
        LogLine L(string code, params string[] args) => new(DateTimeOffset.UtcNow, LogLevel.Info, "fallback", code, args);
        BulkImportViewModel.LogText(L("encode_continued", "42")).Should().Be(culture == "ar" ? "يستمر الترميز من ٤٢٪" : "Encoding continues from 42%");
        var said = new HashSet<string>();
        foreach (var why in new[] { "source", "settings", "encoder", "encoder_failed", "damaged", "not_kept", "unusable" })
        {
            var text = BulkImportViewModel.LogText(L("encode_restarted", why));
            said.Add(text).Should().BeTrue();
            text.Should().StartWith(culture == "ar" ? "بدأ الترميز من جديد" : "Encoding started over");
            if (culture == "ar") text.Should().NotMatchRegex("[A-Za-z\u064B-\u065F\u0670]");

            // The row says it for as long as the file encodes
            var item = QueueItem.For(new ScannedVideo("/v/lesson.mp4", 10, 0, "video/mp4", [], null, null, null, new ImportMetadata { FallbackTitle = "lesson" }, []), "b1", "ch1", DateTimeOffset.UtcNow);
            item.Steps.First(s => s.Kind == ImportStepKind.Hash).Status = StepStatus.Done;
            item.Steps.First(s => s.Kind == ImportStepKind.Encode).Status = StepStatus.Running;
            item.EncodeRestarted = why;
            var row = new QueueRow(item.Id, "lesson.mp4", "lesson");
            row.Update(item, null);
            row.Note.Replace('\u00A0', ' ').Should().Be(text);
            row.ShowNote.Should().BeTrue();
            item.Steps.First(s => s.Kind == ImportStepKind.Encode).Status = StepStatus.Done;
            row.Update(item, null);
            row.Note.Should().BeEmpty();
        }
        BulkImportViewModel.LogText(L("encoder_fallback", "h264_nvenc", "libx264")).Should().Be(BulkImportViewModel.RestartText("encoder_failed"));
    });

    [Fact]
    public void Existing_sidecar_log_lines_show_language_size_and_outcomes_in_English_and_Arabic()
    {
        LogLine L(string code, params string[] args) => new(DateTimeOffset.UtcNow, LogLevel.Info, "fallback", code, args);

        WithCulture("en-US", () =>
        {
            BulkImportViewModel.LogText(L("started", "ExistingCaption:en")).Should().Be("Started captions (English)");
            BulkImportViewModel.LogText(L("done", "ExistingCaption:ar")).Should().Be("Finished captions (Arabic)");
            BulkImportViewModel.LogText(L("failed", "ExistingCaption:en", "1", "server", "ERR-83WB-2TDV", "The caption file could not be read (422 invalid_caption)"))
                .Should().StartWith("Stopped captions (English) after 1 attempt\nThe server refused the request.\nThe caption file could not be read (422 invalid_caption)\nReference ERR-83WB-2TDV");
            BulkImportViewModel.LogText(L("decode_again")).Should().Be("Part of this video is damaged. The encoding tool stopped there, so it’s encoding again without the damaged part");
            BulkImportViewModel.LogText(L("encode_failed", "source_damaged", "x")).Should().Contain("the file’s video is damaged");
            BulkImportViewModel.LogText(L("sidecar_sending_thumbnail", "131072")).Should().Be("Sending thumbnail (128 KiB)");
            BulkImportViewModel.LogText(L("sidecar_sending_thumbnail", "6000000")).Should().Be("Sending thumbnail (5.7 MiB)");
            BulkImportViewModel.LogText(L("sidecar_sending_caption", "en", "43008")).Should().Be("Sending captions (English, 42 KiB)");
            BulkImportViewModel.LogText(L("sidecar_thumbnail_outcome", "added")).Should().Be("Thumbnail added to the existing video");
            BulkImportViewModel.LogText(L("sidecar_thumbnail_outcome", "kept")).Should().Be("Existing thumbnail was kept");
            BulkImportViewModel.LogText(L("sidecar_thumbnail_outcome", "unchanged")).Should().Be("Thumbnail already matches the existing video");
            BulkImportViewModel.LogText(L("sidecar_thumbnail_outcome", "differs")).Should().Be("Existing thumbnail was kept; the local file differs");
            BulkImportViewModel.LogText(L("sidecar_caption_outcome", "en", "added")).Should().Be("Captions (English) added to the existing video");
            BulkImportViewModel.LogText(L("sidecar_caption_outcome", "en", "unchanged")).Should().Be("Captions (English) already match the existing video");
            BulkImportViewModel.LogText(L("sidecar_caption_outcome", "en", "differs")).Should().Be("Existing captions (English) were kept; the local file differs");
            BulkImportViewModel.LogText(L("sidecar_caption_outcome", "en", "kept")).Should().Be("Existing captions (English) were kept");
            BulkImportViewModel.LogText(L("sidecar_caption_outcome", "en", "added_beside")).Should().Be("Captions (English) added; the automatic ones stay");
            BulkImportViewModel.LogText(L("sidecar_caption_outcome", "en", "pending")).Should().Be("Captions (English) differ from the creator’s; the creator chooses in Studio which to keep");
            BulkImportViewModel.ErrorText("invalid_caption", "The caption file is empty")
                .Should().Be("The caption file couldn’t be used.\nThe caption file is empty");
            BulkImportViewModel.ErrorText("invalid_caption", "The caption file is 2.5 MiB, 2,621,440 characters (limit 2,097,152 characters)")
                .Should().Be("The caption file couldn’t be used.\nThe caption file is 2.5 MiB, 2,621,440 characters (limit 2,097,152 characters)");
            BulkImportViewModel.ErrorText("thumbnail_unreadable", "The thumbnail is 6.1 MiB (limit 6 MiB)")
                .Should().Be("The thumbnail couldn’t be used.\nThe thumbnail is 6.1 MiB (limit 6 MiB)");
        });

        WithCulture("ar", () =>
        {
            var arabicLines = new[]
            {
                BulkImportViewModel.LogText(L("started", "ExistingCaption:en")),
                BulkImportViewModel.LogText(L("done", "ExistingCaption:ar")),
                BulkImportViewModel.LogText(L("sidecar_sending_thumbnail", "131072")),
                BulkImportViewModel.LogText(L("sidecar_sending_caption", "en", "43008")),
                BulkImportViewModel.LogText(L("sidecar_thumbnail_outcome", "added")),
                BulkImportViewModel.LogText(L("sidecar_thumbnail_outcome", "kept")),
                BulkImportViewModel.LogText(L("sidecar_thumbnail_outcome", "unchanged")),
                BulkImportViewModel.LogText(L("sidecar_thumbnail_outcome", "differs")),
                BulkImportViewModel.LogText(L("sidecar_caption_outcome", "ar", "added")),
                BulkImportViewModel.LogText(L("sidecar_caption_outcome", "ar", "unchanged")),
                BulkImportViewModel.LogText(L("sidecar_caption_outcome", "ar", "differs")),
                BulkImportViewModel.LogText(L("sidecar_caption_outcome", "ar", "kept")),
                BulkImportViewModel.LogText(L("sidecar_caption_outcome", "ar", "added_beside")),
                BulkImportViewModel.LogText(L("sidecar_caption_outcome", "ar", "pending")),
                BulkImportViewModel.ErrorText("invalid_caption", null),
                BulkImportViewModel.ErrorText("thumbnail_unreadable", null),
                BulkImportViewModel.LogText(L("decode_again")),
            };
            foreach (var text in arabicLines)
            {
                text.Should().NotStartWith("ImportLog_").And.NotStartWith("ImportStep_").And.NotStartWith("ImportError_");
                text.Should().NotMatchRegex("[A-Za-z]", "Arabic log lines must not mix Latin text");
                text.Should().NotMatchRegex("[\u200E\u200F\u202A-\u202E\u2066-\u2069]", "no bidi control marks");
                text.Should().NotMatchRegex("[\u064B-\u065F\u0670]", "no Arabic diacritics that Uno draws as boxes");
            }
            arabicLines[0].Should().Be("بدأ إرسال الترجمات (الإنجليزية)");
            arabicLines[1].Should().Be("اكتمل إرسال الترجمات (العربية)");
            arabicLines[2].Should().Be("إرسال الصورة المصغرة (١٢٨ كيلوبايت)");
            arabicLines[3].Should().Be("إرسال الترجمات (الإنجليزية، ٤٢ كيلوبايت)");
            BulkImportViewModel.ErrorText("invalid_caption", "The caption file is empty")
                .Should().Be("لا يمكن استخدام ملف الترجمة.\nThe caption file is empty");
        });
    }

    [Fact]
    public void Arabic_existing_caption_logs_localize_other_and_regional_tags_and_isolate_raw_latin_fallbacks() => WithCulture("ar", () =>
    {
        LogLine L(string code, params string[] args) => new(DateTimeOffset.UtcNow, LogLevel.Info, "fallback", code, args);

        // Common language ("fr") renders with a localized Arabic name, no inline Latin.
        BulkImportViewModel.LogText(L("started", "ExistingCaption:fr")).Should().Be("بدأ إرسال الترجمات (الفرنسية)");
        BulkImportViewModel.LogText(L("sidecar_sending_caption", "fr", "43008")).Should().Be("إرسال الترجمات (الفرنسية، ٤٢ كيلوبايت)");
        BulkImportViewModel.LogText(L("sidecar_caption_outcome", "fr", "added")).Should().Be("أضيفت الترجمات (الفرنسية) إلى المرئي الموجود");

        // Regional tags ("ar-EG", "en-US") and unknown/unrecognized tags ("zz", "xx-YY", "ar-ZZ")
        // must never mix Arabic and Latin on the same line.
        foreach (var tag in new[] { "fr", "ar-EG", "en-US", "zz", "xx-YY", "ar-ZZ" })
        {
            var entries = new[]
            {
                BulkImportViewModel.LogText(L("started", "ExistingCaption:" + tag)),
                BulkImportViewModel.LogText(L("done", "ExistingCaption:" + tag)),
                BulkImportViewModel.LogText(L("skipped", "ExistingCaption:" + tag)),
                BulkImportViewModel.LogText(L("attempt_failed", "ExistingCaption:" + tag, "2", "server", "1", "Bad caption")),
                BulkImportViewModel.LogText(L("failed", "ExistingCaption:" + tag, "1", "server", "ERR-83WB-2TDV", "Bad caption")),
                BulkImportViewModel.LogText(L("sidecar_sending_caption", tag, "43008")),
                BulkImportViewModel.LogText(L("sidecar_caption_outcome", tag, "differs")),
                BulkImportViewModel.LogText(L("sidecar_caption_outcome", tag, "added_beside")),
                BulkImportViewModel.LogText(L("sidecar_caption_outcome", tag, "pending")),
            };
            foreach (var entry in entries)
            {
                entry.Should().NotMatchRegex("[\u200E\u200F\u202A-\u202E\u2066-\u2069]");
                entry.Should().NotMatchRegex("[\u064B-\u065F\u0670]");
                foreach (var physicalLine in entry.Split('\n'))
                {
                    var hasArabic = ShownLine.HasArabic(physicalLine);
                    var hasLatin = physicalLine.Any(c => c is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z'));
                    (hasArabic && hasLatin).Should().BeFalse($"line '{physicalLine}' for tag '{tag}' must not mix Arabic and Latin");
                }
            }
        }

        // Unknown raw Latin tags stand on their own LTR line after the pure-Arabic line.
        var startedUnknown = BulkImportViewModel.LogText(L("started", "ExistingCaption:zz"));
        startedUnknown.Should().Be("بدأ إرسال الترجمات\nzz");
        var blocks = ShownLine.Of(startedUnknown);
        blocks.Select(b => b.Text).Should().Equal("بدأ إرسال الترجمات", "zz");
        blocks.Select(b => b.Direction).Should().Equal(FlowDirection.RightToLeft, FlowDirection.LeftToRight);

        BulkImportViewModel.LogText(L("skipped", "ExistingCaption:zz")).Should().Be("لا حاجة إلى إرسال الترجمات\nzz");
        BulkImportViewModel.LogText(L("attempt_failed", "ExistingCaption:zz", "2", "server", "1", "Bad caption"))
            .Should().StartWith("تعذر إتمام إرسال الترجمات في المحاولة ٢، والتالية بعد ١ ث\nzz\n");
        BulkImportViewModel.LogText(L("started", "ExistingCaption")).Should().Be("بدأ إرسال الترجمات");
        BulkImportViewModel.LogText(L("started", "ExistingThumbnail")).Should().Be("بدأ إرسال الصورة المصغرة");
        BulkImportViewModel.LogText(L("done", "ExistingThumbnail")).Should().Be("اكتمل إرسال الصورة المصغرة");
        BulkImportViewModel.LogText(L("retry", "ExistingThumbnail")).Should().Be("إعادة محاولة إرسال الصورة المصغرة");
        BulkImportViewModel.LogText(L("skipped", "ExistingThumbnail")).Should().Be("لا حاجة إلى إرسال الصورة المصغرة");
        BulkImportViewModel.StepName("ExistingThumbnail").Should().Be("الصورة المصغرة");
        BulkImportViewModel.LogText(L("sidecar_sending_caption", "zz", "43008")).Should().Be("إرسال الترجمات (٤٢ كيلوبايت)\nzz");
        BulkImportViewModel.LogText(L("sidecar_caption_outcome", "zz", "differs")).Should().Be("بقيت الترجمات الموجودة، والملف المحلي مختلف\nzz");
    });

    [Fact]
    public void Queue_row_attaches_the_reference_for_a_failed_language_specific_existing_caption() => WithCulture("en", () =>
    {
        var step = new StepState
        {
            Kind = ImportStepKind.ExistingCaption,
            CaptionLanguage = "en",
            Status = StepStatus.Failed,
            Attempts = 1,
            LastErrorCode = "server",
            LastError = "The caption file could not be read (422 invalid_caption)",
        };
        var item = new QueueItem { AlreadyImported = true, Steps = [step] };
        item.Log.Add(new LogLine(DateTimeOffset.UtcNow, LogLevel.Error, "", "failed", ["ExistingCaption:en", "1", "server", "ERR-83WB-2TDV", step.LastError]));
        var row = new QueueRow(item.Id, "lesson.mp4", "Lesson");
        row.Update(item, null);
        BulkImportViewModel.ErrorTextFor(row).Should().Contain("ERR-83WB-2TDV");
    });

    [Fact]
    public void Queue_row_names_the_unreadable_caption_file_and_localizes_status_without_mixed_latin_in_Arabic()
    {
        var video = new ScannedVideo(
            "/videos/lesson-01.mp4", 100, 0, "video/mp4",
            [new CaptionFile("ar", "/videos/lesson-01.ar.srt"), new CaptionFile("en", "/videos/lesson-01.en.srt")],
            null, null, null, new ImportMetadata { FallbackTitle = "lesson-01" }, []);
        var failedStep = new StepState
        {
            Kind = ImportStepKind.ExistingCaption,
            CaptionLanguage = "ar",
            Status = StepStatus.Failed,
            Attempts = 1,
            LastErrorCode = "invalid_caption",
            LastError = "Invalid subtitle file: Invalid timing for cue 1: start=5s, end=2s",
            FailedFile = new AlUmmahNow.ToolsCore.Import.Sources.SourceStat(42, 1000),
        };
        var item = new QueueItem { AlreadyImported = true, Video = video, Steps = [failedStep] };

        WithCulture("en-US", () =>
        {
            var row = new QueueRow(item.Id, video.FileName, "Lesson 1");
            row.Update(item, null);
            row.Status.Should().Be("Stopped at captions ar");
            row.Detail.Should().NotContain("lesson-01.ar.srt").And.NotContain("Invalid timing");
            var detail = BulkImportViewModel.ErrorTextFor(row);
            detail.Should().Contain("lesson-01.ar.srt");
            detail.Should().Contain("Invalid timing for cue 1");
            row.CanRetry.Should().BeFalse();
        });

        WithCulture("ar", () =>
        {
            var row = new QueueRow(item.Id, video.FileName, "الدرس الأول");
            row.Update(item, null);
            row.Status.Should().NotMatchRegex("[A-Za-z0-9]", "Arabic status line must not contain Latin or ASCII digits");
            row.Detail.Should().NotContain("lesson-01.ar.srt").And.NotContain("Invalid timing");
            var detail = BulkImportViewModel.ErrorTextFor(row);
            detail.Should().Contain("lesson-01.ar.srt");
            detail.Should().Contain("Invalid timing for cue 1");
            foreach (var physicalLine in detail.Split('\n'))
            {
                var hasArabic = ShownLine.HasArabic(physicalLine);
                var hasLatin = physicalLine.Any(c => c is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z'));
                (hasArabic && hasLatin).Should().BeFalse($"line '{physicalLine}' must not mix Arabic and Latin");
            }

            // Done / differs states must also avoid mixing Latin tags into Arabic lines.
            var doneItem = new QueueItem
            {
                AlreadyImported = true,
                Video = video,
                Steps =
                [
                    new StepState { Kind = ImportStepKind.ExistingCaption, CaptionLanguage = "ar", Status = StepStatus.Done, SidecarOutcome = "added" },
                    new StepState { Kind = ImportStepKind.ExistingCaption, CaptionLanguage = "en", Status = StepStatus.Done, SidecarOutcome = "differs" },
                ],
            };
            var doneRow = new QueueRow(doneItem.Id, video.FileName, "الدرس الأول");
            doneRow.Update(doneItem, null);
            doneRow.Status.Should().NotMatchRegex("[A-Za-z0-9]");
            doneRow.Note.Should().NotMatchRegex("[A-Za-z0-9]");
        });
    }
}
