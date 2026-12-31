using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using AlUmmahNow.Core;
using AlUmmahNow.ToolsCore.Transcription;

namespace AlUmmahNow.ToolsCore.Import;

/// <summary>A channel the admin can import into (admin-api <c>GET /api/content/channels</c>).</summary>
public sealed record ImportChannel(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("handle")] string? Handle,
    [property: JsonPropertyName("ownerEmail")] string? OwnerEmail,
    [property: JsonPropertyName("nameLocalized")] IReadOnlyDictionary<string, string>? NameLocalized = null)
{
    /// <summary>The channel's name in the requested UI language when present, falling back to <see cref="Name"/>.</summary>
    public string NameFor(bool arabic)
    {
        var key = arabic ? "ar" : "en";
        if (NameLocalized is not null && NameLocalized.TryGetValue(key, out var own) && !string.IsNullOrWhiteSpace(own))
        {
            return own.Trim();
        }
        return Name;
    }

    /// <summary>The channel's name for the current UI culture.</summary>
    [JsonIgnore]
    public string LocalizedName => NameFor(CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "ar");
}

/// <summary>Per-field validation codes for the bilingual New Channel form (no silent fallback).</summary>
public sealed record ChannelFormErrors(
    string? NameEn = null,
    string? NameAr = null,
    string? DescriptionEn = null,
    string? DescriptionAr = null)
{
    public bool HasErrors => NameEn is not null || NameAr is not null || DescriptionEn is not null || DescriptionAr is not null;
}

/// <summary>Validates bilingual channel inputs before calling admin-api.</summary>
public static class ChannelValidation
{
    public const int MaxNameLength = 100;
    public const int MaxDescriptionLength = 5000;

    public static ChannelFormErrors Validate(string? nameEn, string? nameAr, string? descriptionEn, string? descriptionAr)
    {
        var enName = (nameEn ?? "").Trim();
        var arName = (nameAr ?? "").Trim();
        var enDesc = (descriptionEn ?? "").Trim();
        var arDesc = (descriptionAr ?? "").Trim();

        string? nameEnErr = enName.Length == 0 ? "required" : enName.Length > MaxNameLength ? "too_long" : null;
        string? nameArErr = arName.Length == 0 ? "required" : arName.Length > MaxNameLength ? "too_long" : null;

        // A description is optional, in one language or both
        string? descEnErr = enDesc.Length > MaxDescriptionLength ? "too_long" : null;
        string? descArErr = arDesc.Length > MaxDescriptionLength ? "too_long" : null;

        return new ChannelFormErrors(nameEnErr, nameArErr, descEnErr, descArErr);
    }
}

/// <summary>A Quran reference returned when the translate endpoint refuses Quranic text.</summary>
public sealed record FieldTranslateQuranRef(
    [property: JsonPropertyName("range")] string Range,
    [property: JsonPropertyName("label")] string Label);

/// <summary>One translated item from admin-api <c>POST /api/translate/fields</c>.</summary>
public sealed record FieldTranslateItem(
    [property: JsonPropertyName("text")] string Text,
    [property: JsonPropertyName("refused")] string? Refused = null,
    [property: JsonPropertyName("quran")] IReadOnlyList<FieldTranslateQuranRef>? Quran = null,
    [property: JsonPropertyName("cached")] bool Cached = false);

/// <summary>Reply from admin-api <c>POST /api/translate/fields</c>.</summary>
public sealed record FieldTranslateReply(
    [property: JsonPropertyName("items")] IReadOnlyList<FieldTranslateItem> Items,
    [property: JsonPropertyName("provider")] string? Provider = null,
    [property: JsonPropertyName("machineTranslation")] bool MachineTranslation = true);

public sealed record ImportBatch(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("channelId")] string ChannelId,
    [property: JsonPropertyName("name")] string? Name);

/// <summary>admin-api's record of one file (<c>import_items</c>): unique per channel by the file's SHA-256.</summary>
public sealed record ImportItemRecord(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("batchId")] string BatchId,
    [property: JsonPropertyName("videoId")] string? VideoId,
    [property: JsonPropertyName("state")] string State,
    [property: JsonPropertyName("error")] string? Error);

/// <summary>The TUS session api-videos opened for the file: the admin's, used with their Admin Tools token.</summary>
public sealed record UploadSession(
    [property: JsonPropertyName("videoId")] string VideoId,
    [property: JsonPropertyName("tusSessionId")] string TusSessionId,
    [property: JsonPropertyName("tusUploadId")] string? TusUploadId,
    [property: JsonPropertyName("chunkSize")] long ChunkSize,
    [property: JsonPropertyName("resumable")] bool Resumable,
    [property: JsonPropertyName("reused")] bool Reused);

public sealed record OpenedItem(ImportItemRecord Item, UploadSession Upload);

/// <summary>The fingerprint api-videos keys an unfinished upload on (web lib/upload/fingerprint.ts).</summary>
public sealed record UploadFingerprint(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("size")] long Size,
    [property: JsonPropertyName("lastModified")] long LastModified,
    [property: JsonPropertyName("hash")] string Hash);

/// <summary>A caption track to attach: the file's text as it is (api-videos converts SRT and SBV to WebVTT).</summary>
public sealed record CaptionSidecar(
    [property: JsonPropertyName("language")] string Language,
    [property: JsonPropertyName("content")] string Content);

public sealed record ThumbnailSidecar(
    [property: JsonPropertyName("data")] string Data,
    [property: JsonPropertyName("mimeType")] string MimeType);

