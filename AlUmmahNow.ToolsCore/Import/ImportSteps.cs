using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using AlUmmahNow.ToolsCore.Import.Sources;

namespace AlUmmahNow.ToolsCore.Import;

/// <summary>The file's SHA-256 and fingerprint. A file changed since the scan is refused (scan again).</summary>
public sealed class HashStep : IImportStep
{
    private readonly SourceAccess _source;
    private readonly IMediaTools? _media;

    public HashStep(SourceAccess? source = null, IMediaTools? media = null)
    {
        _source = source ?? SourceAccess.Default;
        _media = media;
    }

    public ImportStepKind Kind => ImportStepKind.Hash;

    public async Task<StepResult> RunAsync(QueueItem item, IStepContext context, CancellationToken ct)
    {
        var video = item.Video;
        await _source.CheckUnchangedAsync(video, context, ct).ConfigureAwait(false);
        if (await VideoCheck.RunAsync(item, _source, _media, context, ct).ConfigureAwait(false) == StepResult.NoVideo)
            return StepResult.NoVideo;
        if (item.Hashing is { } kept && (kept.Size != video.Size || kept.ModifiedMs != video.LastModifiedMs))
        {
            kept.Dispose();
            item.Hashing = null;
        }
        var state = item.Hashing ??= new HashSoFar(video.Size, video.LastModifiedMs);
        if (state.Offset > 0)
        {
            var offset = state.Offset.ToString(CultureInfo.InvariantCulture);
            context.Log(LogLevel.Info, "hash_resumed", $"The check goes on from byte {offset}", offset);
        }
        string sha256, fingerprint;
        var stream = _source.Open(video.Path, video.Size, video.LastModifiedMs, context);
        await using (stream.ConfigureAwait(false))
        {
            (sha256, fingerprint) = await FileHasher.HashAsync(stream, state, new DirectProgress(context.Progress), ct).ConfigureAwait(false);
        }
        // Read whole: whatever comes next, this hash is used up
        item.Hashing = null;
        state.Dispose();
        await _source.CheckUnchangedAsync(video, context, ct, read: true).ConfigureAwait(false);
        item.Sha256 = sha256;
        item.FingerprintHash = fingerprint;
        context.Log(LogLevel.Info, "sha", $"SHA-256 {sha256}", sha256);
        return StepResult.Done;
    }
}

/// <summary>
/// The server answered "Upload already completed" to a PATCH while it holds only part of the file and the video is not
/// processing: the upload step opens the item again, once, and goes on. <see cref="Conflict"/> is the answer itself.
/// </summary>
internal sealed class UploadNotTakenException(TusException conflict) : Exception(conflict.Message, conflict)
{
    public TusException Conflict { get; } = conflict;
}

/// <summary>
/// Opens the file on admin-api (a new video for the channel, or the unfinished one of this same file), sends the
/// renditions encoded here (TA-12; the server takes them only before the original completes), sends the file over TUS
/// from where the server has it, and marks it uploaded. A file the channel already has is skipped. When its video is gone
/// from the server the item is opened again, once, and everything goes to the new video.
/// </summary>
public sealed class UploadStep : IImportStep
{
    private const long DefaultChunk = 8L * 1024 * 1024;
    private readonly ImportApiClient _api;
    private readonly TusClient _tus;
    private readonly Uri _tusEndpoint;
    private readonly Func<CancellationToken, Task<string?>> _token;
    private readonly RenditionSender _renditions;
    private readonly SourceAccess _source;
    private readonly IMediaTools? _media;

    public UploadStep(ImportApiClient api, TusClient tus, Uri videosApi, Func<CancellationToken, Task<string?>> token, string? workRoot = null, SourceAccess? source = null, IMediaTools? media = null)
    {
        _media = media;
        _source = source ?? SourceAccess.Default;
        _api = api;
        _tus = tus;
        _tusEndpoint = new Uri(videosApi, "/api/videos/tus");
        _token = token;
        _renditions = new RenditionSender(api, workRoot);
    }

    public ImportStepKind Kind => ImportStepKind.Upload;

