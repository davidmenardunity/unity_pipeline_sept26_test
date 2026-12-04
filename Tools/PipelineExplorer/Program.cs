using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using Microsoft.AspNetCore.DataProtection;
using Pipeline.Client;

// Pipeline Explorer: a small local web app for trying the Unity Asset Pipeline Client API 1.0
// (Tools/openapi/asset-pipeline-client-1.0.yaml). The server holds the token (a user's, or a
// service account's key, exchanged for a project token) and calls the API through the repo's
// typed client; the page only talks to this server, on 127.0.0.1.

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls(builder.Configuration["urls"] ?? "http://127.0.0.1:5280");
builder.Services.AddSingleton<Pipelines>();
// The keys that encrypt the saved sign-in live with it (see Pipelines.StateDir), protected by Windows for this user.
builder.Services.AddDataProtection().SetApplicationName("PipelineExplorer")
    .PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(Pipelines.StateDir, "keys")))
    .ProtectKeysWithDpapi();
// Dropped files go through this server: allow assets bigger than the 30 MB default.
const long MaxUpload = 512L * 1024 * 1024;
builder.WebHost.ConfigureKestrel(k => k.Limits.MaxRequestBodySize = MaxUpload);
builder.Services.Configure<Microsoft.AspNetCore.Http.Features.FormOptions>(o => o.MultipartBodyLengthLimit = MaxUpload);
var app = builder.Build();

// Only this machine's browser, and only pages that send our header (a plain
// cross-site form or fetch can't), so other sites can't drive the API with your token.
app.Use(async (ctx, next) =>
{
    if (ctx.Request.Host.Host is not ("localhost" or "127.0.0.1"))
    {
        ctx.Response.StatusCode = 403;
        return;
    }
    if (ctx.Request.Path.StartsWithSegments("/api") && ctx.Request.Headers["X-Pipeline-Explorer"] != "1")
    {
        ctx.Response.StatusCode = 403;
        await ctx.Response.WriteAsJsonAsync(new { error = "missing X-Pipeline-Explorer header" });
        return;
    }
    // The page names the operation a request belongs to, so the pipeline calls it causes can be grouped under it.
    var op = ctx.Request.Headers["X-Op"].ToString();
    Operation.Current.Value = op.Length is > 0 and <= 40 ? op : null;
    try
    {
        await next();
    }
    catch (Exception e) when (!ctx.Response.HasStarted && e is PipelineApiException or ValidationFailedException
                                  or TimeoutException or InvalidOperationException or NotConfiguredException)
    {
        var api = e as PipelineApiException;
        ctx.Response.StatusCode = e is NotConfiguredException ? 409 : api is { Status: > 0 } ? api.Status : 502;
        await ctx.Response.WriteAsJsonAsync(new
        {
            error = e.Message,
            status = api?.Status,
            code = api?.Code,
            detail = api?.Detail,
            requestId = api?.RequestId,
            vpn = api?.IsVpnBlock,
            causeCode = api?.CauseCode,
            causeDetail = api?.CauseDetail,
            terminal = api?.IsTerminal,
            bugReport = api?.BugReport,
        });
    }
});

app.UseDefaultFiles();
// Revalidate the page's files on every load, so a rebuilt app is never run from a stale cache.
app.UseStaticFiles(new StaticFileOptions
{
    OnPrepareResponse = f => f.Context.Response.Headers.CacheControl = "no-cache",
});

// The Scene Preview WebGL player, served from the Unity project's build folder (not copied into the
// repo), at /player. Unity compresses its build files (.br or .gz): serve them with the matching
// Content-Encoding and the type of the file inside, which is what the Unity loader expects.
var playerDir = WebGlPlayer.FindBuild(app.Environment.ContentRootPath);
// The level editor's runtime (LevelEditor_WebGL build profile), at /level-player.
var levelPlayerDir = WebGlPlayer.FindBuild(app.Environment.ContentRootPath, WebGlPlayer.LevelEditorFolder, "PIPELINE_EXPLORER_LEVEL_PLAYER");
// The scene viewer's runtime (SceneViewer_WebGL build profile), at /scene-player.
var scenePlayerDir = WebGlPlayer.FindBuild(app.Environment.ContentRootPath, WebGlPlayer.SceneViewerFolder, "PIPELINE_EXPLORER_SCENE_PLAYER");
// The co-authoring runtime (CoAuthoring_WebGL build profile: the level editor with presence), at /coauthor-player.
var coauthorPlayerDir = WebGlPlayer.FindBuild(app.Environment.ContentRootPath, WebGlPlayer.CoAuthoringFolder, "PIPELINE_EXPLORER_COAUTHOR_PLAYER");
foreach (var (dir, at) in new[] { (playerDir, "/player"), (levelPlayerDir, "/level-player"), (scenePlayerDir, "/scene-player"), (coauthorPlayerDir, "/coauthor-player") })
{
    if (dir is null) continue;
    var types = new Microsoft.AspNetCore.StaticFiles.FileExtensionContentTypeProvider();
    foreach (var ext in (string[])[".br", ".gz", ".unityweb", ".data", ".symbols.json"]) types.Mappings[ext] = "application/octet-stream";
    types.Mappings[".wasm"] = "application/wasm";
    app.UseStaticFiles(new StaticFileOptions
    {
        FileProvider = new Microsoft.Extensions.FileProviders.PhysicalFileProvider(dir),
        RequestPath = at,
        ContentTypeProvider = types,
        OnPrepareResponse = f =>
        {
            var headers = f.Context.Response.Headers;
            headers.CacheControl = "no-cache";
            var name = f.File.Name;
            var encoding = name.EndsWith(".br") ? "br" : name.EndsWith(".gz") ? "gzip" : null;
            if (encoding is null) return;
            headers.ContentEncoding = encoding;
            var inner = name[..name.LastIndexOf('.')];
            f.Context.Response.ContentType = inner.EndsWith(".js") ? "application/javascript"
                : inner.EndsWith(".wasm") ? "application/wasm" : "application/octet-stream";
        },
    });
}

var api = app.MapGroup("/api");

// ── config and project service ──────────────────────────────────────────────

api.MapGet("/config", (Pipelines p) => p.Describe());

// A bearer token pasted in the page. Kept in this process's memory only: never written to disk,
// never sent back (the page only learns its kind and expiry).
api.MapPost("/token", (Pipelines p, PastedToken body) =>
{
    var token = Pipelines.CleanToken(body.Token);
    if (token.Length == 0) return Results.BadRequest(new { error = "paste a bearer token" });
    if (TokenInfo.Inspect(token).Kind == "unknown")
        return Results.BadRequest(new { error = "that doesn't look like a bearer token (a user JWT starts with eyJ, a service account bearer with unity_sa_bt.)" });
    p.SetToken(token);
    return Results.Ok(p.Describe());
});

// Sign in as a service account with its key id and secret (Unity Cloud > Administration > Service accounts).
// The client trades it at the token exchange for a project token (one hour, renewed as needed); the account
// needs a role on the project. Saved like a pasted token: encrypted, never sent back to the page.
api.MapPost("/service-account", (Pipelines p, ServiceAccountKey body) =>
{
    var token = PipelineConfig.ServiceAccountKey(body.KeyId ?? "", body.Secret ?? "");
    if (token.Length == 0) return Results.BadRequest(new { error = "give the service account's key id and its secret key" });
    if ((body.KeyId ?? "").Contains(':')) return Results.BadRequest(new { error = "a key id can't contain ':'" });
    p.SetToken(token);
    return Results.Ok(p.Describe());
});

// Diagnostics for a service account: exchanges its key now and shows what was asked and the claims of the token
// it got (never the token or the key), to tell whether the exchange gave a project token.
api.MapGet("/service-account/exchange", async (Pipelines p, CancellationToken ct) =>
{
    var c = p.Default;
    if (!c.IsServiceAccount) return Results.BadRequest(new { error = "not signed in with a service account" });
    try
    {
        var x = await c.ExchangeNowAsync(ct);
        return x is { } e ? Results.Ok(new { url = e.Url, claims = e.Claims }) : Results.Ok(new { url = (string?)null });
    }
    catch (PipelineApiException e) { return Results.Json(new { error = e.Message, status = e.Status, requestId = e.RequestId }, statusCode: 502); }
});

// Forget the pasted token and go back to the one in the config file, if any.
api.MapDelete("/token", (Pipelines p) =>
{
    p.SetToken(null);
    return p.Describe();
});

