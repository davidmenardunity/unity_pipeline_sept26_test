using System.Net;
using System.Text;

namespace Pipeline.Client.Tests;

/// <summary>Answers each request from a list of rules, and records what was sent.</summary>
sealed class FakeHandler : HttpMessageHandler
{
    readonly List<(Func<HttpRequestMessage, bool> Match, Func<HttpRequestMessage, HttpResponseMessage> Answer)> rules = [];

    public List<HttpRequestMessage> Sent { get; } = [];

    public FakeHandler On(Func<HttpRequestMessage, bool> match, Func<HttpRequestMessage, HttpResponseMessage> answer)
    {
        rules.Add((match, answer));
        return this;
    }

    public FakeHandler On(string urlContains, Func<HttpRequestMessage, HttpResponseMessage> answer) =>
        On(r => r.RequestUri!.ToString().Contains(urlContains, StringComparison.Ordinal), answer);

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Sent.Add(request);
        foreach (var (match, answer) in rules)
            if (match(request)) return Task.FromResult(answer(request));
        return Task.FromResult(Problem(599, "unexpected_request", $"no rule for {request.Method} {request.RequestUri}"));
    }

    public static HttpResponseMessage Json(int status, string json) =>
        new((HttpStatusCode)status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    public static HttpResponseMessage Bytes(byte[] bytes) =>
        new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };

    public static HttpResponseMessage NotYet(int retryAfterSeconds = 1)
    {
        var r = new HttpResponseMessage(HttpStatusCode.Accepted) { Content = new ByteArrayContent([]) };
        r.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(retryAfterSeconds));
        return r;
    }

    public static HttpResponseMessage Problem(int status, string code, string detail, string? cause = null)
    {
        var json = $"{{\"status\":{status},\"code\":\"{code}\",\"detail\":\"{detail}\",\"requestId\":\"req-1\"{(cause is null ? "" : $",\"cause\":{cause}")}}}";
        return new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(json, Encoding.UTF8, "application/problem+json") };
    }
}

static class TestConfig
{
    public const string Org = "123";
    public const string Project = "00000000-0000-0000-0000-000000000001";
    public const string Workbench = "wb-1";

    // A service account key, as the app keeps one: "Basic " + base64(keyId:secret). Fake values.
    public static readonly string ServiceAccountKey = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("key-id:not-a-real-secret"));

    // An unsigned JWT that is not a Genesis token (issuer "test"), so the client sends it as it is.
    public static readonly string Bearer = Jwt("""{"iss":"test","exp":4102444800}""");

    public static string Jwt(string payload)
    {
        static string B64(string s) => Convert.ToBase64String(Encoding.UTF8.GetBytes(s)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return $"{B64("""{"alg":"none"}""")}.{B64(payload)}.sig";
    }

    public static PipelineConfig Config(string token) =>
        new(token, Org, Project, "production", "main", "us", "WebGL", null, Workbench, null, null);
}