    public async Task<StepResult> RunAsync(QueueItem item, IStepContext context, CancellationToken ct)
    {
        if (item.AlreadyImported) return StepResult.AlreadyUploaded;
        if (item.Sha256 is null || item.FingerprintHash is null) throw new StepFailedException("not_hashed", "The file has not been checked yet", retryable: false);
        await _source.CheckUnchangedAsync(item.Video, context, ct).ConfigureAwait(false);
        // Hashed by a version that did not check
        if (await VideoCheck.RunAsync(item, _source, _media, context, ct).ConfigureAwait(false) == StepResult.NoVideo)
            return StepResult.NoVideo;
        if (item.StartOver) await DropAsync(item, context, ct).ConfigureAwait(false);
        if (item.ServerItemId is null || item.VideoId is null || item.TusSessionId is null ||
            item.UploadCreatePending || (item.UploadUrl is null && item.UploadOffset > 0))
        {
            if (!await OpenAsync(_api, _tusEndpoint, item, context, ct).ConfigureAwait(false)) return StepResult.AlreadyUploaded;
        }

        var share = 0.0;
        var reopened = false;
        var replaced = false;
        while (true)
        {
            var video = item.VideoId;
            var recovering = true;
            try
            {
                if (!item.ServerEncodes && item.Renditions is { Sent: false } set)
                {
                    // The renditions' share of the step's progress, by bytes
                    share = (double)set.Bytes / Math.Max(1, set.Bytes + item.Video.Size);
                    await _renditions.SendAsync(item, context, new DirectProgress(p => context.Progress(p * share)), ct).ConfigureAwait(false);
                }
                await TransferAsync(item, context, share, ct, canReplaceGoneUpload: reopened).ConfigureAwait(false);
                break;
            }
            catch (TusGoneException)
            {
                if (await AlreadyUploadedAsync(item, context, ct).ConfigureAwait(false)) break;
                if (reopened) throw;
                reopened = true;
                context.Log(LogLevel.Warning, "session_ended", "The upload session ended; opening it again");
            }
            catch (UploadNotTakenException refused)
            {
                if (reopened) throw refused.Conflict;
                reopened = true;
                context.Log(LogLevel.Warning, "upload_not_taken", "The server stopped taking this upload before it was complete; opening it again");
            }
            catch (ImportApiException gone) when (gone.IsVideoGone)
            {
                // Somebody removed it while a folder was being uploaded by itself: a person says whether it comes back
                if (item.RefuseDeleted) throw VideoDeleted(gone);
                if (replaced) throw VideoGone(gone);
                recovering = false;
            }
            if (!await OpenAsync(_api, _tusEndpoint, item, context, ct, recovering).ConfigureAwait(false)) return StepResult.AlreadyUploaded;
            // Another video each time would never end: the second one that goes is where it stops
            if (item.VideoId != video)
            {
                if (replaced) throw VideoGone();
                replaced = true;
            }
            else if (!recovering)
            {
                throw VideoGone();
            }
        }

        item.Sending?.Dispose();
        item.Sending = null;
        await SendChangedTagsAsync(item, context, ct).ConfigureAwait(false);
        await _api.MarkUploadedAsync(item.ServerItemId!, ct).ConfigureAwait(false);
        context.Log(LogLevel.Info, "uploaded", $"Uploaded: video {item.VideoId}", item.VideoId ?? "");
        return StepResult.Done;
    }

    /// <summary>Tags changed here after the video was opened on the server, which keeps the first ones. They never stop the file.</summary>
    private async Task SendChangedTagsAsync(QueueItem item, IStepContext context, CancellationToken ct)
    {
        while (item.TagsSent != item.TagsRevision)
        {
            var revision = item.TagsRevision;
            try
            {
                await _api.UpdateVideoTagsAsync(item.VideoId!, TagRules.Fit(item.Video.Metadata.Tags).Tags, ct).ConfigureAwait(false);
                context.Log(LogLevel.Info, "tags_updated", "The changed tags are on the video");
            }
            catch (ImportApiException ex) when (!ex.IsRetryable && ex.Status != 401)
            {
                context.Log(LogLevel.Warning, "tags_not_updated", $"The changed tags could not be saved to the video: {ex.Message}", ex.Message);
            }
            item.TagsSent = revision;
            context.Save();
        }
    }

