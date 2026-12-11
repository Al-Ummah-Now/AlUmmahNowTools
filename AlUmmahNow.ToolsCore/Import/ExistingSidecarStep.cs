using System.Globalization;
using System.Text;
using AlUmmahNow.ToolsCore.Import.Sources;

namespace AlUmmahNow.ToolsCore.Import;

/// <summary>One thumbnail or caption language for a video the server already received.</summary>
public sealed class ExistingSidecarStep(ImportApiClient api, ImportStepKind kind, SourceAccess? source = null) : IImportStep
{
    private readonly SourceAccess _source = source ?? SourceAccess.Default;

    public ImportStepKind Kind => kind;

    public async Task<StepResult> RunAsync(QueueItem item, IStepContext context, CancellationToken ct)
    {
        if (!item.AlreadyImported || item.ServerItemId is null) return StepResult.Skipped;
        var step = item.CurrentStep!;
        CaptionSidecar? caption = null;
        ThumbnailSidecar? thumbnail = null;
        if (Kind == ImportStepKind.ExistingThumbnail)
        {
            var path = item.Video.ThumbnailPath!;
            var stat = await _source.StatAsync(path, context, ct).ConfigureAwait(false);
            if (stat.Length > AttachStep.MaxThumbnailBytes)
                throw new StepFailedException("thumbnail_unreadable", $"The thumbnail is {FormatLimitSize(stat.Length, AttachStep.MaxThumbnailBytes)} (limit 6 MB)", retryable: false);
            var bytes = await _source.ReadAllBytesAsync(path, context, ct).ConfigureAwait(false);
            if (bytes.Length > AttachStep.MaxThumbnailBytes)
                throw new StepFailedException("thumbnail_unreadable", $"The thumbnail is {FormatLimitSize(bytes.Length, AttachStep.MaxThumbnailBytes)} (limit 6 MB)", retryable: false);
            context.Log(LogLevel.Info, "sidecar_sending_thumbnail", $"Sending thumbnail ({FormatBytes(bytes.Length)})", bytes.Length.ToString(CultureInfo.InvariantCulture));
            thumbnail = new ThumbnailSidecar(Convert.ToBase64String(bytes), FolderScanner.ImageTypes[Path.GetExtension(path)]);
        }
        else
        {
            var file = item.Video.Captions.Single(c => c.Language == step.CaptionLanguage);
            byte[] bytes;
            var stream = _source.Open(file.Path, null, null, context);
            await using (stream.ConfigureAwait(false))
            {
                var size = await stream.SizeAsync(ct).ConfigureAwait(false);
                if (size == 0)
                    throw new StepFailedException("invalid_caption", "The caption file is empty", retryable: false);
                if (size > 4L * AttachStep.MaxCaptionChars)
                    throw new StepFailedException("invalid_caption", $"The caption file is {FormatLimitSize(size, AttachStep.MaxCaptionChars)} (limit 2 MB)", retryable: false);
                bytes = new byte[size];
                await stream.ReadExactlyAsync(bytes, ct).ConfigureAwait(false);
            }
            string text;
            using (var reader = new StreamReader(new MemoryStream(bytes), Encoding.UTF8))
                text = await reader.ReadToEndAsync(ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(text))
                throw new StepFailedException("invalid_caption", "The caption file is empty", retryable: false);
            if (text.Length > AttachStep.MaxCaptionChars)
                throw new StepFailedException("invalid_caption", $"The caption file is {FormatLimitSize(bytes.Length, AttachStep.MaxCaptionChars)} (limit 2 MB)", retryable: false);
            context.Log(LogLevel.Info, "sidecar_sending_caption", $"Sending captions ({file.Language}, {FormatBytes(bytes.Length)})", file.Language, bytes.Length.ToString(CultureInfo.InvariantCulture));
            caption = new CaptionSidecar(file.Language, text);
        }

        var outcome = await api.AttachExistingSidecarAsync(item.ServerItemId, item.Id, caption, thumbnail, ct).ConfigureAwait(false);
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
        "unchanged" => $"Captions ({language}) already match the existing video",
        "differs" => $"Existing captions ({language}) were kept; the local file differs",
        "kept" => $"Existing captions ({language}) were kept",
        _ => $"Captions ({language}) outcome: {outcome}",
    };

    internal static string FormatBytes(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double size = bytes;
        var unit = 0;
        while (size >= 1024 && unit < units.Length - 1)
        {
            size /= 1024;
            unit++;
        }
        return $"{Math.Round(size, 1).ToString("0.#", CultureInfo.InvariantCulture)} {units[unit]}";
    }

    private static string FormatLimitSize(long bytes, long limitBytes)
    {
        var formatted = FormatBytes(bytes);
        if (bytes > limitBytes && formatted == FormatBytes(limitBytes))
            return $"{(limitBytes / (1024d * 1024d) + 0.1).ToString("0.#", CultureInfo.InvariantCulture)} MB";
        return formatted;
    }
}
