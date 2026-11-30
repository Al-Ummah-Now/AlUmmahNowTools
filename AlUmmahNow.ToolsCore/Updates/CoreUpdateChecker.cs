using System.Text.Json;
using AlUmmahNow.Core;

namespace AlUmmahNow.ToolsCore.Updates;

/// <summary>
/// The trust anchors this build carries (wiki AUN-APP-UPDATES §3.5): the repo's offline root public key and the
/// root-signed key list current at build time, both compiled in. With no root key a build trusts no release and only
/// shows the notice with its fixed link (§5.5).
/// </summary>
public static class ToolsUpdateKeys
{
    /// <summary>Base64 raw ed25519 root public keys (not secret). The private key is offline with the owner.</summary>
#if UPDATE_TEST
    public static readonly string[] RootKeys = { Environment.GetEnvironmentVariable("TOOLS_UPDATE_TEST_ROOT") ?? throw new InvalidOperationException("TOOLS_UPDATE_TEST_ROOT") };
#else
    public static readonly string[] RootKeys = { "WDF0ms+fkqEYaNE9+4ouJJUzdja9NV+sZkoitP8P2kg=" };
#endif

    /// <summary>The key list and its root signature as of this build.</summary>
    public static string BundledKeyList => Read("update-keys.json");
    public static string BundledKeyListSig => Read("update-keys.json.sig");

    private static string Read(string name)
    {
        using var stream = typeof(ToolsUpdateKeys).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"{name} is not in the build");
        using var reader = new StreamReader(stream, new System.Text.UTF8Encoding(false));
        return reader.ReadToEnd();
    }
}

/// <summary><see cref="IUpdateCore"/> over aun-core's <c>UpdateChecker</c> (the rules live in aun-core's aun-updates).</summary>
public sealed class CoreUpdateChecker : IUpdateCore, IDisposable
{
    private readonly UpdateChecker _checker;
    private readonly string? _installedVersion;

    public CoreUpdateChecker(string installedVersion, string? stateJson)
    {
        _installedVersion = installedVersion;
        try
        {
            _checker = new UpdateChecker(UpdateService.Repo, ToolsUpdateKeys.RootKeys, installedVersion, false, stateJson, ToolsUpdateKeys.BundledKeyList, ToolsUpdateKeys.BundledKeyListSig);
        }
        catch (AunException)
        {
            // A bundled list that doesn't verify (a test refuses such a build) must not stop the app: nothing is trusted then
            _checker = new UpdateChecker(UpdateService.Repo, ToolsUpdateKeys.RootKeys, installedVersion, false, stateJson, null, null);
        }
    }

    internal CoreUpdateChecker(UpdateChecker checker) => _checker = checker;

    public static CoreUpdateChecker Load(string installedVersion, string statePath) =>
        new(installedVersion, File.Exists(statePath) ? SafeRead(statePath) : null);

    private static string? SafeRead(string path)
    {
        try
        {
            return File.ReadAllText(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public CorePrompt ApplyAnswer(string updateJson, bool? deviceHasUpdate)
    {
        VerifyAnswerKeyList(updateJson);
        try
        {
            var p = _checker.ApplyAnswer(updateJson, deviceHasUpdate);
            return new CorePrompt(p.Kind.ToString(), p.Version, p.NotesEn, p.NotesAr, p.MessageEn, p.MessageAr, p.Action, p.Url, p.ManifestUrl, p.Tag, p.CheckHours);
        }
        catch (AunException ex)
        {
            throw new InvalidOperationException("unreadable app-config answer", ex);
        }
    }

    private void VerifyAnswerKeyList(string updateJson)
    {
        if (_installedVersion is null || ToolsUpdateKeys.RootKeys.Length == 0) return;
        using var answer = JsonDocument.Parse(updateJson);
        var update = answer.RootElement.TryGetProperty("update", out var wrapped) ? wrapped : answer.RootElement;
        if (!update.TryGetProperty("keys", out var keys) || keys.ValueKind == JsonValueKind.Null) return;
        if (keys.ValueKind != JsonValueKind.Object ||
            !keys.TryGetProperty("list", out var list) || list.ValueKind != JsonValueKind.String ||
            !keys.TryGetProperty("sig", out var sig) || sig.ValueKind != JsonValueKind.String)
            throw new UpdateVerificationException("bad_key_list");
        try
        {
            // Core's ApplyAnswer keeps using the previous keys if the server sends a bad list. Validate
            // the supplied list with Core first so Settings can show the verification error.
            using var validator = new UpdateChecker(UpdateService.Repo, ToolsUpdateKeys.RootKeys, _installedVersion, false,
                null, list.GetString(), sig.GetString());
        }
        catch (AunException.InvalidInput)
        {
            throw new UpdateVerificationException("bad_key_list");
        }
    }

    public CoreRelease VerifyManifest(byte[] manifest, string signature, string tag)
    {
        var check = _checker.VerifyManifest(manifest, signature, tag);
        if (check.Refused is not null || check.Release is null) throw new UpdateVerificationException(check.Refused ?? "bad_manifest");
        var r = check.Release;
        return new CoreRelease(r.Version, r.Tag, r.NotesEn, r.NotesAr,
            r.Artifacts.Select(a => new CoreArtifact(a.App, a.Platform, a.Arch, a.Kind, a.Url, a.Sha256, a.Size)).ToList());
    }

    public bool AllowedDownloadUrl(string url) => _checker.AllowedDownloadUrl(url);
    public void Dismiss(string version) => _checker.Dismiss(version);

    public bool? AutoInstall
    {
        get => _checker.AutoInstall();
        set => _checker.SetAutoInstall(value);
    }

    public void MarkChecked(long atMs) => _checker.MarkChecked(atMs);
    public long? LastCheckMs => _checker.LastCheckMs();
    public string OfflinePromptKind() => _checker.OfflinePromptKind().ToString();
    public string StateJson() => _checker.StateJson();
    public void Dispose() => _checker.Dispose();
}