    /// <summary>What was changed in the file's tags so that the site takes them, once per video.</summary>
    private static void LogTags(TagFit fit, IStepContext context)
    {
        foreach (var (written, used) in fit.Shortened)
            context.Log(LogLevel.Warning, "tag_shortened", $"A tag was too long, so it was shortened: \"{written}\" is now \"{used}\"", written, used);
        foreach (var tag in fit.LeftOut)
            context.Log(LogLevel.Warning, "tag_left_out", $"A video can have {TagRules.MaxCount} tags. Left out: {tag}", tag, TagRules.MaxCount.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    internal static StepFailedException VideoDeleted(Exception inner) =>
        new("video_deleted", "The video of this file was deleted from the channel", retryable: false, inner);

    internal static StepFailedException VideoGone(Exception? inner = null) =>
        new("video_gone", "The video this file was being sent to is gone from the server again", retryable: false, inner);

    /// <summary>
    /// The server gave the file another video: the one before was removed there (its channel was given to someone else, or it
    /// waited too long for its first byte). Nothing the old one had counts for the new one; what was encoded here does.
    /// </summary>
    private static void MoveToNewVideo(QueueItem item, IStepContext context)
    {
        context.Log(LogLevel.Warning, "video_replaced", "The video this file was being sent to is gone from the server. Sending the file to a new one");
        item.Sending?.Dispose();
        item.Sending = null;
        (item.UploadUrl, item.UploadOffset, item.UploadCreatePending, item.UploadPatchPending) = (null, 0, false, false);
        (item.SentTo, item.SentSha256, item.RestartedLostUpload, item.LeftUploadUrl) = (0, null, false, null);
        if (item.Renditions is { } set) item.Renditions = set.ForNewVideo();
    }

    private static void RecordLostUploadRestart(QueueItem item, IStepContext context)
    {
        if (item.RestartedLostUpload)
            throw new StepFailedException("upload_gone", "The server lost the upload again", retryable: false);

        item.RestartedLostUpload = true;
        context.Log(LogLevel.Warning, "upload_restarted", "The server lost the upload. Sending the file again from the beginning.");
    }

    /// <summary>Opens the file on admin-api (the Encode step does it first, to encode only what will be uploaded); false when the channel already has the file.</summary>
    internal static async Task<bool> OpenAsync(ImportApiClient api, Uri tusEndpoint, QueueItem item, IStepContext context, CancellationToken ct, bool recovering = false)
    {
        var tagsRevision = item.TagsRevision;
        var v = item.Video;
        var request = new ItemUploadRequest(
            item.Sha256!,
            v.FileName,
            v.Size,
            v.MimeType,
            new UploadFingerprint(v.FileName, v.Size, v.LastModifiedMs, item.FingerprintHash!),
            v.Metadata) { RefuseDeleted = item.RefuseDeleted };
        try
        {
            var opened = await api.OpenItemAsync(item.BatchId, request, ct).ConfigureAwait(false);
            var url = string.IsNullOrEmpty(opened.Upload.TusUploadId) ? null : TusClient.ResolveUploadUrl(tusEndpoint, opened.Upload.TusUploadId).ToString();
            if (item.VideoId is { } before && before != opened.Upload.VideoId) MoveToNewVideo(item, context);
            if (item.VideoId != opened.Upload.VideoId) LogTags(TagRules.Fit(v.Metadata.Tags), context);
            // A video opened before keeps the tags it was opened with
            if (!opened.Upload.Reused) item.TagsSent = tagsRevision;
            if (url == item.LeftUploadUrl) url = null;
            if (recovering && item.UploadUrl is not null && url is null)
                RecordLostUploadRestart(item, context);
            item.ServerItemId = opened.Item.Id;
            item.VideoId = opened.Upload.VideoId;
            item.TusSessionId = opened.Upload.TusSessionId;
            item.ChunkSize = opened.Upload.ChunkSize > 0 ? opened.Upload.ChunkSize : DefaultChunk;
            item.UploadUrl = url;
            // A resumed upload keeps its offset until the server's HEAD says where it is
            if (item.UploadUrl is null) item.UploadOffset = 0;
            else item.UploadCreatePending = false;
            context.Save();
            if (opened.Upload.Reused) context.Log(LogLevel.Info, "upload_reopened", $"Upload opened again: video {item.VideoId}", item.VideoId);
            else context.Log(LogLevel.Info, "upload_opened", $"Upload opened: video {item.VideoId}", item.VideoId);
            return true;
        }
        catch (VideoDeletedException deleted)
        {
            throw VideoDeleted(deleted);
        }
        catch (AlreadyImportedException already)
        {
            if (item.AcceptedTitleTarget is { Title: { } expected, Snapshot: { } snapshot } target && target.ItemId == already.Item.Id
                && v.Metadata is { TitleEn: { } en, TitleAr: { } ar })
            {
                try
                {
                    await api.UpdatePlaceholderTitleAsync(already.Item.Id, expected, snapshot, new TitleSuggestion(ar, en), ct).ConfigureAwait(false);
                    context.Log(LogLevel.Info, "title_suggest_updated", "Accepted title applied to the video");
                }
                catch (ImportApiException ex) when (ex.Code == "title_changed")
                {
                    context.Log(LogLevel.Info, "title_suggest_changed", "The live title changed. The accepted title was not applied.");
                }
            }
            // Tags changed here are for a new video: one that is on the channel keeps its own, unless it is changed from its row
            if (tagsRevision != 0) context.Log(LogLevel.Info, "tags_kept", "The video on the channel keeps the tags it has");
            item.TagsSent = item.TagsRevision;
            item.AlreadyImported = true;
            item.ServerItemId = already.Item.Id;
            item.VideoId = already.Item.VideoId;
            context.Save();
            context.Log(LogLevel.Info, "already_imported", $"Already in this channel: video {already.Item.VideoId}. Nothing to upload", already.Item.VideoId ?? "");
            return false;
        }
    }

    private async Task TransferAsync(QueueItem item, IStepContext context, double from, CancellationToken ct, bool canReplaceGoneUpload = false)
    {
        var size = item.Video.Size;
        var token = await Token(ct).ConfigureAwait(false);
        if (item.UploadUrl is null)
        {
            if (item.RestartedLostUpload && item.UploadCreatePending)
                throw new StepFailedException("upload_gone", "The restarted upload could not be recovered", retryable: false);
            var metadata = new Dictionary<string, string>
            {
                ["filename"] = item.Video.FileName,
                ["filetype"] = item.Video.MimeType,
                ["title"] = item.Video.Metadata.Title,
                ["tusSessionId"] = item.TusSessionId!,
                ["videoId"] = item.VideoId!,
            };
            item.UploadCreatePending = true;
            item.UploadPatchPending = false;
            context.Save();
            item.UploadUrl = (await _tus.CreateAsync(_tusEndpoint, token, size, metadata, ct).ConfigureAwait(false)).ToString();
            item.UploadCreatePending = false;
            item.UploadOffset = 0;
            (item.SentTo, item.SentSha256) = (0, null);
            context.Save();
        }

        var url = new Uri(item.UploadUrl);
        long offset;
        try
        {
            offset = await ConfirmOffsetAsync(url, token, item.UploadOffset, item.UploadPatchPending, ct).ConfigureAwait(false);
        }
        catch (TusGoneException) when (canReplaceGoneUpload)
        {
            if (await AlreadyUploadedAsync(item, context, ct).ConfigureAwait(false)) return;
            RecordLostUploadRestart(item, context);
            item.UploadUrl = null;
            item.UploadOffset = 0;
            await TransferAsync(item, context, from, ct).ConfigureAwait(false);
            return;
        }
        if (offset < 0 || offset > size) throw new TusException(502, "The server returned an invalid upload offset");
        if (offset == size)
        {
            if (await AlreadyUploadedAsync(item, context, ct).ConfigureAwait(false)) return;
            throw new TusException(503, "The server is still confirming the finished upload", code: "upload_completed");
        }
        item.UploadOffset = offset;
        item.UploadPatchPending = false;
        context.Save();
        if (item.StartOver || item.UploadUrl == item.LeftUploadUrl)
        {
            if (offset > 0) throw new StepFailedException("upload_left", "The server still has the upload that was given up", retryable: true);
            item.StartOver = false;
            context.Save();
        }
        await using var file = _source.Open(item.Video.Path, size, item.Video.LastModifiedMs, context);
        // Show the server's durable progress while rechecking the bytes already sent.
        if (offset > 0) context.Progress(from + ((1 - from) * (double)offset / size));
        await VerifyRewindAsync(item, file, offset, context, ct).ConfigureAwait(false);
        var highWater = offset;
        var corrections = 0;
        while (offset < size)
        {
            ct.ThrowIfCancellationRequested();
            var sent = await SentAsync(item, file, offset, context, ct).ConfigureAwait(false);
            var again = sent.Offset > offset;
            var part = new byte[again ? sent.Offset - offset : Math.Min(item.ChunkSize, size - offset)];
            file.Position = offset;
            await file.ReadExactlyAsync(part, ct).ConfigureAwait(false);
            if (!again) sent.AppendPart(part);
            else if (!sent.IsLastPart(part)) throw await DifferentAsync(item, context, ct).ConfigureAwait(false);
            if (sent.Offset >= size)
            {
                // Other apps may write to the file while it is sent, and a share may read differently the second time: the last
                // part only goes when the file is the one that was checked, and what was sent has its SHA-256
                await _source.CheckUnchangedAsync(item.Video, context, ct, read: true).ConfigureAwait(false);
                if (sent.Sha256 != item.Sha256) throw await DifferentAsync(item, context, ct).ConfigureAwait(false);
            }
            token = await Token(ct).ConfigureAwait(false);
            item.UploadPatchPending = true;
            context.Save();
            var previous = offset;
            bool reconciled;
            try
            {
                (offset, reconciled) = await _tus.PatchWithOffsetAsync(url, token, part, offset, ct).ConfigureAwait(false);
            }
            catch (TusException conflict) when (conflict.Status == 409 && conflict.Code == "upload_completed")
            {
                if (await AlreadyUploadedAsync(item, context, ct).ConfigureAwait(false)) return;
                // HEAD has fewer bytes than the file, the video is not processing, and the server takes no more: the video
                // stopped waiting for them (api-videos marks one that waited a day for its first byte, or stalled, as failed).
                // Asking it again does not change that; opening the item again sets it back to uploading, on this upload.
                item.UploadPatchPending = false;
                context.Save();
                throw new UploadNotTakenException(conflict);
            }
            catch (TusException conflict) when (conflict.Status == 409 && corrections < 2)
            {
                offset = await ConfirmOffsetAsync(url, token, offset, mayBeWriting: true, ct).ConfigureAwait(false);
                reconciled = true;
            }
            if (offset < 0 || offset > size) throw new TusException(502, "The server returned an invalid upload offset");
            if (offset == size && reconciled)
            {
                if (await AlreadyUploadedAsync(item, context, ct).ConfigureAwait(false)) return;
                throw new TusException(503, "The server is still confirming the finished upload", code: "upload_completed");
            }
            if (offset > highWater)
            {
                highWater = offset;
                corrections = 0;
            }
            else if (reconciled && ++corrections > 2)
            {
                throw new TusException(409, "The server could not confirm the upload position. Try again to resume the upload.", code: "offset_mismatch");
            }
            if (offset < previous) await VerifyRewindAsync(item, file, offset, context, ct).ConfigureAwait(false);
            // Keep the longest verified checkpoint until the retransmission catches up.
            if (offset == sent.Offset && offset >= item.SentTo) (item.SentTo, item.SentSha256) = (offset, sent.Sha256);
            item.UploadOffset = offset;
            item.UploadPatchPending = false;
            context.Save();
            context.Progress(from + ((1 - from) * (double)offset / size));
        }
    }

    private async Task<long> ConfirmOffsetAsync(Uri url, string token, long previous, bool mayBeWriting, CancellationToken ct)
    {
        var offset = await _tus.OffsetAsync(url, token, ct).ConfigureAwait(false);
        // A dropped response or a cancelled client may leave the server committing a complete body.
        // A server with a write lock returns 423 while busy. Give older servers time to commit too.
        if (mayBeWriting)
        {
            for (var delay = 250; offset <= previous && delay <= 1000; delay *= 2)
            {
                await Task.Delay(delay, ct).ConfigureAwait(false);
                offset = await _tus.OffsetAsync(url, token, ct).ConfigureAwait(false);
            }
        }
        return offset;
    }

    private async Task<bool> AlreadyUploadedAsync(QueueItem item, IStepContext context, CancellationToken ct)
    {
        if (item.VideoId is null || !await _api.IsVideoUploadedAsync(item.VideoId, ct).ConfigureAwait(false)) return false;
        item.UploadOffset = item.Video.Size;
        item.UploadPatchPending = false;
        context.Save();
        context.Progress(1);
        return true;
    }

    private async Task VerifyRewindAsync(QueueItem item, Stream file, long offset, IStepContext context, CancellationToken ct)
    {
        if (offset >= item.SentTo || item.SentSha256 is null) return;
        // Verify even the portion the server lost. Rehash the prefix from this file before resending it.
        item.Sending?.Dispose();
        item.Sending = null;
        await SentAsync(item, file, item.SentTo, context, ct).ConfigureAwait(false);
    }

    /// <summary>The hash of what the server has. What was sent before this start of the app is read again, and must be the same.</summary>
    private async Task<SentSoFar> SentAsync(QueueItem item, Stream file, long offset, IStepContext context, CancellationToken ct)
    {
        var video = item.Video;
        var known = item.SentSha256 is not null && item.SentTo > 0 && item.SentTo <= offset ? item.SentTo : 0;
        SentSoFar sent;
        if (item.Sending is { } kept && kept.Size == video.Size && kept.ModifiedMs == video.LastModifiedMs)
        {
            if (kept.Covers(offset)) return kept;
            // A prefix check cut short by a dropped share or a pause goes on from where it stopped
            if (kept.Offset > 0 && kept.Offset < offset && (known == 0 || kept.Offset <= known || kept.VerifiedKnown == known))
            {
                sent = kept;
                var at = sent.Offset.ToString(CultureInfo.InvariantCulture);
                context.Log(LogLevel.Info, "hash_resumed", $"The check goes on from byte {at}", at);
            }
            else
            {
                kept.Dispose();
                sent = item.Sending = new SentSoFar(video.Size, video.LastModifiedMs);
            }
        }
        else
        {
            item.Sending?.Dispose();
            sent = item.Sending = new SentSoFar(video.Size, video.LastModifiedMs);
        }
        if (offset == 0) return sent;
        if (sent.Offset == 0)
        {
            var from = offset.ToString(CultureInfo.InvariantCulture);
            context.Log(LogLevel.Info, "sent_check", $"The first {from} bytes were sent before; they are checked again", from);
        }
        if (known > 0 && sent.Offset == known && sent.VerifiedKnown != known)
        {
            if (sent.Sha256 != item.SentSha256) throw await DifferentAsync(item, context, ct).ConfigureAwait(false);
            sent.VerifiedKnown = known;
        }
        var buffer = new byte[1 << 20];
        file.Position = sent.Offset;
        while (sent.Offset < offset)
        {
            var until = sent.Offset < known ? known : offset;
            var n = await file.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, until - sent.Offset)), ct).ConfigureAwait(false);
            if (n == 0) throw SourceAccess.Changed(read: true);
            sent.Append(buffer.AsSpan(0, n));
            if (known > 0 && sent.Offset == known)
            {
                if (sent.Sha256 != item.SentSha256) throw await DifferentAsync(item, context, ct).ConfigureAwait(false);
                sent.VerifiedKnown = known;
            }
        }
        return sent;
    }

    /// <summary>What was sent is not the file that was checked: the server's copy is given up, now or at the next try.</summary>
    private async Task<StepFailedException> DifferentAsync(QueueItem item, IStepContext context, CancellationToken ct)
    {
        item.StartOver = true;
        context.Save();
        try
        {
            await DropAsync(item, context, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is TusException or ImportApiException)
        {
            // Its next try begins with it
        }
        return new StepFailedException("content_changed", "What was read to be sent is not what was checked before", retryable: false);
    }

    private async Task DropAsync(QueueItem item, IStepContext context, CancellationToken ct)
    {
        item.Sending?.Dispose();
        item.Sending = null;
        if (item.UploadUrl is { } url)
        {
            try
            {
                await _tus.DeleteAsync(new Uri(url), await Token(ct).ConfigureAwait(false), ct).ConfigureAwait(false);
            }
            catch (TusGoneException)
            {
                // Gone already
            }
            catch (TusException refused) when (refused.Status is >= 400 and < 500 and not (401 or 408 or 423 or 429))
            {
                // Trying again would be refused again: the upload is left to the server, and another one begun
                item.LeftUploadUrl = url;
                var status = refused.Status.ToString(CultureInfo.InvariantCulture);
                context.Log(LogLevel.Warning, "upload_kept", $"The server kept the stopped upload ({status}); another one is begun", status);
            }
        }
        (item.UploadUrl, item.TusSessionId, item.UploadOffset) = (null, null, 0);
        (item.SentTo, item.SentSha256) = (0, null);
        context.Save();
    }

    private Task<string> Token(CancellationToken ct) =>
        ImportApiClient.InvokeTokenAsync(_token, ct);
}