// A second token, for Collaboration (annotations) only: it doesn't accept the pipeline's Genesis tokens.
// Kept like the first one (encrypted for this Windows user), and never sent back.
api.MapPost("/collab-token", async (Pipelines p, PastedToken body, CancellationToken ct) =>
{
    // A token for comments is a user's: with a service account signed in, it would mix two identities.
    if (p.Default.IsServiceAccount)
        return Results.Conflict(new { error = "signed in with a service account: comments use the service account too. Sign in with a user token to use a token for comments." });
    var token = Pipelines.CleanToken(body.Token);
    if (token.Length == 0) return Results.BadRequest(new { error = "paste a bearer token" });
    // A Genesis access token is opaque (not a JWT): take any single token of a plausible length.
    if (token.Length < 20 || token.Any(char.IsWhiteSpace))
        return Results.BadRequest(new { error = "that doesn't look like a token (one word, at least 20 characters)" });
    // An opaque Genesis token is exchanged for a JWT on each use: check now that it can be.
    if (!token.StartsWith("eyJ", StringComparison.Ordinal) && !await p.Default.CanExchangeGenesisAsync(token, ct))
        return Results.BadRequest(new { error = "Unity's token exchange refused it: check it's a current Genesis access token for this environment" });
    p.SetCollaborationToken(token);
    return Results.Ok(p.Describe());
});

api.MapDelete("/collab-token", (Pipelines p) =>
{
    p.SetCollaborationToken(null);
    return p.Describe();
});

api.MapPost("/config/reload", (Pipelines p) =>
{
    p.Reload();
    return p.Describe();
});

// 1.0 has no project service routes: its state comes with the workbench list, and creating or reading
// a workbench starts it.
api.MapGet("/service", async (Pipelines p, string? branch, CancellationToken ct) =>
    Service(await p.For(branch).GetProjectServiceStatusAsync(ct)));

// The supported editor versions, newest first (for a new workbench).
api.MapGet("/editor-versions", async (Pipelines p, CancellationToken ct) => await p.Default.ListEditorVersionsAsync(ct));

// wait=false only asks for the start (by reading a workbench); the page then polls /service.
api.MapPost("/service/start", async (Pipelines p, string? branch, bool? wait, CancellationToken ct) =>
{
    var client = p.For(branch);
    if (wait == false) await client.StartProjectServiceAsync(ct);
    else await client.EnsureProjectServiceAsync(null, ct);
    return Service(await client.GetProjectServiceStatusAsync(ct));
});

// ── org and project picker ──────────────────────────────────────────────────

api.MapGet("/orgs/{org}", async (Pipelines p, string org, CancellationToken ct) =>
    await p.ForOrg(org).GetOrganizationAsync(ct));

api.MapGet("/orgs/{org}/projects", async (Pipelines p, string org, CancellationToken ct) =>
    (await p.ForOrg(org).ListProjectsAsync(ct))
        .Where(x => x.ArchivedAt is null)
        .OrderByDescending(x => x.CreatedAt));

// Point the app at another org/project (until the server restarts; .env is not changed).
api.MapPost("/select", (Pipelines p, Selection body) =>
{
    p.Select(body.OrganizationId.Trim(), body.ProjectId.Trim());
    return p.Describe();
});

// ── branches and workbenches ────────────────────────────────────────────────

api.MapGet("/branches", async (Pipelines p, CancellationToken ct) =>
{
    var c = p.Default;
    var known = new SortedSet<string>(StringComparer.Ordinal) { c.Config.Branch };
    IReadOnlyList<Workbench> workbenches = [];
    try { workbenches = await c.ListWorkbenchesAsync(ct); }
    catch (PipelineApiException) { /* the branch list is still useful without them */ }
    foreach (var wb in workbenches.Where(w => Pipelines.KindOf(w) == "git"))
        if (p.GitBranchOf(wb.WorkbenchId) is { Length: > 0 } b) known.Add(b);

    // The repo this project's workbenches track; GIT_REPO_URL if there are none yet.
    var repo = workbenches.Where(w => Pipelines.KindOf(w) == "git").OrderByDescending(w => w.CreatedAt).Select(w => w.UpstreamRepository)
        .FirstOrDefault(r => !string.IsNullOrEmpty(r)) ?? c.Config.RepositoryUrl;
    string? gitError = null;
    IReadOnlyDictionary<string, string> heads = new Dictionary<string, string>();
    if (repo is not null)
    {
        try
        {
            heads = await p.HeadsAsync(repo, ct);
            known.UnionWith(heads.Keys);
        }
        catch (Exception e) when (e is not OperationCanceledException) { gitError = e.Message; }
    }
    // Every other version control this project's workbenches come from (Unity Version Control…): one source per
    // repository, with its branches and their heads, and the VCS connection its newest workbench uses, so the page
    // can list those branches next to git's (Compare) and create a workbench on one.
    var others = await Task.WhenAll(workbenches.Where(w => Pipelines.KindOf(w) != "git" && !string.IsNullOrEmpty(w.UpstreamRepository))
        .GroupBy(w => (Kind: Pipelines.KindOf(w), Repo: w.UpstreamRepository!))
        .Select(async g =>
        {
            var vcs = p.VersionControlFor(g.Key.Kind);
            IReadOnlyDictionary<string, string> h = new Dictionary<string, string>();
            string? error = null;
            try { h = await p.HeadsAsync(g.Key.Kind, g.Key.Repo, ct); }
            catch (Exception e) when (e is not OperationCanceledException) { error = e.Message; }
            var branches = new SortedSet<string>(h.Keys, StringComparer.Ordinal);
            foreach (var w in g) if (p.BranchOf(w, h) is { Length: > 0 } b) branches.Add(b);
            return new
            {
                kind = vcs.Kind, name = vcs.DisplayName, repository = (string?)g.Key.Repo, branches, heads = h, error,
                vcsConnectionId = g.OrderByDescending(w => w.CreatedAt).Select(w => w.VcsConnectionId).FirstOrDefault(v => !string.IsNullOrEmpty(v)),
            };
        }));
    var gitSource = new
    {
        kind = "git", name = p.VersionControlFor("git").DisplayName, repository = repo, branches = known, heads, error = gitError,
        vcsConnectionId = (string?)null,
    };
    // heads: each branch's latest commit, so the page can tell a workbench made from an older one. sources: every
    // version control's branches the same way, git first.
    return new { branches = known, heads, repository = repo, gitError, sources = others.Prepend(gitSource) };
});

// Each workbench with gitBranch: the git branch it was made from. Pipeline no longer says (a workbench's
// own branch, branchName, is always "main"), so it's the branch this app created it on, else the one
// branch whose latest commit it was made from, else null (unknown, or several branches share that commit).
api.MapGet("/workbenches", async (Pipelines p, CancellationToken ct) =>
{
    var c = p.Default;
    var list = await c.ListWorkbenchesAsync(ct);
    // Each version control's branch heads, read once per repository, in parallel: git ls-remote, cm find changeset…
    (string Kind, string? Repo) Source(Workbench w) =>
        (Pipelines.KindOf(w), w.UpstreamRepository ?? (Pipelines.KindOf(w) == "git" ? c.Config.RepositoryUrl : null));
    var read = await Task.WhenAll(list.Select(Source).Where(s => s.Repo is { Length: > 0 }).Distinct().Select(async s =>
    {
        try { return (s, Heads: (IReadOnlyDictionary<string, string>?)await p.HeadsAsync(s.Kind, s.Repo!, ct), Error: (string?)null); }
        catch (Exception e) when (e is not OperationCanceledException) { return (s, Heads: (IReadOnlyDictionary<string, string>?)null, Error: (string?)e.Message); }
    }));
    var bySource = read.ToDictionary(r => r.s, r => (r.Heads, r.Error));
    return list.Select(w => bySource.TryGetValue(Source(w), out var r) ? p.WithUpstream(w, r.Heads, r.Error) : p.WithUpstream(w, null, null));
});

