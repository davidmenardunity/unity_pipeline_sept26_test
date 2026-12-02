namespace Pipeline.Client.Tests;

/// <summary>Behaviour of PipelineClient against the Asset Pipeline API 1.0, on a fake network.</summary>
public class ClientTests
{
    static (PipelineClient Client, FakeHandler Net) Make(string token)
    {
        var net = new FakeHandler();
        return (new PipelineClient(TestConfig.Config(token), net), net);
    }

    static string Url(HttpRequestMessage r) => r.RequestUri!.ToString();

    [Fact]
    public async Task ServiceAccount_ListsProjectsWithItsKey_AndOtherCallsWithTheExchangedToken()
    {
        // The legacy project list refuses the exchanged project token; it takes the key itself as Basic auth.
        var (client, net) = Make(TestConfig.ServiceAccountKey);
        var exchanged = TestConfig.Jwt("""{"iss":"services","exp":4102444800}""");
        net.On("/auth/v1/token-exchange", _ => FakeHandler.Json(200, $$"""{"accessToken":"{{exchanged}}"}"""))
           .On("/projects?limit=", _ => FakeHandler.Json(200, """{"results":[],"total":0,"limit":100,"offset":0}"""))
           .On("/thumbnail", _ => FakeHandler.Bytes([1]));

        await client.ListProjectsAsync();
        await client.GetPreviewAsync(TestConfig.Workbench, "env", "1", "g");

        var list = net.Sent.Single(r => Url(r).Contains("/projects?limit="));
        Assert.Equal("Basic", list.Headers.Authorization!.Scheme);
        Assert.Equal(TestConfig.ServiceAccountKey[6..], list.Headers.Authorization.Parameter);
        var thumb = net.Sent.Single(r => Url(r).Contains("/thumbnail"));
        Assert.Equal("Bearer", thumb.Headers.Authorization!.Scheme);
        Assert.Equal(exchanged, thumb.Headers.Authorization.Parameter);
    }

    [Fact]
    public async Task ServiceAccount_WithoutAnOrgRole_GetsA403FromTheProjectList()
    {
        var (client, net) = Make(TestConfig.ServiceAccountKey);
        net.On("/projects?limit=", _ => FakeHandler.Problem(403, "forbidden", "no org role"));
        var e = await Assert.ThrowsAsync<PipelineApiException>(() => client.ListProjectsAsync());
        Assert.Equal(403, e.Status);
    }

    [Fact]
    public async Task ServiceAccount_RefusedKey_SaysWhatToCheck()
    {
        var (client, net) = Make(TestConfig.ServiceAccountKey);
        net.On("/auth/v1/token-exchange", _ => FakeHandler.Problem(401, "unauthorized", "bad key"));
        var e = await Assert.ThrowsAsync<PipelineApiException>(() => client.AccessTokenAsync());
        Assert.Contains("service account key was refused", e.Detail);
        Assert.Contains(TestConfig.Project, e.Detail);
    }

    [Theory]
    [InlineData(404)]   // "Artifact 'png' not found": the preview importer made no image
    [InlineData(409)]
    [InlineData(422)]
    [InlineData(500)]
    public async Task LargePreview_FallsBackToTheSmallThumbnail(int status)
    {
        var (client, net) = Make(TestConfig.Bearer);
        net.On("size=large", _ => FakeHandler.Problem(status, "x", "no large image"))
           .On("size=small", _ => FakeHandler.Bytes([7, 7]));
        var bytes = await client.GetPreviewAsync(TestConfig.Workbench, "env", "1", "g");
        Assert.Equal(new byte[] { 7, 7 }, bytes);
    }

    [Fact]
    public async Task Preview_NoPreview_IsNull()
    {
        var (client, net) = Make(TestConfig.Bearer);
        net.On("/thumbnail", _ => FakeHandler.Problem(409, "conflict", "d", """{"code":"no_preview"}"""));
        Assert.Null(await client.GetPreviewAsync(TestConfig.Workbench, "env", "1", "g", size: "small"));
    }

    [Fact]
    public async Task ContentArchive_WaitsOutTheNotYet202()
    {
        var (client, net) = Make(TestConfig.Bearer);
        var calls = 0;
        net.On("/content-archive", _ => ++calls == 1 ? FakeHandler.NotYet(1) : FakeHandler.Bytes([0xCA]));
        var bytes = await client.GetContentArchiveAsync(TestConfig.Workbench, "g");
        Assert.Equal(new byte[] { 0xCA }, bytes);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task ContentArchive_ForASceneWithoutABuilder_Is404_WithTheCause()
    {
        // What 1.0 answered for a .unity before scenes had an archive builder.
        var (client, net) = Make(TestConfig.Bearer);
        net.On("/content-archive", _ => FakeHandler.Problem(404, "artifact_not_found", "Artifact 'ca' not found for this import", """{"code":"not_found"}"""));
        var e = await Assert.ThrowsAsync<PipelineApiException>(() => client.GetContentArchiveAsync(TestConfig.Workbench, "g"));
        Assert.Equal(404, e.Status);
        Assert.Equal("not_found", e.CauseCode);
        Assert.Contains("'ca'", e.Message);
    }

    [Fact]
    public async Task Import_WithAnotherImporter_IsRefusedWithoutACall()
    {
        // 1.0 imports with the asset's own importer only: a T:{guid}+{type} address can't be honoured.
        var (client, net) = Make(TestConfig.Bearer);
        var slot = await client.RequestImportAsync(TestConfig.Workbench, "env", "1", "T:abc+Some.Importer");
        Assert.Equal("importer_not_selectable", slot.Error!.Code);
        Assert.Empty(net.Sent);
    }

    [Fact]
    public async Task Import_OfTheAssetsOwnImporter_UsesTheGuid()
    {
        var (client, net) = Make(TestConfig.Bearer);
        net.On("/assets/abc/import", _ => FakeHandler.Json(200, """{"result":"ok","artifacts":[""]}"""));
        var slot = await client.RequestImportAsync(TestConfig.Workbench, "env", "1", "G:abc");
        Assert.Null(slot.Error);
        Assert.Contains("/workbenches/wb-1/assets/abc/import", Url(net.Sent.Single()));
    }
}
