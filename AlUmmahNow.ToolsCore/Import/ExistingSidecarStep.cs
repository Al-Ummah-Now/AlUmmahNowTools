using System.Globalization;
using System.Text.RegularExpressions;
using AlUmmahNow.ToolsCore.Import.Sources;

namespace AlUmmahNow.ToolsCore.Import;

/// <summary>One thumbnail or caption language for a video the server already received.</summary>
public sealed class ExistingSidecarStep(ImportApiClient api, ImportStepKind kind, SourceAccess? source = null) : IImportStep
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
        CaptionSidecar? caption = null;
        ThumbnailSidecar? thumbnail = null;
        SourceStat? captionStat = null;
        if (Kind == ImportStepKind.ExistingThumbnail)
        {
            var path = item.Video.ThumbnailPath!;
            var stat = await _source.StatAsync(path, context, ct).ConfigureAwait(false);
            if (stat.Length > AttachStep.MaxThumbnailBytes)
                throw new StepFailedException("thumbnail_unreadable", FormatThumbnailLimit(stat.Length), retryable: false);
            var bytes = await _source.ReadAllBytesAsync(path, context, ct).ConfigureAwait(false);
            if (bytes.Length > AttachStep.MaxThumbnailBytes)
                throw new StepFailedException("thumbnail_unreadable", FormatThumbnailLimit(bytes.Length), retryable: false);
            context.Log(LogLevel.Info, "sidecar_sending_thumbnail", $"Sending thumbnail ({FormatBytes(bytes.Length)})", bytes.Length.ToString(CultureInfo.InvariantCulture));
            thumbnail = new ThumbnailSidecar(Convert.ToBase64String(bytes), FolderScanner.ImageTypes[Path.GetExtension(path)]);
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
            outcome = await api.AttachExistingSidecarAsync(item.ServerItemId, item.Id, caption, thumbnail, ct).ConfigureAwait(false);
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
    }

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
        "added_beside" => $"Captions ({language}) added as the creator's captions; the automatic ones stay available",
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
