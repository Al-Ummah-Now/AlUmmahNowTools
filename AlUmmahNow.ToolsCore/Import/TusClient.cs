using System.Buffers;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AlUmmahNow.ToolsCore.Import;

/// <summary>A file's SHA-256 as far as it has been read, so a failed attempt or a pause goes on from there.</summary>
internal sealed class HashSoFar : IDisposable
{
    public HashSoFar(long size, long modifiedMs)
    {
        Size = size;
        ModifiedMs = modifiedMs;
    }

    public long Size { get; }
    public long ModifiedMs { get; }
    public long Offset { get; private set; }
    public IncrementalHash Hash { get; } = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

    public void Append(byte[] buffer, int count)
    {
        Hash.AppendData(buffer, 0, count);
        Offset += count;
    }

    public void Dispose() => Hash.Dispose();
}

/// <summary>The hash of what an upload sent, with its last part, which may have to be sent again.</summary>
internal sealed class SentSoFar : IDisposable
{
    private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

    public SentSoFar(long size, long modifiedMs)
    {
        Size = size;
        ModifiedMs = modifiedMs;
    }

    public long Size { get; }
    public long ModifiedMs { get; }
    /// <summary>Hashed up to here</summary>
    public long Offset { get; private set; }
    public long PartStart { get; private set; }
    /// <summary>The saved <c>SentTo</c> offset whose SHA-256 has already matched this hash</summary>
    public long VerifiedKnown { get; set; }
    private byte[]? _part;

    public string Sha256 => Convert.ToHexString(_hash.GetCurrentHash()).ToLowerInvariant();

    /// <summary>An upload may go on at <paramref name="offset"/>: where this is, or the last part again.</summary>
    public bool Covers(long offset) => offset == Offset || (_part is not null && offset == PartStart);

    public void Append(ReadOnlySpan<byte> bytes)
    {
        _hash.AppendData(bytes);
        Offset += bytes.Length;
        _part = null;
    }

    public void AppendPart(ReadOnlySpan<byte> part)
    {
        PartStart = Offset;
        Append(part);
        _part = SHA256.HashData(part);
    }

    public bool IsLastPart(ReadOnlySpan<byte> part) => _part is not null && SHA256.HashData(part).AsSpan().SequenceEqual(_part);

    public void Dispose() => _hash.Dispose();
}

/// <summary>The file's SHA-256 (admin-api dedupes a channel's files on it) and its upload fingerprint.</summary>
public static class FileHasher
{
    /// <summary>The first and last MiB make the fingerprint hash (web lib/upload/fingerprint.ts)</summary>
    public const int FingerprintEdgeBytes = 1024 * 1024;

