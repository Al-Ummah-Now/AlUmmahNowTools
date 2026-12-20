using System.Buffers.Text;
using System.Text;
using AlUmmahNow.ToolsCore.Import;
using AlUmmahNow.ToolsCore.Tenancy;
using Xunit;

namespace AlUmmahNow.ToolsCore.Tests;

/// <summary>One app, several brands: nothing of one reaches another, and Al Ummah Now's stays where every install has it.</summary>
public class BrandTests
{
    private const string Client = "11111111-2222-4333-8444-555555555555";

    private static string Entry(string id, string domain) => $$"""
        {"id":"{{id}}","name":{"en":"Test Brand","ar":"علامة اختبار"},"environments":{
          "production":{"hosts":{"auth":"auth.{{domain}}","adminApi":"admin-api.{{domain}}","api":"api.{{domain}}"} },
          "stage":{"hosts":{} } } }
        """;

    private static string File(params string[] entries) => "{\"version\":1,\"brands\":[" + string.Join(",", entries) + "]}";

    private static IReadOnlyList<ToolsBrand> Parse(params string[] entries) =>
        ToolsBrands.Parse(File(entries), _ => $$"""{"clients":{"production":"{{Client}}","qa":"{{Client}}"} }""");

    internal static string Jwt(string claims) => "e30." + Base64Url.EncodeToString(Encoding.UTF8.GetBytes(claims)) + ".sig";

    private static readonly ToolsEnvironment Other = Parse(Entry("default", "main.test"), Entry("testbrand", "testbrand.test"))[1].Environments[0];

