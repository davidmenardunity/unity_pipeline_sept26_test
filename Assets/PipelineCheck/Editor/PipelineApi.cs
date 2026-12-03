using System;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;

namespace Unity.Pipeline.Project.PipelineCheck.Editor
{
    /// <summary>
    /// The few Asset Pipeline API 1.0 calls the check makes, signed in as whoever is signed in to this Editor:
    /// the Editor's access token is exchanged for a Unity Services token, as the Explorer does with a pasted
    /// one. Nothing is stored. Await it from the main thread: the Editor's token is read there.
    /// </summary>
    public sealed class PipelineApi : IDisposable
    {
        public const string Host = "https://services.api.unity.com";
        const string ExchangeUrl = "https://services.unity.com/api/auth/v1/genesis-token-exchange/unity";

        readonly HttpClient http = new HttpClient { Timeout = TimeSpan.FromMinutes(3) };
        readonly string baseUrl;
        string token;
        DateTime tokenUntil;

        public PipelineApi(string organizationId, string projectId)
        {
            baseUrl = $"{Host}/api/asset-pipeline/v1/organizations/{Uri.EscapeDataString(organizationId.Trim())}/projects/{Uri.EscapeDataString(projectId.Trim())}";
        }

        public void Dispose() => http.Dispose();

        public string WorkbenchUrl(string workbenchId) => $"{baseUrl}/workbenches/{Uri.EscapeDataString(workbenchId)}";

        // ── calls ──────────────────────────────────────────────────────────────

        /// <summary>
        /// POST …/workbenches for a git workbench. A 202 with no body means the project service is starting and
        /// nothing was made: it's sent again with the same Idempotency-Key until a workbench comes back.
        /// </summary>
        public async Task<WorkbenchDto> CreateWorkbenchAsync(string repositoryUrl, string branch, string name,
            Action<string> log, CancellationToken ct)
        {
            var body = JsonUtility.ToJson(new CreateWorkbenchBody { type = "git", repo = repositoryUrl, branch = branch, name = name });
            var key = Guid.NewGuid().ToString();
            var deadline = DateTime.UtcNow + TimeSpan.FromMinutes(15);
            var said = false;
            while (true)
            {
                var a = await SendAsync(HttpMethod.Post, $"{baseUrl}/workbenches", body, ct, key);
                if (a.Status == 202 && a.Body.Length == 0)
                {
                    if (DateTime.UtcNow > deadline) throw new PipelineCheckException("the project service didn't start within 15 minutes, so no workbench was made");
                    if (!said) log?.Invoke("The project service is starting; asking again until it makes the workbench.");
                    said = true;
                    await Task.Delay(a.Wait(5), ct);
                    continue;
                }
                a.ThrowIfFailed("POST …/workbenches");
                return JsonUtility.FromJson<WorkbenchDto>(a.Text);
            }
        }

        /// <summary>GET …/workbenches/{id}; null while the project service is starting (202).</summary>
        public async Task<WorkbenchDto> GetWorkbenchAsync(string workbenchId, CancellationToken ct)
        {
            var a = await SendAsync(HttpMethod.Get, WorkbenchUrl(workbenchId), null, ct);
            if (a.Status == 202) return null;
            a.ThrowIfFailed("GET …/workbenches/{id}");
            return JsonUtility.FromJson<WorkbenchDto>(a.Text);
        }

        /// <summary>GET …/revisions?limit=1: the head and the validated revision; null while starting (202).</summary>
        public async Task<RevisionListDto> GetRevisionsAsync(string workbenchId, CancellationToken ct)
        {
            var a = await SendAsync(HttpMethod.Get, $"{WorkbenchUrl(workbenchId)}/revisions?limit=1", null, ct);
            if (a.Status == 202) return null;
            a.ThrowIfFailed("GET …/revisions");
            return JsonUtility.FromJson<RevisionListDto>(a.Text);
        }

        /// <summary>GET …/pending-changes: what a publish would send (up to <paramref name="limit"/>); null while starting (202).</summary>
        public async Task<PendingChangeDto[]> ListPendingChangesAsync(string workbenchId, int limit, CancellationToken ct)
        {
            var a = await SendAsync(HttpMethod.Get, $"{WorkbenchUrl(workbenchId)}/pending-changes?limit={limit}", null, ct);
            if (a.Status == 202) return null;
            a.ThrowIfFailed("GET …/pending-changes");
            return JsonUtility.FromJson<PendingChangeListDto>(a.Text)?.changes ?? Array.Empty<PendingChangeDto>();
        }

