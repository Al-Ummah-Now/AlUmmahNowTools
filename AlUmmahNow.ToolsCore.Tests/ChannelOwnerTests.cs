using System.Net;
using System.Text.Json.Nodes;
using AlUmmahNow.ToolsCore.Import;
using Xunit;

namespace AlUmmahNow.ToolsCore.Tests;

/// <summary>A new channel for another user: what is asked of the server, and who may.</summary>
public class ChannelOwnerTests
{
    private const string Owner = "usr_0123456789abcdef0123456789abcdef";
    private static readonly Uri Admin = new("https://admin-api.example.test");

    private static ImportApiClient Client(FakeHandler handler) => new(Admin, _ => Task.FromResult<string?>("tok"), handler);

    private static async Task<JsonObject> CreatedWith(string? ownerId)
    {
        string? sent = null;
        var handler = new FakeHandler
        {
            Answer = req =>
            {
                sent = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                return FakeHandler.Json(HttpStatusCode.Created, "{\"success\":true,\"result\":{\"channel\":{\"id\":\"ch1\",\"name\":\"Seerah\"}}}");
            },
        };
        await Client(handler).CreateChannelAsync("Seerah", "السيرة", null, null, null, ownerId);
        return JsonNode.Parse(sent!)!.AsObject();
    }

    [Fact]
    public async Task A_chosen_owner_is_sent() => Assert.Equal(Owner, (await CreatedWith(Owner))["ownerId"]!.GetValue<string>());

    [Fact]
    public async Task Without_one_the_request_is_as_before() => Assert.False((await CreatedWith(null)).ContainsKey("ownerId"));

    [Fact]
    public async Task People_are_looked_up_as_the_videos_admin_does()
    {
        var handler = new FakeHandler
        {
            Answer = _ => FakeHandler.Json(HttpStatusCode.OK, "{\"success\":true,\"result\":{\"items\":[" +
                "{\"id\":\"" + Owner + "\",\"displayName\":\"Ahmad Salih\",\"userName\":null,\"email\":\"a@example.org\",\"avatarUrl\":\"https://cdn.example.org/a.png\",\"createdAt\":null,\"isBanned\":false,\"channelCount\":2,\"channelRole\":null,\"invite\":null}," +
                "{\"id\":\"usr_2\",\"displayName\":\"\",\"email\":\"b@example.org\",\"avatarUrl\":null,\"isBanned\":true,\"invite\":{\"id\":\"i\",\"status\":\"invited\"}}]}}"),
        };
        var found = await Client(handler).SearchUsersAsync("  @ahmad & s ");
        var asked = handler.Requests.Single();
        Assert.Equal(HttpMethod.Get, asked.Method);
        Assert.Equal("/api/content/users/search?q=ahmad%20%26%20s", asked.RequestUri!.PathAndQuery);
        Assert.Equal(("Ahmad Salih", "a@example.org", false, "https://cdn.example.org/a.png"), (found[0].Name, found[0].Contact, found[0].AwaitsSignIn, found[0].Picture!.ToString()));
        // Without a name the email is the name, and is not said twice
        Assert.Equal(("b@example.org", null, true, true), (found[1].Name, found[1].Contact, found[1].AwaitsSignIn, found[1].IsBanned));
    }

    [Theory]
    [InlineData("")]
    [InlineData(" @a ")]
    public async Task Too_short_a_text_asks_nothing(string typed)
    {
        var handler = new FakeHandler();
        Assert.Empty(await Client(handler).SearchUsersAsync(typed));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task A_longer_text_than_the_server_takes_is_cut()
    {
        var handler = new FakeHandler { Answer = _ => FakeHandler.Json(HttpStatusCode.OK, "{\"success\":true,\"result\":{\"items\":[]}}") };
        await Client(handler).SearchUsersAsync(new string('x', 300));
        Assert.Equal("?q=" + new string('x', 200), handler.Requests.Single().RequestUri!.Query);
    }

    [Theory]
    [InlineData("invited", true)]
    [InlineData("sending", true)]
    [InlineData("expired", true)]
    [InlineData("active", false)]
    [InlineData("revoked", false)]
    [InlineData(null, false)]
    public void Only_an_open_invite_means_not_signed_in_yet(string? status, bool awaits) =>
        Assert.Equal(awaits, new ChannelOwner(Owner, Invite: new OwnerInvite(status)).AwaitsSignIn);

    [Theory]
    [InlineData("http://cdn.example.org/a.png")]
    [InlineData("file:///etc/passwd")]
    [InlineData("/a.png")]
    [InlineData(null)]
    public void Only_a_picture_over_https_is_shown(string? address) => Assert.Null(new ChannelOwner(Owner, AvatarUrl: address).Picture);

    [Fact]
    public async Task Choosing_needs_all_three_permissions_as_the_server_tells_them()
    {
        string[] all = ["channels:manage", "users:manage", "channels:transfer"];
        Assert.True(ChannelOwner.CanChoose(await Me(all)));
        foreach (var missing in all) Assert.False(ChannelOwner.CanChoose(await Me(all.Where(p => p != missing).ToArray())), missing);
        Assert.False(ChannelOwner.CanChoose(await Me(null)));
        Assert.False(ChannelOwner.CanChoose(null));
    }

    private static async Task<StaffProfile> Me(string[]? content)
    {
        var said = content is null ? "" : ",\"contentPermissions\":[" + string.Join(",", content.Select(p => $"\"{p}\"")) + "]";
        var client = new AdminApiClient(Admin, new FakeHandler
        {
            Answer = _ => FakeHandler.Json(HttpStatusCode.OK, "{\"success\":true,\"result\":{\"userId\":\"usr_1\",\"email\":null,\"roles\":[],\"permissions\":[\"imports:manage\"]" + said + "}}"),
        });
        return (await client.CheckStaffAsync("tok")).Profile!;
    }
}