/// <summary>
/// Sends the file's captions, chapters, thumbnail, playlist and publish date to admin-api, which queues the attach
/// job on the server (its state, retries and errors are on the Jobs and Errors pages of videos admin).
/// </summary>
public sealed class AttachStep : IImportStep
{
    private const int MaxTracksPerRequest = 20;
    public const long MaxThumbnailBytes = 6L * 1024 * 1024;
    private readonly ImportApiClient _api;
    private readonly SourceAccess _source;
    private readonly IMediaTools? _media;

    public AttachStep(ImportApiClient api, SourceAccess? source = null, IMediaTools? media = null)
    {
        _api = api;
        _media = media;
        _source = source ?? SourceAccess.Default;
    }

    public ImportStepKind Kind => ImportStepKind.Attach;

    public async Task<StepResult> RunAsync(QueueItem item, IStepContext context, CancellationToken ct)
    {
        if (item.ServerItemId is null) throw new StepFailedException("not_uploaded", "The file was not uploaded", retryable: false);
        // The server accepts 20 tracks per job. Save each receipt before sending the next
        // chunk so a later failure can be retried without replaying accepted tracks.
        var batches = item.Video.Captions.Chunk(MaxTracksPerRequest).DefaultIfEmpty([]).ToList();
        var sent = false;
        for (var index = 0; index < batches.Count; index++)
        {
            var batch = batches[index];
            var key = string.Join(",", batch.Select(c => c.Language));
            if (item.AttachJobs.ContainsKey(key)) { sent = true; continue; }
            var payload = await BuildAsync(item.Video with { Captions = batch }, _source, context, ct, includeOtherParts: index == 0, _media, item.Steps.FirstOrDefault(s => s.Kind == Kind)).ConfigureAwait(false);
            if (payload.IsEmpty) continue;
            var jobId = await _api.AttachSidecarsAsync(item.ServerItemId, payload, ct).ConfigureAwait(false);
            item.AttachJobId = jobId;
            item.AttachJobs[key] = jobId;
            context.Save();
            LogSent(context, payload, jobId, item.Video.Metadata.HasOriginalDate);
            sent = true;
        }
        return sent ? StepResult.Done : StepResult.Skipped;
    }