api.MapPost("/workbenches", async (Pipelines p, NewWorkbench body, CancellationToken ct) =>
{
    var c = p.Default;
    var repo = string.IsNullOrWhiteSpace(body.Repository) ? c.Config.RepositoryUrl : body.Repository.Trim();
    if (repo is null) return Results.BadRequest(new { error = "no repository: set GIT_REPO_URL in the config or pass one" });
    if (string.IsNullOrWhiteSpace(body.Branch)) return Results.BadRequest(new { error = "branch is required" });
    // Needs the branch's project service running: the page starts it first and shows its progress.
    var branch = body.Branch.Trim();
    var name = string.IsNullOrWhiteSpace(body.Name) ? null : body.Name.Trim();
    // Only this request knows the git branch. Note it under the name first (the list matches it up if
    // the answer never comes), and finish even if the page goes away mid-request (a reload): the
    // workbench gets created either way, and its branch must be recorded.
    if (name is not null) p.RememberGitBranch(Pipelines.PendingKey(name), branch);
    if (body.VcsConnectionId is { Length: > 0 } vcs && !Guid.TryParse(vcs.Trim(), out _))
        return Results.BadRequest(new { error = "a VCS connection id is a UUID" });
    var type = (body.Type ?? "git").Trim().ToLowerInvariant();
    if (type is not ("git" or "uvcs")) return Results.BadRequest(new { error = "type is git or uvcs" });
    // Unity Version Control: the repository's name (Game/Game), not a spec with its server.
    if (type == "uvcs" && repo.Contains('@')) repo = repo[..repo.IndexOf('@')];
    if (type == "git" && PipelineClient.ParseUvcs(repo) is not null)
        return Results.BadRequest(new { error = $"{repo} is a Unity Version Control repository: create the workbench with type uvcs" });
    var created = await c.CreateWorkbenchAsync(repo, branch, name, CancellationToken.None, body.VcsConnectionId,
        body.ProjectDirectory, body.EditorVersion, type);
    p.RememberGitBranch(created.WorkbenchId, branch);
    return Results.Ok(p.WithUpstream(created, null, null));
});

api.MapDelete("/workbenches/{wb}", async (Pipelines p, string wb, CancellationToken ct) =>
{
    await p.Default.DeleteWorkbenchAsync(wb, ct);
    return Results.NoContent();
});

// The workbench plus where it stands: readiness says which revision reads can use.
api.MapGet("/workbenches/{wb}", async (Pipelines p, string wb, HttpRequest request, CancellationToken ct) =>
{
    var c = p.Default;
    // X-Poll: the page is only checking for new revisions; mark the calls as polls.
    using var _ = request.Headers["X-Poll"] == "1" ? c.AsPolling() : null;
    var workbench = await c.GetWorkbenchAsync(wb, ct);
    WorkbenchReadiness? readiness = null;
    string? readinessError = null;
    // A workbench that is still starting has no revisions yet: Pipeline answers 404 workbench_not_found
    // for them, so don't ask (and don't fill the activity panel with errors) until it's ready.
    if (workbench.State == "starting")
        readiness = new WorkbenchReadiness(wb, "starting", workbench.UpstreamBranch, null, null);
    else
    {
        try { readiness = await c.GetReadinessAsync(wb, ct); }
        catch (PipelineApiException e) when (e.Code == "workbench_not_found" && workbench.State != "failed")
        { readiness = new WorkbenchReadiness(wb, "starting", workbench.UpstreamBranch, null, null); }
        catch (PipelineApiException e) { readinessError = e.Message; }
    }
    return new { workbench, readiness, readinessError };
});

// The workbench's revisions, newest first: who made each, when, and whether it validated.
api.MapGet("/workbenches/{wb}/revisions", async (Pipelines p, string wb, int? limit, CancellationToken ct) =>
    await p.Default.ListRevisionsAsync(wb, Math.Clamp(limit ?? 20, 1, 100), ct));

// What a publish would send.
api.MapGet("/workbenches/{wb}/pending-changes", async (Pipelines p, string wb, CancellationToken ct) =>
    await p.Default.ListPendingChangesAsync(wb, ct));

// One revision's validation (with import diagnostics).
api.MapGet("/workbenches/{wb}/revisions/{rev}/validation", async (Pipelines p, string wb, string rev, CancellationToken ct) =>
    await p.Default.GetRevisionValidationAsync(wb, rev, ct));

// The assets an asset refers to directly.
api.MapGet("/workbenches/{wb}/assets/{guid}/references", async (Pipelines p, string wb, string guid, CancellationToken ct) =>
    await p.Default.GetReferencesAsync(wb, guid, ct));

// The asset as a binary glTF model.
api.MapGet("/workbenches/{wb}/assets/{guid}/preview-3d", async (Pipelines p, string wb, string guid, CancellationToken ct) =>
    Results.File(await p.Default.GetPreview3dAsync(wb, guid, null, ct), "model/gltf-binary", $"{guid}.glb"));

api.MapGet("/workbenches/{wb}/environments", async (Pipelines p, string wb, CancellationToken ct) =>
    await p.Default.ListEnvironmentsAsync(wb, ct));

api.MapPost("/workbenches/{wb}/environments", async (Pipelines p, string wb, NewEnvironment body, CancellationToken ct) =>
    await p.Default.CreateEnvironmentAsync(wb, string.IsNullOrWhiteSpace(body.Platform) ? p.Default.Config.Platform : body.Platform, ct));

// ── reads, pinned to a revision ─────────────────────────────────────────────

var rev = api.MapGroup("/workbenches/{wb}/revisions/{rev}");

rev.MapGet("/tree", async (Pipelines p, string wb, string rev, string path, CancellationToken ct) =>
    await p.Default.GetFileTreeAsync(wb, rev, path, ct));

rev.MapGet("/asset", async (Pipelines p, string wb, string rev, string path, CancellationToken ct) =>
{
    var c = p.Default;
    var guid = await c.ResolveGuidAsync(wb, rev, path, null, ct);
    AssetInfo? info = null;
    if (guid is not null)
    {
        try { info = await c.GetAssetAsync(wb, rev, guid, ct); }
        catch (PipelineApiException) { /* the GUID is what matters; facts are a bonus */ }
    }
    return new { path, guid, info };
});

// An asset by GUID (its path, hashes, size): resolves a reference to another asset.
rev.MapGet("/assets/{guid}", async (Pipelines p, string wb, string rev, string guid, CancellationToken ct) =>
    await p.Default.GetAssetAsync(wb, rev, guid, ct));

rev.MapGet("/meta", async (Pipelines p, string wb, string rev, string guid, CancellationToken ct) =>
    Bytes(await p.Default.GetMetaAsync(wb, rev, guid, null, ct), $"{guid}.meta"));

rev.MapGet("/file", async (Pipelines p, string wb, string rev, string path, CancellationToken ct) =>
    Bytes(await p.Default.GetFileAsync(wb, rev, path, null, ct), Path.GetFileName(path)));

// Add (or overwrite) files in a folder, from a multipart form ("files"). All of them go
// in one commit, so one new revision (with `message`, if given), which then validates; returns its id.
rev.MapPost("/files", async (Pipelines p, string wb, string rev, string folder, string? branch, string? message, HttpRequest request,
    CancellationToken ct) =>
{
    if (!request.HasFormContentType) return Results.BadRequest(new { error = "expected a multipart form" });
    var form = await request.ReadFormAsync(ct);
    if (form.Files.Count == 0) return Results.BadRequest(new { error = "no files in the form" });
    var files = new List<(string Path, byte[] Content)>();
    foreach (var f in form.Files)
    {
        var name = Path.GetFileName(f.FileName);
        if (name.Length == 0) return Results.BadRequest(new { error = "a file has no name" });
        // The pipeline mints .meta files itself (they carry the GUID); uploading one is refused here.
        if (name.EndsWith(".meta", StringComparison.OrdinalIgnoreCase))
            return Results.BadRequest(new { error = $"{name}: .meta files are created by the pipeline; drop the asset alone" });
        using var buffer = new MemoryStream();
        await f.CopyToAsync(buffer, ct);
        files.Add(($"{folder.Trim('/')}/{name}", buffer.ToArray()));
    }
    var c = p.Default;
    var revision = await c.SaveFilesAsync(wb, rev, await WorkbenchBranchAsync(c, wb, branch, ct),
        files, string.IsNullOrWhiteSpace(message) ? null : message.Trim(), ct);
    return Results.Ok(new { revision, paths = files.Select(f => f.Path) });
});

// Save edited text files (e.g. a prefab whose values were changed) as one new revision, with a message.
rev.MapPost("/save", async (Pipelines p, string wb, string rev, SaveRequest body, CancellationToken ct) =>
{
    if (body.Files is not { Count: > 0 }) return Results.BadRequest(new { error = "no files to save" });
    if (body.Files.Any(f => string.IsNullOrWhiteSpace(f.Path) || f.Path.EndsWith(".meta", StringComparison.OrdinalIgnoreCase)))
        return Results.BadRequest(new { error = "every file needs a path, and .meta files are the pipeline's own" });
    var c = p.Default;
    var files = body.Files.Select(f => (f.Path.Trim('/'), new UTF8Encoding(false).GetBytes(f.Text ?? ""))).ToList();
    var message = string.IsNullOrWhiteSpace(body.Message) ? null : body.Message.Trim();
    var revision = await c.SaveFilesAsync(wb, rev, await WorkbenchBranchAsync(c, wb, body.Branch, ct), files, message, ct);
    return Results.Ok(new { revision, paths = files.Select(f => f.Item1) });
});

