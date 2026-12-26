using AlUmmahNow.ToolsCore.Import;
using AlUmmahNow.VisualImporterUno.Shell;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

namespace AlUmmahNow.VisualImporterUno.ViewModels;

/// <summary>A row of the owner box's list: a person, or (no choice) somebody who can't be chosen or a word about the search.</summary>
/// <param name="Mark">"You", "Invited, not signed in yet" or "Banned", beside the name</param>
public sealed record OwnerSuggestion(ChannelOwner? Owner, bool CanBeChosen, string Title, string? Detail = null, string? Mark = null)
    : Suggestion(CanBeChosen ? Owner : null, Title, Detail)
{
    public string Name => Owner is null ? Shown : Title;
    public Visibility PersonShown => Owner is null ? Visibility.Collapsed : Visibility.Visible;
    public Visibility MarkShown => string.IsNullOrEmpty(Mark) ? Visibility.Collapsed : Visibility.Visible;
    public ImageSource? Picture => ChannelOwnerPicker.PictureOf(Owner);
    public override string Spoken => Loc.Commas(new[] { Title, Detail, Mark }.OfType<string>().Where(t => t.Length > 0));
}

/// <summary>Looks people up by name, email or @handle for the owner box.</summary>
public sealed class OwnerSearch(Func<string, CancellationToken, Task<IReadOnlyList<ChannelOwner>>> find, Func<ChannelOwner, OwnerSuggestion> row, Func<string, string> none, TimeSpan pause, Action<Exception?> ended)
    : SuggestionSearch<ChannelOwner, OwnerSuggestion>(find, row, word => new OwnerSuggestion(null, false, word), none, pause, ended);

/// <summary>
/// Who will own a new channel (wiki TOOLS-ADMIN TA-11): the signed-in admin until somebody else is chosen from the search. The
/// choice stays through a refused search or a channel that could not be made.
/// </summary>
public sealed partial class ChannelOwnerPicker : ObservableObject, IDisposable
{
    private readonly ChannelOwner _self;

    /// <param name="shown">The account may choose (<see cref="ChannelOwner.CanChoose"/>)</param>
    /// <param name="self">The signed-in admin</param>
    internal ChannelOwnerPicker(bool shown, ChannelOwner self, Func<string, CancellationToken, Task<IReadOnlyList<ChannelOwner>>> find, TimeSpan pause)
    {
        (Shown, _self) = (shown, self);
        Search = new OwnerSearch(
            async (query, ct) => ChannelOwner.SearchTerm(query).Length == 0 ? [self] : await find(query, ct),
            Row,
            query => Loc.Get(ChannelOwner.SearchTerm(query).Length < ChannelOwner.MinSearchLength ? "Import_OwnerTypeMore" : "Import_OwnerNone"),
            pause,
            ex => Error = ex is null ? "" : ErrorText(ex));
    }

    public bool Shown { get; }

    public OwnerSearch Search { get; }

    /// <summary>The other person who will own the channel; null: the signed-in admin.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Name), nameof(Contact), nameof(IsOther), nameof(AwaitsSignIn), nameof(Picture), nameof(Initials), nameof(Spoken))]
    private ChannelOwner? _chosen;

    /// <summary>What went wrong with the search or the choice, or empty.</summary>
    [ObservableProperty]
    private string _error = "";

    /// <summary>The box's text. Left over from a search nobody was chosen in, it would make the channel somebody else's than it says.</summary>
    public string Typed { get; set; } = "";

    public bool IsOther => Chosen is not null;
    public bool AwaitsSignIn => Chosen?.AwaitsSignIn == true;
    public string Name => Chosen is null ? Loc.Get("Import_OwnerYou") : NameOf(Chosen);
    public string Contact => Chosen is null ? _self.Email ?? _self.Name ?? "" : ContactOf(Chosen);
    public string Initials => NameOf(Chosen ?? _self);
    public ImageSource? Picture => PictureOf(Chosen);

    /// <summary>The email shown with the channel once it is made.</summary>
    internal string? Email => (Chosen ?? _self).Email;

    /// <summary>The whole choice in one sentence, for a screen reader.</summary>
    public string Spoken => Loc.Commas(new[] { Loc.Get("Import_OwnerWill"), Name, Contact, AwaitsSignIn ? Loc.Get("Import_OwnerInvited") : "" }.Where(t => t.Length > 0));

    public void Choose(ChannelOwner owner)
    {
        Chosen = owner.Id == _self.Id ? null : owner;
        Typed = NameOf(owner);
        Error = "";
    }

    /// <summary>Back to the signed-in admin.</summary>
    public void ChooseSelf()
    {
        Search.Cancel();
        Chosen = null;
        Typed = "";
        Error = "";
    }

    /// <summary>False, saying so, while the box holds a name nobody was chosen for.</summary>
    public bool Check()
    {
        var typed = Typed.Trim();
        if (!Shown || typed.Length == 0 || typed == NameOf(Chosen ?? _self))
        {
            Error = "";
            return true;
        }
        Error = Loc.Get("Import_OwnerNotChosen");
        return false;
    }

    /// <summary>The server refused the chosen owner: what to say at the field, or null when it is about something else.</summary>
    internal static string? Refusal(ImportApiException error) => error switch
    {
        { Status: 404, Code: "user_not_found" } => Loc.Get("Import_OwnerGone"),
        { Status: 403, Code: "forbidden" } => Loc.Get("Import_OwnerForbidden"),
        _ => null,
    };

    internal static string ErrorText(Exception error) => error switch
    {
        ImportApiException { Status: 0 } => Loc.Get("Import_OwnerOffline"),
        ImportApiException { Status: 403, Code: "forbidden" } => Loc.Get("Import_OwnerSearchForbidden"),
        ImportApiException { ServerMessage: { Length: > 0 } said, Status: not 401 } => Loc.GetWithDetail("Import_OwnerSearchFailed", said),
        _ => BulkImportViewModel.ErrorText(error),
    };

    private OwnerSuggestion Row(ChannelOwner owner) => new(
        owner,
        !owner.IsBanned,
        NameOf(owner),
        ContactOf(owner),
        owner.IsBanned ? Loc.Get("Import_OwnerBanned")
            : owner.Id == _self.Id ? Loc.Get("Import_OwnerYou")
            : owner.AwaitsSignIn ? Loc.Get("Import_OwnerInvited")
            : null);

    internal static string NameOf(ChannelOwner owner) => owner.Name ?? Loc.Get("Import_OwnerNoName");

    private static string ContactOf(ChannelOwner owner) => owner.Contact ?? (string.IsNullOrWhiteSpace(owner.Email) ? Loc.Get("Import_OwnerNoEmail") : "");

    internal static ImageSource? PictureOf(ChannelOwner? owner) => owner?.Picture is { } address ? new BitmapImage(address) { DecodePixelWidth = 80 } : null;

    public void Dispose() => Search.Dispose();
}