    public static async Task<(string Sha256, string FingerprintHash)> HashAsync(string path, IProgress<double>? progress, CancellationToken ct)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var state = new HashSoFar(stream.Length, 0);
        return await HashAsync(stream, state, progress, ct).ConfigureAwait(false);
    }

    /// <summary>Goes on from <paramref name="state"/>, which keeps what was read when this throws.</summary>
    internal static async Task<(string Sha256, string FingerprintHash)> HashAsync(Stream stream, HashSoFar state, IProgress<double>? progress, CancellationToken ct)
    {
        var length = state.Size;
        stream.Position = state.Offset;
        var buffer = ArrayPool<byte>.Shared.Rent(1 << 20);
        try
        {
            int n;
            while ((n = await stream.ReadAsync(buffer.AsMemory(0, 1 << 20), ct).ConfigureAwait(false)) > 0)
            {
                state.Append(buffer, n);
                progress?.Report(length == 0 ? 1 : (double)state.Offset / length);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        if (state.Offset != length) throw Sources.SourceAccess.Changed(read: true);

        return (Convert.ToHexString(state.Hash.GetHashAndReset()).ToLowerInvariant(), await EdgesAsync(stream, length, ct).ConfigureAwait(false));
    }

    /// <summary>The fingerprint hash alone: reads at most 2 MiB, whatever the file's size.</summary>
    internal static async Task<string> EdgesAsync(Stream stream, long length, CancellationToken ct)
    {
        // The whole file when it is at most 2 MiB, else the first MiB then the last
        using var edges = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        if (length <= 2L * FingerprintEdgeBytes)
        {
            stream.Position = 0;
            var all = new byte[length];
            await stream.ReadExactlyAsync(all, ct).ConfigureAwait(false);
            edges.AppendData(all);
        }
        else
        {
            var edge = new byte[FingerprintEdgeBytes];
            stream.Position = 0;
            await stream.ReadExactlyAsync(edge, ct).ConfigureAwait(false);
            edges.AppendData(edge);
            stream.Position = length - FingerprintEdgeBytes;
            await stream.ReadExactlyAsync(edge, ct).ConfigureAwait(false);
            edges.AppendData(edge);
        }
        return Convert.ToHexString(edges.GetHashAndReset()).ToLowerInvariant();
    }
}

/// <summary>The TUS upload is gone (404 or 410): its session must be opened again.</summary>
public sealed class TusGoneException : Exception
{
    public TusGoneException(string message) : base(message) { }
}

/// <summary>A TUS request failed. <see cref="Status"/> is 0 when it was never answered.</summary>
public sealed class TusException : Exception
{
    public TusException(int status, string message, TimeSpan? retryAfter = null, Exception? inner = null, string? code = null) : base(message, inner)
    {
        Status = status;
        RetryAfter = retryAfter;
        Code = code;
    }

    public string? Code { get; }
    public int Status { get; }
    public TimeSpan? RetryAfter { get; }
    public bool IsRetryable => Status is 0 or 401 or 408 or 409 or 412 or 423 or 429 or >= 500;
}

/// <summary>
/// TUS 1.0 against api-videos' proxy (<c>/api/videos/tus</c>): create with the session admin-api opened, then
/// HEAD and PATCH with the admin's token. aun-core's UploadEngine opens its own uploads through the user's initiate
/// route (tier quotas and limits), so the importer speaks TUS itself on admin-api's session.
/// </summary>
public class TusClient
{
    private const string Version = "1.0.0";
    private readonly HttpClient _http;

    public TusClient(HttpMessageHandler? handler = null)
    {
        _http = new HttpClient(handler ?? new HttpClientHandler { AllowAutoRedirect = false }, disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("AlUmmahNowTools/1.0");
    }

    public static bool IsSafeNetworkUri(Uri? uri) => ShellBrowserLauncher.IsAllowedUri(uri);

    public static bool SameOrigin(Uri a, Uri b) =>
        string.Equals(a.Scheme, b.Scheme, StringComparison.OrdinalIgnoreCase)
        && string.Equals(a.Host, b.Host, StringComparison.OrdinalIgnoreCase)
        && a.Port == b.Port;

    public static bool IsValidMetadataKey(string key) =>
        !string.IsNullOrEmpty(key) && key.All(c => c >= 0x21 && c <= 0x7E && c != ',');

    /// <summary>Resolves a server-returned TUS upload id beneath <paramref name="tusEndpoint"/>, rejecting traversal or origin escape.</summary>
    public static Uri ResolveUploadUrl(Uri tusEndpoint, string tusUploadId)
    {
        var safeId = ImportApiClient.SafePathSegment(tusUploadId, nameof(tusUploadId));
        var path = tusEndpoint.AbsolutePath.TrimEnd('/') + "/" + safeId;
        return ImportApiClient.ResolveSameOrigin(tusEndpoint, path);
    }

    /// <summary>Creates the upload; answers its URL (on the same origin as <paramref name="endpoint"/>).</summary>
    public virtual async Task<Uri> CreateAsync(Uri endpoint, string token, long length, IReadOnlyDictionary<string, string> metadata, CancellationToken ct)
    {
        if (!IsSafeNetworkUri(endpoint)) throw new TusException(400, "Refused insecure TUS endpoint");
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = new ByteArrayContent(Array.Empty<byte>()) };
        Headers(request, token);
        request.Headers.Add("Upload-Length", length.ToString(System.Globalization.CultureInfo.InvariantCulture));
        request.Headers.Add("Upload-Metadata", EncodeMetadata(metadata));
        using var response = await SendAsync(request, ct).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.Created) throw Failure(response, "create");
        var location = response.Headers.Location ?? throw new TusException((int)response.StatusCode, "The upload was created without a Location");
        var url = location.IsAbsoluteUri ? location : new Uri(endpoint, location);
        if (!IsSafeNetworkUri(url) || !SameOrigin(url, endpoint)) throw new TusException(502, "The upload URL is not on the videos API");
        return url;
    }

    public virtual async Task<long> OffsetAsync(Uri upload, string token, CancellationToken ct)
    {
        if (!IsSafeNetworkUri(upload)) throw new TusException(400, "Refused insecure TUS upload URL");
        using var request = new HttpRequestMessage(HttpMethod.Head, upload);
        Headers(request, token);
        using var response = await SendAsync(request, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) throw Failure(response, "HEAD");
        return Offset(response) ?? throw new TusException((int)response.StatusCode, "HEAD answered without Upload-Offset");
    }

    /// <summary>Sends <paramref name="count"/> bytes from <paramref name="file"/> at <paramref name="offset"/>; answers the new offset.</summary>
    public async Task<long> PatchAsync(Uri upload, string token, Stream file, long offset, int count, CancellationToken ct)
    {
        var part = new byte[count];
        file.Position = offset;
        await file.ReadExactlyAsync(part, ct).ConfigureAwait(false);
        return await PatchAsync(upload, token, part, offset, ct).ConfigureAwait(false);
    }

    /// <summary>Gives up the upload, what it has with it. One that has ended cannot be given up (409).</summary>
    public virtual async Task DeleteAsync(Uri upload, string token, CancellationToken ct)
    {
        if (!IsSafeNetworkUri(upload)) throw new TusException(400, "Refused insecure TUS upload URL");
        using var request = new HttpRequestMessage(HttpMethod.Delete, upload);
        Headers(request, token);
        using var response = await SendAsync(request, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) throw Failure(response, "DELETE");
    }

    /// <summary>Sends <paramref name="part"/> at <paramref name="offset"/>; answers the new offset.</summary>
    public virtual async Task<long> PatchAsync(Uri upload, string token, byte[] part, long offset, CancellationToken ct) =>
        (await PatchWithOffsetAsync(upload, token, part, offset, ct).ConfigureAwait(false)).Offset;

    internal async Task<(long Offset, bool Reconciled)> PatchWithOffsetAsync(Uri upload, string token, byte[] part, long offset, CancellationToken ct)
    {
        if (!IsSafeNetworkUri(upload)) throw new TusException(400, "Refused insecure TUS upload URL");
        using var request = new HttpRequestMessage(HttpMethod.Patch, upload) { Content = new ByteArrayContent(part) };
        Headers(request, token);
        request.Headers.Add("Upload-Offset", offset.ToString(System.Globalization.CultureInfo.InvariantCulture));
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/offset+octet-stream");
        using var response = await SendAsync(request, ct).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.Conflict)
        {
            var conflict = await PatchConflictAsync(response, ct).ConfigureAwait(false);
            // HEAD is authoritative in either direction. The caller has the whole source file.
            var confirmed = await OffsetAsync(upload, token, ct).ConfigureAwait(false);
            if (confirmed != offset) return (confirmed, true);
            throw conflict;
        }
        if (!response.IsSuccessStatusCode) throw Failure(response, "PATCH");
        if (Offset(response) is not { } next || next <= offset)
            throw new TusException(502, "PATCH did not confirm any bytes, retrying from the server's offset", code: "offset_mismatch");
        return (next, false);
    }

    private static async Task<TusException> PatchConflictAsync(HttpResponseMessage response, CancellationToken ct)
    {
        JsonNode? body = null;
        try
        {
            body = JsonNode.Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        }
        catch (JsonException)
        {
            // A proxy can send an empty or non-JSON 409. HEAD is still safe.
        }
        var code = ImportApiClient.ErrorField(body, "code");
        // Older servers use the generic conflict code and keep the reason in the legacy error string.
        if (code is null or "conflict" or "http_409")
        {
            code = (body as JsonObject)?["error"] is JsonValue reason && reason.TryGetValue<string>(out var text)
                ? text switch
                {
                    "Upload already completed" => "upload_completed",
                    "Offset mismatch" => "offset_mismatch",
                    _ => code,
                }
                : code;
        }
        var message = code == "upload_completed"
            ? "The server says this upload is complete. Try again to verify it and finish."
            : "The server could not confirm the upload position. Try again to resume the upload.";
        return new TusException(409, message, RetryAfter(response), code: code ?? "conflict");
    }

    public static string EncodeMetadata(IReadOnlyDictionary<string, string> metadata)
    {
        foreach (var key in metadata.Keys)
        {
            if (!IsValidMetadataKey(key))
                throw new ArgumentException($"Invalid TUS metadata key: '{key}'.", nameof(metadata));
        }
        return string.Join(",", metadata.Select(kv => $"{kv.Key} {Convert.ToBase64String(Encoding.UTF8.GetBytes(kv.Value))}"));
    }

    private static void Headers(HttpRequestMessage request, string token)
    {
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Add("Tus-Resumable", Version);
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        // Allow larger chunks more time on slow connections, while bounding requests that stop responding.
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var bytes = request.Content?.Headers.ContentLength ?? 0;
        limit.CancelAfter(TimeSpan.FromSeconds(Math.Max(600, 120 + bytes / 8192.0)));
        try
        {
            return await _http.SendAsync(request, limit.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            throw new TusException(0, "The videos API could not be reached", inner: ex);
        }
    }

    private static long? Offset(HttpResponseMessage response) =>
        response.Headers.TryGetValues("Upload-Offset", out var v) && long.TryParse(v.FirstOrDefault(), out var o) ? o : null;

    private static Exception Failure(HttpResponseMessage response, string what)
    {
        var status = (int)response.StatusCode;
        if (status is 404 or 410) return new TusGoneException($"The upload is gone ({what} {status})");
        return new TusException(status, $"{what} failed with {status}", RetryAfter(response));
    }

    private static TimeSpan? RetryAfter(HttpResponseMessage response) =>
        response.Headers.RetryAfter?.Delta ?? (response.Headers.RetryAfter?.Date - DateTimeOffset.UtcNow);
}