// Edits through the Unity data model (Inspector, Level editor): DataModelEndpoints.cs.
rev.MapDataModel((c, wb, given, ct) => WorkbenchBranchAsync(c, wb, given, ct));

// Co-authoring: commands from people and agents, one queue per workbench, saved as one commit (CoAuthoringEndpoints.cs).
api.MapCoAuthoring((c, wb, given, ct) => WorkbenchBranchAsync(c, wb, given, ct),
    Path.GetFullPath(Path.Combine(app.Environment.ContentRootPath, "..", "..")));

// The same, pushed with this machine's git when Pipeline's publish can't run (LocalGitPush.cs).
api.MapLocalGitPush(Path.GetFullPath(Path.Combine(app.Environment.ContentRootPath, "..", "..")),
    wb => app.Services.GetRequiredService<Pipelines>().GitBranchOf(wb));

// Publish the workbench's changes to the branch it was made from (POST …/publishes), in whichever version control
// it comes from. Reads that branch's head before and after, so the page can say what landed.
api.MapPost("/workbenches/{wb}/publish", async (Pipelines p, string wb, PublishRequest body, CancellationToken ct) =>
{
    var c = p.Default;
    var workbench = await c.GetWorkbenchAsync(wb, ct);
    var kind = Pipelines.KindOf(workbench);
    var repo = workbench.UpstreamRepository ?? (kind == "git" ? c.Config.RepositoryUrl : null);
    IReadOnlyDictionary<string, string> before = new Dictionary<string, string>();
    if (repo is not null) try { before = await p.HeadsAsync(kind, repo, ct, fresh: true); } catch (InvalidOperationException) { }
    var branch = p.BranchOf(workbench, before);
    string? Head(IReadOnlyDictionary<string, string> heads) => branch is not null && heads.TryGetValue(branch, out var h) ? h : null;
    var result = await c.PublishAsync(wb, string.IsNullOrWhiteSpace(body.Message) ? null : body.Message.Trim(), null, ct,
        string.IsNullOrWhiteSpace(body.BranchName) ? null : body.BranchName.Trim());
    IReadOnlyDictionary<string, string> after = before;
    if (repo is not null) try { after = await p.HeadsAsync(kind, repo, ct, fresh: true); } catch (InvalidOperationException) { }
    // A new branch on the remote after a drafted publish is most likely the draft.
    var newBranches = after.Keys.Except(before.Keys).ToList();
    // The workbench revision that was published; empty when there was nothing new to publish.
    string? published = null;
    try
    {
        using var doc = System.Text.Json.JsonDocument.Parse(result.Body);
        if (doc.RootElement.TryGetProperty("publishedRevision", out var pr)) published = pr.ToString();
    }
    catch (System.Text.Json.JsonException) { }
    return Results.Ok(new
    {
        result.Outcome, result.Status, response = result.Body, branch, publishedRevision = published,
        headBefore = Head(before), headAfter = Head(after), newBranches,
        upstreamRevision = workbench.UpstreamRevision,
        upstream = VersionControls.Describe(p.VersionControlFor(workbench), branch, workbench.UpstreamRevision, after),
    });
});

// Bring the workbench up to date with its branch (POST …/pulls), in whichever version control it comes from: fetch
// the branch's new changes and merge them in. onConflict (keepUpstream, keepWorkbench) settles a pull_conflict.
// Says which revision it was at before and after, and where the branch is, so the page can tell what came in.
api.MapPost("/workbenches/{wb}/sync", async (Pipelines p, string wb, HttpRequest http, CancellationToken ct) =>
{
    var c = p.Default;
    SyncRequest? request = null;
    if (http.ContentLength is > 0)
        try { request = await http.ReadFromJsonAsync<SyncRequest>(ct); }
        catch (System.Text.Json.JsonException) { return Results.BadRequest(new { error = "the body is JSON with onConflict: keepUpstream or keepWorkbench" }); }
    var onConflict = request?.OnConflict is { Length: > 0 } oc ? oc.Trim() : null;
    if (onConflict is not (null or "keepUpstream" or "keepWorkbench"))
        return Results.BadRequest(new { error = "onConflict is keepUpstream or keepWorkbench" });
    var before = await c.GetWorkbenchAsync(wb, ct);
    var (status, body) = await c.SyncWorkbenchAsync(wb, null, ct, onConflict);
    var after = await c.GetWorkbenchAsync(wb, ct);
    var upstream = await p.UpstreamAsync(after, ct, fresh: true);
    return Results.Ok(new
    {
        status, response = body, branch = upstream.Branch, head = upstream.Head, upstream,
        commitBefore = before.UpstreamRevision, commitAfter = after.UpstreamRevision,
        validation = after.Validation?.Status,
    });
});

// ── environment reads: previews and imports ─────────────────────────────────

var envRev = api.MapGroup("/workbenches/{wb}/environments/{env}/revisions/{rev}");

// The asset's 2D image (1.0's thumbnail, size=large, else the Editor's small one). The environment in the route is
// the page's; 1.0 has only the one it manages.
envRev.MapGet("/preview", async (Pipelines p, string wb, string env, string rev, string guid, string? size, CancellationToken ct) =>
    await p.Default.GetPreviewAsync(wb, env, rev, guid, null, ct, size is "small" ? "small" : "large") is { } image
        ? Results.File(image, ImageType(image))
        : Results.NoContent());   // this asset type has no image

// ── the embedded Scene Preview player ───────────────────────────────────────

// Which WebGL build files the player page should load (names vary with the build's compression).
api.MapGet("/player", () => WebGlPlayer.Describe(playerDir));
api.MapGet("/level-player", () => WebGlPlayer.Describe(levelPlayerDir, "level-player", WebGlPlayer.LevelEditorFolder, "LevelEditor_WebGL"));
api.MapGet("/coauthor-player", () => WebGlPlayer.Describe(coauthorPlayerDir, "coauthor-player", WebGlPlayer.CoAuthoringFolder, "CoAuthoring_WebGL"));
api.MapGet("/scene-player", () => WebGlPlayer.Describe(scenePlayerDir, "scene-player", WebGlPlayer.SceneViewerFolder, "SceneViewer_WebGL"));
// The Animations tab: its clip list, player (AnimationViewer_WebGL) and generated models: AnimationEndpoints.cs.
app.MapAnimations(api);

// One call for "preview this asset in the player": the asset as a Unity content archive (.ca) for WebGL
// (GET …/assets/{guid}/content-archive), and the URL the player downloads it from. 1.0 makes it in the web
// environment it manages, with com.unity.pipeline's scene preview importer; the first request for an asset
// can take minutes, and the client waits out its 202s. The bytes are kept here for the player's download.
var archives = new ArchiveCache();
// Archives on disk, reused across workbenches made from the same commit (see ArchiveStore).
var archiveStore = ArchiveStore.ForProject(app.Environment.ContentRootPath, app.Logger);
app.Logger.LogInformation("Content archives are kept in {Root}.", archiveStore.Root);
rev.MapPost("/player-archive", async (Pipelines p, string wb, string rev, PlayerArchiveRequest body, CancellationToken ct) =>
{
    var platform = string.IsNullOrWhiteSpace(body.Platform) ? "WebGL" : body.Platform.Trim();
    if (!platform.Equals("WebGL", StringComparison.OrdinalIgnoreCase))
        return Results.Json(new { error = $"the Asset Pipeline API 1.0 makes content archives for WebGL only, not {platform}" }, statusCode: 400);
    var steps = new List<string> { "content archive for WebGL, in the environment the API manages" };
    if (!string.IsNullOrWhiteSpace(body.Importer) && body.Importer.Trim() != WebGlPlayer.ContentImporter)
        steps.Add($"(1.0 picks the importer itself: {body.Importer.Trim()} isn't selectable)");
    var bytes = await archiveStore.GetAsync(p.Default, wb, body.Guid, steps, ct);
    var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant();
    archives.Put(hash, bytes);
    // contentHash covers everything in the archive, so two archives can be compared.
    return Results.Ok(new
    {
        environmentId = PipelineClient.WebEnvironmentId, platform = "WebGL", address = $"G:{body.Guid}", artifact = ".ca",
        url = $"/api/archives/{hash}", steps, contentHash = hash, revision = rev,
    });
});

// A content archive the server fetched for the player (kept for an hour, the last 16).
api.MapGet("/archives/{hash}", (string hash) =>
    archives.Get(hash) is { } bytes ? Results.File(bytes, "application/octet-stream", $"{hash[..12]}.ca") : Results.NotFound());

