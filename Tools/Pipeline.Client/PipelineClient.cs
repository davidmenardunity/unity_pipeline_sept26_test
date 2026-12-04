using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Pipeline.Client;

/// <summary>
/// Typed client for the Unity Asset Pipeline Client API 1.0
/// (https://services.api.unity.com/api/asset-pipeline/v1; spec in Tools/openapi/asset-pipeline-client-1.0.yaml).
///
/// What 1.0 changed for this client:
/// <list type="bullet">
/// <item>Bearer only. A service account's key goes to the token exchange for a one-hour project token.</item>
/// <item>No environments, profiles, jobs or project service routes: the project service starts when a
///   workbench is created or read, and imports, thumbnails and content archives are per asset, in the one
///   web (WebGL) environment the API manages.</item>
/// <item>Reads of files, .meta, imports and archives are at the newest processed revision; asset lists, path
///   lookups and asset facts can name a revision.</item>
/// <item>"Not yet" is <c>202</c> with no body and a <c>Retry-After</c>: <see cref="ReadAsync"/> waits it out.</item>
/// </list>
/// </summary>
public sealed class PipelineClient : IDisposable
{
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    readonly HttpClient http;
    readonly string host;          // https://services.api.unity.com (or staging)
    readonly string clientBase;    // …/api/asset-pipeline/v1/organizations/{org}/projects/{project}
    readonly string internalHost;  // org and project directory (legacy Unity API), token exchange for Genesis tokens
    readonly string collaborationBase;  // Unity Cloud Collaboration (annotations), same public host

    public PipelineConfig Config { get; }

    /// <summary>Signed in with a service account key, not a user's token. Never both: see <see cref="CollaborationAsync"/>.</summary>
    public bool IsServiceAccount => Config.Token.StartsWith("Basic ", StringComparison.Ordinal);

    /// <summary>Raised as each call is sent (for showing pending calls).</summary>
    public event Action<ApiCallStarted>? CallStarted;

    /// <summary>Raised after every call, success or failure, with the id from <see cref="CallStarted"/>.</summary>
    public event Action<ApiCall>? CallCompleted;

    long nextCallId;

    // Calls made while polling (202 waits, readiness) are flagged so the activity
    // panel can group them instead of listing every repeat.
    readonly AsyncLocal<bool> polling = new();

    /// <summary>Calls made inside this scope are reported as polls (hidden in the activity by default).</summary>
    public IDisposable AsPolling() => Polling();

    IDisposable Polling()
    {
        var previous = polling.Value;
        polling.Value = true;
        return new Scope(() => polling.Value = previous);
    }

    sealed class Scope(Action onDispose) : IDisposable
    {
        public void Dispose() => onDispose();
    }

    public PipelineClient(PipelineConfig config, HttpMessageHandler? handler = null)
    {
        Config = config;
        http = handler is null ? new HttpClient() : new HttpClient(handler);
        http.Timeout = Timeout.InfiniteTimeSpan;   // per-call timeouts below
        (host, internalHost) = config.Environment == "production"
            ? ("https://services.api.unity.com", "https://services.unity.com")
            : ("https://staging.services.api.unity.com", "https://staging.services.unity.com");
        clientBase = $"{host}/api/asset-pipeline/v1/organizations/{config.OrganizationId}/projects/{config.ProjectId}";
        collaborationBase = $"{host}/collaboration/v1";
    }

    public void Dispose() => http.Dispose();

    /// <summary>
    /// A path inside the project as ONE URL segment ("Assets/Scenes" goes out as "Assets%2FScenes"):
    /// <c>files/{path}</c> takes it that way.
    /// </summary>
    public static string Segment(string projectPath) => Uri.EscapeDataString(projectPath.Trim('/'));

    // ── authentication ──────────────────────────────────────────────────────

    (string Token, DateTime Until)? exchanged;
    readonly SemaphoreSlim exchanging = new(1, 1);

    /// <summary>
    /// For a service account: what the last token exchange was asked (its URL; the key is never part of it) and the
    /// claims of the token it gave (the JWT's payload, not the token), to tell a project token from an organization one.
    /// </summary>
    public (string Url, JsonElement Claims)? LastExchange { get; private set; }

    /// <summary>A service account's exchanged token, fetched now if none is held; then <see cref="LastExchange"/>.</summary>
    public async Task<(string Url, JsonElement Claims)?> ExchangeNowAsync(CancellationToken ct = default)
    {
        if (!IsServiceAccount) return null;
        exchanged = null;
        await AccessTokenAsync(ct).ConfigureAwait(false);
        return LastExchange;
    }

    static JsonElement JwtPayload(string jwt)
    {
        var parts = jwt.Split('.');
        if (parts.Length < 2) return JsonDocument.Parse("{}").RootElement.Clone();
        var b64 = parts[1].Replace('-', '+').Replace('_', '/');
        b64 = b64.PadRight(b64.Length + (4 - b64.Length % 4) % 4, '=');
        try { using var d = JsonDocument.Parse(Convert.FromBase64String(b64)); return d.RootElement.Clone(); }
        catch (Exception e) when (e is FormatException or JsonException) { return JsonDocument.Parse("{}").RootElement.Clone(); }
    }

