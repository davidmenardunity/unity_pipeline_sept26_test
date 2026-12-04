using System.Diagnostics;

namespace Pipeline.Client;

/// <summary>
/// What a client needs from the version control a workbench comes from, the same for every kind: its branches and
/// where each one is, in the form the workbench records its own revision (<c>upstreamRevision</c>). With it, every
/// feature built on "is this workbench behind its branch?" (the Update button, publish checks) works for git and
/// Unity Version Control alike, and a kind the API adds later gets them by implementing this.
/// </summary>
public interface IVersionControl
{
    /// <summary>The workbench <c>type</c> the API uses for it: <c>git</c>, <c>uvcs</c>.</summary>
    string Kind { get; }

    /// <summary>How people call it: "git", "Unity Version Control".</summary>
    string DisplayName { get; }

    /// <summary>
    /// Branch → its latest revision, in the form a workbench's <c>upstreamRevision</c> takes for this kind (a git
    /// commit sha; a Unity Version Control changeset GUID). <paramref name="repository"/> is the workbench's
    /// <c>upstreamRepository</c>.
    /// </summary>
    Task<IReadOnlyDictionary<string, string>> HeadsAsync(string repository, CancellationToken ct = default);

    /// <summary>A revision, short enough to show.</summary>
    string Short(string revision);
}

/// <summary>Where a workbench stands against its branch. The same shape for every version control.</summary>
/// <param name="Kind">The workbench's type: git, uvcs.</param>
/// <param name="Name">The version control's display name.</param>
/// <param name="Branch">The branch it follows, or null when it can't be told.</param>
/// <param name="Revision">The upstream revision it was made from, last pulled, or last published at.</param>
/// <param name="Head">The branch's latest revision, or null when unknown (the branch is gone, or couldn't be read).</param>
/// <param name="Behind">The branch has moved past the workbench: an update would bring changes in.</param>
/// <param name="Error">Why the branch's head couldn't be read, when it couldn't.</param>
public sealed record UpstreamState(string Kind, string Name, string? Branch, string? Revision, string? Head, bool Behind,
    string? ShortRevision, string? ShortHead, string? Error = null);

public static class VersionControls
{
    /// <summary>Every workbench type this client handles. A test keeps it equal to the API's list.</summary>
    public static readonly IReadOnlyList<string> Kinds = ["git", "uvcs"];

    /// <summary>
    /// The version control for a workbench type. <paramref name="uvcsServer"/> names the Unity Version Control server
    /// a repository is on (a Unity Cloud organization's is <c>{orgId}@cloud</c>); <paramref name="run"/> runs a
    /// command line (tests pass a fake). Throws for a type this client doesn't handle yet.
    /// </summary>
    public static IVersionControl For(string kind, Func<string>? uvcsServer = null, CommandRunner? run = null)
    {
        run ??= Commands.RunAsync;
        return kind switch
        {
            "git" => new GitVersionControl(run),
            "uvcs" => new UvcsVersionControl(uvcsServer ?? throw new ArgumentNullException(nameof(uvcsServer), "Unity Version Control needs its server"), run),
            _ => throw new NotSupportedException($"no version control for workbench type '{kind}' yet: add it to VersionControls"),
        };
    }

    /// <summary>Where a workbench on <paramref name="branch"/> at <paramref name="revision"/> stands, given the branches' heads.</summary>
    public static UpstreamState Describe(IVersionControl vcs, string? branch, string? revision, IReadOnlyDictionary<string, string>? heads, string? error = null)
    {
        var head = branch is not null && heads is not null && heads.TryGetValue(branch, out var h) ? h : null;
        var behind = head is not null && !string.IsNullOrEmpty(revision) && !string.Equals(head, revision, StringComparison.OrdinalIgnoreCase);
        return new UpstreamState(vcs.Kind, vcs.DisplayName, branch, revision, head, behind,
            string.IsNullOrEmpty(revision) ? null : vcs.Short(revision), head is null ? null : vcs.Short(head), error);
    }
}

/// <summary>Runs <c>exe args…</c>; returns its standard output, or throws <see cref="InvalidOperationException"/> with its error.</summary>
public delegate Task<string> CommandRunner(string exe, IReadOnlyList<string> args, CancellationToken ct);