// The same, straight from the API: for a player or a tool that only knows the asset.
api.MapGet("/workbenches/{wb}/assets/{guid}/content-archive", async (Pipelines p, string wb, string guid, CancellationToken ct) =>
    Results.File(await archiveStore.GetAsync(p.Default, wb, guid, [], ct), "application/octet-stream", $"{guid}.ca"));

envRev.MapPost("/imports", async (Pipelines p, string wb, string env, string rev, ImportRequest body, CancellationToken ct) =>
{
    var slot = await p.Default.RequestImportAsync(wb, env, rev, body.Address, null, ct);
    return new { address = body.Address, error = slot.Error, artifacts = slot.ArtifactNames(), manifest = slot.Manifest };
});

// name may be empty: the main import result's artifact has no name.
envRev.MapGet("/imports/artifact", async (Pipelines p, string wb, string env, string rev, string address, string? name,
    CancellationToken ct) =>
    Bytes(await p.Default.GetImportArtifactAsync(wb, env, rev, address, name ?? "", null, ct),
        string.IsNullOrEmpty(name) ? $"{address.Replace(':', '_').Replace('+', '_')}.bin" : Path.GetFileName(name)));

// ── VCS connections (what lets Pipeline push to git) ────────────────────────

api.MapGet("/vcs-connections", async (Pipelines p, CancellationToken ct) =>
    await p.Default.ListVcsConnectionsAsync(ct));

// A connection to the repository host's organization (1.0 connects an organization, group or server, not one
// repository), with a token that can push: typed into the page by its owner, passed on to Integration Manager
// and never stored or logged here. A service account can't create one (401).
api.MapPost("/vcs-connections", async (Pipelines p, NewVcsConnection body, CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(body.Url)) return Results.BadRequest(new { error = "a connection needs the repository: a git URL or a Unity Version Control repository" });
    if (string.IsNullOrWhiteSpace(body.Token))
        return Results.BadRequest(new { error = "a connection needs a token that can read (and, to publish, push to) the repository" });
    var uvcs = PipelineClient.ParseUvcs(body.Url);
    if (uvcs is null && !Uri.TryCreate(body.Url.Trim(), UriKind.Absolute, out _))
        return Results.BadRequest(new { error = "give the git repository's https URL, or a Unity Version Control repository: repo@org@cloud, or repo@host:port for a server" });
    if (uvcs is { Cloud: false } && string.IsNullOrWhiteSpace(body.User))
        return Results.BadRequest(new { error = "a Unity Version Control server needs the user the token or password belongs to" });
    if (body.AuthType is { Length: > 0 } mode && mode is not ("SSOWorkingMode" or "UPWorkingMode" or "LDAPWorkingMode"))
        return Results.BadRequest(new { error = "the sign-in mode is SSOWorkingMode, UPWorkingMode or LDAPWorkingMode" });
    try
    {
        var json = await p.Default.CreateVcsConnectionAsync(body.Url.Trim(), body.Token.Trim(), uvcs is null ? null : body.User,
            uvcs is null || string.IsNullOrEmpty(body.AuthType) ? null : body.AuthType, ct);
        return Results.Bytes(json, "application/json");
    }
    catch (PipelineApiException e)
    {
        // Integration Manager's answer only (never the request: it holds the token).
        app.Logger.LogWarning("Creating the connection for {Url} failed: HTTP {Status} {Code} {Detail}", body.Url, e.Status, e.Code, e.Detail ?? e.Message);
        throw;
    }
});

// 1.0 has no validate route: listing the connection's repositories uses its credential, which is the check.
api.MapPost("/vcs-connections/{id}/validate", async (Pipelines p, string id, CancellationToken ct) =>
{
    try
    {
        var repos = await p.Default.ListConnectionRepositoriesAsync(id, ct);
        return Results.Ok(new { ok = true, repositories = repos["results"] });
    }
    catch (PipelineApiException e) { return Results.Ok(new { ok = false, problem = e.Message }); }
});

api.MapDelete("/vcs-connections/{id}", async (Pipelines p, string id, CancellationToken ct) =>
{
    await p.Default.DeleteVcsConnectionAsync(id, ct);
    return Results.NoContent();
});

// ── collaboration: annotations on assets ────────────────────────────────────
// A pass-through to Unity Cloud Collaboration (/collaboration/v1/…), with this server's token. The
// Scene Preview player's Collaboration SDK and the page both call it here: the player has no token
// of its own, and the service doesn't allow calls from this origin (CORS).

api.MapMethods("/collab/{**path}", ["GET", "POST", "PUT", "PATCH", "DELETE"], async (Pipelines p, string path,
    HttpRequest request, HttpResponse response, CancellationToken ct) =>
{
    byte[]? body = null;
    if (request.ContentLength is > 0 || request.Headers.TransferEncoding.Count > 0)
    {
        using var buffer = new MemoryStream();
        await request.Body.CopyToAsync(buffer, ct);
        body = buffer.ToArray();
    }
    // Collaboration takes unity/projects/{project}/assets/{asset}. Players built earlier target
    // assets/projects/… (the SDK's AssetReference) or unity/project/…: send them to the right one.
    if (body is { Length: > 0 })
    {
        var text = Encoding.UTF8.GetString(body);
        var fixedText = text.Replace("\"assets/projects/", "\"unity/projects/").Replace("\"unity/project/", "\"unity/projects/");
        if (fixedText != text) body = Encoding.UTF8.GetBytes(fixedText);
    }
    // The SDK's URLs carry the API prefix too (…/api/collab/collaboration/v1/projects/…).
    var rest = path.StartsWith("collaboration/v1/", StringComparison.Ordinal) ? path["collaboration/v1/".Length..] : path;
    var (status, bytes) = await p.Default.CollaborationAsync(new HttpMethod(request.Method), rest + request.QueryString,
        body, request.ContentType, ct);
    if (status == 200 && request.Method == "POST" && rest.EndsWith("/annotations-search", StringComparison.Ordinal))
        bytes = await CollabSearch.WithAttachmentsAsync(p.Default, rest[..^"annotations-search".Length], bytes, ct);
    response.StatusCode = status;
    if (bytes.Length > 0) response.ContentType = "application/json";
    await response.Body.WriteAsync(bytes, ct);
});

// Uploads to a pre-signed storage URL Collaboration handed out (a comment's screenshot): the player can't
// PUT there itself (the storage doesn't allow this origin). Only HTTPS cloud-storage hosts.
api.MapPut("/collab-upload", async (string url, HttpRequest request, CancellationToken ct) =>
{
    if (!Uri.TryCreate(url, UriKind.Absolute, out var target) || target.Scheme != "https"
        || !(target.Host.EndsWith(".googleapis.com") || target.Host.EndsWith(".amazonaws.com") || target.Host.EndsWith(".blob.core.windows.net")
             || target.Host.EndsWith(".unity.com") || target.Host.EndsWith(".unity3d.com")))
        return Results.BadRequest(new { error = $"not a storage URL: {target?.Host}" });
    using var buffer = new MemoryStream();
    await request.Body.CopyToAsync(buffer, ct);
    using var content = new ByteArrayContent(buffer.ToArray());
    content.Headers.ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse(request.ContentType ?? "application/octet-stream");
    using var http = new HttpClient();
    using var put = new HttpRequestMessage(HttpMethod.Put, target) { Content = content };
    put.Headers.TryAddWithoutValidation("x-ms-blob-type", "BlockBlob");   // Azure Blob storage requires it (others ignore it)
    using var response = await http.SendAsync(put, ct);
    var text = await response.Content.ReadAsStringAsync(ct);
    return response.IsSuccessStatusCode ? Results.NoContent()
        : Results.Json(new { error = $"storage answered HTTP {(int)response.StatusCode}: {text[..Math.Min(text.Length, 500)]}" }, statusCode: 502);
});

// The org's members, for @mentions (cached for 10 min).
api.MapGet("/members", async (Pipelines p, CancellationToken ct) =>
    Results.Bytes(await p.MembersAsync(ct), "application/json"));

// ── activity: every pipeline call the server made ───────────────────────────

api.MapGet("/activity", (Pipelines p, long? after) => p.ActivitySince(after ?? 0));

app.Run();

// The branch a change is committed to inside the workbench: its own (Pipeline names it "main"), not the
// git branch it was made from. `given` overrides it.
static async Task<string> WorkbenchBranchAsync(PipelineClient c, string wb, string? given, CancellationToken ct)
{
    if (!string.IsNullOrWhiteSpace(given)) return given.Trim();
    try { return (await c.GetWorkbenchAsync(wb, ct)).BranchName ?? "main"; }
    catch (PipelineApiException) { return "main"; }
}