    private static void LogSent(IStepContext context, SidecarPayload payload, string? jobId, bool originalDate)
    {
        // Arguments: the job, then each part sent (captions as "captions=ar,en")
        var parts = new List<string>();
        if (payload.Captions is { Count: > 0 } c) parts.Add("captions=" + string.Join(",", c.Select(t => t.Language)));
        if (payload.Chapters is not null) parts.Add("chapters");
        if (payload.Thumbnail is not null) parts.Add("thumbnail");
        if (payload.PlaylistId is not null) parts.Add("playlist");
        if (payload.PublishAt is not null) parts.Add(originalDate ? "original_date" : "publish_date");
        context.Log(LogLevel.Info, "sent", $"Sent {string.Join(", ", parts)}; the server attaches them (job {jobId})", new[] { jobId ?? "" }.Concat(parts).ToArray());
    }

    /// <summary>
    /// What can be sent: a part that cannot be read is left out with a line in the log. A share that dropped fails the step
    /// instead, so nothing is left out because of it.
    /// </summary>
    internal static async Task<SidecarPayload> BuildAsync(ScannedVideo video, SourceAccess source, IStepContext context, CancellationToken ct, bool includeOtherParts = true, IMediaTools? media = null, StepState? step = null)
    {
        var captions = new List<CaptionSidecar>();
        foreach (var caption in video.Captions)
        {
            var text = await Read(source, caption.Path, context, ct).ConfigureAwait(false);
            if (text is null) continue;
            captions.Add(new CaptionSidecar(caption.Language, text));
        }

        if (!includeOtherParts) return new SidecarPayload(captions, null, null, null, null);

        var chapters = video.InfoChapters;
        if (video.ChaptersPath is not null)
        {
            try
            {
                chapters = ChapterFile.Parse(video.ChaptersPath, await source.ReadAllTextAsync(video.ChaptersPath, context, ct).ConfigureAwait(false));
                if (chapters.Length == 0) chapters = null;
            }
            catch (Exception ex) when (ex is FormatException || LeftOut(ex))
            {
                context.Log(LogLevel.Warning, "left_out_unreadable", $"{Path.GetFileName(video.ChaptersPath)} could not be read ({Why(ex)}); left out", Path.GetFileName(video.ChaptersPath), Why(ex));
            }
        }

        ThumbnailSidecar? thumbnail = null;
        if (video.ThumbnailPath is not null)
        {
            try
            {
                var name = Path.GetFileName(video.ThumbnailPath);
                if ((await source.StatAsync(video.ThumbnailPath, context, ct).ConfigureAwait(false)).Length > MaxThumbnailBytes)
                {
                    context.Log(LogLevel.Warning, "left_out_size", $"{name} is larger than 6 MB; left out", name, "6");
                }
                else
                {
                    var bytes = await source.ReadAllBytesAsync(video.ThumbnailPath, context, ct).ConfigureAwait(false);
                    var size = await ThumbnailBars.VideoSizeAsync(video, media, source, context, ct).ConfigureAwait(false);
                    thumbnail = ThumbnailBars.Fit(bytes, FolderScanner.ImageTypes[Path.GetExtension(name)], size, context);
                    if (thumbnail is null) ThumbnailBars.LeftOut(step, context);
                }
            }
            catch (Exception ex) when (LeftOut(ex))
            {
                context.Log(LogLevel.Warning, "left_out_unreadable", $"{Path.GetFileName(video.ThumbnailPath)} could not be read ({Why(ex)}); left out", Path.GetFileName(video.ThumbnailPath), Why(ex));
            }
        }

        return new SidecarPayload(
            captions.Count > 0 ? captions : null,
            chapters,
            thumbnail,
            video.Metadata.PlaylistId,
            video.Metadata.PublishAt);
    }

