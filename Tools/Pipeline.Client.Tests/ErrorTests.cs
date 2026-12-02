using System.Text;

namespace Pipeline.Client.Tests;

/// <summary>The service's problem+json errors, as the page shows them.</summary>
public class ErrorTests
{
    static PipelineApiException Parse(int status, string json) =>
        PipelineApiException.FromResponse("GET", "x", status, Encoding.UTF8.GetBytes(json));

    [Fact]
    public void CauseDetail_ReplacesTheGenericDetail()
    {
        // An import that failed in the Editor: the useful text is in cause.body.detail, not the top-level detail.
        var e = Parse(422, """
            {"status":422,"code":"import_failed","detail":"The import failed.","requestId":"r",
             "cause":{"code":"import_failed","body":{"detail":"Type not found for scriptedImporterTypeName='X+Y'"}}}
            """);
        Assert.Equal("import_failed", e.CauseCode);
        Assert.Equal("Type not found for scriptedImporterTypeName='X+Y'", e.CauseDetail);
        Assert.Contains("Type not found", e.Detail);
    }

    [Theory]
    [InlineData("""{"status":409,"code":"c","cause":{"code":"x","body":{"disposition":"terminal"}}}""", true)]
    [InlineData("""{"status":409,"code":"c","cause":{"code":"x","disposition":"terminal"}}""", true)]
    [InlineData("""{"status":409,"code":"c","retryable":false}""", true)]
    [InlineData("""{"status":503,"code":"c","retryable":true}""", false)]
    [InlineData("""{"status":503,"code":"c"}""", false)]
    public void IsTerminal_FromDispositionOrRetryable(string json, bool terminal) =>
        Assert.Equal(terminal, Parse(409, json).IsTerminal);

    [Fact]
    public void EditorImageUnavailable_KeepsTheCauseCode()
    {
        // What creating a workbench for an Editor version the service has no image of (7000.0.0a23) answered.
        var e = Parse(409, """{"status":409,"code":"workbench_create_failed","detail":"d","cause":{"code":"editor_image_unavailable","body":{"detail":"No Editor image for 7000.0.0a23"}}}""");
        Assert.Equal("editor_image_unavailable", e.CauseCode);
        Assert.Contains("7000.0.0a23", e.CauseDetail);
    }

    [Fact]
    public void HtmlForbidden_IsAVpnBlock() =>
        Assert.True(Parse(403, "<html><body>Forbidden</body></html>").IsVpnBlock);

    [Fact]
    public void WorkbenchNotFound_IsReadable()
    {
        var e = Parse(404, """{"status":404,"code":"workbench_not_found","detail":"The workbench was not found.","requestId":"r"}""");
        Assert.Equal("workbench_not_found", e.Code);
        Assert.Contains("workbench_not_found", e.Message);
    }
}