static object Service(ProjectServiceStatus s) => new
{
    s.Status, s.Message, s.IsReady, s.IsStarting, s.IsStopped, s.IsIdle, summary = s.Describe(),
};

// The type of an image 1.0 sent (PNG, JPEG, WebP, GIF, BMP), from its first bytes.
static string ImageType(byte[] b) => b switch
{
    [0x89, (byte)'P', (byte)'N', (byte)'G', ..] => "image/png",
    [0xFF, 0xD8, ..] => "image/jpeg",
    [(byte)'G', (byte)'I', (byte)'F', ..] => "image/gif",
    [(byte)'B', (byte)'M', ..] => "image/bmp",
    [(byte)'R', (byte)'I', (byte)'F', (byte)'F', _, _, _, _, (byte)'W', (byte)'E', (byte)'B', (byte)'P', ..] => "image/webp",
    _ => "application/octet-stream",
};

// Bytes back to the page, typed so it can show text and images inline.
static IResult Bytes(byte[] bytes, string fileName)
{
    if (bytes is [0x89, (byte)'P', (byte)'N', (byte)'G', ..]) return Results.File(bytes, "image/png");
    if (Text.Looks(bytes)) return Results.File(bytes, "text/plain; charset=utf-8");
    return Results.File(bytes, "application/octet-stream", fileName);
}

record NewVcsConnection(string? Name, string? Url, string? User, string? Token, string? AuthType);
record NewWorkbench(string Branch, string? Repository, string? Name, string? VcsConnectionId = null, string? Type = null,
    string? ProjectDirectory = null, string? EditorVersion = null);

/// <summary>Content archives fetched for the player, by SHA-256: the last 16, for an hour.</summary>
sealed class ArchiveCache
{
    readonly ConcurrentDictionary<string, (DateTime At, byte[] Bytes)> items = new();

    public void Put(string hash, byte[] bytes)
    {
        items[hash] = (DateTime.UtcNow, bytes);
        foreach (var old in items.Where(kv => DateTime.UtcNow - kv.Value.At > TimeSpan.FromHours(1))
                     .Concat(items.OrderByDescending(kv => kv.Value.At).Skip(16)).Select(kv => kv.Key).Distinct().ToList())
            items.TryRemove(old, out _);
    }

    public byte[]? Get(string hash) => items.TryGetValue(hash, out var e) ? e.Bytes : null;
}

record ActivityItem(long Id, DateTimeOffset At, string Method, string Path, int Status, int Ms, string? RequestId,
    string? ErrorCode, string? ErrorDetail, bool IsPoll, string? Exchange, string? Curl, string? Op);
record SaveRequest(List<SavedFile>? Files, string? Message, string? Branch);
record PublishRequest(string? Message, string? BranchName = null);
record SyncRequest(string? OnConflict);
record SavedFile(string Path, string? Text);

/// <summary>The page operation the current request belongs to (its X-Op header), for grouping activity.</summary>
static class Operation
{
    public static readonly AsyncLocal<string?> Current = new();
}
record NewEnvironment(string? Platform);
record Selection(string OrganizationId, string ProjectId);
record PastedToken(string? Token);
record ServiceAccountKey(string? KeyId, string? Secret);
record ImportRequest(string Address);
record PlayerArchiveRequest(string Guid, string? Platform, string? Importer);

/// <summary>Finding and describing the Scene Preview WebGL build the app embeds.</summary>
static class WebGlPlayer
{
    public const string ContentImporter = "Unity.Pipeline.Samples.ScenePreview.Importer.PreviewContentImporter";
    const string BuildFolder = "ScenePreview_WebGL";
    public const string LevelEditorFolder = "LevelEditor_WebGL";
    public const string CoAuthoringFolder = "CoAuthoring_WebGL";
    public const string SceneViewerFolder = "SceneViewer_WebGL";

    /// <summary>
    /// The build folder: PIPELINE_EXPLORER_PLAYER, else Builds/ScenePreview_WebGL in the Unity project the
    /// app sits in (Tools/ is next to Builds/).
    /// </summary>
    public static string? FindBuild(string contentRoot, string folder = BuildFolder, string variable = "PIPELINE_EXPLORER_PLAYER")
    {
        if (Environment.GetEnvironmentVariable(variable) is { Length: > 0 } configured)
            return Directory.Exists(configured) ? Path.GetFullPath(configured) : null;
        foreach (var start in (string[])[contentRoot, AppContext.BaseDirectory])
            for (var dir = new DirectoryInfo(start); dir is not null; dir = dir.Parent)
                if (Path.Combine(dir.FullName, "Builds", folder) is var path && Directory.Exists(Path.Combine(path, "Build")))
                    return path;
        return null;
    }

    public static object Describe(string? dir, string at = "player", string folder = BuildFolder, string profile = "ScenePreview_WebGL")
    {
        if (dir is null)
            return new { available = false, message = $"No WebGL player build yet: build the {profile} profile to Builds/{folder} in the Unity project, then restart the app." };
        // Newest first: a build switched between compressed and uncompressed leaves the old files behind.
        var files = new DirectoryInfo(Path.Combine(dir, "Build")).GetFiles().OrderByDescending(f => f.LastWriteTimeUtc).Select(f => f.Name).ToList();
        string? Find(string infix) => files.FirstOrDefault(f => f.Contains(infix, StringComparison.Ordinal));
        var loader = Find(".loader.js");
        var data = Find(".data");
        var framework = Find(".framework.js");
        var code = Find(".wasm");
        if (loader is null || data is null || framework is null || code is null)
            return new { available = false, message = $"The build in {dir} is incomplete (found: {string.Join(", ", files)})." };
        return new
        {
            available = true,
            folder = dir,
            loaderUrl = $"{at}/Build/{loader}",
            dataUrl = $"{at}/Build/{data}",
            frameworkUrl = $"{at}/Build/{framework}",
            codeUrl = $"{at}/Build/{code}",
            streamingAssetsUrl = $"{at}/StreamingAssets",
        };
    }
}

sealed class NotConfiguredException(IEnumerable<string> missing)
    : Exception($"pipeline-onboard.config is missing {string.Join(", ", missing)}; onboard first (README steps 3–6)");

/// <summary>The config and one client per branch (the project service is addressed by branch).</summary>
sealed class Pipelines
{
    readonly IWebHostEnvironment host;
    readonly ConcurrentDictionary<string, PipelineClient> clients = new(StringComparer.Ordinal);
    readonly List<ActivityItem> activity = [];
    long lastActivity;
    PipelineConfig config;
    string? pastedToken;   // overrides the config file's token while set
    readonly IDataProtector protector;
    readonly ILogger<Pipelines> log;

    /// <summary>
    /// Where this app keeps what it saves between runs: <c>UserSettings/PipelineExplorer</c> in the Unity project it lives in
    /// (per user, never committed), else <c>%LOCALAPPDATA%\PipelineExplorer</c>. Not %LOCALAPPDATA% first: started from a
    /// packaged or sandboxed host, writes there can land in a per-process copy the next run never reads, so a sign-in
    /// was lost on every restart.
    /// </summary>
    public static readonly string StateDir = FindStateDir();

