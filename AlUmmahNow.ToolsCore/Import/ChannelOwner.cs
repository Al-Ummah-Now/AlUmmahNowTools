using System.Text.Json.Serialization;

namespace AlUmmahNow.ToolsCore.Import;

/// <summary>The invite a user came with (admin-api adds it): only <c>active</c> has signed in.</summary>
public sealed record OwnerInvite([property: JsonPropertyName("status")] string? Status);

/// <summary>A user who can be given a new channel (admin-api <c>GET /api/content/users/search</c>).</summary>
public sealed record ChannelOwner(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("displayName")] string? DisplayName = null,
    [property: JsonPropertyName("userName")] string? UserName = null,
    [property: JsonPropertyName("email")] string? Email = null,
    [property: JsonPropertyName("avatarUrl")] string? AvatarUrl = null,
    [property: JsonPropertyName("isBanned")] bool IsBanned = false,
    [property: JsonPropertyName("invite")] OwnerInvite? Invite = null)
{
    /// <summary>The server looks nobody up for less than this (shared-types ADMIN_USER_SEARCH_MIN_LENGTH).</summary>
    public const int MinSearchLength = 2;

    /// <summary>A longer search is refused by the server.</summary>
    public const int MaxSearchLength = 200;

    /// <summary>What the search looks for: without spaces around it or the @ of a handle, as the server reads it.</summary>
    public static string SearchTerm(string? typed)
    {
        var term = (typed ?? "").Trim().TrimStart('@').Trim();
        return term.Length > MaxSearchLength ? term[..MaxSearchLength] : term;
    }

    /// <summary>Invited and never signed in: the account and its profile are there, so it can own a channel.</summary>
    [JsonIgnore]
    public bool AwaitsSignIn => Invite is { Status: not (null or "active" or "revoked") };

    /// <summary>The display name, else the email, else the handle; null when the server knows none of them.</summary>
    [JsonIgnore]
    public string? Name => First(DisplayName, Email, Handle);

    /// <summary>What tells two people of one name apart: the email, else the handle; null when the name already is it.</summary>
    [JsonIgnore]
    public string? Contact => First(Email, Handle) is { } contact && contact != Name ? contact : null;

    private string? Handle => string.IsNullOrWhiteSpace(UserName) ? null : "@" + UserName.Trim();

    /// <summary>The picture's address, only over https.</summary>
    [JsonIgnore]
    public Uri? Picture => Uri.TryCreate(AvatarUrl, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps ? uri : null;

    /// <summary>
    /// Whether the account may give a new channel to somebody else: <c>channels:manage</c> makes channels,
    /// <c>users:manage</c> makes one for another user, and <c>channels:transfer</c> is what the search asks for.
    /// </summary>
    public static bool CanChoose(StaffProfile? profile) =>
        profile is not null && profile.CanContent("channels:manage") && profile.CanContent("users:manage") && profile.CanContent("channels:transfer");

    private static string? First(params string?[] values) => values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim();
}