    /// <summary>The part alone cannot be read: not a share or drive that is away, which a later try finds again.</summary>
    private static bool LeftOut(Exception ex) => ex switch
    {
        SourceReadException r => r.Failure.Kind != ReadKind.Network && r.Failure.Code is not ("share_credentials" or "drive_gone"),
        StepFailedException f => f.Code is "file_writing" or "file_changed",
        _ => ex is IOException or UnauthorizedAccessException,
    };

    private static string Why(Exception ex) => ex is IOException or UnauthorizedAccessException ? ImportQueue.Describe(ex) : ex.Message;

    private static async Task<string?> Read(SourceAccess source, string path, IStepContext context, CancellationToken ct)
    {
        try
        {
            return (await CaptionText.ReadAsync(source, path, context, ct).ConfigureAwait(false)).Text;
        }
        catch (Exception ex) when (ex is FormatException || LeftOut(ex))
        {
            context.Log(LogLevel.Warning, "left_out_unreadable", $"{Path.GetFileName(path)} could not be read ({Why(ex)}); left out", Path.GetFileName(path), Why(ex));
            return null;
        }
    }
}

/// <summary>
/// Sends the app's errors to the Errors page (app <c>tools</c>) in the background: batches of up to 20, kept and
/// sent again when admin-api cannot take them, at most 200 waiting. Reporting never throws into the app.
/// </summary>
public sealed class ErrorReporter : IDisposable
{
    private const int MaxWaiting = 200;
    private readonly Func<IReadOnlyList<ErrorReport>, CancellationToken, Task> _send;
    private readonly string _release;
    private readonly Func<string> _locale;
    private readonly ConcurrentQueue<ErrorReport> _waiting = new();
    private readonly SemaphoreSlim _flushing = new(1, 1);
    private readonly Timer _timer;

