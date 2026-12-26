using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using AlUmmahNow.ToolsCore.Widgets;

namespace AlUmmahNow.ToolsCore;

/// <summary>Who the signed-in account is to admin-api (<c>GET /api/admin/import/me</c>).</summary>
public sealed record StaffProfile(
    [property: JsonPropertyName("userId")] string UserId,
    [property: JsonPropertyName("email")] string? Email,
    [property: JsonPropertyName("roles")] IReadOnlyList<string> Roles,
    [property: JsonPropertyName("permissions")] IReadOnlyList<string> Permissions,
    [property: JsonPropertyName("contentPermissions")] IReadOnlyList<string>? ContentPermissions = null)
{
    public bool Can(string permission) => Permissions.Contains(permission, StringComparer.Ordinal);

    /// <summary>One of the videos admin's own permissions (channels, videos, users); none from a server that does not say.</summary>
    public bool CanContent(string permission) => ContentPermissions?.Contains(permission, StringComparer.Ordinal) == true;
}

public enum StaffCheckOutcome
{
    /// <summary>The account holds <c>imports:manage</c>: the app opens</summary>
    Staff,
    /// <summary>Signed in, but not staff (403): "This app is for Al Ummah Now staff"</summary>
    NotStaff,
    /// <summary>The token was refused (401): sign in again</summary>
    SignedOut,
    /// <summary>admin-api could not be reached or failed: try again</summary>
    Unreachable,
}

public sealed record StaffCheck(StaffCheckOutcome Outcome, StaffProfile? Profile = null);

/// <summary>The admin API calls of the app, with the account's access token.</summary>
public sealed class AdminApiClient
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly HttpClient _http;
    private readonly Uri _base;

    public AdminApiClient(Uri adminApi, HttpMessageHandler? handler = null)
    {
        _base = adminApi;
        _http = new HttpClient(handler ?? new HttpClientHandler { AllowAutoRedirect = false }, disposeHandler: true) { Timeout = TimeSpan.FromSeconds(30) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("AlUmmahNowTools/1.0");
    }

    public async Task<StaffCheck> CheckStaffAsync(string accessToken, CancellationToken ct = default)
    {
        if (!ShellBrowserLauncher.IsAllowedUri(_base)) throw new ArgumentException("Refused insecure admin API URI.", nameof(accessToken));
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(_base, "/api/admin/import/me"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            return new StaffCheck(StaffCheckOutcome.Unreachable);
        }

        using (response)
        {
            if (response.StatusCode == HttpStatusCode.Unauthorized) return new StaffCheck(StaffCheckOutcome.SignedOut);
            if (response.StatusCode == HttpStatusCode.Forbidden) return new StaffCheck(StaffCheckOutcome.NotStaff);
            if (!response.IsSuccessStatusCode) return new StaffCheck(StaffCheckOutcome.Unreachable);
            try
            {
                var body = await response.Content.ReadFromJsonAsync<Envelope>(Json, ct).ConfigureAwait(false);
                var profile = body?.Result;
                if (profile is null) return new StaffCheck(StaffCheckOutcome.Unreachable);
                return profile.Can("imports:manage") ? new StaffCheck(StaffCheckOutcome.Staff, profile) : new StaffCheck(StaffCheckOutcome.NotStaff, profile);
            }
            catch (JsonException)
            {
                return new StaffCheck(StaffCheckOutcome.Unreachable);
            }
        }
    }

    /// <summary>The figures of the desktop widgets, all the asked ones at once. Nothing of the answer is ever logged.</summary>
    public async Task<WidgetAnswer> WidgetSummaryAsync(string accessToken, IReadOnlyList<WidgetAsk> asks, CancellationToken ct = default)
    {
        if (!ShellBrowserLauncher.IsAllowedUri(_base)) throw new ArgumentException("Refused insecure admin API URI.", nameof(accessToken));
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(_base, "/api/widgets/summary?" + WidgetAsk.Query(asks)));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        try
        {
            using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (response.IsSuccessStatusCode) return new WidgetAnswer(WidgetOutcome.Ok, WidgetSummary.Parse(body, asks.Select(a => a.Kind)));
            return new WidgetAnswer(response.StatusCode switch
            {
                HttpStatusCode.Unauthorized => WidgetOutcome.SignedOut,
                HttpStatusCode.Forbidden when body.Contains("passkey_required", StringComparison.Ordinal) => WidgetOutcome.NeedsPasskey,
                HttpStatusCode.Forbidden => WidgetOutcome.NotStaff,
                HttpStatusCode.NotFound => WidgetOutcome.NotThere,
                _ => WidgetOutcome.Failed,
            })
            { RetryAfter = response.Headers.RetryAfter?.Delta };
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            return new WidgetAnswer(WidgetOutcome.Offline);
        }
        catch (JsonException)
        {
            return new WidgetAnswer(WidgetOutcome.Failed);
        }
    }

    private sealed record Envelope([property: JsonPropertyName("result")] StaffProfile? Result);
}
