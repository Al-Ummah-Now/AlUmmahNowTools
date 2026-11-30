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
            if ((await _source.StatAsync(path, context, ct).ConfigureAwait(false)).Length > AttachStep.MaxThumbnailBytes)
                throw new StepFailedException("thumbnail_unreadable", "The thumbnail is larger than 6 MB", retryable: false);
            var bytes = await _source.ReadAllBytesAsync(path, context, ct).ConfigureAwait(false);
            thumbnail = new ThumbnailSidecar(Convert.ToBase64String(bytes), FolderScanner.ImageTypes[Path.GetExtension(path)]);
        }
        else
        {
            var file = item.Video.Captions.Single(c => c.Language == step.CaptionLanguage);
            var text = await _source.ReadAllTextAsync(file.Path, context, ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(text) || text.Length > AttachStep.MaxCaptionChars)
                throw new StepFailedException("invalid_caption", "The caption file is empty or larger than 2 MB", retryable: false);
            caption = new CaptionSidecar(file.Language, text);
        }

        step.SidecarOutcome = await api.AttachExistingSidecarAsync(item.ServerItemId, item.Id, caption, thumbnail, ct).ConfigureAwait(false);
        return StepResult.Done;
    }
}