    public ErrorReporter(Func<IReadOnlyList<ErrorReport>, CancellationToken, Task> send, string release, Func<string> locale, TimeSpan? every = null)
    {
        _send = send;
        _release = release;
        _locale = locale;
        var period = every ?? TimeSpan.FromSeconds(15);
        _timer = new Timer(_ => _ = FlushAsync(), null, period, period);
    }

    public int Waiting => _waiting.Count;

    /// <summary>Queues a report; answers its reference (ERR-XXXX-XXXX) to show or log.</summary>
    public string Report(string kind, Exception error, string message, string? route = null, IReadOnlyDictionary<string, object?>? extra = null, string? reference = null, IEnumerable<string>? files = null)
    {
        var known = files?.ToList();
        var report = new ErrorReport(
            kind,
            reference ?? ErrorReport.NewRef(),
            LocalPaths.Clean(message, Plain(error), known),
            Name: error.GetType().Name,
            Stack: kind is "unhandled" or "rejection" ? Stack(error, known) : null,
            Route: route,
            Status: error switch { ImportApiException a when a.Status > 0 => a.Status, TusException t when t.Status > 0 => t.Status, _ => null },
            Release: _release,
            Locale: _locale(),
            OccurredAt: DateTimeOffset.UtcNow.ToString("O"),
            Extra: extra?.ToDictionary(e => e.Key, e => e.Value is string text ? LocalPaths.Clean(text, "…", known) : e.Value));
        _waiting.Enqueue(report);
        while (_waiting.Count > MaxWaiting && _waiting.TryDequeue(out _)) { }
        return report.Ref;
    }

