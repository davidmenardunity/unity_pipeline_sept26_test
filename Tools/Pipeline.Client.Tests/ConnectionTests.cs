using System.Text.Json.Nodes;

namespace Pipeline.Client.Tests;

/// <summary>VCS connections: what a git URL or a Unity Version Control repository becomes in Integration Manager's request.</summary>
public class ConnectionTests
{
    static string? lastBody;

    static (PipelineClient Client, FakeHandler Net) Make()
    {
        var net = new FakeHandler();
        // The client disposes the request once sent: keep its body as it goes out.
        net.On("/connections", r => { lastBody = r.Content!.ReadAsStringAsync().Result; return FakeHandler.Json(201, """{"connectionId":"c1"}"""); });
        return (new PipelineClient(TestConfig.Config(TestConfig.Jwt("""{"iss":"services","exp":4102444800}""")), net), net);
    }

    static Task<JsonObject> Sent(FakeHandler net) => Task.FromResult(JsonNode.Parse(lastBody!)!.AsObject());

    [Theory]
    [InlineData("game@studio@cloud", "studio@cloud", true, null)]
    [InlineData("studio@cloud", "studio@cloud", true, null)]
    [InlineData("game@uvcs.example.com:8087", "uvcs.example.com:8087", false, "uvcs.example.com:8087")]
    [InlineData("game@ssl:uvcs.example.com:8088", "ssl:uvcs.example.com:8088", false, "uvcs.example.com:8088")]
    [InlineData("localhost:8087", "localhost:8087", false, "localhost:8087")]
    public void ParsesUvcsRepositoriesToTheirOrganizationOrServer(string repo, string target, bool cloud, string? host)
    {
        var t = PipelineClient.ParseUvcs(repo);
        Assert.NotNull(t);
        Assert.Equal(target, t!.Target);
        Assert.Equal(cloud, t.Cloud);
        Assert.Equal(host, t.ProviderHost);
    }

    [Theory]
    [InlineData("https://github.com/owner/repo")]
    [InlineData("https://gitlab.com/group/repo.git")]
    [InlineData("git@github.com:owner/repo.git")]   // SSH git, not UVCS (no port)
    [InlineData("a@b@c@cloud")]
    [InlineData("")]
    public void GitUrlsAndNonsenseAreNotUvcs(string repo) => Assert.Null(PipelineClient.ParseUvcs(repo));

    [Fact]
    public async Task UvcsCloud_ConnectsTheOrganization_WithTheEnvironment()
    {
        var (client, net) = Make();
        await client.CreateVcsConnectionAsync("game@studio@cloud", "tok");
        var body = await Sent(net);
        Assert.Equal("Uvcs", body["providerType"]!.GetValue<string>());
        Assert.Equal("studio@cloud", body["target"]!.GetValue<string>());
        Assert.Equal("SSOWorkingMode", body["authType"]!.GetValue<string>());
        Assert.NotNull(body["uvcsEnvironment"]);
        Assert.Null(body["providerHost"]);
    }

    [Fact]
    public async Task UvcsServer_NeedsAUser_AndNamesItsHost()
    {
        var (client, net) = Make();
        await Assert.ThrowsAsync<ArgumentException>(() => client.CreateVcsConnectionAsync("game@uvcs.example.com:8087", "pw"));
        await client.CreateVcsConnectionAsync("game@uvcs.example.com:8087", "pw", "ana", "LDAPWorkingMode");
        var body = await Sent(net);
        Assert.Equal("uvcs.example.com:8087", body["target"]!.GetValue<string>());
        Assert.Equal("uvcs.example.com:8087", body["providerHost"]!.GetValue<string>());
        Assert.Equal("LDAPWorkingMode", body["authType"]!.GetValue<string>());
        Assert.Equal("ana", body["user"]!.GetValue<string>());
        Assert.Null(body["uvcsEnvironment"]);
    }

    [Fact]
    public async Task GitHub_StillConnectsTheOwnerOnTheApiHost()
    {
        var (client, net) = Make();
        await client.CreateVcsConnectionAsync("https://github.com/owner/repo.git", "tok");
        var body = await Sent(net);
        Assert.Equal("GitHub", body["providerType"]!.GetValue<string>());
        Assert.Equal("api.github.com", body["providerHost"]!.GetValue<string>());
        Assert.Equal("owner", body["target"]!.GetValue<string>());
    }
}