        /// <summary>GET …/files/{path} at the head: the answer as it came (a 202 is waited out, up to a minute).</summary>
        public async Task<ApiAnswer> GetFileAsync(string workbenchId, string path, CancellationToken ct)
        {
            var url = $"{WorkbenchUrl(workbenchId)}/files/{Uri.EscapeDataString(path.Trim('/'))}";
            var deadline = DateTime.UtcNow + TimeSpan.FromMinutes(1);
            while (true)
            {
                var a = await SendAsync(HttpMethod.Get, url, null, ct, accept: "*/*");
                if (a.Status != 202 || a.Body.Length > 0 || DateTime.UtcNow > deadline) return a;
                await Task.Delay(a.Wait(2), ct);
            }
        }

        /// <summary>One GET …/assets/{guid}/content-archive, as answered: 200 with the bytes, 202 while it's being made, or an error.</summary>
        public Task<ApiAnswer> RequestContentArchiveAsync(string workbenchId, string guid, CancellationToken ct) =>
            SendAsync(HttpMethod.Get, $"{WorkbenchUrl(workbenchId)}/assets/{Uri.EscapeDataString(guid)}/content-archive", null, ct, accept: "*/*");

        public async Task DeleteWorkbenchAsync(string workbenchId, CancellationToken ct)
        {
            var a = await SendAsync(HttpMethod.Delete, WorkbenchUrl(workbenchId), null, ct);
            a.ThrowIfFailed("DELETE …/workbenches/{id}");
        }

        // ── transport ──────────────────────────────────────────────────────────

        async Task<ApiAnswer> SendAsync(HttpMethod method, string url, string json, CancellationToken ct,
            string idempotencyKey = null, string accept = "application/json")
        {
            for (var attempt = 0; ; attempt++)
            {
                using (var request = new HttpRequestMessage(method, url))
                {
                    request.Headers.Accept.ParseAdd(accept);
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await TokenAsync(ct));
                    if (idempotencyKey != null) request.Headers.TryAddWithoutValidation("Idempotency-Key", idempotencyKey);
                    if (json != null) request.Content = new StringContent(json, Encoding.UTF8, "application/json");
                    using (var response = await http.SendAsync(request, ct))
                    {
                        var answer = new ApiAnswer(method.Method, url, (int)response.StatusCode,
                            await response.Content.ReadAsByteArrayAsync(),
                            response.Headers.RetryAfter?.Delta,
                            response.Headers.TryGetValues("X-Request-ID", out var ids) ? string.Join(",", ids) : null);
                        // The exchanged token can lapse during a long wait: exchange again once.
                        if (answer.Status == 401 && attempt == 0)
                        {
                            token = null;
                            continue;
                        }
                        return answer;
                    }
                }
            }
        }

        async Task<string> TokenAsync(CancellationToken ct)
        {
            if (token != null && DateTime.UtcNow < tokenUntil) return token;
            var genesis = CloudProjectSettings.accessToken;
            if (string.IsNullOrEmpty(genesis))
                throw new PipelineCheckException("this Editor isn't signed in to a Unity account: sign in from the account menu, then run the check again");
            using (var request = new HttpRequestMessage(HttpMethod.Post, ExchangeUrl))
            {
                request.Content = new StringContent(JsonUtility.ToJson(new ExchangeBody { token = genesis }), Encoding.UTF8, "application/json");
                using (var response = await http.SendAsync(request, ct))
                {
                    if (!response.IsSuccessStatusCode)
                        throw new PipelineCheckException($"the Unity Services token exchange refused this Editor's sign-in ({(int)response.StatusCode}): sign out and in again from the account menu");
                    var exchanged = JsonUtility.FromJson<ExchangeBody>(await response.Content.ReadAsStringAsync()).token;
                    if (string.IsNullOrEmpty(exchanged)) throw new PipelineCheckException("the token exchange answered without a token");
                    token = exchanged;
                    // Exchanged tokens are short-lived; ask for a new one well before it could lapse.
                    tokenUntil = DateTime.UtcNow + TimeSpan.FromMinutes(8);
                    return token;
                }
            }
        }

        [Serializable] class ExchangeBody { public string token; }