    /// <summary>
    /// The bearer to send: for a service account key ("Basic …") a project token from the token exchange, kept
    /// until shortly before its hour is up; for a Genesis token (issuer unity-ads, or opaque), the Unity
    /// Services token it exchanges for, since 1.0 refuses Genesis issuers (401 Jwt_issuer_is_not_configured);
    /// any other token as it is.
    /// </summary>
    public async Task<string> AccessTokenAsync(CancellationToken ct = default)
    {
        if (!Config.Token.StartsWith("Basic ", StringComparison.Ordinal))
        {
            var info = TokenInfo.Inspect(Config.Token);
            var genesis = info.Issuer is "unity-ads" || info.Kind == "unknown";
            return genesis ? await ServicesTokenAsync(ct).ConfigureAwait(false) ?? Config.Token : Config.Token;
        }
        if (exchanged is { } e && DateTime.UtcNow < e.Until) return e.Token;
        await exchanging.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (exchanged is { } again && DateTime.UtcNow < again.Until) return again.Token;
            // Sent directly, not through SendAsync: the answer is a token, and the activity log records bodies.
            var url = $"{host}/auth/v1/token-exchange?projectId={Uri.EscapeDataString(Config.ProjectId)}";
            using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json") };
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Config.Token[6..]);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(30));
            using var response = await http.SendAsync(request, cts.Token).ConfigureAwait(false);
            var status = (int)response.StatusCode;
            var bytes = await response.Content.ReadAsByteArrayAsync(cts.Token).ConfigureAwait(false);
            if (status is < 200 or >= 300)
            {
                var failure = PipelineApiException.FromResponse("POST", "auth/v1/token-exchange", status, bytes);
                throw new PipelineApiException("POST", "auth/v1/token-exchange", status, failure.Code,
                    $"the service account key was refused ({failure.Detail ?? "no detail"}): check the key id and secret, and that the account has a role on project {Config.ProjectId}",
                    failure.RequestId, false);
            }
            using var doc = JsonDocument.Parse(bytes);
            var token = (doc.RootElement.TryGetProperty("accessToken", out var a) ? a.GetString()
                         : doc.RootElement.TryGetProperty("token", out var t) ? t.GetString() : null)
                        ?? throw new PipelineApiException("POST", "auth/v1/token-exchange", status, null, "no accessToken in the exchange's answer", null, false);
            var until = (TokenInfo.Inspect(token).ExpiresAt?.UtcDateTime ?? DateTime.UtcNow.AddHours(1)) - TimeSpan.FromMinutes(5);
            exchanged = (token, until);
            LastExchange = (url, JwtPayload(token));
            return token;
        }
        finally { exchanging.Release(); }
    }

    // ── transport ───────────────────────────────────────────────────────────

    /// <summary>An answer with the headers 1.0 steers by.</summary>
    sealed record Answer(int Status, byte[] Body, TimeSpan? RetryAfter, string? Location);

    async Task<(int Status, byte[] Body)> SendAsync(HttpMethod method, string url, object? json,
        HttpContent? content, string accept, TimeSpan timeout, CancellationToken ct, string? bearer = null)
    {
        var a = await SendFullAsync(method, url, json, content, accept, timeout, ct, bearer).ConfigureAwait(false);
        return (a.Status, a.Body);
    }

    async Task<Answer> SendFullAsync(HttpMethod method, string url, object? json, HttpContent? content, string accept,
        TimeSpan timeout, CancellationToken ct, string? bearer = null, IReadOnlyDictionary<string, string>? headers = null)
    {
        using var request = new HttpRequestMessage(method, url);
        request.Headers.Accept.ParseAdd(accept);
        request.Headers.Authorization = ReferenceEquals(bearer, KeyAuth) && Config.Token.StartsWith("Basic ", StringComparison.Ordinal)
            ? new AuthenticationHeaderValue("Basic", Config.Token[6..])
            : new AuthenticationHeaderValue("Bearer", ReferenceEquals(bearer, KeyAuth) ? await AccessTokenAsync(ct).ConfigureAwait(false)
                : bearer ?? await AccessTokenAsync(ct).ConfigureAwait(false));
        if (headers is not null)
            foreach (var (name, value) in headers) request.Headers.TryAddWithoutValidation(name, value);
        byte[]? sentBytes = null;
        if (json is not null)
        {
            // Serialised up front (not JsonContent) so the details pane can show what went out.
            sentBytes = JsonSerializer.SerializeToUtf8Bytes(json, json.GetType(), Json);
            request.Content = new ByteArrayContent(sentBytes);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
        }
        else if (content is not null) request.Content = content;
        var exchange = await DescribeRequestAsync(request, sentBytes, ct).ConfigureAwait(false);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        var id = Interlocked.Increment(ref nextCallId);
        var started = DateTimeOffset.Now;
        var isPoll = polling.Value;
        CallStarted?.Invoke(new ApiCallStarted(id, started, method.Method, ShortPath(url), isPoll, exchange));
        var watch = Stopwatch.StartNew();
        int status;
        byte[] body;
        TimeSpan? retryAfter;
        string? location;
        try
        {
            using var response = await http.SendAsync(request, cts.Token).ConfigureAwait(false);
            status = (int)response.StatusCode;
            body = await response.Content.ReadAsByteArrayAsync(cts.Token).ConfigureAwait(false);
            retryAfter = response.Headers.RetryAfter is { } ra
                ? ra.Delta ?? (ra.Date is { } d ? d - DateTimeOffset.UtcNow : null) : null;
            location = response.Headers.Location?.ToString();
            exchange = exchange with
            {
                Status = status,
                Reason = response.ReasonPhrase,
                ResponseHeaders = ApiExchange.Collect(response.Headers, response.Content.Headers),
                ResponseBody = ApiExchange.DescribeBody(body, response.Content.Headers.ContentType?.MediaType),
            };
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            var ex = new PipelineApiException(method.Method, ShortPath(url), 0, null,
                e is TaskCanceledException ? $"timed out after {timeout.TotalSeconds:0}s" : e.Message, null, false, e);
            Report(id, started, method.Method, url, 0, watch.Elapsed, ex, isPoll,
                exchange with { TransportError = ex.Detail ?? e.Message });
            throw ex;
        }

        PipelineApiException? failure = status is >= 200 and < 300 or 304
            ? null : PipelineApiException.FromResponse(method.Method, ShortPath(url), status, body);
        Report(id, started, method.Method, url, status, watch.Elapsed, failure, isPoll, exchange);
        return new Answer(status, body, retryAfter, location);
    }

    /// <summary>The request as it will go out: headers included, token redacted.</summary>
    async Task<ApiExchange> DescribeRequestAsync(HttpRequestMessage request, byte[]? sentBytes, CancellationToken ct)
    {
        var content = request.Content;
        var type = content?.Headers.ContentType?.MediaType;
        string? body = null;
        var binary = false;
        if (content is not null)
        {
            // Read text bodies only; binary uploads are described by their headers.
            var bytes = sentBytes ?? (type is null || !type.Contains("octet-stream")
                ? await content.ReadAsByteArrayAsync(ct).ConfigureAwait(false) : null);
            body = bytes is null ? $"({content.Headers.ContentLength:N0} bytes, {type})"
                : ApiExchange.DescribeBody(bytes, type);
            binary = bytes is null || !ApiExchange.LooksLikeText(bytes, type);
        }
        return new ApiExchange(request.Method.Method, request.RequestUri!.ToString(),
            ApiExchange.Collect(http.DefaultRequestHeaders, request.Headers, content?.Headers), body,
            RequestBodyIsBinary: binary);
    }

    void Report(long id, DateTimeOffset started, string method, string url, int status, TimeSpan elapsed,
        PipelineApiException? failure, bool isPoll, ApiExchange exchange) =>
        CallCompleted?.Invoke(new ApiCall(id, started, method, ShortPath(url), status, elapsed,
            failure?.RequestId, failure?.Code, failure?.Detail, isPoll, exchange));

    string ShortPath(string url) =>
        url.Replace(clientBase, "…").Replace(internalHost, "(internal)").Replace(collaborationBase, "(collaboration)");

    PipelineApiException Failure(string method, string url, int status, byte[] body) =>
        PipelineApiException.FromResponse(method, ShortPath(url), status, body);

    /// <summary>
    /// 1.0's "not yet": <c>202</c> with no body and a <c>Retry-After</c> (the project service is starting,
    /// the revision isn't processed, the import or archive is still being made). Sends again after the
    /// delay it asks for, as a poll, until another answer or <paramref name="budget"/> runs out.
    /// </summary>
    async Task<Answer> ReadAsync(HttpMethod method, string url, object? body, string accept, IProgress<string>? progress,
        CancellationToken ct, TimeSpan? budget = null, IReadOnlyDictionary<string, string>? headers = null,
        Func<HttpContent>? content = null, TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (budget ?? TimeSpan.FromMinutes(15));
        var first = true;
        while (true)
        {
            Answer a;
            using (first ? null : Polling())
                a = await SendFullAsync(method, url, body, content?.Invoke(), accept, timeout ?? TimeSpan.FromSeconds(120), ct, null, headers)
                    .ConfigureAwait(false);
            first = false;
            // A 202 that carries a body is an answer (a create or pull that's under way), not a "not yet".
            if (a.Status != 202 || a.Body.Length > 0 || DateTime.UtcNow > deadline) return a;
            var wait = a.RetryAfter is { } r ? TimeSpan.FromSeconds(Math.Clamp(r.TotalSeconds, 1, 30)) : TimeSpan.FromSeconds(3);
            progress?.Report($"not ready yet; asking again in {wait.TotalSeconds:0}s");
            await Task.Delay(wait, ct).ConfigureAwait(false);
        }
    }

    async Task<T> ReadJsonAsync<T>(HttpMethod method, string url, object? body = null, CancellationToken ct = default,
        IProgress<string>? progress = null, TimeSpan? budget = null)
    {
        var a = await ReadAsync(method, url, body, "application/json", progress, ct, budget).ConfigureAwait(false);
        if (a.Status == 202) throw new PipelineApiException(method.Method, ShortPath(url), 202, "not_ready",
            "still not ready after waiting; try again in a moment", null, false);
        if (a.Status is < 200 or >= 300) throw Failure(method.Method, url, a.Status, a.Body);
        return JsonSerializer.Deserialize<T>(a.Body, Json)
               ?? throw new PipelineApiException(method.Method, ShortPath(url), a.Status, null, "empty body", null, false);
    }

    async Task<byte[]> ReadBytesAsync(string url, IProgress<string>? progress, CancellationToken ct, TimeSpan? budget = null)
    {
        var a = await ReadAsync(HttpMethod.Get, url, null, "*/*", progress, ct, budget).ConfigureAwait(false);
        if (a.Status == 202) throw new PipelineApiException("GET", ShortPath(url), 202, "not_ready",
            "still not ready after waiting; try again in a moment", null, false);
        if (a.Status is < 200 or >= 300) throw Failure("GET", url, a.Status, a.Body);
        return a.Body;
    }

    static Dictionary<string, string> Idempotent(string key) => new() { ["Idempotency-Key"] = key };

    // ── project service ─────────────────────────────────────────────────────
    // 1.0 has no start or status route: the workbench list reports the project service's state, and creating
    // or reading a workbench starts it.

    public async Task<ProjectServiceStatus> GetProjectServiceStatusAsync(CancellationToken ct = default)
    {
        var a = await SendFullAsync(HttpMethod.Get, $"{clientBase}/workbenches?limit=1", null, null, "application/json",
            TimeSpan.FromSeconds(60), ct).ConfigureAwait(false);
        if (a.Status is < 200 or >= 300) throw Failure("GET", $"{clientBase}/workbenches", a.Status, a.Body);
        var list = JsonSerializer.Deserialize<WorkbenchListing>(a.Body, Json)!;
        var state = list.ProjectService ?? "unknown";
        var message = state switch
        {
            "not_provisioned" => "Not running. It starts when a workbench is created or read.",
            "starting" => $"Starting{(a.RetryAfter is { } r ? $" (ask again in {r.TotalSeconds:0} s)" : "")}.",
            "stopping" => "Stopping. It starts again when a workbench is created or read.",
            "failed" => "It failed to start. Reading or creating a workbench tries again.",
            _ => null,
        };
        return new ProjectServiceStatus(state, message, null);
    }

    /// <summary>Start the project service: reading a workbench does. Without any, the next create will.</summary>
    public async Task StartProjectServiceAsync(CancellationToken ct = default)
    {
        var first = (await ListWorkbenchSummariesAsync(ct).ConfigureAwait(false)).FirstOrDefault();
        if (first?.WorkbenchId is { } id)
            await SendFullAsync(HttpMethod.Get, Wb(id), null, null, "application/json", TimeSpan.FromSeconds(60), ct).ConfigureAwait(false);
    }

    /// <summary>Start the project service if it isn't ready, and wait until it is (or until a create would start it).</summary>
    public async Task EnsureProjectServiceAsync(IProgress<string>? progress = null, CancellationToken ct = default)
    {
        var status = await GetProjectServiceStatusAsync(ct).ConfigureAwait(false);
        if (status.IsReady) return;
        if ((await ListWorkbenchSummariesAsync(ct).ConfigureAwait(false)).Count == 0) return;   // the create starts it
        progress?.Report("starting the project service…");
        await StartProjectServiceAsync(ct).ConfigureAwait(false);
        var deadline = DateTime.UtcNow + TimeSpan.FromMinutes(6);
        using var _ = Polling();
        while (DateTime.UtcNow < deadline)
        {
            status = await GetProjectServiceStatusAsync(ct).ConfigureAwait(false);
            if (status.IsReady) return;
            await Task.Delay(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
        }
        throw new TimeoutException($"project service not ready after 6 min (last: {status.Status})");
    }

    /// <summary>The editor versions a project service can run (newest first).</summary>
    public async Task<IReadOnlyList<string>> ListEditorVersionsAsync(CancellationToken ct = default) =>
        (await ReadJsonAsync<EditorVersionListing>(HttpMethod.Get, $"{clientBase}/editor-versions", ct: ct).ConfigureAwait(false))
        .EditorVersions ?? [];

    // ── repository connections (Integration Manager, through 1.0) ───────────
    // A service account gets 401 on all of these.

    /// <summary>The project's repository connections, flattened for the page: id, name, type, url.</summary>
    public async Task<IReadOnlyList<VcsConnection>> ListVcsConnectionsAsync(CancellationToken ct = default)
    {
        var all = new List<VcsConnection>();
        string? next = null;
        do
        {
            var url = $"{clientBase}/connections?limit=100" + (next is null ? "" : "&next=" + Uri.EscapeDataString(next));
            var page = await ReadJsonAsync<JsonObject>(HttpMethod.Get, url, ct: ct).ConfigureAwait(false);
            foreach (var c in (page["results"] as JsonArray ?? []).OfType<JsonObject>())
            {
                string? S(string name) => c[name]?.GetValueKind() == JsonValueKind.String ? c[name]!.GetValue<string>() : null;
                var target = S("target");
                var providerHost = S("providerHost");
                var uvcs = S("providerType") == "Uvcs";
                all.Add(new VcsConnection(S("connectionId") ?? "", target ?? S("connectionId") ?? "", S("providerType"),
                    uvcs ? target : S("cloneUrl") ?? (providerHost is not null && target is not null ? $"https://{providerHost}/{target}" : null),
                    S("scope"), S("revoked") is not null || S("locked") is not null));
            }
            next = page["next"]?.GetValueKind() == JsonValueKind.String ? page["next"]!.GetValue<string>() : null;
            if (next is { Length: 0 }) next = null;
        } while (next is not null);
        return all;
    }

    /// <summary>
    /// The host a connection names: for GitHub.com the API host (Integration Manager refuses "github.com", UIM0202);
    /// a GitHub Enterprise Server or GitLab by its web host.
    /// </summary>
    internal static string ProviderHost(string provider, string host) =>
        provider == "GitHub" && host.Equals("github.com", StringComparison.OrdinalIgnoreCase) || host.Equals("www.github.com", StringComparison.OrdinalIgnoreCase)
            ? "api.github.com" : host;

    /// <summary>A Unity Version Control organization or server, as Integration Manager connects it.</summary>
    /// <param name="Target">The organization, <c>org@cloud</c>, or a self-hosted server, <c>[ssl:]host:port</c>.</param>
    /// <param name="ProviderHost">For a self-hosted server, its <c>host:port</c>; null in the cloud (Integration Manager uses the environment's host).</param>
    public sealed record UvcsTarget(string Target, bool Cloud, string? ProviderHost);

    /// <summary>
    /// Whether <paramref name="repository"/> names a Unity Version Control repository rather than a git URL:
    /// <c>repo@org@cloud</c>, <c>org@cloud</c>, <c>repo@[ssl:]host:port</c> or <c>[ssl:]host:port</c>. A connection
    /// can't target one repository (UIM0309), so the repository's organization or server is what's connected.
    /// </summary>
    public static UvcsTarget? ParseUvcs(string repository)
    {
        var s = repository.Trim();
        if (s.Length == 0 || s.Contains("://", StringComparison.Ordinal) || s.Any(char.IsWhiteSpace)) return null;
        if (s.EndsWith("@cloud", StringComparison.OrdinalIgnoreCase))
        {
            var parts = s.Split('@');
            return parts.Length is 2 or 3 && parts.All(p => p.Length > 0) ? new UvcsTarget($"{parts[^2]}@cloud", true, null) : null;
        }
        var server = s.Contains('@') ? s[(s.LastIndexOf('@') + 1)..] : s;
        var bare = server.StartsWith("ssl:", StringComparison.OrdinalIgnoreCase) ? server[4..] : server;
        var colon = bare.LastIndexOf(':');
        return colon > 0 && int.TryParse(bare[(colon + 1)..], out var port) && port is > 0 and < 65536 ? new UvcsTarget(server, false, bare) : null;
    }

    /// <summary>
    /// Connect the project to a repository host's organization, group or server (a single repository is
    /// refused, UIM0309). <paramref name="repository"/> names it: https://github.com/owner/repo connects
    /// "owner" on github.com; a Unity Version Control repository, <c>repo@org@cloud</c>, connects <c>org@cloud</c>,
    /// and <c>repo@host:port</c> that server (which also needs <paramref name="user"/>). <paramref name="authType"/> is
    /// the UVCS working mode the credential belongs to (default: SSOWorkingMode in the cloud, UPWorkingMode on a server).
    /// Returns the connection as JSON.
    /// </summary>
    /// <remarks>Sent directly, not through SendAsync: the body carries the credential, and the activity log records bodies.</remarks>
    public async Task<byte[]> CreateVcsConnectionAsync(string repository, string credential, string? user = null, string? authType = null, CancellationToken ct = default)
    {
        string body;
        if (ParseUvcs(repository) is { } uvcs)
        {
            if (!uvcs.Cloud && string.IsNullOrWhiteSpace(user))
                throw new ArgumentException("a self-hosted Unity Version Control server needs the user the credential belongs to");
            body = JsonSerializer.Serialize(new
            {
                providerType = "Uvcs",
                credential,
                authType = authType ?? (uvcs.Cloud ? "SSOWorkingMode" : "UPWorkingMode"),
                target = uvcs.Target,
                providerHost = uvcs.ProviderHost,
                uvcsEnvironment = uvcs.Cloud ? (Config.Environment == "production" ? "prd" : "stg") : null,
                user = string.IsNullOrWhiteSpace(user) ? null : user.Trim(),
            });
        }
        else
        {
            var uri = new Uri(repository.Trim().Replace(".git", ""));
            var owner = uri.AbsolutePath.Trim('/').Split('/')[0];
            var provider = uri.Host.Contains("github", StringComparison.OrdinalIgnoreCase) ? "GitHub"
                : uri.Host.Contains("gitlab", StringComparison.OrdinalIgnoreCase) ? "GitLab" : "Generic";
            body = provider == "Generic"
                ? JsonSerializer.Serialize(new { providerType = provider, credential, target = $"{uri.Scheme}://{uri.Host}/{owner}" })
                : JsonSerializer.Serialize(new { providerType = provider, credential, providerHost = ProviderHost(provider, uri.Host), target = owner });
        }
        var url = $"{clientBase}/connections";
        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json"),
        };
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await AccessTokenAsync(ct).ConfigureAwait(false));
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(60));
        using var response = await http.SendAsync(request, cts.Token).ConfigureAwait(false);
        var status = (int)response.StatusCode;
        var bytes = await response.Content.ReadAsByteArrayAsync(cts.Token).ConfigureAwait(false);
        if (status is < 200 or >= 300)
        {
            var failure = Failure("POST", url, status, bytes);
            var detail = failure.Detail ?? "";
            if (!string.IsNullOrEmpty(credential)) detail = detail.Replace(credential, "(token)");
            throw new PipelineApiException("POST", ShortPath(url), status, failure.Code, detail, failure.RequestId, false);
        }
        return bytes;
    }

    public async Task DeleteVcsConnectionAsync(string connectionId, CancellationToken ct = default)
    {
        var url = $"{clientBase}/connections/{Uri.EscapeDataString(connectionId)}";
        var a = await SendFullAsync(HttpMethod.Delete, url, null, null, "application/json", TimeSpan.FromSeconds(60), ct).ConfigureAwait(false);
        if (a.Status is < 200 or >= 300) throw Failure("DELETE", url, a.Status, a.Body);
    }

    /// <summary>The repositories a connection reaches (name, fullName, defaultBranch).</summary>
    public async Task<JsonObject> ListConnectionRepositoriesAsync(string connectionId, CancellationToken ct = default) =>
        await ReadJsonAsync<JsonObject>(HttpMethod.Get, $"{clientBase}/connections/{Uri.EscapeDataString(connectionId)}/repositories?limit=100", ct: ct)
            .ConfigureAwait(false);

    // ── collaboration ───────────────────────────────────────────────────────

    /// <summary>
    /// A Unity Cloud Collaboration call (annotations, threads, attachments), passed through as is:
    /// <paramref name="path"/> is relative to /collaboration/v1 (e.g. "projects/{id}/annotations-search?…").
    /// Any status comes back; nothing is thrown for 4xx/5xx, so the caller can relay it.
    /// </summary>
    public async Task<(int Status, byte[] Body)> CollaborationAsync(HttpMethod method, string path, byte[]? body,
        string? contentType, CancellationToken ct = default)
    {
        HttpContent? content = null;
        if (body is { Length: > 0 })
        {
            content = new ByteArrayContent(body);
            content.Headers.ContentType = MediaTypeHeaderValue.Parse(contentType ?? "application/json");
        }
        // One identity per sign-in. A service account uses its own project token, never a user's token for
        // comments. A user: Collaboration trusts Unity Cloud tokens, not the Genesis (unity-ads) token they may
        // paste, so a token given for comments, else the sign-in's own exchanged.
        var token = IsServiceAccount ? await AccessTokenAsync(ct).ConfigureAwait(false)
            : Config.CollaborationToken is { Length: > 0 } given
            ? given.StartsWith("eyJ", StringComparison.Ordinal) ? given
              : await ServicesTokenAsync(ct, given).ConfigureAwait(false)
                ?? throw new PipelineApiException("POST", "genesis-token-exchange", 401, null,
                    "the token for comments couldn't be exchanged for a Unity Services token: it may have expired", null, false)
            : await ServicesTokenAsync(ct).ConfigureAwait(false) ?? Config.Token;
        return await SendAsync(method, $"{collaborationBase}/{path.TrimStart('/')}", null, content, "application/json",
            TimeSpan.FromSeconds(60), ct, token).ConfigureAwait(false);
    }

    (string? Token, DateTime Until, string From)? servicesToken;

    /// <summary>Whether a Genesis access token can be exchanged for a Unity Services JWT (what comments need).</summary>
    public async Task<bool> CanExchangeGenesisAsync(string genesis, CancellationToken ct = default) =>
        await ServicesTokenAsync(ct, genesis).ConfigureAwait(false) is not null;

    /// <summary>A Genesis token exchanged for a Unity Services JWT, cached; null when the exchange refuses it.</summary>
    async Task<string?> ServicesTokenAsync(CancellationToken ct, string? genesis = null)
    {
        genesis ??= Config.Token;
        if (genesis.StartsWith("Basic ", StringComparison.Ordinal)) return null;   // a service account key isn't a Genesis token
        if (servicesToken is { } t && t.From == genesis && DateTime.UtcNow < t.Until) return t.Token;
        // Sent directly, not through SendAsync: both bodies are tokens, and the activity log records bodies.
        var url = $"{internalHost}/api/auth/v1/genesis-token-exchange/unity";
        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(JsonSerializer.Serialize(new { token = genesis }), System.Text.Encoding.UTF8, "application/json"),
        };
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(30));
        using var plain = new HttpClient();
        using var response = await plain.SendAsync(request, cts.Token).ConfigureAwait(false);
        var status = (int)response.StatusCode;
        var bytes = await response.Content.ReadAsByteArrayAsync(cts.Token).ConfigureAwait(false);
        if (status is < 200 or >= 300)
        {
            servicesToken = (null, DateTime.UtcNow.AddMinutes(10), genesis);   // don't ask again on every call
            return null;
        }
        using var doc = JsonDocument.Parse(bytes);
        var token = doc.RootElement.GetProperty("token").GetString()
                    ?? throw new PipelineApiException("POST", ShortPath(url), status, null, "no token in the exchange response", null, false);
        var until = (TokenInfo.Inspect(token).ExpiresAt?.UtcDateTime ?? DateTime.UtcNow.AddMinutes(12)) - TimeSpan.FromMinutes(2);
        servicesToken = (token, until, genesis);
        return token;
    }

    // ── org and projects (internal host, legacy Unity API) ──────────────────
    // 1.0 has no project list. These take the org's numeric id (ORG_ID); a service account scoped to one
    // project may not be allowed them.

    // The legacy project list doesn't trust the exchanged project token (issuer services.unity.com: "Untrusted
    // issuer"); it takes the service account's key itself as Basic auth, and then needs an org-level role.
    // (The legacy org and members routes take neither, so a service account can't read them.)
    static readonly string KeyAuth = new("key-auth");

    string Org => $"{internalHost}/api/unity/legacy/v1/organizations/{Uri.EscapeDataString(Config.OrganizationId)}";

    /// <summary>The org's members (id, name, email), as the access API returns them: for @mentions.</summary>
    public async Task<byte[]> GetMembersJsonAsync(CancellationToken ct = default)
    {
        var url = $"{internalHost}/api/access/legacy/v1/organizations/{Uri.EscapeDataString(Config.OrganizationId)}/members?limit=1000&offset=0";
        var (status, bytes) = await SendAsync(HttpMethod.Get, url, null, null, "application/json", TimeSpan.FromSeconds(30), ct)
            .ConfigureAwait(false);
        if (status is < 200 or >= 300) throw Failure("GET", url, status, bytes);
        return bytes;
    }

    public async Task<Organization> GetOrganizationAsync(CancellationToken ct = default)
    {
        var (status, bytes) = await SendAsync(HttpMethod.Get, Org, null, null, "application/json", TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
        if (status is < 200 or >= 300) throw Failure("GET", Org, status, bytes);
        return JsonSerializer.Deserialize<Organization>(bytes, Json)!;
    }

    /// <summary>The org's Unity Cloud projects, every page; archived ones included (see <see cref="CloudProject.ArchivedAt"/>).</summary>
    public async Task<IReadOnlyList<CloudProject>> ListProjectsAsync(CancellationToken ct = default)
    {
        var all = new List<CloudProject>();
        while (true)
        {
            var url = $"{Org}/projects?limit=100&offset={all.Count}";
            var (status, bytes) = await SendAsync(HttpMethod.Get, url, null, null, "application/json", TimeSpan.FromSeconds(30), ct, KeyAuth).ConfigureAwait(false);
            if (status is < 200 or >= 300) throw Failure("GET", url, status, bytes);
            var page = JsonSerializer.Deserialize<ProjectPage>(bytes, Json)!;
            all.AddRange(page.Results);
            if (page.Results.Count == 0 || all.Count >= page.Total) return all;
        }
    }

    // ── workbenches ─────────────────────────────────────────────────────────

    string Wb(string workbenchId) => $"{clientBase}/workbenches/{Uri.EscapeDataString(workbenchId)}";

    // The list is the only place 1.0 names a workbench's git branch (upstreamBranch): kept for GetWorkbenchAsync.
    readonly System.Collections.Concurrent.ConcurrentDictionary<string, WorkbenchSummary> summaries = new();

    async Task<IReadOnlyList<WorkbenchSummary>> ListWorkbenchSummariesAsync(CancellationToken ct)
    {
        var all = new List<WorkbenchSummary>();
        string? cursor = null;
        do
        {
            var url = $"{clientBase}/workbenches?limit=100" + (cursor is null ? "" : "&cursor=" + Uri.EscapeDataString(cursor));
            var a = await SendFullAsync(HttpMethod.Get, url, null, null, "application/json", TimeSpan.FromSeconds(60), ct).ConfigureAwait(false);
            if (a.Status is < 200 or >= 300) throw Failure("GET", url, a.Status, a.Body);
            var page = JsonSerializer.Deserialize<WorkbenchListing>(a.Body, Json)!;
            all.AddRange(page.Workbenches ?? []);
            cursor = string.IsNullOrEmpty(page.NextCursor) ? null : page.NextCursor;
        } while (cursor is not null);
        foreach (var s in all)
            if (s.WorkbenchId is { } id) summaries[id] = s;
        return all;
    }

    /// <summary>The caller's workbenches (a service account sees only the ones it created).</summary>
    public async Task<IReadOnlyList<Workbench>> ListWorkbenchesAsync(CancellationToken ct = default) =>
        (await ListWorkbenchSummariesAsync(ct).ConfigureAwait(false))
        .Where(s => s.WorkbenchId is not null)
        .Select(s => new Workbench(s.WorkbenchId!, s.Name, s.Owner, s.UpstreamBranch, s.Type, s.UpstreamRepository,
            s.UpstreamRevision, s.CreatedAt, null, null,
            new WorkbenchValidation(s.HeadReady ? "validated" : s.Ready ? "in_progress" : "starting", null, null), s.HeadReady)
        {
            UpstreamBranch = s.UpstreamBranch, ProjectDirectory = s.ProjectDirectory, VcsConnectionId = s.VcsConnectionId,
            State = s.Ready ? "ready" : "starting", LastActivityAt = s.LastActivityAt,
        })
        .ToList();

    /// <summary>One workbench and its state. A 202 (the project service is starting) is waited out.</summary>
    public async Task<Workbench> GetWorkbenchAsync(string workbenchId, CancellationToken ct = default)
    {
        var d = await ReadJsonAsync<WorkbenchDetails>(HttpMethod.Get, Wb(workbenchId), ct: ct, budget: TimeSpan.FromMinutes(6)).ConfigureAwait(false);
        if (!summaries.ContainsKey(workbenchId))
            try { await ListWorkbenchSummariesAsync(ct).ConfigureAwait(false); } catch (PipelineApiException) { /* branch stays unknown */ }
        var s = summaries.GetValueOrDefault(workbenchId);
        return FromDetails(d, workbenchId, s);
    }

    static Workbench FromDetails(WorkbenchDetails d, string workbenchId, WorkbenchSummary? s)
    {
        // The page's vocabulary (validation status) from 1.0's processing outcome.
        var outcome = d.Processing?.Outcome;
        var status = d.State != "ready" ? "starting"
            : outcome switch { "succeeded" => "validated", "failed" => "failed", "running" => "in_progress", _ => outcome };
        var error = d.Processing?.Error is { } p
            ? new ValidationError(p.Code ?? p.Category, p.Detail ?? p.Title, p.Cause?.Code, p.Cause?.Body?.ToJsonString()) : null;
        return new Workbench(string.IsNullOrEmpty(d.WorkbenchId) ? workbenchId : d.WorkbenchId, d.Name ?? s?.Name, s?.Owner,
            s?.UpstreamBranch, d.Type, d.UpstreamRepository, d.UpstreamRevision, s?.CreatedAt, null, null,
            new WorkbenchValidation(status, error, null), outcome == "succeeded", null, d.EditorVersion)
        {
            UpstreamBranch = s?.UpstreamBranch, ProjectDirectory = d.ProjectDirectory, VcsConnectionId = d.VcsConnectionId,
            State = d.State, LastAction = d.LastAction, LastActivityAt = s?.LastActivityAt,
        };
    }

    /// <summary>
    /// A workbench on <paramref name="branch"/>: from git (<paramref name="repositoryUrl"/> is the repo's URL) or, with
    /// <paramref name="type"/> "uvcs", from Unity Version Control (<paramref name="repositoryUrl"/> is the repository's
    /// name, such as <c>Game/Game</c>, on the organization's server). Sent with one Idempotency-Key, again after each
    /// <c>202</c> without a body (the project service was starting and nothing was created).
    /// </summary>
    /// <remarks>
    /// With <paramref name="vcsConnectionId"/>, Pipeline reaches the repo through that connection, which is what
    /// lets it publish back; without one it clones the public URL, read-only.
    /// </remarks>
    public async Task<Workbench> CreateWorkbenchAsync(string repositoryUrl, string branch, string? name = null, CancellationToken ct = default,
        string? vcsConnectionId = null, string? projectDirectory = null, string? editorVersion = null, string type = "git")
    {
        var body = new JsonObject { ["type"] = type, ["branch"] = branch, ["repo"] = repositoryUrl };
        if (!string.IsNullOrWhiteSpace(name)) body["name"] = name.Trim();
        if (!string.IsNullOrWhiteSpace(vcsConnectionId)) body["vcsConnectionId"] = vcsConnectionId.Trim();
        if (!string.IsNullOrWhiteSpace(projectDirectory)) body["projectDirectory"] = projectDirectory.Trim().Trim('/');
        if (!string.IsNullOrWhiteSpace(editorVersion)) body["editorVersion"] = editorVersion.Trim();
        var url = $"{clientBase}/workbenches";
        var a = await ReadAsync(HttpMethod.Post, url, body, "application/json", null, ct, TimeSpan.FromMinutes(10),
            Idempotent(Guid.NewGuid().ToString())).ConfigureAwait(false);
        if (a.Status is < 200 or >= 300 || a.Body.Length == 0)
            throw a.Status == 202
                ? new PipelineApiException("POST", ShortPath(url), 202, "not_ready", "the project service is still starting; create the workbench again in a minute", null, false)
                : Failure("POST", url, a.Status, a.Body);
        var d = JsonSerializer.Deserialize<WorkbenchDetails>(a.Body, Json)!;
        var created = FromDetails(d, d.WorkbenchId, null);
        return created with { BranchName = branch, UpstreamBranch = branch };
    }

    /// <summary>Delete a workbench (unpublished changes are lost). A 202 (project service starting) is waited out.</summary>
    public async Task DeleteWorkbenchAsync(string workbenchId, CancellationToken ct = default)
    {
        var url = Wb(workbenchId);
        var a = await ReadAsync(HttpMethod.Delete, url, null, "application/json", null, ct, TimeSpan.FromMinutes(6)).ConfigureAwait(false);
        if (a.Status is < 200 or >= 300 || a.Status == 202) throw Failure("DELETE", url, a.Status, a.Body);
        summaries.TryRemove(workbenchId, out _);
    }

    /// <summary>The workbench's revisions, newest first, with its head and validated revision.</summary>
    public Task<RevisionList> ListRevisionsAsync(string workbenchId, int limit = 20, CancellationToken ct = default) =>
        ReadJsonAsync<RevisionList>(HttpMethod.Get, $"{Wb(workbenchId)}/revisions?limit={limit}", ct: ct, budget: TimeSpan.FromMinutes(2));

    /// <summary>
    /// Where the workbench stands, in the page's terms: settled (with the revision reads can use) or settling,
    /// from its revisions: the head, the validated revision and the head's state.
    /// </summary>
    public async Task<WorkbenchReadiness> GetReadinessAsync(string workbenchId, CancellationToken ct = default)
    {
        var a = await SendFullAsync(HttpMethod.Get, $"{Wb(workbenchId)}/revisions?limit=1", null, null, "application/json",
            TimeSpan.FromSeconds(60), ct).ConfigureAwait(false);
        if (a.Status == 202) return new WorkbenchReadiness(workbenchId, "settling", null, null, null);   // project service starting
        if (a.Status is < 200 or >= 300) throw Failure("GET", $"{Wb(workbenchId)}/revisions", a.Status, a.Body);
        var list = JsonSerializer.Deserialize<RevisionList>(a.Body, Json)!;
        var branch = summaries.GetValueOrDefault(workbenchId)?.UpstreamBranch;
        var headState = list.Revisions?.FirstOrDefault(r => r.Revision == list.Head)?.State;
        var validated = list.ValidatedRevision;
        if (headState == "pending" || string.IsNullOrEmpty(validated))
            return new WorkbenchReadiness(workbenchId, string.IsNullOrEmpty(list.Head) ? "unknown" : "settling", branch, validated, list.Head);
        return new WorkbenchReadiness(workbenchId, "settled", branch, validated, list.Head);
    }

    /// <summary>One revision's validation, with import diagnostics.</summary>
    public Task<JsonObject> GetRevisionValidationAsync(string workbenchId, string revision, CancellationToken ct = default) =>
        ReadJsonAsync<JsonObject>(HttpMethod.Get, $"{Wb(workbenchId)}/revisions/{Uri.EscapeDataString(revision)}/validation", ct: ct, budget: TimeSpan.FromMinutes(2));

    // ── environments ────────────────────────────────────────────────────────
    // 1.0 manages one web environment per workbench itself: imports and archives are always WebGL. The page
    // still shows an environment picker, so it gets that one.

    public const string WebEnvironmentId = "webgl";

    static readonly PipelineEnvironment WebEnvironment = new(WebEnvironmentId, "WebGL", null, null, "WebGL (managed by the API)");

    public Task<IReadOnlyList<PipelineEnvironment>> ListEnvironmentsAsync(string workbenchId, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<PipelineEnvironment>>([WebEnvironment with { WorkbenchId = workbenchId }]);

    public Task<PipelineEnvironment> CreateEnvironmentAsync(string workbenchId, string platform, CancellationToken ct = default) =>
        string.Equals(platform, "WebGL", StringComparison.OrdinalIgnoreCase)
            ? Task.FromResult(WebEnvironment with { WorkbenchId = workbenchId })
            : throw new PipelineApiException("POST", "environments", 400, "platform_unsupported",
                $"the Asset Pipeline API 1.0 imports for WebGL only; there are no {platform} environments", null, false);

    // ── reads ───────────────────────────────────────────────────────────────

    string Rev(string workbenchId, string revision) => $"{Wb(workbenchId)}/revisions/{Uri.EscapeDataString(revision)}";

    /// <summary>
    /// Every page of a folder listing or a search (GET …/assets). With a revision the project service no
    /// longer holds a snapshot of (409 revision_superseded, snapshot_unavailable…), the newest one is listed instead.
    /// </summary>
    async Task<(List<AssetEntry> Items, string? Revision)> ListAssetsAsync(string workbenchId, string? revision, string query,
        int max, CancellationToken ct)
    {
        var all = new List<AssetEntry>();
        string? cursor = null, listed = null;
        var rev = revision;
        do
        {
            var url = $"{Wb(workbenchId)}/assets?limit=2000{query}" + (rev is null ? "" : "&revision=" + Uri.EscapeDataString(rev))
                      + (cursor is null ? "" : "&cursor=" + Uri.EscapeDataString(cursor));
            var a = await ReadAsync(HttpMethod.Get, url, null, "application/json", null, ct, TimeSpan.FromMinutes(6)).ConfigureAwait(false);
            if (a.Status == 409 && rev is not null && cursor is null)
            {
                rev = null;   // ask for the newest processed revision instead
                continue;
            }
            if (a.Status is < 200 or >= 300 || a.Status == 202)
                throw a.Status == 202
                    ? new PipelineApiException("GET", ShortPath(url), 202, "not_ready", "the revision isn't processed yet", null, false)
                    : Failure("GET", url, a.Status, a.Body);
            var page = JsonSerializer.Deserialize<AssetListPage>(a.Body, Json)!;
            listed ??= page.WorkbenchVersion;
            all.AddRange(page.Results ?? []);
            cursor = string.IsNullOrEmpty(page.NextCursor) ? null : page.NextCursor;
        } while (cursor is not null && all.Count < max);
        return (all, listed);
    }

    /// <summary>One level of a folder (empty or "/" for the root, which leaves Packages out).</summary>
    public async Task<FileTree> GetFileTreeAsync(string workbenchId, string revision, string folder,
        CancellationToken ct = default)
    {
        var path = folder.Trim('/');
        var (items, listed) = await ListAssetsAsync(workbenchId, revision,
            path.Length == 0 ? "" : "&path=" + Uri.EscapeDataString(path), int.MaxValue, ct).ConfigureAwait(false);
        var entries = items.Where(e => e.Path is not null)
            .Select(e => new FileTreeEntry("/" + e.Path!.TrimStart('/'), e.Type == "folder", e.Type)).ToList();
        return new FileTree(entries, listed ?? revision);
    }

    /// <summary>Search by file name (extension included) under <paramref name="folder"/>; an empty query lists every asset.</summary>
    public async Task<IReadOnlyList<SearchHit>> SearchAsync(string workbenchId, string revision, string query,
        CancellationToken ct = default, string? folder = null)
    {
        var q = $"&q={Uri.EscapeDataString(query)}&match=filename" + (string.IsNullOrEmpty(folder) ? "" : "&path=" + Uri.EscapeDataString(folder.Trim('/')));
        var (items, _) = await ListAssetsAsync(workbenchId, revision, q, 20_000, ct).ConfigureAwait(false);
        return items.Where(e => e.Path is not null)
            .Select(e => new SearchHit("/" + e.Path!.TrimStart('/'), e.Guid, e.Name, e.Type == "folder", e.Type)).ToList();
    }

    /// <summary>Paths to GUIDs at a revision (up to 500 per request). A path the revision lacks maps to null.</summary>
    public async Task<IReadOnlyList<string?>> ResolveGuidsAsync(string workbenchId, string revision, IReadOnlyList<string> paths,
        IProgress<string>? progress = null, CancellationToken ct = default)
    {
        var url = $"{Rev(workbenchId, revision)}/asset-guid";
        var found = new List<string?>();
        foreach (var chunk in paths.Chunk(500))
        {
            var batch = await ReadJsonAsync<GuidResults>(HttpMethod.Post, url,
                new { paths = chunk.Select(p => "/" + p.TrimStart('/')).ToArray() }, ct, progress).ConfigureAwait(false);
            var results = batch.Results ?? [];
            for (var i = 0; i < chunk.Length; i++) found.Add(i < results.Count ? results[i].AssetGuid : null);
        }
        return found;
    }

    public async Task<string?> ResolveGuidAsync(string workbenchId, string revision, string path,
        IProgress<string>? progress = null, CancellationToken ct = default) =>
        (await ResolveGuidsAsync(workbenchId, revision, [path], progress, ct).ConfigureAwait(false))[0];

    /// <summary>An asset's facts (path, hashes, size) at a revision.</summary>
    public async Task<AssetInfo> GetAssetAsync(string workbenchId, string revision, string guid,
        CancellationToken ct = default)
    {
        var url = $"{Rev(workbenchId, revision)}/assets";
        var batch = await ReadJsonAsync<AssetBatch>(HttpMethod.Post, url, new { guids = new[] { guid } }, ct).ConfigureAwait(false);
        var r = batch.Results?.FirstOrDefault();
        if (r?.Asset is not { } a)
            throw new PipelineApiException("POST", ShortPath(url), 404, r?.Error?.Code ?? "not_found",
                r?.Error?.Detail ?? $"revision {revision} has no asset {guid}", null, false);
        return new AssetInfo("/" + (a.Path ?? "").TrimStart('/'), a.Guid ?? guid, a.Name, a.Type == "folder", a.FileHash, a.MetafileHash,
            a.FileSize, revision, a.Timestamp);
    }

    /// <summary>A file's bytes by path, at the newest processed revision (1.0 reads files at no other).</summary>
    public Task<byte[]> GetFileAsync(string workbenchId, string revision, string path,
        IProgress<string>? progress = null, CancellationToken ct = default) =>
        ReadBytesAsync($"{Wb(workbenchId)}/files/{Segment(path)}", progress, ct);

    /// <summary>An asset's source file by GUID, at the newest processed revision.</summary>
    public Task<byte[]> GetSourceAsync(string workbenchId, string guid, IProgress<string>? progress = null, CancellationToken ct = default) =>
        ReadBytesAsync($"{Wb(workbenchId)}/assets/{guid}/source", progress, ct);

    /// <summary>The asset's .meta (YAML bytes), at the newest processed revision.</summary>
    public Task<byte[]> GetMetaAsync(string workbenchId, string revision, string guid,
        IProgress<string>? progress = null, CancellationToken ct = default) =>
        ReadBytesAsync($"{Wb(workbenchId)}/assets/{guid}/meta", progress, ct);

    /// <summary>The assets an asset refers to directly (from its YAML and .meta).</summary>
    public Task<JsonObject> GetReferencesAsync(string workbenchId, string guid, CancellationToken ct = default) =>
        ReadJsonAsync<JsonObject>(HttpMethod.Get, $"{Wb(workbenchId)}/assets/{guid}/references", ct: ct);

    /// <summary>
    /// A 2D image of the asset (PNG, JPEG…), or null when it has none (a prefab's small thumbnail: 409
    /// no_preview). <paramref name="size"/> large is made by com.unity.pipeline's preview importer; small is
    /// the Editor's thumbnail. The environment id is kept for the page's routes and not sent.
    /// </summary>
    public async Task<byte[]?> GetPreviewAsync(string workbenchId, string environmentId, string revision,
        string guid, IProgress<string>? progress = null, CancellationToken ct = default, string size = "large")
    {
        var url = $"{Wb(workbenchId)}/assets/{guid}/thumbnail?size={size}";
        var a = await ReadAsync(HttpMethod.Get, url, null, "image/*, application/octet-stream, application/json", progress, ct).ConfigureAwait(false);
        if (a.Status == 200 && a.Body.Length > 0) return a.Body;
        if (a.Status == 202) return null;   // still rendering after the budget
        var failure = Failure("GET", url, a.Status, a.Body);
        if (failure.CauseCode == "no_preview" || failure.Code == "no_preview") return null;
        // A large image the preview importer couldn't make, or made no png for (404 "Artifact 'png' not found"):
        // the Editor's own thumbnail may still exist.
        if (size == "large" && a.Status is 404 or 409 or 422 or 500)
            return await GetPreviewAsync(workbenchId, environmentId, revision, guid, progress, ct, "small").ConfigureAwait(false);
        throw failure;
    }

    /// <summary>A binary glTF model (GLB) of the asset.</summary>
    public Task<byte[]> GetPreview3dAsync(string workbenchId, string guid, IProgress<string>? progress = null, CancellationToken ct = default) =>
        ReadBytesAsync($"{Wb(workbenchId)}/assets/{guid}/preview-3d", progress, ct);

    // ── imports and content archives (WebGL, the asset's own importer) ──────

    static string GuidOf(string address)
    {
        // G:{guid}, or T:{guid}+{importer type} as the page still writes them.
        var rest = address.Length > 2 && address[1] == ':' ? address[2..] : address;
        var plus = rest.IndexOf('+');
        return plus < 0 ? rest : rest[..plus];
    }

    /// <summary>
    /// The import manifest of the asset in <paramref name="address"/> (its result and artifact names), at the
    /// newest processed revision, in the WebGL environment the API manages. 1.0 imports with the asset's own
    /// importer: a T: address naming another importer is refused.
    /// </summary>
    public async Task<ImportSlot> RequestImportAsync(string workbenchId, string environmentId, string revision,
        string address, IProgress<string>? progress = null, CancellationToken ct = default)
    {
        if (address.StartsWith("T:", StringComparison.Ordinal) && address.Contains('+'))
            return new ImportSlot(null, new BatchItemError("importer_not_selectable",
                "The Asset Pipeline API 1.0 imports with the asset's own importer only (G:). A content archive comes from \"Preview in player\"."));
        var url = $"{Wb(workbenchId)}/assets/{GuidOf(address)}/import";
        var a = await ReadAsync(HttpMethod.Get, url, null, "application/json", progress, ct).ConfigureAwait(false);
        if (a.Status is >= 200 and < 300 && a.Status != 202)
            return new ImportSlot(JsonDocument.Parse(a.Body).RootElement.Clone(), null);
        var failure = a.Status == 202
            ? new PipelineApiException("GET", ShortPath(url), 202, "not_ready", "the import is still running", null, false)
            : Failure("GET", url, a.Status, a.Body);
        return new ImportSlot(null, new BatchItemError(failure.CauseCode ?? failure.Code ?? $"http_{a.Status}", failure.Detail ?? failure.Message));
    }

    /// <summary>One artifact of the asset's import, by the name its manifest lists ("" is the primary one).</summary>
    public Task<byte[]> GetImportArtifactAsync(string workbenchId, string environmentId, string revision,
        string address, string name, IProgress<string>? progress = null, CancellationToken ct = default) =>
        ReadBytesAsync(string.IsNullOrEmpty(name)
            ? $"{Wb(workbenchId)}/assets/{GuidOf(address)}/import/artifact"
            : $"{Wb(workbenchId)}/assets/{GuidOf(address)}/import/artifacts/{Uri.EscapeDataString(name)}", progress, ct);

    /// <summary>
    /// The asset as a Unity content archive (.ca) for WebGL, made by com.unity.pipeline's scene preview
    /// importer. The first request for an asset can take minutes; the 202s are waited out.
    /// </summary>
    public Task<byte[]> GetContentArchiveAsync(string workbenchId, string guid, IProgress<string>? progress = null,
        CancellationToken ct = default) =>
        ReadBytesAsync($"{Wb(workbenchId)}/assets/{guid}/content-archive", progress, ct, TimeSpan.FromMinutes(20));

    // ── writes ──────────────────────────────────────────────────────────────
    // Bytes go up first (…/uploads/{id}); one commit (…/changes) then saves, deletes, moves and makes folders.
    // Every commit is a new workbench revision, which the project service validates. Nothing here pushes to
    // git: that's Publish.

    const int MaxUploadBytes = 29_360_128;   // 28 MiB per upload

    /// <summary>Upload one file's bytes; the handle goes in a save change.</summary>
    public async Task<string> UploadAsync(string workbenchId, byte[] content, CancellationToken ct = default)
    {
        if (content.Length > MaxUploadBytes)
            throw new PipelineApiException("PUT", "uploads", 413, "file_too_large", $"{content.Length:N0} bytes: the API takes at most 28 MiB per file", null, false);
        var url = $"{Wb(workbenchId)}/uploads/{Guid.NewGuid()}";
        var a = await ReadAsync(HttpMethod.Put, url, null, "application/json", null, ct, TimeSpan.FromMinutes(6),
            content: () => new ByteArrayContent(content) { Headers = { ContentType = new MediaTypeHeaderValue("application/octet-stream") } },
            timeout: TimeSpan.FromMinutes(3)).ConfigureAwait(false);
        if (a.Status is < 200 or >= 300 || a.Status == 202) throw Failure("PUT", url, a.Status, a.Body);
        return JsonSerializer.Deserialize<UploadResult>(a.Body, Json)!.UploadHandle;
    }

    /// <summary>
    /// One commit of <paramref name="changes"/>. Waits out a starting project service (202) and another write in
    /// progress (409 transaction_exists), then returns the new revision (or the one that already had the changes).
    /// </summary>
    public async Task<CommitResult> CommitChangesAsync(string workbenchId, IReadOnlyList<object> changes, string? message,
        CancellationToken ct = default)
    {
        var url = $"{Wb(workbenchId)}/changes";
        object body = message is null ? new { changes } : new { message, changes };
        var deadline = DateTime.UtcNow + TimeSpan.FromMinutes(5);
        while (true)
        {
            var a = await ReadAsync(HttpMethod.Post, url, body, "application/json", null, ct, TimeSpan.FromMinutes(6),
                timeout: TimeSpan.FromMinutes(5)).ConfigureAwait(false);
            if (a.Status is >= 200 and < 300 && a.Status != 202) return JsonSerializer.Deserialize<CommitResult>(a.Body, Json)!;
            var failure = Failure("POST", url, a.Status, a.Body);
            if (a.Status == 409 && failure.CauseCode == "transaction_exists" && DateTime.UtcNow < deadline)
            {
                await Task.Delay(a.RetryAfter ?? TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
                continue;
            }
            throw failure;
        }
    }

    /// <summary>The folders from <c>Assets/…</c> down to <paramref name="folder"/>, outermost first (a folder that exists changes nothing).</summary>
    static IEnumerable<string> FoldersDownTo(string folder)
    {
        var parts = folder.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 2; i <= parts.Length; i++) yield return string.Join('/', parts[..i]);
    }

    /// <summary>Add or overwrite files, creating missing folders, in one commit. Returns the new revision.</summary>
    public async Task<string> SaveFilesAsync(string workbenchId, string baseRevision, string branch,
        IReadOnlyList<(string Path, byte[] Content)> files, string? message = null, CancellationToken ct = default)
    {
        var changes = new List<object>();
        foreach (var folder in files.SelectMany(f => FoldersDownTo(Path.GetDirectoryName(f.Path)!.Replace('\\', '/'))).Distinct())
            changes.Add(new { type = "folder", path = folder });
        foreach (var (path, content) in files)
            changes.Add(new { type = "save", path = path.Trim('/'), uploadHandle = await UploadAsync(workbenchId, content, ct).ConfigureAwait(false) });
        return Revision(await CommitChangesAsync(workbenchId, changes, message, ct).ConfigureAwait(false));
    }

    /// <summary>Delete files (their .meta goes with them). Returns the new revision.</summary>
    public async Task<string> DeleteFilesAsync(string workbenchId, IReadOnlyList<string> paths, string? message = null, CancellationToken ct = default) =>
        Revision(await CommitChangesAsync(workbenchId, paths.Select(p => (object)new { type = "delete", path = p.Trim('/') }).ToList(), message, ct)
            .ConfigureAwait(false));

    /// <summary>Rename or move one asset, keeping its GUID (the .meta moves with it). Returns the new revision.</summary>
    public async Task<string> MoveAsync(string workbenchId, string baseRevision, string branch, string from, string to,
        string? message = null, CancellationToken ct = default)
    {
        var changes = FoldersDownTo(Path.GetDirectoryName(to)!.Replace('\\', '/')).Select(f => (object)new { type = "folder", path = f }).ToList();
        changes.Add(new { type = "move", path = from.Trim('/'), to = to.Trim('/') });
        return Revision(await CommitChangesAsync(workbenchId, changes, message ?? $"Move {from} to {to}", ct).ConfigureAwait(false));
    }

    /// <summary>The changes a publish would send (path, kind).</summary>
    public Task<JsonObject> ListPendingChangesAsync(string workbenchId, CancellationToken ct = default, int limit = 500,
        TimeSpan? budget = null) =>
        ReadJsonAsync<JsonObject>(HttpMethod.Get, $"{Wb(workbenchId)}/pending-changes?limit={limit}", ct: ct, budget: budget);

    /// <summary>
    /// Take in what the upstream branch gained (POST …/pulls). <paramref name="onConflict"/> settles files
    /// changed on both sides (keepUpstream / keepWorkbench); without it such files refuse the pull (409
    /// pull_conflict). Returns the answer as text.
    /// </summary>
    public async Task<(int Status, string Body)> SyncWorkbenchAsync(string workbenchId, IProgress<string>? progress = null,
        CancellationToken ct = default, string? onConflict = null)
    {
        var url = $"{Wb(workbenchId)}/pulls";
        object body = onConflict is null ? new { } : new { onConflict };
        var a = await ReadAsync(HttpMethod.Post, url, body, "application/json", progress, ct, TimeSpan.FromMinutes(10),
            Idempotent(Guid.NewGuid().ToString()), timeout: TimeSpan.FromMinutes(10)).ConfigureAwait(false);
        if (a.Status is < 200 or >= 300) throw Failure("POST", url, a.Status, a.Body);
        return (a.Status, System.Text.Encoding.UTF8.GetString(a.Body));
    }

    /// <summary>
    /// Publish the workbench's changes to its branch (POST …/publishes). When the branch moved on (409
    /// publish_conflict), publishes on a new branch instead and says "drafted"; waits out a head still being
    /// validated (publish_gate_closed) and another publish (operation_in_progress).
    /// </summary>
    /// <summary>
    /// Publish the workbench to the branch it was made from; on <c>publish_conflict</c>, on a new branch instead.
    /// <paramref name="branchName"/> publishes on that new branch from the start (publishOnBranch), leaving the source branch alone.
    /// </summary>
    public async Task<PublishResult> PublishAsync(string workbenchId, string? message = null,
        IProgress<string>? progress = null, CancellationToken ct = default, string? branchName = null)
    {
        var url = $"{Wb(workbenchId)}/publishes";
        var onBranch = !string.IsNullOrWhiteSpace(branchName);
        var deadline = DateTime.UtcNow + TimeSpan.FromMinutes(15);
        while (true)
        {
            var body = new JsonObject();
            if (message is not null) body["message"] = message;
            if (onBranch) body["publishOnBranch"] = true;
            if (onBranch && !string.IsNullOrWhiteSpace(branchName)) body["branchName"] = branchName.Trim();
            var a = await ReadAsync(HttpMethod.Post, url, body, "application/json", progress, ct, TimeSpan.FromMinutes(6),
                timeout: TimeSpan.FromMinutes(15)).ConfigureAwait(false);
            var text = System.Text.Encoding.UTF8.GetString(a.Body);
            if (a.Status is >= 200 and < 300 && a.Status != 202) return new PublishResult(onBranch ? "drafted" : "published", a.Status, text);
            var failure = Failure("POST", url, a.Status, a.Body);
            if (a.Status == 409 && failure.CauseCode == "publish_conflict" && !onBranch)
            {
                progress?.Report("the branch has new changes: publishing on a new branch");
                onBranch = true;
                continue;
            }
            if (a.Status == 409 && failure.CauseCode is "publish_gate_closed" or "operation_in_progress" && DateTime.UtcNow < deadline)
            {
                progress?.Report($"{failure.CauseCode}: waiting");
                await Task.Delay(a.RetryAfter ?? TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
                continue;
            }
            throw failure;
        }
    }

    static string Revision(CommitResult r) =>
        r.RevisionId ?? throw new InvalidOperationException("the commit answered without a revision");
}

public sealed class ValidationFailedException(ValidationError? error)
    : Exception($"validation failed: {error?.Category}: {error?.Message}")
{
    public ValidationError? Error { get; } = error;
}