/// <summary>What <c>POST /api/admin/import/items/:id/sidecars</c> takes (TA-6).</summary>
public sealed record SidecarPayload(
    [property: JsonPropertyName("captions"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<CaptionSidecar>? Captions,
    [property: JsonPropertyName("chapters"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Chapters,
    [property: JsonPropertyName("thumbnail"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ThumbnailSidecar? Thumbnail,
    [property: JsonPropertyName("playlistId"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? PlaylistId,
    [property: JsonPropertyName("publishAt"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? PublishAt)
{
    public bool IsEmpty => (Captions is null || Captions.Count == 0) && Chapters is null && Thumbnail is null && PlaylistId is null && PublishAt is null;
}

/// <summary>One rung of the server's ladder (shared-types ENCODE_LADDER): named by the short side.</summary>
public sealed record EncodeRungSetting(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("short")] int Short,
    [property: JsonPropertyName("maxrate")] int Maxrate,
    [property: JsonPropertyName("audio")] int Audio);

public sealed record EncodeFpsCap(
    [property: JsonPropertyName("aboveFps")] double AboveFps,
    [property: JsonPropertyName("fps")] double Fps);

public sealed record EncodeProfileHigh(
    [property: JsonPropertyName("minHeight")] int MinHeight,
    [property: JsonPropertyName("minWidth")] int MinWidth);

/// <summary><c>high</c> from these sizes, else <c>main</c>.</summary>
public sealed record EncodeProfileRule(
    [property: JsonPropertyName("high")] EncodeProfileHigh? High);

public sealed record EncodeVideoSettings(
    [property: JsonPropertyName("codec")] string Codec,
    [property: JsonPropertyName("pixelFormat")] string PixelFormat,
    [property: JsonPropertyName("crf")] int Crf,
    [property: JsonPropertyName("bufsizeFactor")] double BufsizeFactor,
    [property: JsonPropertyName("fpsCap")] EncodeFpsCap FpsCap,
    [property: JsonPropertyName("profile")] EncodeProfileRule? Profile = null);

/// <summary>The SHA-256 of the server's tone-mapping tables.</summary>
public sealed record EncodeCubes(
    [property: JsonPropertyName("hlg")] string? Hlg,
    [property: JsonPropertyName("pq")] string? Pq);

/// <summary>Every rung is SDR BT.709 and tagged so; HDR goes through these tables. Absent on a server that does not say.</summary>
public sealed record EncodeColourSettings(
    [property: JsonPropertyName("cubes")] EncodeCubes? Cubes);

/// <summary>The server's HLS encode settings (<c>GET /api/admin/import/encoding</c>), the same the media container uses.</summary>
public sealed record EncodeLadderSettings(
    [property: JsonPropertyName("version")] int Version,
    [property: JsonPropertyName("rungs")] IReadOnlyList<EncodeRungSetting> Rungs,
    [property: JsonPropertyName("shortSideTolerance")] int ShortSideTolerance,
    [property: JsonPropertyName("segmentSeconds")] int SegmentSeconds,
    [property: JsonPropertyName("gopSeconds")] int GopSeconds,
    [property: JsonPropertyName("video")] EncodeVideoSettings Video,
    [property: JsonPropertyName("colour")] EncodeColourSettings? Colour = null,
    [property: JsonPropertyName("hls")] EncodeHlsSettings? Hls = null)
{
    /// <summary>
    /// Whether the server takes the layout its own encode writes: every rung one byte-range file, video only, and the sound once
    /// in a rendition of its own. A server that does not say takes the older one (init and segments, the sound in every rung).
    /// The audio rendition's name names a folder here, so only a plain one is taken.
    /// </summary>
    [JsonIgnore]
    public bool SingleFile => Hls is { SingleFile: { MaxBytes: > 0 }, SharedAudio: { Rendition: { } audio } } &&
        System.Text.RegularExpressions.Regex.IsMatch(audio, "^[a-z]{1,16}$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);
}

/// <summary>One file per rendition, its segments byte ranges of it (<c>-hls_flags single_file</c>).</summary>
public sealed record EncodeHlsSingleFile(
    [property: JsonPropertyName("file")] string File,
    [property: JsonPropertyName("maxBytes")] long MaxBytes);

/// <summary>The sound every video-only rung shares (<c>EXT-X-MEDIA TYPE=AUDIO</c>).</summary>
public sealed record EncodeHlsSharedAudio(
    [property: JsonPropertyName("rendition")] string? Rendition,
    [property: JsonPropertyName("group")] string? Group,
    [property: JsonPropertyName("bitrate")] int Bitrate);

/// <summary>How the server lays out a video's HLS (shared-types ENCODE_LADDER.hls); only what the app reads of it.</summary>
public sealed record EncodeHlsSettings(
    [property: JsonPropertyName("singleFile")] EncodeHlsSingleFile? SingleFile = null,
    [property: JsonPropertyName("sharedAudio")] EncodeHlsSharedAudio? SharedAudio = null);

/// <param name="MaxSingleFileBytes">A rendition's one file (<c>stream.mp4</c>) may be this large; 0 from a server without them</param>
/// <param name="PartBytes">A file above <paramref name="MaxFileBytes"/> goes up in parts of this size (the last one shorter)</param>
public sealed record PrebuiltLimits(
    [property: JsonPropertyName("maxFiles")] int MaxFiles,
    [property: JsonPropertyName("maxFileBytes")] long MaxFileBytes,
    [property: JsonPropertyName("maxTotalBytes")] long MaxTotalBytes,
    [property: JsonPropertyName("maxSingleFileBytes")] long MaxSingleFileBytes = 0,
    [property: JsonPropertyName("partBytes")] long PartBytes = 0);

public sealed record EncodingSettings(
    [property: JsonPropertyName("ladder")] EncodeLadderSettings Ladder,
    [property: JsonPropertyName("prebuiltLimits")] PrebuiltLimits PrebuiltLimits,
    [property: JsonPropertyName("takesRenditions")] bool? TakesRenditions);

/// <summary>A rendition file as <c>POST /renditions</c> declares it: <c>&lt;rung&gt;/&lt;file&gt;</c> and its size.</summary>
public sealed record RenditionFile(
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("bytes")] long Bytes);

/// <param name="PartBytes">The size of a part of a file sent in parts; 0 from a server that takes none</param>
public sealed record RenditionStaging(
    [property: JsonPropertyName("stagingId")] string StagingId,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("partBytes")] long PartBytes = 0);

/// <summary>What the server's transcode did with the renditions (shared-types TranscodeResult.prebuilt).</summary>
public sealed record PrebuiltOutcome(
    [property: JsonPropertyName("used")] bool Used,
    [property: JsonPropertyName("reason")] string? Reason,
    [property: JsonPropertyName("rung")] string? Rung);

public sealed record DeliveryTranscode(
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("progress")] double? Progress,
    [property: JsonPropertyName("error")] string? Error,
    [property: JsonPropertyName("prebuilt")] PrebuiltOutcome? Prebuilt);

public sealed record DeliveryStaging(
    [property: JsonPropertyName("stagingId")] string StagingId,
    [property: JsonPropertyName("status")] string Status);

/// <summary><c>GET /api/admin/import/items/:id/delivery</c>.</summary>
public sealed record DeliveryState(
    [property: JsonPropertyName("takesRenditions")] bool TakesRenditions,
    [property: JsonPropertyName("staging")] DeliveryStaging? Staging,
    [property: JsonPropertyName("r2")] DeliveryTranscode? R2);

/// <summary>An error the app reports to the Errors page (<c>POST /api/admin/import/errors</c>, app <c>tools</c>).</summary>
public sealed record ErrorReport(
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("ref")] string Ref,
    [property: JsonPropertyName("message")] string Message,
    [property: JsonPropertyName("name"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Name = null,
    [property: JsonPropertyName("stack"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Stack = null,
    [property: JsonPropertyName("route"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Route = null,
    [property: JsonPropertyName("status"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Status = null,
    [property: JsonPropertyName("release"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Release = null,
    [property: JsonPropertyName("locale"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Locale = null,
    [property: JsonPropertyName("occurredAt"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? OccurredAt = null,
    [property: JsonPropertyName("extra"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyDictionary<string, object?>? Extra = null)
{
    private const string Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";

    /// <summary>A new reference in the Errors page's format: ERR-XXXX-XXXX, Crockford base32.</summary>
    public static string NewRef()
    {
        Span<byte> bytes = stackalloc byte[8];
        System.Security.Cryptography.RandomNumberGenerator.Fill(bytes);
        var chars = new char[8];
        for (var i = 0; i < 8; i++) chars[i] = Alphabet[bytes[i] & 31];
        return $"ERR-{new string(chars, 0, 4)}-{new string(chars, 4, 4)}";
    }
}

/// <summary>A scrubbed diagnostic log uploaded to <c>POST /api/admin/import/diagnostics</c>.</summary>
public sealed record DiagnosticUpload(
    [property: JsonPropertyName("ref"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Ref,
    [property: JsonPropertyName("release"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Release,
    [property: JsonPropertyName("entryCount")] int EntryCount,
    [property: JsonPropertyName("content")] string Content);

/// <summary>admin-api's answer to <c>POST /api/admin/import/diagnostics</c>.</summary>
public sealed record DiagnosticUploadResult(
    [property: JsonPropertyName("ref")] string Ref,
    [property: JsonPropertyName("sizeBytes")] int SizeBytes,
    [property: JsonPropertyName("storedBytes")] int StoredBytes,
    [property: JsonPropertyName("entryCount")] int EntryCount);

/// <summary>admin-api's <c>GET /quran-index</c>: the index and when the app must drop it.</summary>
public sealed record QuranIndexReply(
    [property: JsonPropertyName("index")] AlUmmahNow.ToolsCore.Transcription.QuranIndexFile Index,
    [property: JsonPropertyName("expiresAt")] DateTimeOffset ExpiresAt);

/// <summary>One language of a translation request: its caption job, or why there is none.</summary>
public sealed record TranslationResult(
    [property: JsonPropertyName("language")] string Language,
    [property: JsonPropertyName("jobId")] string? JobId,
    [property: JsonPropertyName("status")] string? Status,
    [property: JsonPropertyName("existing")] bool? Existing,
    [property: JsonPropertyName("error")] string? Error,
    [property: JsonPropertyName("versionId")] string? VersionId = null,
    [property: JsonPropertyName("number")] int? Number = null);

/// <summary>The caption version a transcript became (AUN-940); both null from a server without versions.</summary>
public sealed record TranscriptReply(
    [property: JsonPropertyName("versionId")] string? VersionId,
    [property: JsonPropertyName("number")] int? Number);

/// <summary>A refused or failed admin-api call: the status (0 when it was never answered), code and message.</summary>
public sealed class ImportApiException : Exception
{
    public ImportApiException(int status, string code, string message, TimeSpan? retryAfter = null, Exception? inner = null, JsonNode? body = null)
        : base(message, inner)
    {
        Status = status;
        Code = code;
        RetryAfter = retryAfter;
        Body = body;
    }

    /// <summary>The whole answer, for details next to the code (files_missing lists the files still to send)</summary>
    public JsonNode? Body { get; }

    public int Status { get; }
    public string Code { get; }
    public TimeSpan? RetryAfter { get; }

    /// <summary>
    /// The server's sentence for a person, in the language the app asked for (<c>X-App-Locale</c>; admin-api's error
    /// envelope), or null when it sent none. <see cref="Exception.Message"/> keeps the old English <c>error</c>.
    /// </summary>
    public string? ServerMessage => ImportApiClient.ErrorField(Body, "message");

    /// <summary>The file's video is not on the server (any more): removed there, whoever did it.</summary>
    public bool IsVideoGone => Status == 404 && Code == "video_not_found";

    /// <summary>A feature switched off on the Features page (<c>404 feature_off</c>): the action is not offered, nothing to show.</summary>
    public bool IsFeatureOff => Status == 404 && Code == "feature_off";

    /// <summary>The server has no such route (<see cref="IsMissingRouteAnswer"/>): it runs a release from before it.</summary>
    public bool IsRouteMissing => Status == 404 && Code == RouteMissing;

    /// <summary>The app's own code for that answer, which carries none.</summary>
    public const string RouteMissing = "route_missing";

    /// <summary>
    /// How admin-api answers a route it does not have: it sets no notFound handler, so Hono's own, 404 with the plain text
    /// "404 Not Found" (its error envelope rewrites JSON only). Any other 404 (a proxy's page, a JSON error) is not that.
    /// </summary>
    internal static bool IsMissingRouteAnswer(HttpStatusCode status, string? mediaType, string body) =>
        status == HttpStatusCode.NotFound && string.Equals(mediaType, "text/plain", StringComparison.OrdinalIgnoreCase) && body == "404 Not Found";

    /// <summary>Worth trying again later: not answered, timed out, too early, rate limited, busy or a server error.</summary>
    public bool IsRetryable => Status is 0 or 408 or 425 or 429 or >= 500 || Code == "busy";
}

/// <summary>The file is already in the channel (<c>409 already_imported</c>): nothing to upload.</summary>
public sealed class AlreadyImportedException : Exception
{
    public AlreadyImportedException(ImportItemRecord item) : base("This file is already in this channel") => Item = item;
    public ImportItemRecord Item { get; }
}

/// <summary>The file was in the channel and its video was deleted there (<c>409 video_deleted</c>, asked for with <see cref="ItemUploadRequest.RefuseDeleted"/>).</summary>
public sealed class VideoDeletedException : Exception
{
    public VideoDeletedException(ImportItemRecord item) : base("The video of this file was deleted from the channel") => Item = item;
    public ImportItemRecord Item { get; }
}

/// <summary>A file that was imported into a channel, by whichever app or computer.</summary>
/// <param name="Video">there, deleted, needs_file (its bytes did not arrive as sent), unfinished (never uploaded whole) or unknown</param>
public sealed record ChannelFile(
    [property: JsonPropertyName("sha256")] string Sha256,
    [property: JsonPropertyName("fileName")] string FileName,
    [property: JsonPropertyName("fileSize")] long FileSize,
    [property: JsonPropertyName("itemId")] string ItemId,
    [property: JsonPropertyName("videoId")] string? VideoId,
    [property: JsonPropertyName("video")] string Video)
{
    /// <summary>The hash of its first and last MiB (<see cref="FileHasher"/>), where the site has it</summary>
    [JsonPropertyName("edgeHash")] public string? EdgeHash { get; init; }
}

/// <summary>A video of a channel, however it was uploaded, with what is known of its file.</summary>
/// <param name="Video">there, needs_file, unfinished or unknown: the site could not read it just now, and says nothing more about it</param>
public sealed record ChannelVideo(
    [property: JsonPropertyName("videoId")] string VideoId,
    [property: JsonPropertyName("video")] string Video)
{
    [JsonPropertyName("fileSize")] public long? FileSize { get; init; }
    [JsonPropertyName("fileName")] public string? FileName { get; init; }
    [JsonPropertyName("edgeHash")] public string? EdgeHash { get; init; }
    [JsonPropertyName("sha256")] public string? Sha256 { get; init; }
    [JsonPropertyName("durationSeconds")] public double? DurationSeconds { get; init; }
    /// <summary>Only where the size is not known</summary>
    [JsonPropertyName("title")] public string? Title { get; init; }
    /// <summary>The site can find out <see cref="EdgeHash"/> (<see cref="ImportApiClient.AskEdgeHashesAsync"/>)</summary>
    [JsonPropertyName("hasOriginal")] public bool HasOriginal { get; init; }
}

public sealed record ChannelVideosPage(
    [property: JsonPropertyName("videos")] IReadOnlyList<ChannelVideo> Videos,
    [property: JsonPropertyName("next")] string? Next);

/// <param name="State">known, pending (ask again) or none</param>
public sealed record EdgeHashAnswer(
    [property: JsonPropertyName("videoId")] string VideoId,
    [property: JsonPropertyName("state")] string State,
    [property: JsonPropertyName("edgeHash")] string? EdgeHash);

/// <param name="Next">Ask for the files after this one; null: that was the last page</param>
public sealed record ChannelFilesPage(
    [property: JsonPropertyName("files")] IReadOnlyList<ChannelFile> Files,
    [property: JsonPropertyName("next")] string? Next);

/// <summary>Everything the importer asks admin-api, with the signed-in account's token on each call.</summary>
public partial class ImportApiClient
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly HttpClient _http;
    private readonly Uri _base;
    private readonly Func<CancellationToken, Task<string?>> _token;
    private readonly Func<CancellationToken, Task<string?>>? _refreshToken;
    private readonly SemaphoreSlim _tokenGate = new(1, 1);
    private readonly object _refreshStateLock = new();
    private TokenGeneration? _currentGeneration;
    private long _authEpoch;

    private sealed class TokenGeneration(string token, long authEpoch)
    {
        public string Token { get; } = token;
        public long AuthEpoch { get; } = authEpoch;
        public Task<RefreshOutcome>? RefreshTask;
    }

    private sealed record RefreshOutcome(string? FreshToken, Exception? Error);

    /// <summary>The app's language (<c>en</c> or <c>ar</c>), sent as <c>X-App-Locale</c> so the server's error messages come in it.</summary>
    public Func<string?>? AppLocale { get; set; }

    /// <summary>How long a JSON call may take, answer included.</summary>
    public TimeSpan JsonTimeout { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// How long one rendition file or part PUT may take: up to the staging's partBytes (32 MiB) on a slow uplink, more
    /// than a JSON call's minute. Each request has its own limit; the client has none.
    /// </summary>
    public TimeSpan UploadTimeout { get; init; } = TimeSpan.FromMinutes(10);

    public ImportApiClient(Uri adminApi, Func<CancellationToken, Task<string?>> token, HttpMessageHandler? handler = null, Func<CancellationToken, Task<string?>>? refreshToken = null)
    {
        _base = adminApi;
        _token = token;
        _refreshToken = refreshToken;
        _http = new HttpClient(handler ?? new HttpClientHandler { AllowAutoRedirect = false }, disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("AlUmmahNowTools/1.0");
    }

    internal static string SafePathSegment(string value, string paramName)
    {
        if (string.IsNullOrEmpty(value)
            || value.All(c => c == '.')
            || value.Any(c => c is '/' or '\\' or '?' or '#' or '\0' || c < ' ' || c == '\u007F'))
        {
            throw new ArgumentException($"Invalid URL path segment for {paramName}.", paramName);
        }
        return Uri.EscapeDataString(value);
    }

    internal static Uri ResolveSameOrigin(Uri baseUri, string relativePath)
    {
        if (!ShellBrowserLauncher.IsAllowedUri(baseUri))
            throw new ArgumentException("Refused insecure API base URI.", nameof(baseUri));
        if (string.IsNullOrEmpty(relativePath)
            || !relativePath.StartsWith('/')
            || relativePath.StartsWith("//", StringComparison.Ordinal)
            || relativePath.IndexOfAny(new[] { '\\', '\r', '\n', '\0' }) >= 0)
        {
            throw new ArgumentException("Refused unsafe API path.", nameof(relativePath));
        }
        var pathOnly = relativePath.Split(new[] { '?', '#' }, 2)[0];
        foreach (var segment in pathOnly.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment is "." or "..")
                throw new ArgumentException("Refused path traversal segment.", nameof(relativePath));
        }
        var resolved = new Uri(baseUri, relativePath);
        if (!TusClient.SameOrigin(baseUri, resolved))
            throw new ArgumentException("API request escaped base origin.", nameof(relativePath));
        return resolved;
    }

    /// <summary>Channels matching <paramref name="query"/> (name or handle), 20 per page.</summary>
    public virtual async Task<IReadOnlyList<ImportChannel>> ListChannelsAsync(string? query, int page = 1, CancellationToken ct = default)
    {
        var q = string.IsNullOrWhiteSpace(query) ? "" : "&q=" + Uri.EscapeDataString(query.Trim());
        var result = await SendAsync(HttpMethod.Get, $"/api/content/channels?page={page}&pageSize=20&sort=name{q}", null, ct).ConfigureAwait(false);
        return result?["items"]?.Deserialize<List<ImportChannel>>(Json) ?? new List<ImportChannel>();
    }

    /// <summary>
    /// Users matching a name, email or @handle (theirs or one of their channels'), best first, invited ones included. Nothing is
    /// asked for less than <see cref="ChannelOwner.MinSearchLength"/> characters.
    /// </summary>
    public virtual async Task<IReadOnlyList<ChannelOwner>> SearchUsersAsync(string? query, CancellationToken ct = default)
    {
        var term = ChannelOwner.SearchTerm(query);
        if (term.Length < ChannelOwner.MinSearchLength) return [];
        var result = await SendAsync(HttpMethod.Get, "/api/content/users/search?q=" + Uri.EscapeDataString(term), null, ct).ConfigureAwait(false);
        return result?["items"]?.Deserialize<List<ChannelOwner>>(Json) ?? throw Unreadable();
    }

    /// <param name="ownerId">The user who will own the channel; null: the signed-in admin</param>
    public virtual async Task<ImportChannel> CreateChannelAsync(
        string nameEn,
        string nameAr,
        string? handle,
        string? descriptionEn,
        string? descriptionAr,
        string? ownerId = null,
        CancellationToken ct = default)
    {
        var enName = nameEn.Trim();
        var arName = nameAr.Trim();
        var body = new Dictionary<string, object?>
        {
            ["name"] = enName,
            ["nameLocalized"] = new Dictionary<string, string> { ["en"] = enName, ["ar"] = arName },
        };
        if (!string.IsNullOrWhiteSpace(handle)) body["handle"] = handle.Trim().TrimStart('@');
        var enDesc = string.IsNullOrWhiteSpace(descriptionEn) ? null : descriptionEn.Trim();
        var arDesc = string.IsNullOrWhiteSpace(descriptionAr) ? null : descriptionAr.Trim();
        // In one language it goes as the plain description, which every page shows when there is no translation:
        // admin-api takes descriptionLocalized only with both
        if ((enDesc ?? arDesc) is { } description) body["description"] = description;
        if (enDesc is not null && arDesc is not null)
        {
            body["descriptionLocalized"] = new Dictionary<string, string> { ["en"] = enDesc, ["ar"] = arDesc };
        }
        if (ownerId is not null) body["ownerId"] = ownerId;
        var result = await SendAsync(HttpMethod.Post, "/api/admin/import/channels", body, ct).ConfigureAwait(false);
        return result?["channel"]?.Deserialize<ImportChannel>(Json) ?? throw Unreadable();
    }

    /// <summary>
    /// Translates one staff-set field between English and Arabic via admin-api <c>POST /api/translate/fields</c>.
    /// Never calls a paid AI directly; uses the platform's Workers AI translation endpoint with glossary and Quran refusal.
    /// </summary>
    public virtual async Task<FieldTranslateItem> TranslateFieldAsync(
        string from,
        string to,
        string text,
        string field,
        CancellationToken ct = default)
    {
        var result = await SendAsync(HttpMethod.Post, "/api/translate/fields", new
        {
            from,
            to,
            texts = new[] { text },
            field,
        }, ct).ConfigureAwait(false);
        var reply = result?.Deserialize<FieldTranslateReply>(Json);
        var first = reply?.Items?.FirstOrDefault();
        return first ?? throw Unreadable();
    }

    public virtual async Task<TitleSuggestion> SuggestTitleAsync(string excerpt, string? videoId, string? channelId, CancellationToken ct)
    {
        var result = await SendAsync(HttpMethod.Post, "/api/admin/import/title-suggestion", new { excerpt, videoId, channelId }, ct).ConfigureAwait(false);
        return result?.Deserialize<TitleSuggestion>(Json) ?? throw new ImportApiException(502, "invalid_title", "A title suggestion was not returned");
    }

    public virtual async Task<ExistingPlaceholderTitle?> FindPlaceholderTitleAsync(string channelId, string sha256, CancellationToken ct)
    {
        var path = $"/api/admin/import/placeholder-title?channelId={Uri.EscapeDataString(channelId)}&sha256={Uri.EscapeDataString(sha256)}";
        var result = await SendAsync(HttpMethod.Get, path, null, ct).ConfigureAwait(false);
        return result?.Deserialize<ExistingPlaceholderTitle>(Json);
    }

    public virtual async Task UpdatePlaceholderTitleAsync(string itemId, string expected, string snapshot, TitleSuggestion suggestion, CancellationToken ct)
    {
        var id = SafePathSegment(itemId, nameof(itemId));
        await SendAsync(HttpMethod.Post, $"/api/admin/import/items/{id}/placeholder-title", new { expected, snapshot, suggestion.Ar, suggestion.En }, ct).ConfigureAwait(false);
    }

    public virtual async Task<ImportBatch> CreateBatchAsync(string channelId, string? name, CancellationToken ct = default)
    {
        var result = await SendAsync(HttpMethod.Post, "/api/admin/import/batches", new { channelId, name }, ct).ConfigureAwait(false);
        return result?["batch"]?.Deserialize<ImportBatch>(Json) ?? throw Unreadable();
    }

    /// <summary>
    /// Opens the file's upload: a new video, or the unfinished one of the same file. Throws
    /// <see cref="AlreadyImportedException"/> when the channel already has this file.
    /// </summary>
    public virtual async Task<OpenedItem> OpenItemAsync(string batchId, ItemUploadRequest request, CancellationToken ct = default)
    {
        var result = await SendAsync(HttpMethod.Post, $"/api/admin/import/batches/{SafePathSegment(batchId, nameof(batchId))}/items", request.ToBody(), ct).ConfigureAwait(false);
        var item = result?["item"]?.Deserialize<ImportItemRecord>(Json);
        var upload = result?["upload"]?.Deserialize<UploadSession>(Json);
        if (item is null || upload is null || string.IsNullOrEmpty(upload.TusSessionId)) throw Unreadable();
        return new OpenedItem(item, upload);
    }

    /// <summary>
    /// The channel's imported files, by SHA-256. A server from before channel folders answers <see cref="ImportApiException.IsRouteMissing"/>;
    /// it does not know <see cref="ItemUploadRequest.RefuseDeleted"/> either.
    /// </summary>
    public virtual async Task<ChannelFilesPage> ListChannelFilesAsync(string channelId, string? after = null, int limit = 100, CancellationToken ct = default)
    {
        var from = after is null ? "" : "&after=" + Uri.EscapeDataString(after);
        var result = await SendAsync(HttpMethod.Get, $"/api/admin/import/channels/{SafePathSegment(channelId, nameof(channelId))}/files?limit={limit}{from}", null, ct).ConfigureAwait(false);
        return result?["files"] is null ? throw Unreadable() : result.Deserialize<ChannelFilesPage>(Json) ?? throw Unreadable();
    }

    /// <summary>Every video of the channel, by id. A site from before this list answers <see cref="ImportApiException.IsRouteMissing"/>.</summary>
    public virtual async Task<ChannelVideosPage> ListChannelVideosAsync(string channelId, string? after = null, int limit = 100, CancellationToken ct = default)
    {
        var from = after is null ? "" : "&after=" + Uri.EscapeDataString(after);
        var result = await SendAsync(HttpMethod.Get, $"/api/admin/import/channels/{SafePathSegment(channelId, nameof(channelId))}/videos?limit={limit}{from}", null, ct).ConfigureAwait(false);
        return result?["videos"] is null ? throw Unreadable() : result.Deserialize<ChannelVideosPage>(Json) ?? throw Unreadable();
    }

    /// <summary>Most videos one request may ask about</summary>
    public const int EdgeHashesMost = 100;

    /// <summary>
    /// The hashes of the first and last MiB of the channel's own originals. What the site does not know yet it works out meanwhile:
    /// the same request again brings it.
    /// </summary>
    public virtual async Task<IReadOnlyList<EdgeHashAnswer>> AskEdgeHashesAsync(string channelId, IReadOnlyCollection<string> videoIds, CancellationToken ct = default)
    {
        var result = await SendAsync(HttpMethod.Post, $"/api/admin/import/channels/{SafePathSegment(channelId, nameof(channelId))}/edge-hashes", new { videoIds }, ct).ConfigureAwait(false);
        return result?["videos"].Deserialize<List<EdgeHashAnswer>>(Json) ?? throw Unreadable();
    }

    /// <summary>Tells the site the hash of an imported file it has none for, after that file was read whole here.</summary>
    public virtual Task TellEdgeHashAsync(string itemId, string sha256, string edgeHash, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Post, $"/api/admin/import/items/{SafePathSegment(itemId, nameof(itemId))}/edge-hash", new { sha256, edgeHash }, ct);

    internal async Task<bool> IsVideoUploadedAsync(string videoId, CancellationToken ct)
    {
        try
        {
            var result = await SendAsync(HttpMethod.Get, $"/api/content/videos/{SafePathSegment(videoId, nameof(videoId))}", null, ct).ConfigureAwait(false);
            return result?["isDeleted"]?.GetValue<bool>() == false
                && result?["status"]?.GetValue<string>() is "processing" or "ready";
        }
        catch (ImportApiException ex) when (ex.Status == 404)
        {
            return false;
        }
    }

    public virtual Task MarkUploadedAsync(string itemId, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Post, $"/api/admin/import/items/{SafePathSegment(itemId, nameof(itemId))}/uploaded", new { }, ct);

    /// <summary>Queues the attach job for the item's video; answers its job id.</summary>
    public virtual async Task<string?> AttachSidecarsAsync(string itemId, SidecarPayload sidecars, CancellationToken ct = default)
    {
        var result = await SendAsync(HttpMethod.Post, $"/api/admin/import/items/{SafePathSegment(itemId, nameof(itemId))}/sidecars", sidecars, ct).ConfigureAwait(false);
        return result?["jobId"]?.GetValue<string>();
    }

    /// <summary>
    /// What became of the file: <c>added</c>, <c>unchanged</c>, <c>differs</c>, <c>kept</c>, or one of the two a newer server
    /// tells apart with a field: <c>added_beside</c> (the language's machine track stays next to it) and <c>pending</c> (the
    /// creator's own captions differ, so Studio asks them which to keep).
    /// </summary>
    public virtual Task<string> AttachExistingSidecarAsync(string itemId, string operationId, CaptionSidecar? caption, ThumbnailSidecar? thumbnail, CancellationToken ct) =>
        SendExistingAsync(itemId, thumbnail is not null
            ? new { operationId, thumbnail }
            : new { operationId, captions = new[] { caption } }, ct);

    /// <summary>
    /// The original publish date of a video the channel already has: <c>added</c>, <c>unchanged</c>, or <c>kept</c> when it has
    /// another one or a person chose its date there.
    /// </summary>
    public virtual Task<string> AttachExistingDateAsync(string itemId, string operationId, string publishAt, CancellationToken ct) =>
        SendExistingAsync(itemId, new { operationId, publishAt }, ct);

    private async Task<string> SendExistingAsync(string itemId, object body, CancellationToken ct)
    {
        var result = await SendAsync(HttpMethod.Post, $"/api/admin/import/items/{SafePathSegment(itemId, nameof(itemId))}/existing-sidecar", body, ct).ConfigureAwait(false);
        var outcome = result?["outcome"]?.GetValue<string>();
        bool Has(string field) => result?[field] is JsonValue value && value.TryGetValue(out bool set) && set;
        return outcome switch
        {
            "added" when Has("machineTrackKept") => "added_beside",
            "differs" when Has("pending") => "pending",
            "added" or "unchanged" or "differs" or "kept" => outcome,
            _ => throw Unreadable(),
        };
    }

    private static string DubPath(string itemId) =>
        $"/api/admin/import/items/{SafePathSegment(itemId, nameof(itemId))}/audio-tracks";

    public virtual Task CheckDubAsync(string itemId, string language, CancellationToken ct) =>
        SendAsync(HttpMethod.Get, DubPath(itemId) + "?language=" + Uri.EscapeDataString(language), null, ct);

    public virtual async Task<(string TrackId, long Offset)> CreateDubAsync(
        string itemId, string language, string sha256, long bytes, string fileName, CancellationToken ct)
    {
        var result = await SendAsync(HttpMethod.Post, DubPath(itemId), new { language, sha256, bytes, fileName }, ct).ConfigureAwait(false);
        return (result?["trackId"]?.GetValue<string>() ?? throw Unreadable(), result?["offset"]?.GetValue<long>() ?? throw Unreadable());
    }

    public virtual async Task<long> PutDubChunkAsync(
        string itemId, string trackId, long offset, byte[] chunk, int count, CancellationToken ct)
    {
        var path = $"{DubPath(itemId)}/{SafePathSegment(trackId, nameof(trackId))}/upload?offset={offset.ToString(CultureInfo.InvariantCulture)}";
        using var body = new ByteArrayContent(chunk, 0, count);
        body.Headers.ContentLength = count;
        body.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        var result = await SendAsync(HttpMethod.Put, path, body, ct, UploadTimeout).ConfigureAwait(false);
        return result?["offset"]?.GetValue<long>() ?? throw Unreadable();
    }

    public virtual async Task<string> CompleteDubAsync(string itemId, string trackId, CancellationToken ct)
    {
        var result = await SendAsync(HttpMethod.Post, $"{DubPath(itemId)}/{SafePathSegment(trackId, nameof(trackId))}/complete", new { }, ct).ConfigureAwait(false);
        return result?["status"]?.GetValue<string>() ?? throw Unreadable();
    }

    public virtual Task MarkFailedAsync(string itemId, string error, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Post, $"/api/admin/import/items/{SafePathSegment(itemId, nameof(itemId))}/failed", new { error }, ct);

    /// <summary>The server's ladder and limits; with a channel, whether R2 transcodes its uploads (renditions are used only then).</summary>
    public virtual async Task<EncodingSettings> GetEncodingAsync(string? channelId, CancellationToken ct = default)
    {
        var q = string.IsNullOrEmpty(channelId) ? "" : "?channelId=" + Uri.EscapeDataString(channelId);
        var result = await SendAsync(HttpMethod.Get, "/api/admin/import/encoding" + q, null, ct).ConfigureAwait(false);
        return result?.Deserialize<EncodingSettings>(Json) ?? throw Unreadable();
    }

    /// <summary>Declares the rungs and files for the item's video; answers the staging.</summary>
    public virtual async Task<RenditionStaging> StageRenditionsAsync(string itemId, IReadOnlyList<string> rungs, IReadOnlyList<RenditionFile> files, string encoder, CancellationToken ct = default)
    {
        var result = await SendAsync(HttpMethod.Post, $"/api/admin/import/items/{SafePathSegment(itemId, nameof(itemId))}/renditions", new { rungs, files, encoder }, ct).ConfigureAwait(false);
        return result?.Deserialize<RenditionStaging>(Json) ?? throw Unreadable();
    }

    /// <summary>One file of the staging, exactly its declared size.</summary>
    public virtual Task PutRenditionFileAsync(string itemId, string stagingId, string path, Stream content, long length, CancellationToken ct = default) =>
        PutRenditionAsync(itemId, stagingId, path, null, content, length, ct);

    /// <summary>
    /// Part <paramref name="part"/> (from 1) of a file above one PUT (a single-file rendition's <c>stream.mp4</c>): each part the
    /// staging's partBytes long, the last one what is left.
    /// </summary>
    public virtual Task PutRenditionPartAsync(string itemId, string stagingId, string path, int part, Stream content, long length, CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(part, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(part, 99_999);
        return PutRenditionAsync(itemId, stagingId, path, part, content, length, ct);
    }

    private Task PutRenditionAsync(string itemId, string stagingId, string path, int? part, Stream content, long length, CancellationToken ct)
    {
        var slash = path.IndexOf('/');
        if (slash <= 0 || slash >= path.Length - 1 || path.IndexOf('/', slash + 1) >= 0)
            throw new ArgumentException("Rendition file path must be '<rung>/<file>'.", nameof(path));
        var rung = SafePathSegment(path[..slash], nameof(path));
        var file = SafePathSegment(path[(slash + 1)..], nameof(path));
        var url = $"/api/admin/import/items/{SafePathSegment(itemId, nameof(itemId))}/renditions/{SafePathSegment(stagingId, nameof(stagingId))}/files/{rung}/{file}"
            + (part is { } n ? "?part=" + n.ToString(CultureInfo.InvariantCulture) : "");
        var body = new StreamContent(content);
        body.Headers.ContentLength = length;
        body.Headers.ContentType = new MediaTypeHeaderValue(path.EndsWith(".m3u8", StringComparison.Ordinal) ? "application/vnd.apple.mpegurl" : "video/mp4");
        return SendAsync(HttpMethod.Put, url, body, ct, UploadTimeout);
    }

    /// <summary>
    /// Every file is there: the renditions wait for the original's transcode. Answers the files the server is still
    /// missing (at most 50 at a time), empty when it took the staging.
    /// </summary>
    public virtual async Task<IReadOnlyList<string>> CompleteRenditionsAsync(string itemId, string stagingId, CancellationToken ct = default)
    {
        try
        {
            await SendAsync(HttpMethod.Post, $"/api/admin/import/items/{SafePathSegment(itemId, nameof(itemId))}/renditions/{SafePathSegment(stagingId, nameof(stagingId))}/complete", new { }, ct).ConfigureAwait(false);
            return Array.Empty<string>();
        }
        catch (ImportApiException missing) when (missing.Code == "files_missing" && missing.Body?["missing"] is JsonArray list)
        {
            return list.Select(n => n?.GetValue<string>()).Where(p => !string.IsNullOrEmpty(p)).Select(p => p!).ToList();
        }
    }

    public virtual Task CancelRenditionsAsync(string itemId, string stagingId, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Delete, $"/api/admin/import/items/{SafePathSegment(itemId, nameof(itemId))}/renditions/{SafePathSegment(stagingId, nameof(stagingId))}", null, ct);

    /// <summary>Whether the server takes renditions for the item's video, and what its transcode did with them.</summary>
    public virtual async Task<DeliveryState> GetDeliveryAsync(string itemId, CancellationToken ct = default)
    {
        var result = await SendAsync(HttpMethod.Get, $"/api/admin/import/items/{SafePathSegment(itemId, nameof(itemId))}/delivery", null, ct).ConfigureAwait(false);
        return result?.Deserialize<DeliveryState>(Json) ?? throw Unreadable();
    }

    /// <summary>
    /// The Quran matcher's index (TA-13), built from the server's fresh Content Sync copy; kept in memory only and
    /// dropped at <see cref="QuranIndexReply.ExpiresAt"/> (QF terms). 503 quran_index_unavailable while there is no
    /// fresh copy.
    /// </summary>
    public virtual async Task<QuranIndexReply> GetQuranIndexAsync(CancellationToken ct = default)
    {
        var result = await SendAsync(HttpMethod.Get, "/api/admin/import/quran-index", null, ct).ConfigureAwait(false);
        return result?.Deserialize<QuranIndexReply>(Json) ?? throw Unreadable();
    }

    /// <summary>
    /// A transcript made on this computer, Quran spans as references only (TA-7): always a new version of the language's
    /// captions (AUN-940), which the server's claim job writes. The same <paramref name="requestId"/> again is the same
    /// version. A server without versions answers 409 draft_exists or claim_pending when the language already has a draft.
    /// </summary>
    public virtual async Task<TranscriptReply> PostTranscriptAsync(string itemId, TranscriptUpload transcript, string model, string requestId, CancellationToken ct = default)
    {
        var result = await SendAsync(HttpMethod.Post, $"/api/admin/import/items/{SafePathSegment(itemId, nameof(itemId))}/transcript", new
        {
            language = transcript.Language,
            segments = transcript.Segments,
            engine = new { provider = "whisper.cpp", model },
            requestId,
        }, ct).ConfigureAwait(false);
        return result?.Deserialize<TranscriptReply>(Json) ?? new TranscriptReply(null, null);
    }

    /// <summary>
    /// A caption job and a new version per language (TA-7, TA-20, AUN-940), from <paramref name="sourceVersionId"/> or, without
    /// one, from the captions viewers see; each language answers on its own. The same <paramref name="requestId"/> again is
    /// the same request.
    /// </summary>
    public virtual async Task<IReadOnlyList<TranslationResult>> RequestTranslationsAsync(string itemId, string sourceLanguage, IReadOnlyList<string> languages, string? requestId = null, string? sourceVersionId = null, CancellationToken ct = default)
    {
        var result = await SendAsync(HttpMethod.Post, $"/api/admin/import/items/{SafePathSegment(itemId, nameof(itemId))}/translations", new { sourceLanguage, languages, sourceVersionId, requestId }, ct).ConfigureAwait(false);
        return result?["results"]?.Deserialize<List<TranslationResult>>(Json) ?? throw Unreadable();
    }

    public virtual Task ReportErrorsAsync(IReadOnlyList<ErrorReport> events, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Post, "/api/admin/import/errors", new { events }, ct);

    /// <summary>Uploads a scrubbed diagnostic log bundle to R2 (opt-in or user-triggered) linked to an ERR-XXXX-XXXX ref.</summary>
    public virtual async Task<DiagnosticUploadResult> UploadDiagnosticAsync(DiagnosticUpload upload, CancellationToken ct = default)
    {
        var result = await SendAsync(HttpMethod.Post, "/api/admin/import/diagnostics", upload, ct).ConfigureAwait(false);
        return result?.Deserialize<DiagnosticUploadResult>(Json) ?? throw Unreadable();
    }

    private static string? TextOf(JsonNode? json, string key) =>
        (json as JsonObject)?[key] is JsonValue v && v.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text) ? text : null;

    // The current envelope carries top-level fields. Also accept a structured error object.
    internal static string? ErrorField(JsonNode? json, string key) =>
        TextOf((json as JsonObject)?["error"], key) ?? TextOf(json, key);

    /// <summary>The item of a 409 already_imported, or null when the answer has none the app can read.</summary>
    private static ImportItemRecord? ItemOf(JsonNode? json)
    {
        try
        {
            return (json as JsonObject)?["item"] is JsonObject item && item.Deserialize<ImportItemRecord>(Json) is { Id.Length: > 0 } read ? read : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static ImportApiException Unreadable() => new(200, "unreadable", "admin-api answered something the app cannot read");

    private async Task<JsonNode?> SendAsync(HttpMethod method, string path, object? body, CancellationToken ct, TimeSpan? timeout = null)
    {
        // The request's own limit, the answer's body included (the client has none: a part PUT takes minutes)
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeout ?? JsonTimeout);
        try
        {
            return await SendWithinAsync(method, path, body, limit.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested && limit.IsCancellationRequested)
        {
            // As a lost connection: retryable, and shown as admin-api out of reach
            throw new ImportApiException(0, "unreachable", "admin-api did not answer in time", inner: ex);
        }
    }

    internal static ImportApiException ToTokenException(AunException ex) => ex switch
    {
        AunException.RateLimited rl => new ImportApiException(
            429,
            "auth_rate_limited",
            "Auth server is busy",
            retryAfter: rl.retryAfterMs is > 0 ? TimeSpan.FromMilliseconds(rl.retryAfterMs.Value) : null,
            inner: rl),
        AunException.Http http when http.status is 408 or 425 or >= 500 => new ImportApiException(
            http.status,
            "auth_unreachable",
            "Auth server could not refresh the sign-in",
            inner: http),
        _ => new ImportApiException(0, "unreachable", "Auth server could not be reached", inner: ex),
    };

    internal static async Task<string?> FetchTokenOrThrowTransientAsync(Func<CancellationToken, Task<string?>> fetch, CancellationToken ct)
    {
        try
        {
            return await fetch(ct).ConfigureAwait(false);
        }
        catch (AunException ex) when (!ToolsSession.IsSignedOutAuthError(ex))
        {
            throw ToTokenException(ex);
        }
        catch (HttpRequestException ex)
        {
            throw new ImportApiException(0, "unreachable", "Auth server could not be reached", inner: ex);
        }
        catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new ImportApiException(0, "unreachable", "Auth server did not answer in time", inner: ex);
        }
    }

    internal static async Task<string> InvokeTokenAsync(Func<CancellationToken, Task<string?>> fetch, CancellationToken ct)
    {
        var token = await FetchTokenOrThrowTransientAsync(fetch, ct).ConfigureAwait(false);
        if (string.IsNullOrEmpty(token)) throw new ImportApiException(401, "signed_out", "Sign in again");
        return token;
    }

    private async Task<TokenGeneration> GetTokenAsync(CancellationToken ct)
    {
        await _tokenGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var token = await InvokeTokenAsync(_token, ct).ConfigureAwait(false);
            lock (_refreshStateLock)
            {
                if (_currentGeneration is null
                    || _currentGeneration.AuthEpoch != _authEpoch
                    || !string.Equals(_currentGeneration.Token, token, StringComparison.Ordinal)
                    || _currentGeneration.RefreshTask is { IsCompleted: true })
                {
                    _currentGeneration = new TokenGeneration(token, _authEpoch);
                }
                return _currentGeneration;
            }
        }
        catch (ImportApiException ex) when (ex.Status == 401)
        {
            lock (_refreshStateLock)
            {
                _authEpoch++;
                _currentGeneration = null;
            }
            throw;
        }
        finally
        {
            _tokenGate.Release();
        }
    }

    private async Task<string?> RefreshTokenAfterUnauthorizedAsync(TokenGeneration generation, CancellationToken ct)
    {
        Task<RefreshOutcome> task;
        TaskCompletionSource<RefreshOutcome>? owner = null;
        lock (_refreshStateLock)
        {
            if (generation.AuthEpoch != _authEpoch)
                return null;

            // Share this generation's in-flight or completed refresh outcome across all siblings first,
            // even if a newer generation later rotated to another token.
            if (generation.RefreshTask is { } existing)
            {
                task = existing;
            }
            else if (_currentGeneration is { } current
                     && current.AuthEpoch == _authEpoch
                     && !string.Equals(current.Token, generation.Token, StringComparison.Ordinal))
            {
                return current.Token;
            }
            else
            {
                owner = new TaskCompletionSource<RefreshOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
                task = owner.Task;
                generation.RefreshTask = task;
            }
        }

        if (owner is not null)
        {
            // Detached from any single caller's cancellation so sibling waiters still receive the shared outcome.
            _ = RunSingleFlightRefreshAsync(generation, owner);
        }

        var outcome = await task.WaitAsync(ct).ConfigureAwait(false);
        string? latestInEpoch = null;
        lock (_refreshStateLock)
        {
            if (generation.AuthEpoch != _authEpoch)
                return null;
            if (outcome.Error is null && outcome.FreshToken is not null
                && _currentGeneration is { } latest && latest.AuthEpoch == generation.AuthEpoch)
            {
                latestInEpoch = latest.Token;
            }
        }
        return latestInEpoch ?? UnwrapRefreshOutcome(outcome);
    }

    private async Task RunSingleFlightRefreshAsync(TokenGeneration generation, TaskCompletionSource<RefreshOutcome> owner)
    {
        RefreshOutcome outcome;
        try
        {
            await _tokenGate.WaitAsync().ConfigureAwait(false);
            try
            {
                bool signedOut;
                string? alreadyRotated = null;
                lock (_refreshStateLock)
                {
                    signedOut = generation.AuthEpoch != _authEpoch;
                    if (!signedOut
                        && _currentGeneration is { } current
                        && current.AuthEpoch == _authEpoch
                        && !string.Equals(current.Token, generation.Token, StringComparison.Ordinal))
                    {
                        alreadyRotated = current.Token;
                    }
                }

                if (signedOut)
                {
                    outcome = new RefreshOutcome(null, null);
                }
                else if (alreadyRotated is not null)
                {
                    outcome = new RefreshOutcome(alreadyRotated, null);
                }
                else
                {
                    var fresh = await FetchTokenOrThrowTransientAsync(_refreshToken ?? _token, CancellationToken.None).ConfigureAwait(false);
                    lock (_refreshStateLock)
                    {
                        if (generation.AuthEpoch != _authEpoch)
                        {
                            outcome = new RefreshOutcome(null, null);
                        }
                        else if (string.IsNullOrEmpty(fresh))
                        {
                            _authEpoch++;
                            _currentGeneration = null;
                            outcome = new RefreshOutcome(null, null);
                        }
                        else if (string.Equals(fresh, generation.Token, StringComparison.Ordinal))
                        {
                            outcome = new RefreshOutcome(null, null);
                        }
                        else
                        {
                            _currentGeneration = new TokenGeneration(fresh, _authEpoch);
                            outcome = new RefreshOutcome(fresh, null);
                        }
                    }
                }
            }
            finally
            {
                _tokenGate.Release();
            }
        }
        catch (Exception ex)
        {
            outcome = new RefreshOutcome(null, ex);
        }

        owner.TrySetResult(outcome);
    }

    private static string? UnwrapRefreshOutcome(RefreshOutcome outcome)
    {
        if (outcome.Error is not null)
            ExceptionDispatchInfo.Capture(outcome.Error).Throw();
        return outcome.FreshToken;
    }

    private async Task<JsonNode?> SendWithinAsync(HttpMethod method, string path, object? body, CancellationToken ct)
    {
        var generation = await GetTokenAsync(ct).ConfigureAwait(false);
        var token = generation.Token;
        var retriedAfter401 = false;
        while (true)
        {
            using var request = new HttpRequestMessage(method, ResolveSameOrigin(_base, path));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            if (AppLocale?.Invoke() is { Length: > 0 } locale && locale.All(c => c >= ' ' && c != '\u007F'))
                request.Headers.TryAddWithoutValidation("X-App-Locale", locale);
            if (body is HttpContent raw) request.Content = raw;
            else if (body is not null) request.Content = JsonContent.Create(body, body.GetType(), options: Json);
            HttpResponseMessage response;
            try
            {
                response = await _http.SendAsync(request, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                throw new ImportApiException(0, "unreachable", "admin-api could not be reached", inner: ex);
            }

            using (response)
            {
                if (response.StatusCode == HttpStatusCode.Unauthorized && !retriedAfter401 && body is not HttpContent)
                {
                    retriedAfter401 = true;
                    var fresh = await RefreshTokenAfterUnauthorizedAsync(generation, ct).ConfigureAwait(false);
                    if (!string.IsNullOrEmpty(fresh))
                    {
                        token = fresh;
                        continue;
                    }
                }

                JsonNode? json = null;
                var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                try
                {
                    if (!string.IsNullOrWhiteSpace(text)) json = JsonNode.Parse(text);
                }
                catch (JsonException)
                {
                    json = null;
                }

                if (response.IsSuccessStatusCode) return json?["result"];
                // Any body may come with an error (a proxy's page, plain text): only an object's own text is read
                var code = ImportApiException.IsMissingRouteAnswer(response.StatusCode, response.Content.Headers.ContentType?.MediaType, text)
                    ? ImportApiException.RouteMissing
                    : ErrorField(json, "code") ?? "http_" + (int)response.StatusCode;
                var message = TextOf(json, "error") ?? TextOf((json as JsonObject)?["error"], "message") ?? response.ReasonPhrase ?? "Request failed";
                if (response.StatusCode == HttpStatusCode.Conflict && code == "already_imported" && ItemOf(json) is { } item) throw new AlreadyImportedException(item);
                if (response.StatusCode == HttpStatusCode.Conflict && code == "video_deleted" && ItemOf(json) is { } deleted) throw new VideoDeletedException(deleted);
                var retryAfter = response.Headers.RetryAfter?.Delta;
                throw new ImportApiException((int)response.StatusCode, code, message, retryAfter, body: json);
            }
        }
    }
}

/// <summary>A file to open on admin-api, with the initiate's metadata (api-videos InitiateBodySchema).</summary>
public sealed record ItemUploadRequest(
    string Sha256,
    string FileName,
    long FileSize,
    string MimeType,
    UploadFingerprint Fingerprint,
    ImportMetadata Metadata)
{
    /// <summary>A file whose video was deleted from the channel is refused (<see cref="VideoDeletedException"/>); else it becomes a new video.</summary>
    public bool RefuseDeleted { get; init; }

    internal Dictionary<string, object?> ToBody()
    {
        var m = Metadata;
        var body = new Dictionary<string, object?>
        {
            ["sha256"] = Sha256,
            ["fileName"] = FileName,
            ["fileSize"] = FileSize,
            ["mimeType"] = MimeType,
            ["fingerprint"] = Fingerprint,
            ["title"] = m.Title,
        };
        if (!string.IsNullOrWhiteSpace(m.Description)) body["description"] = m.Description;
        var titles = Localized(m.TitleEn, m.TitleAr);
        if (titles is not null) body["titleLocalized"] = titles;
        var descriptions = Localized(m.DescriptionEn, m.DescriptionAr);
        if (descriptions is not null) body["descriptionLocalized"] = descriptions;
        // A tag that is too long is shortened: it never stops a file (UploadStep.OpenAsync says so in the item's log)
        if (TagRules.Fit(m.Tags).Tags is { Count: > 0 } tags) body["tags"] = string.Join(",", tags);
        if (!string.IsNullOrWhiteSpace(m.Category)) body["category"] = m.Category;
        if (m.Visibility is not null) body["visibility"] = m.Visibility;
        if (RefuseDeleted) body["ifDeleted"] = "refuse";
        return body;
    }

    private static Dictionary<string, string>? Localized(string? en, string? ar)
    {
        var map = new Dictionary<string, string>();
        if (!string.IsNullOrWhiteSpace(en)) map["en"] = en.Trim();
        if (!string.IsNullOrWhiteSpace(ar)) map["ar"] = ar.Trim();
        return map.Count == 0 ? null : map;
    }
}
