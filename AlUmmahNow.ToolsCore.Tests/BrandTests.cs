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

    [Theory]
    [InlineData("default", "{}", true)]
    [InlineData("testbrand", "{}", false)]
    [InlineData("testbrand", "{\"tenant_id\":\"testbrand\"}", true)]
    [InlineData("default", "{\"tenant_id\":\"testbrand\"}", false)]
    [InlineData("default", "{\"properties\":{\"tenantId\":\"default\"}}", true)]
    [InlineData("default", "{\"tenant_id\":\"default\",\"properties\":{\"tenantId\":\"testbrand\"}}", false)]
    [InlineData("default", "{\"tenant_id\":7}", false)]
    public void A_token_is_of_the_brand_it_names(string brand, string claims, bool belongs) =>
        Assert.Equal(belongs, BrandToken.Belongs(brand, Jwt(claims)));

    [Fact]
    public void A_token_that_is_not_a_jwt_is_Al_Ummah_Nows() =>
        Assert.Equal((true, false, true), (BrandToken.Belongs("default", "opaque"), BrandToken.Belongs("testbrand", "opaque"), BrandToken.Belongs("default", "a.%%.c")));

    private static ToolsSession Session(ToolsEnvironment environment, FakeAuth auth, FakeHandler? handler = null) =>
        new(environment, auth, new AdminApiClient(environment.AdminApi, handler ?? new FakeHandler()), new FakeBrowser { Behaviour = FakeBrowser.Redirects() }, ("ok", "ok"));

    [Fact]
    public async Task Signing_in_with_another_brands_token_fails_and_keeps_nothing()
    {
        var auth = new FakeAuth { Token = Jwt("{\"tenant_id\":\"default\"}") };
        var handler = new FakeHandler();
        using var session = Session(Other, auth, handler);
        await session.SignInAsync();
        Assert.Equal((SessionState.SignedOut, (SignInFailure?)SignInFailure.Failed), (session.State, session.LastFailure));
        Assert.Equal(["usr_1"], auth.SignedOut);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Signing_in_with_the_brands_own_token_works()
    {
        using var session = Session(Other, new FakeAuth { Token = Jwt("{\"tenant_id\":\"testbrand\"}") });
        await session.SignInAsync();
        Assert.Equal(SessionState.Staff, session.State);
    }

    [Fact]
    public async Task A_token_that_turns_out_to_be_another_brands_is_never_handed_out()
    {
        var auth = new FakeAuth { Saved = new ToolsAccount("usr_1", null, null), Token = Jwt("{\"tenant_id\":\"testbrand\"}") };
        var handler = new FakeHandler();
        using var session = Session(ToolsEnvironment.Qa, auth, handler);
        Assert.Null(await session.AccessTokenAsync());
        Assert.Null(await session.RefreshAccessTokenAsync());
        await session.RestoreAsync();
        Assert.Equal(SessionState.SignedOut, session.State);
        Assert.Empty(handler.Requests);
    }

    private sealed class MemoryStore : ISecureStore
    {
        public readonly Dictionary<string, byte[]> Items = new();
        public byte[]? Get(string key) => Items.GetValueOrDefault(key);
        public void Set(string key, byte[] value) => Items[key] = value;
        public void Delete(string key) => Items.Remove(key);
        public string[] List(string prefix) => Items.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToArray();
    }

    /// <summary>As an app before there were brands saved it.</summary>
    private static MemoryStore Saved(string token)
    {
        var store = new MemoryStore();
        store.Set("aun/auth/active", "usr_1"u8.ToArray());
        store.Set("aun/auth/account/usr_1", Encoding.UTF8.GetBytes(
            $$$"""{"info":{"user_id":"usr_1","email":"staff@example.org","needs_reauth":false,"added_at_ms":1,"last_used_at_ms":1},"tokens":{"access_token":"{{{token}}}","refresh_token":"rt","id_token":null,"expires_at_ms":{{{DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeMilliseconds()}}},"scope":"openid"}}"""));
        return store;
    }

    [Fact]
    public async Task An_existing_sign_in_still_opens()
    {
        var token = Jwt("{\"sub\":\"usr_1\"}");
        using var auth = new CoreAuthBackend(ToolsEnvironment.Production, Saved(token));
        Assert.Equal("usr_1", auth.Active()?.UserId);
        Assert.Equal(token, await auth.AccessTokenAsync());
    }

    [Fact]
    public async Task A_saved_sign_in_of_another_brand_is_refused_before_anything_of_it_is_sent()
    {
        foreach (var (environment, token) in new[] { (Other, Jwt("{\"sub\":\"usr_1\"}")), (ToolsEnvironment.Production, Jwt("{\"tenant_id\":\"testbrand\"}")) })
        {
            var store = Saved(token);
            var before = store.Items["aun/auth/account/usr_1"];
            using var auth = new CoreAuthBackend(environment, store);
            Assert.Null(auth.Active());
            Assert.Null(await auth.AccessTokenAsync());
            // A refresh would have marked it expired and sent the refresh token
            Assert.Null(await auth.RefreshAccessTokenAsync());
            Assert.Same(before, store.Items["aun/auth/account/usr_1"]);
        }
    }
}