    static string FindStateDir()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (Directory.Exists(Path.Combine(dir.FullName, "Assets")) && Directory.Exists(Path.Combine(dir.FullName, "ProjectSettings")))
                return Path.Combine(dir.FullName, "UserSettings", "PipelineExplorer");
        return LegacyStateDir;
    }

    static readonly string LegacyStateDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PipelineExplorer");

    /// <summary>A saved file's path; one saved by an older version under %LOCALAPPDATA% is read from there until it's saved again.</summary>
    static string StatePath(string name, bool forReading = false)
    {
        var path = Path.Combine(StateDir, name);
        if (forReading && !File.Exists(path) && Path.Combine(LegacyStateDir, name) is var legacy && File.Exists(legacy)) return legacy;
        return path;
    }

    // A pasted token is kept between runs, encrypted with ASP.NET Core data protection (its keys
    // are protected by Windows for the current user), outside version control.
    static readonly string SavedTokenPath = StatePath("token.dat");
    // The git branch each workbench this app created was made from (Pipeline only says so when creating).
    static readonly string GitBranchesPath = StatePath("workbench-branches.json");
    Dictionary<string, string>? gitBranches;
    readonly System.Collections.Concurrent.ConcurrentDictionary<(string Kind, string Repo), (DateTime At, IReadOnlyDictionary<string, string> Heads)> headsCache = new();

    /// <summary>Where a workbench being created is noted, by name, until its id is known.</summary>
    public static string PendingKey(string name) => "name:" + name;

    public string? GitBranchOf(string workbenchId)
    {
        lock (GitBranchesPath)
        {
            gitBranches ??= ReadJson<Dictionary<string, string>>(StatePath("workbench-branches.json", forReading: true)) ?? [];
            return gitBranches.GetValueOrDefault(workbenchId);
        }
    }

    public void RememberGitBranch(string workbenchId, string branch)
    {
        lock (GitBranchesPath)
        {
            gitBranches ??= ReadJson<Dictionary<string, string>>(StatePath("workbench-branches.json", forReading: true)) ?? [];
            gitBranches[workbenchId] = branch;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(GitBranchesPath)!);
                File.WriteAllText(GitBranchesPath, System.Text.Json.JsonSerializer.Serialize(gitBranches));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                log.LogWarning("Couldn't save the workbench's branch ({Message}).", e.Message);
            }
        }
    }

    T? ReadJson<T>(string path) where T : class
    {
        try { return File.Exists(path) ? System.Text.Json.JsonSerializer.Deserialize<T>(File.ReadAllText(path)) : null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            log.LogWarning("Couldn't read {Path} ({Message}).", path, e.Message);
            return null;
        }
    }

    /// <summary>The workbench's type (git, uvcs); a workbench that doesn't say is git.</summary>
    public static string KindOf(Workbench w) => w.Type is { Length: > 0 } t ? t.Trim().ToLowerInvariant() : "git";

    /// <summary>The version control a workbench comes from. A Unity Version Control repository is on the organization's server.</summary>
    public IVersionControl VersionControlFor(Workbench w) => VersionControlFor(KindOf(w));
    public IVersionControl VersionControlFor(string kind) => VersionControls.For(kind, () => $"{config.OrganizationId}@cloud");

    /// <summary>Branch → latest commit on the git remote: for the git branch list.</summary>
    public Task<IReadOnlyDictionary<string, string>> HeadsAsync(string repo, CancellationToken ct, bool fresh = false) => HeadsAsync("git", repo, ct, fresh);

    /// <summary>Branch → latest revision in the workbench's form, from <paramref name="kind"/>'s version control, cached for 20 s.</summary>
    public async Task<IReadOnlyDictionary<string, string>> HeadsAsync(string kind, string repo, CancellationToken ct, bool fresh = false)
    {
        if (!fresh && headsCache.TryGetValue((kind, repo), out var h) && DateTime.UtcNow - h.At < TimeSpan.FromSeconds(20)) return h.Heads;
        var heads = await VersionControlFor(kind).HeadsAsync(repo, ct);
        headsCache[(kind, repo)] = (DateTime.UtcNow, heads);
        return heads;
    }

    /// <summary>
    /// The branch a workbench follows, the same rule for every kind: what 1.0 says (upstreamBranch), else what this
    /// app noted when creating it, else the one branch whose head it's at.
    /// </summary>
    public string? BranchOf(Workbench w, IReadOnlyDictionary<string, string>? heads) =>
        KnownBranchOf(w) ?? (heads?.Where(kv => string.Equals(kv.Value, w.UpstreamRevision, StringComparison.OrdinalIgnoreCase)).Select(kv => kv.Key).ToList() is [var only] ? only : null);

    string? KnownBranchOf(Workbench w)
    {
        // 1.0 names the branch a workbench was made from (upstreamBranch); else what this app noted.
        var known = w.UpstreamBranch is { Length: > 0 } upstream ? upstream : GitBranchOf(w.WorkbenchId);
        // Created from this app, but its answer was lost: the branch was noted under its name.
        if (known is null && w.Name is { Length: > 0 } name && GitBranchOf(PendingKey(name)) is { } pending)
            RememberGitBranch(w.WorkbenchId, known = pending);
        return known;
    }

    /// <summary>Where a workbench stands against its branch, read now (or from the last 20 s).</summary>
    public async Task<UpstreamState> UpstreamAsync(Workbench w, CancellationToken ct, bool fresh = false)
    {
        var vcs = VersionControlFor(w);
        var repo = w.UpstreamRepository ?? (vcs.Kind == "git" ? config.RepositoryUrl : null);
        IReadOnlyDictionary<string, string>? heads = null;
        string? error = repo is null ? "the workbench doesn't say which repository it's from" : null;
        if (repo is not null)
            try { heads = await HeadsAsync(vcs.Kind, repo, ct, fresh); }
            catch (InvalidOperationException e) { error = e.Message; }
        return VersionControls.Describe(vcs, BranchOf(w, heads), w.UpstreamRevision, heads, error);
    }

    /// <summary>
    /// The workbench as JSON, plus upstream (its branch, the branch's head, whether it's behind: the same for every
    /// version control) and, for git, gitBranch: the git branch the page lists it under.
    /// </summary>
    public System.Text.Json.Nodes.JsonObject WithUpstream(Workbench w, IReadOnlyDictionary<string, string>? heads, string? error)
    {
        var node = System.Text.Json.JsonSerializer.SerializeToNode(w, System.Text.Json.JsonSerializerOptions.Web)!.AsObject();
        var known = KnownBranchOf(w);
        var branch = BranchOf(w, heads);
        node["upstream"] = System.Text.Json.JsonSerializer.SerializeToNode(
            VersionControls.Describe(VersionControlFor(w), branch, w.UpstreamRevision, heads, error), System.Text.Json.JsonSerializerOptions.Web);
        if (KindOf(w) != "git") return node;
        node["gitBranch"] = branch;
        node["gitBranchKnown"] = known is not null;
        // Several branches at that commit: the page can say which, instead of guessing.
        var fromHead = heads?.Where(kv => kv.Value == w.UpstreamRevision).Select(kv => kv.Key).ToList() ?? [];
        if (known is null && fromHead.Count > 1) node["gitBranchCandidates"] = new System.Text.Json.Nodes.JsonArray(fromHead.Select(b => (System.Text.Json.Nodes.JsonNode?)b).ToArray());
        return node;
    }

    // The last org/project picked in the page, so other clients (the Blender add-on) see it after a restart.
    static readonly string SavedSelectionPath = StatePath("selection.json");

    public Pipelines(IWebHostEnvironment host, IDataProtectionProvider dataProtection, ILogger<Pipelines> log)
    {
        this.host = host;
        this.log = log;
        protector = dataProtection.CreateProtector("PipelineExplorer.BearerToken");
        config = Load();
        pastedToken = ReadSavedToken();
        if (pastedToken is not null) config = config with { Token = pastedToken };
        collaborationToken = ReadSavedToken(SavedCollaborationTokenPath);
        config = config with { CollaborationToken = collaborationToken };
        // The org/project last picked in the page wins over the config file: .env only says where to start.
        if (ReadSavedSelection() is { OrganizationId.Length: > 0, ProjectId.Length: > 0 } saved)
            config = config with { OrganizationId = saved.OrganizationId, ProjectId = saved.ProjectId };
    }

    string? collaborationToken;
    static readonly string SavedCollaborationTokenPath = StatePath("collab-token.dat");

    public void SetCollaborationToken(string? token)
    {
        collaborationToken = string.IsNullOrEmpty(token) ? null : token;
        SaveToken(collaborationToken, SavedCollaborationTokenPath);
        config = config with { CollaborationToken = collaborationToken };
        DropClients();
    }

    Selection? ReadSavedSelection()
    {
        try
        {
            var path = StatePath("selection.json", forReading: true);
            return File.Exists(path)
                ? System.Text.Json.JsonSerializer.Deserialize<Selection>(File.ReadAllText(path)) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            log.LogWarning("Couldn't read the saved org/project ({Message}).", e.Message);
            return null;
        }
    }

    void SaveSelection(Selection selection)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(SavedSelectionPath)!);
            File.WriteAllText(SavedSelectionPath, System.Text.Json.JsonSerializer.Serialize(selection));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            log.LogWarning("Couldn't save the org/project pick ({Message}).", e.Message);
        }
    }

    string? ReadSavedToken(string? path = null)
    {
        path ??= SavedTokenPath;
        try
        {
            return File.Exists(path) ? protector.Unprotect(File.ReadAllText(path)) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
        {
            log.LogWarning("Couldn't read the saved bearer token ({Message}); paste it again.", e.Message);
            return null;
        }
    }

    void SaveToken(string? token, string? path = null)
    {
        path ??= SavedTokenPath;
        try
        {
            if (token is null)
            {
                File.Delete(path);
                return;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, protector.Protect(token));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            log.LogWarning("Couldn't save the bearer token ({Message}); it's used until the app stops.", e.Message);
        }
    }

    // The env var wins, then the .env next to pipeline.http, then the onboarding
    // scripts' config in pipeline-main, each looked for in the folders above the
    // working directory and the binary; then the client's own search.
    PipelineConfig Load()
    {
        var explicitPath = Environment.GetEnvironmentVariable("PIPELINE_ONBOARD_CONFIG") is { Length: > 0 } env ? env
            : FindUp(".env") ?? FindUp(Path.Combine("pipeline-main", "pipeline-onboard.config"));
        return PipelineConfig.Load(explicitPath);
    }

    string? FindUp(string relative)
    {
        foreach (var start in (string[])[host.ContentRootPath, AppContext.BaseDirectory])
            for (var dir = new DirectoryInfo(start); dir is not null; dir = dir.Parent)
                if (Path.Combine(dir.FullName, relative) is var path && File.Exists(path))
                    return path;
        return null;
    }

    /// <summary>Re-read the config, e.g. after a fresh token was written to .env. A pasted token still wins.</summary>
    public void Reload()
    {
        config = Load() with { CollaborationToken = collaborationToken };
        if (pastedToken is not null) config = config with { Token = pastedToken };
        if (ReadSavedSelection() is { } saved && (string.IsNullOrEmpty(config.OrganizationId) || string.IsNullOrEmpty(config.ProjectId)))
            config = config with { OrganizationId = saved.OrganizationId, ProjectId = saved.ProjectId };
        DropClients();
    }

    /// <summary>
    /// Use a pasted token, and keep it for the next runs (null: forget it and go back to the config
    /// file's). Org/project picks are kept.
    /// </summary>
    public void SetToken(string? token)
    {
        pastedToken = string.IsNullOrEmpty(token) ? null : token;
        SaveToken(pastedToken);
        config = config with { Token = pastedToken ?? Load().Token };   // CollaborationToken is kept
        DropClients();
    }

    /// <summary>Strip whitespace, quotes and a copied "Bearer " prefix.</summary>
    public static string CleanToken(string? value)
    {
        var t = (value ?? "").Trim().Trim('"', '\'').Trim();
        return t.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? t[7..].Trim() : t;
    }

    void DropClients()
    {
        foreach (var key in clients.Keys)
            if (clients.TryRemove(key, out var c)) c.Dispose();
    }

    /// <summary>Use another org/project. Saved workbench/environment ids belong to the old one, so they go.</summary>
    public void Select(string organizationId, string projectId)
    {
        SaveSelection(new Selection(organizationId, projectId));
        if (organizationId == config.OrganizationId && projectId == config.ProjectId) return;
        config = config with { OrganizationId = organizationId, ProjectId = projectId, WorkbenchId = null, EnvironmentId = null };
        DropClients();
    }

    /// <summary>A client for org-level calls (org details, project list): needs only the token.</summary>
    public PipelineClient ForOrg(string organizationId)
    {
        if (config.Token.Length == 0) throw new NotConfiguredException(["UNITY_JWT"]);
        return clients.GetOrAdd("org:" + organizationId, _ =>
        {
            var c = new PipelineClient(config with { OrganizationId = organizationId });
            c.CallCompleted += Record;
            return c;
        });
    }

    public PipelineClient Default => For(null);

    (string Org, DateTime At, byte[] Json)? membersCache;

    public async Task<byte[]> MembersAsync(CancellationToken ct)
    {
        if (membersCache is { } c && c.Org == config.OrganizationId && DateTime.UtcNow - c.At < TimeSpan.FromMinutes(10))
            return c.Json;
        var json = await ForOrg(config.OrganizationId).GetMembersJsonAsync(ct);
        membersCache = (config.OrganizationId, DateTime.UtcNow, json);
        return json;
    }

    public PipelineClient For(string? branch)
    {
        if (config.Missing() is { Count: > 0 } missing) throw new NotConfiguredException(missing);
        var b = string.IsNullOrWhiteSpace(branch) ? config.Branch : branch.Trim();
        return clients.GetOrAdd(b, _ =>
        {
            var c = new PipelineClient(config with { Branch = b });
            c.CallCompleted += Record;
            return c;
        });
    }

    void Record(ApiCall call)
    {
        lock (activity)
        {
            var text = call.Exchange?.Format(call.At, call.Duration);
            if (text is { Length: > 16_000 }) text = text[..16_000] + "\n… (trimmed)";
            activity.Add(new ActivityItem(++lastActivity, call.At, call.Method, call.Path, call.Status,
                (int)call.Duration.TotalMilliseconds, call.RequestId, call.ErrorCode, call.ErrorDetail,
                call.IsPoll, text, call.Exchange?.ToCurl(), Operation.Current.Value));
            if (activity.Count > 300) activity.RemoveRange(0, activity.Count - 300);
        }
    }

    public object ActivitySince(long after)
    {
        lock (activity)
            return new { last = lastActivity, items = activity.Where(a => a.Id > after).ToList() };
    }

    public object Describe()
    {
        var token = config.Token.Length > 0 ? TokenInfo.Inspect(config.Token) : null;
        return new
        {
            missing = config.Missing(),
            source = config.SourcePath,
            organizationId = config.OrganizationId,
            projectId = config.ProjectId,
            environment = config.Environment,
            branch = config.Branch,
            repository = config.RepositoryUrl,
            platform = config.Platform,
            workbenchId = config.WorkbenchId,
            environmentId = config.EnvironmentId,
            token = token is null ? null : new { token.Kind, token.ExpiresAt, token.IsExpired, token.Issuer, token.Audience, token.KeyId },
            tokenSource = pastedToken is not null ? "pasted" : token is null ? null : "file",
            identity = config.Token.StartsWith("Basic ", StringComparison.Ordinal) ? "service_account" : config.Token.Length > 0 ? "user" : null,
            // Only a user's sign-in uses a token for comments; a service account's is kept on disk but unused.
            collaborationToken = collaborationToken is null || config.Token.StartsWith("Basic ", StringComparison.Ordinal) ? null
                : TokenInfo.Inspect(collaborationToken) is var c ? new { c.Kind, c.ExpiresAt, c.IsExpired, c.Issuer } : null,
        };
    }
}

