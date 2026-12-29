using System.Globalization;
using System.Text.RegularExpressions;
using AlUmmahNow.ToolsCore.Import.Sources;

namespace AlUmmahNow.ToolsCore.Import;

/// <summary>One thumbnail, caption language or original date for a video the server already received.</summary>
public sealed class ExistingSidecarStep(ImportApiClient api, ImportStepKind kind, SourceAccess? source = null, IMediaTools? media = null) : IImportStep
{
    private readonly SourceAccess _source = source ?? SourceAccess.Default;

    public ImportStepKind Kind => kind;

    // Match the previous server's sole validation error so already saved failures can be retried.
    internal static bool IsLegacyCueLengthError(string? message) => message is not null &&
        Regex.IsMatch(message, @"\AInvalid subtitle file: Text too long for cue [0-9]+: [0-9]+ characters \(max 10000\)\z",
            RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    public async Task<StepResult> RunAsync(QueueItem item, IStepContext context, CancellationToken ct)
    {
        if (!item.AlreadyImported || item.ServerItemId is null) return StepResult.Skipped;
        var step = item.CurrentStep!;
        if (Kind == ImportStepKind.ExistingDate)
        {
            // The info file may have lost it since
            if (!item.Video.Metadata.HasOriginalDate) return StepResult.Skipped;
            var date = item.Video.Metadata.PublishAt!;
            step.SidecarOutcome = await api.AttachExistingDateAsync(item.ServerItemId, item.Id, date, ct).ConfigureAwait(false);
            context.Log(LogLevel.Info, "sidecar_date_outcome", DateOutcomeText(step.SidecarOutcome), step.SidecarOutcome);
            return StepResult.Done;
        }
        CaptionSidecar? caption = null;
        ThumbnailSidecar? thumbnail = null;
        byte[]? picture = null;
        SourceStat? captionStat = null;
        if (Kind == ImportStepKind.ExistingThumbnail)
        {
            var path = item.Video.ThumbnailPath!;
            var stat = await _source.StatAsync(path, context, ct).ConfigureAwait(false);
            if (stat.Length > AttachStep.MaxThumbnailBytes)
                throw new StepFailedException("thumbnail_unreadable", FormatThumbnailLimit(stat.Length), retryable: false);
            var bytes = picture = await _source.ReadAllBytesAsync(path, context, ct).ConfigureAwait(false);
            if (bytes.Length > AttachStep.MaxThumbnailBytes)
                throw new StepFailedException("thumbnail_unreadable", FormatThumbnailLimit(bytes.Length), retryable: false);
            var shape = await ThumbnailBars.VideoSizeAsync(item.Video, media, _source, context, ct).ConfigureAwait(false);
            thumbnail = ThumbnailBars.Fit(bytes, FolderScanner.ImageTypes[Path.GetExtension(path)], shape, context);
            if (thumbnail is null)
            {
                ThumbnailBars.LeftOut(step, context);
                return StepResult.Done;
            }
            LogSending(thumbnail);
        }
        else
        {
            var file = item.Video.Captions.Single(c => c.Language == step.CaptionLanguage);
            captionStat = await _source.StatAsync(file.Path, context, ct).ConfigureAwait(false);
            try
            {
                var (text, size) = await CaptionText.ReadAsync(_source, file.Path, context, ct).ConfigureAwait(false);
                context.Log(LogLevel.Info, "sidecar_sending_caption", $"Sending captions ({file.Language}, {FormatBytes(size)})", file.Language, size.ToString(CultureInfo.InvariantCulture));
                caption = new CaptionSidecar(file.Language, text);
            }
            catch (FormatException error)
            {
                step.FailedFile = captionStat;
                throw new StepFailedException("invalid_caption", error.Message, retryable: false);
            }
        }

        string outcome;
        try
        {
            try
            {
                outcome = await SendAsync().ConfigureAwait(false);
            }
            catch (ImportApiException refused) when (OtherShape(refused) && ThumbnailBars.VideoSize(refused) is { } size
                && ThumbnailBars.Cut(picture!, size) is not null && ThumbnailBars.Fit(picture!, thumbnail!.MimeType, size, context) is { } cut && cut.Data != thumbnail.Data)
            {
                // The file's own size could not be told here, or the server has another one
                thumbnail = cut;
                LogSending(cut);
                outcome = await SendAsync().ConfigureAwait(false);
            }
        }
        catch (ImportApiException refused) when (OtherShape(refused))
        {
            ThumbnailBars.LeftOut(step, context);
            return StepResult.Done;
        }
        catch (ImportApiException error) when (Kind == ImportStepKind.ExistingCaption && error.Status == 422 && error.Code == "invalid_caption")
        {
            step.FailedFile = IsLegacyCueLengthError(error.Message) ? null : captionStat;
            throw new StepFailedException("invalid_caption", error.Message, retryable: false, error);
        }
        step.FailedFile = null;
        step.SidecarOutcome = outcome;
        if (Kind == ImportStepKind.ExistingThumbnail)
            context.Log(LogLevel.Info, "sidecar_thumbnail_outcome", ThumbnailOutcomeText(outcome), outcome);
        else
            context.Log(LogLevel.Info, "sidecar_caption_outcome", CaptionOutcomeText(caption!.Language, outcome), caption.Language, outcome);
        return StepResult.Done;

        Task<string> SendAsync() => api.AttachExistingSidecarAsync(item.ServerItemId, item.Id, caption, thumbnail, ct);

        void LogSending(ThumbnailSidecar sent)
        {
            var length = Convert.FromBase64String(sent.Data).Length;
            context.Log(LogLevel.Info, "sidecar_sending_thumbnail", $"Sending thumbnail ({FormatBytes(length)})", length.ToString(CultureInfo.InvariantCulture));
        }

        bool OtherShape(ImportApiException error) => Kind == ImportStepKind.ExistingThumbnail && error is { Status: 422, Code: "thumbnail_shape" };
    }

    private static string DateOutcomeText(string outcome) => outcome switch
    {
        "added" => "The existing video now has its original date",
        "unchanged" => "The existing video already has its original date",
        "kept" => "The existing video kept its date",
        _ => $"Original date outcome: {outcome}",
    };

    private static string ThumbnailOutcomeText(string outcome) => outcome switch
    {
        "added" => "Thumbnail added to the existing video",
        "kept" => "Existing thumbnail was kept",
        "unchanged" => "Thumbnail already matches the existing video",
        "differs" => "Existing thumbnail was kept; the local file differs",
        _ => $"Thumbnail outcome: {outcome}",
    };

    private static string CaptionOutcomeText(string language, string outcome) => outcome switch
    {
        "added" => $"Captions ({language}) added to the existing video",
        "added_beside" => $"Captions ({language}) added; the automatic ones stay",
        "pending" => $"Captions ({language}) differ from the creator's; the creator chooses in Studio which to keep",
        "unchanged" => $"Captions ({language}) already match the existing video",
        "differs" => $"Existing captions ({language}) were kept; the local file differs",
        "kept" => $"Existing captions ({language}) were kept",
        _ => $"Captions ({language}) outcome: {outcome}",
    };

    internal static string FormatBytes(long bytes)
    {
        string[] units = ["B", "KiB", "MiB", "GiB", "TiB"];
        double size = bytes;
        var unit = 0;
        while (size >= 1024 && unit < units.Length - 1)
        {
            size /= 1024;
            unit++;
        }
        return $"{Math.Round(size, 1).ToString("0.#", CultureInfo.InvariantCulture)} {units[unit]}";
    }

    private static string FormatThumbnailLimit(long bytes) =>
        FormatBytes(bytes) == FormatBytes(AttachStep.MaxThumbnailBytes)
            ? $"The thumbnail is {bytes.ToString("N0", CultureInfo.InvariantCulture)} bytes (limit {AttachStep.MaxThumbnailBytes.ToString("N0", CultureInfo.InvariantCulture)} bytes)"
            : $"The thumbnail is {FormatBytes(bytes)} (limit 6 MiB)";
}
