using AlUmmahNow.ToolsCore.Import;

namespace AlUmmahNow.VisualImporterUno.ViewModels;

/// <summary>A row of a channel box's list: a channel, or (no channel) a word about the search.</summary>
public sealed record ChannelSuggestion(ImportChannel? Channel, string Title, string? Detail = null) : Suggestion(Channel, Title, Detail);

/// <summary>Looks channels up by name or handle for a box that suggests them (Import, Social sources).</summary>
public sealed class ChannelSearch(Func<string, CancellationToken, Task<IReadOnlyList<ImportChannel>>> find, Func<ImportChannel, string> name, string none, TimeSpan pause, Action<Exception?> ended)
    : SuggestionSearch<ImportChannel, ChannelSuggestion>(find, c => new ChannelSuggestion(c, name(c), c.OwnerEmail), word => new ChannelSuggestion(null, word), _ => none, pause, ended);