public static class Commands
{
    public static async Task<string> RunAsync(string exe, IReadOnlyList<string> args, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(exe) { RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        psi.Environment["GIT_TERMINAL_PROMPT"] = "0";
        Process proc;
        try { proc = Process.Start(psi) ?? throw new InvalidOperationException($"couldn't start {exe}"); }
        catch (System.ComponentModel.Win32Exception e) { throw new InvalidOperationException($"couldn't start {exe}: {e.Message}"); }
        using (proc)
        {
            proc.StandardInput.Close();   // never wait on a prompt
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(40));
            var stdout = proc.StandardOutput.ReadToEndAsync(timeout.Token);
            var stderr = proc.StandardError.ReadToEndAsync(timeout.Token);
            try { await proc.WaitForExitAsync(timeout.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                try { proc.Kill(true); } catch (InvalidOperationException) { }
                throw new InvalidOperationException($"{exe} {args.FirstOrDefault()} timed out");
            }
            if (proc.ExitCode != 0)
            {
                var err = (await stderr.ConfigureAwait(false)).Trim();
                if (err.Length == 0) err = (await stdout.ConfigureAwait(false)).Trim();
                throw new InvalidOperationException($"{exe} {args.FirstOrDefault()}: {err}");
            }
            return await stdout.ConfigureAwait(false);
        }
    }
}

/// <summary>Git: branches and their latest commits from <c>git ls-remote --heads</c> (a public repo needs no credentials).</summary>
public sealed class GitVersionControl(CommandRunner run) : IVersionControl
{
    public string Kind => "git";
    public string DisplayName => "git";
    public string Short(string revision) => revision.Length > 7 ? revision[..7] : revision;

    public async Task<IReadOnlyDictionary<string, string>> HeadsAsync(string repository, CancellationToken ct = default) =>
        Parse(await run("git", ["ls-remote", "--heads", repository], ct).ConfigureAwait(false));

    public static IReadOnlyDictionary<string, string> Parse(string lsRemote) =>
        lsRemote.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Trim().Split('\t'))
            .Where(parts => parts is [_, var r] && r.StartsWith("refs/heads/", StringComparison.Ordinal))
            .ToDictionary(parts => parts[1]["refs/heads/".Length..], parts => parts[0], StringComparer.Ordinal);
}

/// <summary>
/// Unity Version Control: each branch's latest changeset from <c>cm find changeset</c>, run with this computer's
/// Unity Version Control sign-in. A workbench records a changeset by its GUID, so heads are GUIDs too.
/// </summary>
public sealed class UvcsVersionControl(Func<string> server, CommandRunner run) : IVersionControl
{
    public string Kind => "uvcs";
    public string DisplayName => "Unity Version Control";
    public string Short(string revision) => revision.Length > 8 ? revision[..8] : revision;

    /// <summary>The repository as <c>cm</c> names it: a name alone (Game/Game) is on the organization's server.</summary>
    public string Spec(string repository) => repository.Contains('@') ? repository : $"{repository}@{server()}";

    public async Task<IReadOnlyDictionary<string, string>> HeadsAsync(string repository, CancellationToken ct = default) =>
        Parse(await run("cm", ["find", "changeset", $"on repository '{Spec(repository)}'", "--format={branch}|{changesetid}|{guid}", "--nototal"], ct)
            .ConfigureAwait(false));

    /// <summary>Lines of <c>branch|changesetid|guid</c> → each branch's highest changeset's GUID.</summary>
    public static IReadOnlyDictionary<string, string> Parse(string find)
    {
        var best = new Dictionary<string, (long Id, string Guid)>(StringComparer.Ordinal);
        foreach (var line in find.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = line.Trim().Split('|');
            if (parts is not [var branch, var id, var guid] || !long.TryParse(id, out var n) || guid.Length == 0) continue;
            if (!best.TryGetValue(branch, out var b) || n > b.Id) best[branch] = (n, guid);
        }
        return best.ToDictionary(kv => kv.Key, kv => kv.Value.Guid, StringComparer.Ordinal);
    }
}