    /// <summary>What went wrong without a word of the system's or ffmpeg's: the code, and the code it ended with.</summary>
    internal static string Plain(Exception error)
    {
        var code = error switch { LocalEncodeException l => l.Code, Transcription.TranscribeException t => t.Code, _ => ImportQueue.ErrorCode(error) };
        var what = code switch
        {
            "probe_failed" or "no_media" => "ffprobe could not read the file",
            "source_read" => "The file could not be read to its end",
            "ffmpeg_failed" => "ffmpeg stopped",
            "source_damaged" => "The file's video is damaged",
            "ffmpeg_missing" => "ffmpeg could not be started",
            _ => error is LocalEncodeException ? "The file could not be encoded here" : "It failed",
        };
        return what + " (" + code + (error is LocalEncodeException { ExitCode: { } exit } ? ", " + exit.ToString(CultureInfo.InvariantCulture) : "") + ")";
    }

    /// <summary>The methods; where their source was when it was built is nobody's.</summary>
    private static string? Stack(Exception error, IReadOnlyList<string>? files) =>
        error.StackTrace is { } stack ? LocalPaths.Clean(System.Text.RegularExpressions.Regex.Replace(stack, @"\) in [^\r\n]*", ")"), "…", files) : null;

    /// <summary>Sends what is waiting; what admin-api does not take stays for the next try.</summary>
    public async Task FlushAsync(CancellationToken ct = default)
    {
        if (!await _flushing.WaitAsync(0, ct).ConfigureAwait(false)) return;
        try
        {
            while (!_waiting.IsEmpty)
            {
                var batch = new List<ErrorReport>();
                while (batch.Count < 20 && _waiting.TryPeek(out var next))
                {
                    batch.Add(next);
                    _waiting.TryDequeue(out _);
                }
                try
                {
                    await _send(batch, ct).ConfigureAwait(false);
                }
                catch (ImportApiException refused) when (!refused.IsRetryable)
                {
                    // Refused as invalid (or signed out): sending it again would be refused again
                    continue;
                }
                catch (Exception)
                {
                    foreach (var r in batch) _waiting.Enqueue(r);
                    return;
                }
            }
        }
        finally
        {
            _flushing.Release();
        }
    }

    public void Dispose()
    {
        _timer.Dispose();
        _flushing.Dispose();
    }
}

/// <summary>A file that failed for good: admin-api's item says why, and the Errors page gets a report with its reference.</summary>
public sealed class ServerFailureSink : IImportFailureSink
{
    private readonly ImportApiClient _api;
    private readonly ErrorReporter _reporter;
    private readonly Func<bool> _sendDiagnosticLogs;
    private readonly string _release;

    public ServerFailureSink(ImportApiClient api, ErrorReporter reporter, Func<bool>? sendDiagnosticLogs = null, string? release = null)
    {
        _api = api;
        _reporter = reporter;
        _sendDiagnosticLogs = sendDiagnosticLogs ?? (() => false);
        _release = release ?? "";
    }

    public Task ItemFailedAsync(QueueItem item, StepState step, Exception error, string reference, CancellationToken ct) =>
        ItemFailedAsync(item, step, error, reference, null, ct);

    public async Task ItemFailedAsync(QueueItem item, StepState step, Exception error, string reference, IReadOnlyList<LogLine>? logSnapshot, CancellationToken ct)
    {
        if (error is StepFailedException { Code: "no_video" }) return;
        // It goes to the server: no folders of this computer
        var files = LocalPaths.Of(item.Video).ToList();
        var message = LocalPaths.Clean(ImportQueue.Describe(error), ErrorReporter.Plain(error), files);
        var answer = StepFailedException.Answers(error);
        var known = error is StepFailedException or ImportApiException or TusException or TusGoneException or IOException or UnauthorizedAccessException or HttpRequestException;
        if (!answer) _reporter.Report(
            known ? "upload" : "unhandled",
            error,
            $"Import {step.Kind} failed: {message}",
            route: "/import/" + step.Kind.ToString().ToLowerInvariant(),
            extra: new Dictionary<string, object?>
            {
                ["step"] = step.Kind.ToString(),
                ["attempts"] = step.Attempts,
                ["itemId"] = item.ServerItemId,
                ["videoId"] = item.VideoId,
                ["fileSize"] = item.Video.Size,
            },
            reference: reference,
            files: files);
        // Build from the lock-captured snapshot (or copy best-effort when called directly) so building never blocks failure reporting
        DiagnosticUpload? diagnostic = null;
        if (!answer && !string.IsNullOrEmpty(reference) && _sendDiagnosticLogs())
        {
            try
            {
                diagnostic = DiagnosticLog.Build(item, _release, reference, logSnapshot ?? item.Log.ToList());
            }
            catch
            {
                diagnostic = null;
            }
        }
        // The encode opens the file's video on the server before its upload
        if (step.Kind is ImportStepKind.Upload or ImportStepKind.Encode && item.ServerItemId is not null && !item.AlreadyImported)
        {
            await _api.MarkFailedAsync(item.ServerItemId, answer ? message : $"{message} (reference {reference})", ct).ConfigureAwait(false);
        }
        await _reporter.FlushAsync(ct).ConfigureAwait(false);
        if (diagnostic is not null && diagnostic.EntryCount > 0)
        {
            try
            {
                await _api.UploadDiagnosticAsync(diagnostic, ct).ConfigureAwait(false);
            }
            catch
            {
                // Best effort: never break failure reporting when the diagnostics endpoint is unavailable
            }
        }
    }
}
