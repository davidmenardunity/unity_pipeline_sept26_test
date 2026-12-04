using System.Diagnostics;
using System.Text.Json.Nodes;
using Pipeline.Client;

/// <summary>
/// Push a workbench's changes to its git branch with this machine's git, instead of Pipeline's publish. For when
/// a publish can't run: the workbench has no VCS connection, Pipeline can't read the connection's credential, or
/// its latest revision failed to process.
/// </summary>
/// <remarks>
/// <para>What is pushed: the workbench's pending changes (what differs from the commit it was made from). A file's
/// content comes from the co-authoring draft (Library/CoAuthoring/{wb}/files) when it has one: that is the text a
/// co-authoring Save committed, and Pipeline only serves files from revisions it has processed, so a revision that
/// failed to import never comes back from it. Otherwise it comes from Pipeline (GET files/{path}).</para>
/// <para>Left out: folders (git keeps files), files identical to the commit the workbench was made from, and what
/// Pipeline's own Editor rewrites on every workbench (the URP global settings).</para>
/// <para>How: a temporary worktree of the local repository at that commit; one commit with the files; rebased onto
/// the branch's latest commit on origin (refused if someone else changed the same files); pushed with the git
/// credentials this machine already has. The local checkout and its branch aren't touched. No token passes
/// through this app.</para>
/// </remarks>
static class LocalGitPush
{
    /// <summary>Changes Pipeline's own Editor makes on every workbench when it imports: never pushed from here.</summary>
    static readonly Dictionary<string, string> PipelineWrites = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Assets/Settings/UniversalRenderPipelineGlobalSettings.asset"] = "Pipeline's own Editor rewrites it on every workbench",
        ["Assets/Settings/UniversalRenderPipelineGlobalSettings.asset.meta"] = "Pipeline's own Editor rewrites it on every workbench",
    };

    sealed record Change(string Path, string Kind, string? Source, byte[]? Bytes, string? Skip);

    sealed record Plan(string Repository, string Branch, string BaseCommit, string RepoRoot, string ProjectDirectory, List<Change> Changes)
    {
        public IEnumerable<Change> ToPush => Changes.Where(c => c.Skip == null);

        public object Describe() => new
        {
            repository = Repository, branch = Branch, baseCommit = BaseCommit,
            files = ToPush.Select(c => new { path = c.Path, kind = c.Kind, source = c.Source, bytes = c.Bytes?.Length }),
            skipped = Changes.Where(c => c.Skip != null).Select(c => new { path = c.Path, kind = c.Kind, reason = c.Skip }),
        };
    }

    public static void MapLocalGitPush(this RouteGroupBuilder api, string projectRoot, Func<string, string?> gitBranchOf)
    {
        // What a push would send, without pushing.
        api.MapGet("/workbenches/{wb}/push-local", async (Pipelines p, string wb, CancellationToken ct) =>
        {
            var plan = await PlanAsync(p.Default, wb, projectRoot, gitBranchOf, ct);
            return Results.Ok(plan.Describe());
        });

        api.MapPost("/workbenches/{wb}/push-local", async (Pipelines p, string wb, PublishRequest body, ILoggerFactory logs, CancellationToken ct) =>
        {
            var plan = await PlanAsync(p.Default, wb, projectRoot, gitBranchOf, ct);
            if (!plan.ToPush.Any()) return Results.BadRequest(new { error = "Nothing to push: the workbench has no changes of its own since the commit it was made from." });
            var message = string.IsNullOrWhiteSpace(body.Message) ? $"Changes from Pipeline workbench {wb[..8]}" : body.Message.Trim();
            var result = await PushAsync(plan, message + $"\n\nPushed from Pipeline workbench {wb} with the Pipeline Explorer (local git).", logs.CreateLogger("LocalGitPush"), ct);
            return Results.Ok(result);
        });
    }

    static async Task<Plan> PlanAsync(PipelineClient c, string wb, string projectRoot, Func<string, string?> gitBranchOf, CancellationToken ct)
    {
        var w = await c.GetWorkbenchAsync(wb, ct);
        var repository = w.UpstreamRepository ?? throw Bad("Pipeline didn't say which repository this workbench was made from.");
        var baseCommit = w.UpstreamRevision ?? throw Bad("Pipeline didn't say which commit this workbench was made from.");
        var branch = gitBranchOf(wb) ?? w.UpstreamBranch ?? throw Bad("Can't tell which git branch this workbench was made from.");
        var root = (await GitAsync(projectRoot, ["rev-parse", "--show-toplevel"], ct)).Trim();
        var origin = (await GitAsync(root, ["remote", "get-url", "origin"], ct)).Trim();
        if (Norm(origin) != Norm(repository))
            throw Bad($"This checkout's origin is {origin}, but the workbench was made from {repository}: push from a checkout of that repository.");
        var projectDirectory = (w.ProjectDirectory ?? "").Trim('/');

        var pending = await c.ListPendingChangesAsync(wb, ct, limit: 500, budget: TimeSpan.FromMinutes(2));
        var draft = Path.Combine(Environment.GetEnvironmentVariable("COAUTHOR_DATA") is { Length: > 0 } d ? d : Path.Combine(projectRoot, "Library", "CoAuthoring"), wb, "files");
        var changes = new List<Change>();
        foreach (var n in pending["changes"] as JsonArray ?? [])
        {
            var path = n?["path"]?.GetValue<string>() ?? "";
            var kind = n?["kind"]?.GetValue<string>() ?? "modified";
            if (path.Length == 0) continue;
            if (PipelineWrites.TryGetValue(path, out var why)) { changes.Add(new(path, kind, null, null, why)); continue; }
            if (n?["isFolder"]?.GetValue<bool>() == true || !Path.GetFileName(path.TrimEnd('/')).Contains('.'))
            { changes.Add(new(path, kind, null, null, "a folder (git keeps files, not folders)")); continue; }
            if (kind == "removed") { changes.Add(new(path, kind, "removed", null, null)); continue; }

            byte[] bytes; string source;
            var local = Path.Combine(draft, path.Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(local)) { bytes = await File.ReadAllBytesAsync(local, ct); source = "co-authoring save"; }
            else
            {
                try { bytes = await c.GetFileAsync(wb, "", path, null, ct); source = "Pipeline"; }
                catch (PipelineApiException e) when (e.Status is 404 or 409) { changes.Add(new(path, kind, null, null, $"Pipeline couldn't read it ({e.Status})")); continue; }
            }
            var inGit = await GitBytesAsync(root, $"{baseCommit}:{RepoPath(projectDirectory, path)}", ct);
            if (inGit != null && inGit.AsSpan().SequenceEqual(bytes)) { changes.Add(new(path, kind, source, null, "the same as in git")); continue; }
            changes.Add(new(path, kind, source, bytes, null));
        }
        return new Plan(repository, branch, baseCommit, root, projectDirectory, changes);
    }

    static async Task<object> PushAsync(Plan plan, string message, ILogger log, CancellationToken ct)
    {
        var tree = Path.Combine(Path.GetTempPath(), "pipeline-push-" + Guid.NewGuid().ToString("N")[..12]);
        var root = plan.RepoRoot;
        await GitAsync(root, ["fetch", "--quiet", "origin", $"+refs/heads/{plan.Branch}:refs/remotes/origin/{plan.Branch}"], ct, TimeSpan.FromMinutes(2));
        var headBefore = (await GitAsync(root, ["rev-parse", $"refs/remotes/origin/{plan.Branch}"], ct)).Trim();
        await GitAsync(root, ["worktree", "add", "--detach", "--quiet", tree, plan.BaseCommit], ct, TimeSpan.FromMinutes(2));
        try
        {
            foreach (var change in plan.ToPush)
            {
                var repoPath = RepoPath(plan.ProjectDirectory, change.Path);
                var file = Path.Combine(tree, repoPath.Replace('/', Path.DirectorySeparatorChar));
                if (change.Kind == "removed") { await GitAsync(tree, ["rm", "--quiet", "--ignore-unmatch", "--", repoPath], ct); continue; }
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                await File.WriteAllBytesAsync(file, change.Bytes!, ct);
                await GitAsync(tree, ["add", "--", repoPath], ct);
            }
            await GitAsync(tree, ["commit", "--quiet", "-m", message], ct);
            // Onto the branch as it is now: refused if someone changed the same lines since the workbench was made.
            try { await GitAsync(tree, ["rebase", "--quiet", $"refs/remotes/origin/{plan.Branch}"], ct, TimeSpan.FromMinutes(1)); }
            catch (InvalidOperationException e)
            {
                try { await GitAsync(tree, ["rebase", "--abort"], ct); } catch (InvalidOperationException) { }
                throw Bad($"{plan.Branch} changed the same files since the workbench was made ({plan.BaseCommit[..7]}), so nothing was pushed. {e.Message}");
            }
            var commit = (await GitAsync(tree, ["rev-parse", "HEAD"], ct)).Trim();
            // The machine's own git credentials (credential manager, SSH key): this app never sees them.
            await GitAsync(tree, ["push", "--quiet", "origin", $"HEAD:refs/heads/{plan.Branch}"], ct, TimeSpan.FromMinutes(3));
            log.LogInformation("Pushed {Count} file(s) from workbench to {Branch} as {Commit}.", plan.ToPush.Count(), plan.Branch, commit[..7]);
            await GitAsync(root, ["fetch", "--quiet", "origin", $"+refs/heads/{plan.Branch}:refs/remotes/origin/{plan.Branch}"], ct, TimeSpan.FromMinutes(1));
            return new
            {
                branch = plan.Branch, commit, headBefore, repository = plan.Repository,
                files = plan.ToPush.Select(c => new { path = c.Path, kind = c.Kind, source = c.Source }),
                skipped = plan.Changes.Where(c => c.Skip != null).Select(c => new { path = c.Path, reason = c.Skip }),
            };
        }
        finally
        {
            try { await GitAsync(root, ["worktree", "remove", "--force", tree], CancellationToken.None); }
            catch (InvalidOperationException e) { log.LogWarning("Couldn't remove the temporary worktree {Tree}: {Message}", tree, e.Message); }
        }
    }

    static string RepoPath(string projectDirectory, string path) => projectDirectory.Length == 0 ? path : $"{projectDirectory}/{path}";

    static string Norm(string url)
    {
        var u = url.Trim().ToLowerInvariant().Replace("git@github.com:", "https://github.com/").TrimEnd('/');
        return u.EndsWith(".git") ? u[..^4] : u;
    }

    // Shown to the page as the error (the app turns InvalidOperationException into an error answer).
    static InvalidOperationException Bad(string message) => new(message);

    static async Task<string> GitAsync(string dir, string[] args, CancellationToken ct, TimeSpan? timeout = null)
    {
        var (code, stdout, stderr) = await RunAsync(dir, args, ct, timeout);
        if (code != 0) throw new InvalidOperationException($"git {args[0]}: {(stderr.Trim().Length > 0 ? stderr.Trim() : stdout.Trim())}");
        return stdout;
    }

    /// <summary>A blob's bytes (<c>commit:path</c>), or null when the commit doesn't have that path.</summary>
    static async Task<byte[]?> GitBytesAsync(string dir, string spec, CancellationToken ct)
    {
        var psi = Start(dir, ["cat-file", "blob", spec]);
        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("couldn't start git");
        using var buffer = new MemoryStream();
        var copy = proc.StandardOutput.BaseStream.CopyToAsync(buffer, ct);
        var err = proc.StandardError.ReadToEndAsync(ct);
        await Task.WhenAll(copy, err, proc.WaitForExitAsync(ct));
        return proc.ExitCode == 0 ? buffer.ToArray() : null;
    }

    static async Task<(int Code, string Stdout, string Stderr)> RunAsync(string dir, string[] args, CancellationToken ct, TimeSpan? timeout)
    {
        using var proc = Process.Start(Start(dir, args)) ?? throw new InvalidOperationException("couldn't start git");
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeout ?? TimeSpan.FromSeconds(30));
        var stdout = proc.StandardOutput.ReadToEndAsync(limit.Token);
        var stderr = proc.StandardError.ReadToEndAsync(limit.Token);
        try { await proc.WaitForExitAsync(limit.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            proc.Kill(true);
            throw new InvalidOperationException($"git {args[0]} timed out");
        }
        return (proc.ExitCode, await stdout, await stderr);
    }

    static ProcessStartInfo Start(string dir, string[] args)
    {
        var psi = new ProcessStartInfo("git") { RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = dir, UseShellExecute = false };
        foreach (var a in args) psi.ArgumentList.Add(a);
        // Never wait on a terminal prompt (a credential manager's own window still works).
        psi.Environment["GIT_TERMINAL_PROMPT"] = "0";
        return psi;
    }
}