static class Text
{
    static readonly UTF8Encoding Strict = new(false, true);

    /// <summary>Text if the start has no NULs and decodes as UTF-8 (allowing a cut character at the end).</summary>
    public static bool Looks(byte[] bytes)
    {
        var head = bytes.AsSpan(0, Math.Min(bytes.Length, 4096));
        if (head.IndexOf((byte)0) >= 0) return false;
        var maxCut = bytes.Length > head.Length ? 3 : 0;
        for (var cut = 0; cut <= maxCut && cut < head.Length; cut++)
        {
            try { Strict.GetString(head[..^cut]); return true; }
            catch (DecoderFallbackException) { }
        }
        return head.Length == 0;
    }
}

/// <summary>
/// Collaboration's annotations-search answers without each comment's attachments and camera (seen
/// 2026-10-30): the players' pins and drawings, and the page's "pin"/"drawing" chips, would all be lost on
/// reading. Each result that lacks them gets them from the comment itself (GET annotations/{id}).
/// </summary>
static class CollabSearch
{
    static readonly string[] Fields = ["attachments", "camera", "localSpace", "time"];

    public static async Task<byte[]> WithAttachmentsAsync(PipelineClient c, string projectPath, byte[] bytes, CancellationToken ct)
    {
        System.Text.Json.Nodes.JsonNode? root;
        try { root = System.Text.Json.Nodes.JsonNode.Parse(bytes); }
        catch (System.Text.Json.JsonException) { return bytes; }
        var list = (root?["results"] ?? root?["annotations"]) as System.Text.Json.Nodes.JsonArray;
        var missing = list?.OfType<System.Text.Json.Nodes.JsonObject>()
            .Where(a => a["attachments"] is null && a["annotationId"]?.GetValue<string>() is { Length: > 0 }).ToList();
        if (missing is not { Count: > 0 }) return bytes;
        await Parallel.ForEachAsync(missing, new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = ct }, async (a, t) =>
        {
            var (status, full) = await c.CollaborationAsync(HttpMethod.Get, $"{projectPath}annotations/{a["annotationId"]!.GetValue<string>()}", null, null, t);
            if (status != 200) return;
            try
            {
                if (System.Text.Json.Nodes.JsonNode.Parse(full) is not System.Text.Json.Nodes.JsonObject one) return;
                lock (a)
                    foreach (var f in Fields)
                        if (a[f] is null && one[f] is { } v) a[f] = v.DeepClone();
            }
            catch (System.Text.Json.JsonException) { /* keep the result as searched */ }
        });
        return Encoding.UTF8.GetBytes(root!.ToJsonString());
    }
}
