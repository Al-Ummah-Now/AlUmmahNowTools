using System.Security.Cryptography;
using AlUmmahNow.ToolsCore.Import.Sources;

namespace AlUmmahNow.ToolsCore.Import;

public sealed class DubStep(ImportApiClient api, FfmpegMediaTools media, SourceAccess? source = null) : IImportStep
{
    private readonly SourceAccess _source = source ?? SourceAccess.Default;
    private const int ChunkBytes = 4 * 1024 * 1024;

    public ImportStepKind Kind => ImportStepKind.Dub;

    public async Task<StepResult> RunAsync(QueueItem item, IStepContext context, CancellationToken ct)
    {
        var step = item.CurrentStep!;
        var dub = item.Video.Dubs.Single(file => file.Language == step.DubLanguage);
        if (item.ServerItemId is not { } itemId)
            throw new StepFailedException("dub_upload", "The import item has no server ID", retryable: false);

        if (string.Equals(item.Transcript?.Language ?? item.SpokenLanguage, dub.Language, StringComparison.OrdinalIgnoreCase))
        {
            step.SidecarOutcome = "dub_matches_original";
            return StepResult.Skipped;
        }

        try
        {
            await api.CheckDubAsync(itemId, dub.Language, ct).ConfigureAwait(false);
            return await _source.WithPathAsync(dub.Path, context, async path =>
            {
                if (!FolderScanner.IsVideo(dub.Path))
                    return await UploadAsync(path, dub.Language, itemId, context, ct).ConfigureAwait(false);

                var directory = Directory.CreateTempSubdirectory("aun-dub-");
                var extracted = Path.Combine(directory.FullName, "dub.m4a");
                try
                {
                    await media.ExtractDubAsync(path, extracted, ct).ConfigureAwait(false);
                    return await UploadAsync(extracted, dub.Language, itemId, context, ct).ConfigureAwait(false);
                }
                finally
                {
                    directory.Delete(recursive: true);
                }
            }, ct).ConfigureAwait(false);
        }
        catch (ImportApiException ex) when (ex.Code is "feature_off" or "dub_matches_original")
        {
            step.SidecarOutcome = ex.Code;
            return StepResult.Skipped;
        }
        catch (ImportApiException ex) when (ex.Code == "video_not_ready")
        {
            context.Later(TimeSpan.FromSeconds(30));
            return StepResult.Later;
        }
        catch (ImportApiException ex) when (ex.Code is "invalid_track" or "unsupported_language")
        {
            throw new StepFailedException("dub_language_unsupported", ex.Message, retryable: true, ex);
        }
        catch (ImportApiException ex)
        {
            throw new StepFailedException("dub_upload", ex.Message, ex.Code is "offset_mismatch" or "upload_incomplete" || ImportQueue.IsRetryable(ex), ex);
        }
        catch (LocalEncodeException ex)
        {
            throw new StepFailedException(ex.Code == "ffmpeg_missing" ? ex.Code : "dub_extract", ex.Message, retryable: false, ex);
        }
    }

    private async Task<StepResult> UploadAsync(string path, string language, string itemId, IStepContext context, CancellationToken ct)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, useAsync: true);
        var sha256 = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false));
        var (trackId, offset) = await api.CreateDubAsync(itemId, language, sha256, stream.Length,
            "dub" + Path.GetExtension(path), ct).ConfigureAwait(false);
        if (offset < 0 || offset > stream.Length)
            throw new StepFailedException("dub_upload", "The server returned an invalid upload offset", retryable: true);

        var buffer = new byte[Math.Min(ChunkBytes, stream.Length - offset)];
        while (offset < stream.Length)
        {
            stream.Position = offset;
            var count = (int)Math.Min(buffer.Length, stream.Length - offset);
            await stream.ReadExactlyAsync(buffer.AsMemory(0, count), ct).ConfigureAwait(false);
            var next = await api.PutDubChunkAsync(itemId, trackId, offset, buffer, count, ct).ConfigureAwait(false);
            if (next < offset + count || next > stream.Length)
                throw new StepFailedException("dub_upload", "The server returned an invalid upload offset", retryable: true);
            offset = next;
            context.Progress((double)offset / stream.Length);
        }
        var status = await api.CompleteDubAsync(itemId, trackId, ct).ConfigureAwait(false);
        if (status is not ("processing" or "ready"))
            throw new StepFailedException("dub_upload", $"The server returned audio track status {status}", retryable: false);
        return StepResult.Done;
    }
}