        [Serializable]
        class CreateWorkbenchBody
        {
            public string type;
            public string repo;
            public string branch;
            public string name;
        }
    }

    /// <summary>One answer from the API.</summary>
    public sealed class ApiAnswer
    {
        public readonly string Method;
        public readonly string Url;
        public readonly int Status;
        public readonly byte[] Body;
        public readonly TimeSpan? RetryAfter;
        public readonly string RequestId;

        public ApiAnswer(string method, string url, int status, byte[] body, TimeSpan? retryAfter, string requestId)
        {
            Method = method;
            Url = url;
            Status = status;
            Body = body ?? Array.Empty<byte>();
            RetryAfter = retryAfter;
            RequestId = requestId;
        }

        public bool Succeeded => Status >= 200 && Status < 300;
        public string Text => Encoding.UTF8.GetString(Body);

        /// <summary>How long to wait before asking again: the Retry-After the API sent, kept between 1 and 30 s.</summary>
        public TimeSpan Wait(int fallbackSeconds) =>
            TimeSpan.FromSeconds(Mathf.Clamp((float)(RetryAfter?.TotalSeconds ?? fallbackSeconds), 1, 30));

        /// <summary>The problem+json body, or null when the body isn't one.</summary>
        public ProblemDto Problem()
        {
            if (Succeeded || Body.Length == 0) return null;
            try { return JsonUtility.FromJson<ProblemDto>(Text); }
            catch (ArgumentException) { return null; }
        }

        public void ThrowIfFailed(string call)
        {
            if (!Succeeded) throw new PipelineCheckException($"{call} answered {Describe()}");
        }

        /// <summary>The status, the most specific code and detail in the body, and the request id.</summary>
        public string Describe()
        {
            var p = Problem();
            var text = p?.Describe() ?? (Body.Length == 0 ? "(no body)" : Truncate(Text, 400));
            var requestId = !string.IsNullOrEmpty(p?.requestId) ? p.requestId : RequestId;
            return $"{Status}: {text}" + (string.IsNullOrEmpty(requestId) ? "" : $" (requestId {requestId})");
        }

        static string Truncate(string s, int max) => s.Length <= max ? s : s.Substring(0, max) + "…";
    }

    public sealed class PipelineCheckException : Exception
    {
        public PipelineCheckException(string message) : base(message) { }
    }

    // ── the API's JSON, as far as the check reads it (JsonUtility: absent objects come back empty, not null) ──

    [Serializable]
    public class WorkbenchDto
    {
        public string workbenchId;
        public string name;
        public string state;
        public string editorVersion;
        public string upstreamRevision;
        public string upstreamRepository;
        public string projectDirectory;
        public ProcessingDto processing;
    }

    [Serializable]
    public class PendingChangeListDto
    {
        public PendingChangeDto[] changes;
    }

    [Serializable]
    public class PendingChangeDto
    {
        public string path;
        public string kind;
    }

    [Serializable]
    public class ProcessingDto
    {
        public string outcome;
        public ProblemDto error;
    }

    [Serializable]
    public class RevisionListDto
    {
        public string head;
        public string validatedRevision;
        public RevisionDto[] revisions;

        public RevisionDto Head()
        {
            if (revisions == null) return null;
            foreach (var r in revisions)
                if (r != null && r.revision == head) return r;
            return null;
        }
    }

    [Serializable]
    public class RevisionDto
    {
        public string revision;
        public string state;
        public ProblemDto error;
    }

    [Serializable]
    public class ProblemDto
    {
        public string title;
        public string detail;
        public string code;
        public string category;
        public string service;
        public string requestId;
        public int status;
        public CauseDto cause;

        public bool IsEmpty => string.IsNullOrEmpty(title) && string.IsNullOrEmpty(detail) && string.IsNullOrEmpty(code)
                               && (cause == null || string.IsNullOrEmpty(cause.code));

        /// <summary>The project service's own code and detail when there is one (that's what explains it), else the outer ones.</summary>
        public string Describe()
        {
            var innerCode = cause?.body != null && !string.IsNullOrEmpty(cause.body.code) ? cause.body.code : cause?.code;
            var innerDetail = cause?.body?.detail;
            var c = !string.IsNullOrEmpty(innerCode) ? innerCode : !string.IsNullOrEmpty(code) ? code : category;
            var d = !string.IsNullOrEmpty(innerDetail) ? innerDetail : !string.IsNullOrEmpty(detail) ? detail : title;
            return string.IsNullOrEmpty(c) ? d : $"{c}: {d}";
        }
    }

    [Serializable]
    public class CauseDto
    {
        public int status;
        public string code;
        public CauseBodyDto body;
    }

    [Serializable]
    public class CauseBodyDto
    {
        public string code;
        public string detail;
        public string title;
        public string disposition;
    }
}
