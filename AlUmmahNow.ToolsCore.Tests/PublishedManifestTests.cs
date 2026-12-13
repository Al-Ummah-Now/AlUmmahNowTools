using System.Text.Json;
using AlUmmahNow.ToolsCore.Updates;
using Xunit;

namespace AlUmmahNow.ToolsCore.Tests;

public sealed class PublishedManifestTests
{
    private const string InstalledVersion = "2026.12.11.2";

    [Theory]
    [InlineData("2026.11.30", "v2026.12.11.2")]
    [InlineData(InstalledVersion, "v2026.12.12")]
    [InlineData(InstalledVersion, "v2026.12.12.2")]
    public void Published_manifests_with_osSigned_are_refused(string installed, string tag)
    {
        var manifest = PublishedManifest(tag);
        using var checker = new CoreUpdateChecker(installed, null);
        var refusal = Assert.Throws<UpdateVerificationException>(() =>
            checker.VerifyManifest(File.ReadAllBytes(manifest), File.ReadAllText(manifest + ".sig"), tag));
        Assert.Equal("bad_manifest", refusal.Reason);
    }

    [Fact]
    public void Earlier_published_manifest_lists_windows_installers()
    {
        const string tag = "v2026.11.30.7";
        using var checker = new CoreUpdateChecker("2026.11.30", null);
        VerifyWindowsRelease(checker, PublishedManifest(tag), tag);
    }

    [Fact]
    public void Release_candidate_verifies_and_lists_windows_installers()
    {
        // The release job supplies the exact signed bytes it is about to publish.
        var manifest = Environment.GetEnvironmentVariable("TOOLS_RELEASE_MANIFEST");
        const string fixtureTag = "v2026.12.12.4";
        var tag = manifest is null ? fixtureTag : Environment.GetEnvironmentVariable("TAG")
            ?? throw new InvalidOperationException("TAG is required with TOOLS_RELEASE_MANIFEST");
        using var checker = new CoreUpdateChecker(InstalledVersion, null);
        if (Environment.GetEnvironmentVariable("TOOLS_RELEASE_KEY_LIST") is string keyList)
        {
            // Installed clients receive rotated release keys through a root-signed list in app-config.
            var keys = new { list = File.ReadAllText(keyList), sig = File.ReadAllText(keyList + ".sig") };
            checker.ApplyAnswer(JsonSerializer.Serialize(new { keys }), null);
        }
        VerifyWindowsRelease(checker, manifest ?? PublishedManifest(fixtureTag), tag);
    }

    private static string PublishedManifest(string tag) =>
        Path.Combine(AppContext.BaseDirectory, "fixtures", "published-manifests", tag, "app-release.json");

    private static void VerifyWindowsRelease(CoreUpdateChecker checker, string manifest, string tag)
    {
        var release = checker.VerifyManifest(File.ReadAllBytes(manifest), File.ReadAllText(manifest + ".sig"), tag);
        Assert.Equal(tag[1..], release.Version);
        foreach (var kind in new[] { "msi", "zip", "velopack-full" })
            Assert.Contains(release.Artifacts, a => a.App == "tools" && a.Platform == "windows" && a.Arch == "x64" && a.Kind == kind);
    }
}