    [Fact]
    public void An_existing_install_keeps_its_places()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        Assert.Equal(["tools-production", "tools-stage", "tools-qa"], ToolsEnvironment.All.Select(e => e.StoreName));
        Assert.Equal(Path.Combine(local, "AlUmmahNowTools", "queue-production.json"), ImportQueue.DefaultPath(ToolsEnvironment.Production));
        Assert.Equal(Path.Combine(local, "AlUmmahNowTools", "queue-qa.json"), ImportQueue.DefaultPath(ToolsEnvironment.Qa));
        Assert.Equal(new WorkFolders(Path.Combine(local, "AlUmmahNowTools", "renditions"), Path.Combine(local, "AlUmmahNowTools", "transcripts")), WorkFolders.Default);
        Assert.Equal(WorkFolders.Default, WorkFolders.For(ToolsEnvironment.Production.BrandId));
        Assert.Equal("https://videos.api.alummahnow.net/", ToolsEnvironment.Production.VideosApi.AbsoluteUri);
        Assert.Equal("https://admin.api.qa.alummahnow.net/", ToolsEnvironment.Qa.AdminApi.AbsoluteUri);
        Assert.Equal("cf0d26c6-4cd1-4bbf-8247-c63a5d417b15", ToolsEnvironment.Production.ClientId);
    }

    [Fact]
    public void Only_Al_Ummah_Now_is_offered_until_the_chooser_is_approved()
    {
        Assert.Same(ToolsBrands.Default, Assert.Single(ToolsBrands.Offered));
        Assert.Equal(("Al Ummah Now", "الأمة الآن"), (ToolsBrands.Default.Name("en"), ToolsBrands.Default.Name("ar")));
    }

    [Fact]
    public void Preferences_of_an_existing_install_are_read_whole_and_never_mention_a_brand()
    {
        var path = Path.Combine(Temp.Folder(), "preferences.json");
        System.IO.File.WriteAllText(path, """
            {"Language":"ar","Theme":"Light","Environment":"Qa","SpeechModel":"small","EncodeHere":false,"HardwareEncoding":true,"SendDiagnosticLogs":true,"NavigationCollapsed":true}
            """);
        var p = ToolsPreferences.Load(path);
        p.Save(path);
        var again = ToolsPreferences.Load(path);
        foreach (var read in new[] { p, again })
            Assert.Equal(("ar", ToolsTheme.Light, ToolsEnvironmentKind.Qa, "small", false, true, true, true, null),
                (read.Language, read.Theme!.Value, read.Environment, read.SpeechModel, read.EncodeHere, read.HardwareEncoding, read.SendDiagnosticLogs, read.NavigationCollapsed, read.Brand));
        Assert.DoesNotContain("Brand", System.IO.File.ReadAllText(path));
    }

    [Fact]
    public void Another_brand_shares_no_place_with_Al_Ummah_Now()
    {
        Assert.Equal("tools-testbrand-production", Other.StoreName);
        var queue = ImportQueue.DefaultPath(Other);
        Assert.EndsWith(Path.Combine("AlUmmahNowTools", "aun-tenants", "testbrand", "queue-production.json"), queue);
        var work = WorkFolders.For("testbrand");
        Assert.EndsWith(Path.Combine("AlUmmahNowTools", "aun-tenants", "testbrand", "renditions"), work.Renditions);
        Assert.EndsWith(Path.Combine("AlUmmahNowTools", "aun-tenants", "testbrand", "transcripts"), work.Transcripts);
        Assert.Throws<ArgumentException>(() => WorkFolders.For("../default"));
    }

    [Fact]
    public async Task One_brands_queue_and_its_clean_up_leave_anothers_alone()
    {
        var root = Temp.Folder();
        string Place(string brand, string name) => ToolsBrand.PathFor(brand, Path.Combine(root, name));
        WorkFolders Work(string brand) => new(Place(brand, "renditions"), Place(brand, "transcripts"));
        ImportQueue Queue(string brand) => new(Place(brand, "queue-production.json"), [], work: Work(brand));
        QueueItem Item(string name) => QueueItem.For(
            new ScannedVideo(Path.Combine(root, name), 10, 0, "video/mp4", [], null, null, null, new ImportMetadata { FallbackTitle = name }, []), "b1", "ch1", DateTimeOffset.UtcNow);

        var (ours, theirs) = (Item("ours.mp4"), Item("theirs.mp4"));
        using (var a = Queue("default")) { a.Add([ours]); await a.StopAsync(); }
        using (var b = Queue("testbrand")) { b.Add([theirs]); await b.StopAsync(); }
        // Both half encoded when the app ended
        var left = Temp.Write(Path.Combine(Work("default").Renditions, ours.Id), "index.m3u8", "x");
        var swept = Temp.Write(Path.Combine(Work("testbrand").Renditions, theirs.Id), "index.m3u8", "x");

        using (var b = Queue("testbrand"))
        {
            Assert.Equal(theirs.Id, Assert.Single(b.Items).Id);
            b.Start();
            await Temp.WaitUntil(() => !System.IO.File.Exists(swept));
            b.RemoveAll([theirs.Id]);
            await b.StopAsync();
        }
        Assert.True(System.IO.File.Exists(left));
        using var after = Queue("default");
        Assert.Equal(ours.Id, Assert.Single(after.Items).Id);
    }

    [Fact]
    public void A_brand_without_a_server_or_a_client_is_not_offered_there_and_never_gets_anothers()
    {
        var brands = ToolsBrands.Parse(
            File(Entry("testbrand", "testbrand.test"), Entry("default", "main.test"), Entry("noclient", "noclient.test")),
            id => id == "noclient" ? null : $$"""{"clients":{"production":"{{Client}}","stage":"{{Client}}"} }""");
        Assert.Equal(["default", "testbrand"], brands.Select(b => b.Id));
        var brand = brands[1];
        Assert.Equal(ToolsEnvironmentKind.Production, Assert.Single(brand.Environments).Kind);
        Assert.Null(brand.Find(ToolsEnvironmentKind.Stage));
        Assert.Equal("https://auth.testbrand.test/", brand.Open(ToolsEnvironmentKind.Qa).Issuer.AbsoluteUri);
    }

    [Fact]
    public void A_wrong_brands_file_is_refused()
    {
        Assert.Throws<InvalidDataException>(() => ToolsBrands.Parse("{\"version\":2,\"brands\":[]}", _ => null));
        Assert.Throws<InvalidDataException>(() => Parse(Entry("testbrand", "testbrand.test")));
        Assert.Throws<InvalidDataException>(() => Parse(Entry("default", "main.test"), Entry("default", "other.test")));
        Assert.Throws<InvalidDataException>(() => Parse(Entry("default", "main.test"), Entry("../x", "other.test")));
        Assert.Throws<InvalidDataException>(() => Parse(Entry("default", "main.test/path")));
        // Two brands on one sign-in server
        Assert.Throws<InvalidDataException>(() => Parse(Entry("default", "main.test"), Entry("testbrand", "main.test")));
    }

    /// <summary>Al Ummah Now's token from before there were brands: it names none.</summary>
    private const string OldToken = "eyJhbGciOiJFUzI1NiJ9.eyJzdWIiOiJ1c3JfMSIsInByb3BlcnRpZXMiOnsiaWQiOiJ1c3JfMSIsImVtYWlsIjoic3RhZmZAZXhhbXBsZS5vcmciLCJyb2xlcyI6WyJhZG1pbiJdfSwiZXhwIjo0MTAyNDQ0ODAwfQ.c2ln";

    /// <summary>Byte for byte what Core 0.4.0-rc.7, the core of every install so far, saved for a sign-in to a local test server.</summary>
    private static MemorySecureStore Saved(string token = OldToken, string keys = "")
    {
        var store = new MemorySecureStore();
        store.Set(keys + "aun/auth/active", "usr_1"u8.ToArray());
        store.Set(keys + "aun/auth/account/usr_1", Encoding.UTF8.GetBytes(
            $$$"""{"info":{"user_id":"usr_1","email":"staff@example.org","display_name":null,"avatar_url":null,"active_channel_id":null,"needs_reauth":false,"added_at_ms":1797796679368,"last_used_at_ms":1797796679368},"tokens":{"access_token":"{{{token}}}","refresh_token":"rt-1","id_token":null,"expires_at_ms":3797796679347,"scope":null}}"""));
        return store;
    }

    private static Dictionary<string, string> Contents(MemorySecureStore store) => store.List("").ToDictionary(k => k, k => Encoding.UTF8.GetString(store.Get(k)!));

    [Fact]
    public async Task An_existing_sign_in_still_opens_and_stays_as_it_was_saved()
    {
        var store = Saved();
        var before = Contents(store);
        using var session = new ToolsSession(ToolsEnvironment.Production, new CoreAuthBackend(ToolsEnvironment.Production, store),
            new AdminApiClient(ToolsEnvironment.Production.AdminApi, new FakeHandler()), new FakeBrowser(), ("ok", "ok"));
        await session.RestoreAsync();
        Assert.Equal((SessionState.Staff, "staff@example.org"), (session.State, session.Account?.Email));
        Assert.Equal(OldToken, await session.AccessTokenAsync());
        Assert.Equal(before, Contents(store));
    }

    [Fact]
    public async Task A_saved_sign_in_of_another_brand_is_refused_before_anything_of_it_is_sent()
    {
        // In Al Ummah Now's place; in the other brand's place without a brand in its token; and Al Ummah Now's keys opened by the other brand
        var foreign = Saved(Jwt("{\"tenant_id\":\"testbrand\"}"));
        var copied = Saved(OldToken, "aun-tenants/testbrand/");
        foreach (var (environment, store) in new[] { (ToolsEnvironment.Production, foreign), (Other, copied), (Other, Saved(Jwt("{\"tenant_id\":\"testbrand\"}"))) })
        {
            var before = Contents(store);
            using var auth = new CoreAuthBackend(environment, store);
            Assert.Null(auth.Active());
            Assert.Null(await auth.AccessTokenAsync());
            // The refresh token would have gone to the wrong brand's server
            Assert.Null(await auth.RefreshAccessTokenAsync());
            Assert.Equal(before, Contents(store));
        }
    }

    /// <summary>A listener on a free port: another test may take the port between finding it and listening on it, so it tries again.</summary>
    private static (System.Net.HttpListener, Uri) LocalServer()
    {
        for (var attempt = 0; ; attempt++)
        {
            var port = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            port.Start();
            var issuer = new Uri($"http://127.0.0.1:{((System.Net.IPEndPoint)port.LocalEndpoint).Port}/");
            port.Stop();
            var server = new System.Net.HttpListener();
            server.Prefixes.Add(issuer.AbsoluteUri);
            try
            {
                server.Start();
                return (server, issuer);
            }
            catch (System.Net.HttpListenerException) when (attempt < 10)
            {
                server.Close();
            }
        }
    }

    /// <summary>A whole sign-in against a local sign-in server that answers with a token of <paramref name="tenant"/>.</summary>
    [Theory]
    [InlineData("default", true)]
    [InlineData("testbrand", true)]
    [InlineData("default", false)]
    [InlineData("testbrand", false)]
    public async Task A_sign_in_is_kept_under_its_brands_keys_and_another_brands_token_is_refused(string brand, bool own)
    {
        var (server, issuer) = LocalServer();
        var token = Jwt($$"""{"sub":"usr_1","tenant_id":"{{(own ? brand : "another")}}"} """);
        var serving = Task.Run(async () =>
        {
            while (true)
            {
                var context = await server.GetContextAsync();
                var found = context.Request.Url!.AbsolutePath is "/token" or "/token/revoke";
                context.Response.StatusCode = found ? 200 : 404;
                context.Response.ContentType = "application/json";
                await context.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(found ? $$"""{"access_token":"{{token}}","refresh_token":"rt","expires_in":3600} """ : "{}"));
                context.Response.Close();
            }
        });
        var environment = Other with { BrandId = brand, Issuer = issuer };
        var store = new MemorySecureStore();
        using var session = new ToolsSession(environment, new CoreAuthBackend(environment, store), new AdminApiClient(environment.AdminApi, new FakeHandler()),
            new FakeBrowser { Behaviour = uri => FakeBrowser.Redirects("code=c1&state=" + System.Web.HttpUtility.ParseQueryString(uri.Query)["state"])(uri) }, ("ok", "ok"));
        await session.SignInAsync();
        // Close, not Stop: see TokenRefreshTests
        server.Close();
        await Assert.ThrowsAnyAsync<Exception>(() => serving);

        if (own)
        {
            Assert.Equal((SessionState.Staff, "usr_1"), (session.State, session.Account?.UserId));
            var under = brand == "default" ? "aun/auth/" : $"aun-tenants/{brand}/aun/auth/";
            Assert.NotEmpty(store.List(""));
            Assert.All(store.List(""), key => Assert.StartsWith(under, key));
        }
        else
        {
            Assert.Equal((SessionState.SignedOut, (SignInFailure?)SignInFailure.Failed), (session.State, session.LastFailure));
            Assert.Empty(store.List(""));
        }
    }
}
