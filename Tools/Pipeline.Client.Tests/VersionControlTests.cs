using System.Text.RegularExpressions;

namespace Pipeline.Client.Tests;

/// <summary>
/// Every version control a workbench can come from gets the same features. These tests hold the line: the API's
/// workbench types all have a version control here, each one answers the same contract, and the page builds its
/// git and Unity Version Control features on that contract rather than on one kind.
/// </summary>
public class VersionControlTests
{
    // ── fakes: what each tool prints for a repo whose main branch moved from rev A to rev B ──────────

    const string RevA = "A", RevB = "B";

    /// <summary>A version control of <paramref name="kind"/> whose "main" branch is at <paramref name="head"/>, and a "feature" branch.</summary>
    static IVersionControl Fake(string kind, string head, string? mainName = null)
    {
        Task<string> Run(string exe, IReadOnlyList<string> args, CancellationToken ct) => Task.FromResult(kind switch
        {
            "git" => $"{Sha(head)}\trefs/heads/{mainName ?? "main"}\n{Sha("F")}\trefs/heads/feature\n",
            "uvcs" => $"{mainName ?? "/main"}|1|{Guid("0")}\n{mainName ?? "/main"}|7|{Guid(head)}\n/main/feature|5|{Guid("F")}\n",
            _ => throw new NotSupportedException(kind),
        });
        return VersionControls.For(kind, () => "123@cloud", Run);
    }

    /// <summary>The main branch's name for each kind.</summary>
    static string MainOf(string kind) => kind == "uvcs" ? "/main" : "main";

    /// <summary>Revision <paramref name="r"/> as <paramref name="kind"/> writes it.</summary>
    static string Rev(string kind, string r) => kind == "uvcs" ? Guid(r) : Sha(r);
    static string Sha(string r) => new(r[0], 40);
    static string Guid(string r) => $"{new string(r[0], 8)}-1111-2222-3333-444444444444";

    public static TheoryData<string> AllKinds() => new(VersionControls.Kinds);

    // ── the API and this client agree on the kinds ──────────────────────────────────────────────

    [Fact]
    public void EveryWorkbenchTypeTheApiHas_HasAVersionControlHere()
    {
        var spec = File.ReadAllText(SpecPath()).Replace("\r\n", "\n");
        var create = spec[spec.IndexOf("    CreateWorkbenchRequest:", StringComparison.Ordinal)..];
        var typeEnum = Regex.Match(create, @"        type:\s+type: string\s+description:[^\n]*\n\s+enum:\n((?:\s+- \w+\n)+)");
        Assert.True(typeEnum.Success, "CreateWorkbenchRequest.type's enum wasn't found in the spec");
        var apiKinds = Regex.Matches(typeEnum.Groups[1].Value, @"- (\w+)").Select(m => m.Groups[1].Value).ToList();
        Assert.NotEmpty(apiKinds);
        // A kind the API adds must get a version control here before the client ships (and one dropped, go).
        Assert.Equal(apiKinds.Order(), VersionControls.Kinds.Order());
        foreach (var kind in apiKinds) Assert.Equal(kind, VersionControls.For(kind, () => "s@cloud").Kind);
    }

    [Fact]
    public void AKindWithoutAVersionControl_IsRefusedByName()
    {
        var e = Assert.Throws<NotSupportedException>(() => VersionControls.For("perforce"));
        Assert.Contains("perforce", e.Message);
    }

    // ── one contract for every kind ─────────────────────────────────────────────────────────────

    [Theory, MemberData(nameof(AllKinds))]
    public async Task HeadsAreInTheFormTheWorkbenchRecords(string kind)
    {
        var heads = await Fake(kind, RevB).HeadsAsync("repo");
        Assert.Equal(Rev(kind, RevB), heads[MainOf(kind)]);
        Assert.Equal(2, heads.Count);
    }

    [Theory, MemberData(nameof(AllKinds))]
    public async Task AWorkbenchOnAnOlderRevision_IsBehind(string kind)
    {
        var vcs = Fake(kind, RevB);
        var state = VersionControls.Describe(vcs, MainOf(kind), Rev(kind, RevA), await vcs.HeadsAsync("repo"));
        Assert.True(state.Behind);
        Assert.Equal(kind, state.Kind);
        Assert.Equal(Rev(kind, RevB), state.Head);
        Assert.Equal(vcs.Short(Rev(kind, RevB)), state.ShortHead);
        Assert.False(string.IsNullOrEmpty(state.Name));
    }

    [Theory, MemberData(nameof(AllKinds))]
    public async Task AWorkbenchAtTheHead_IsNotBehind(string kind)
    {
        var vcs = Fake(kind, RevB);
        Assert.False(VersionControls.Describe(vcs, MainOf(kind), Rev(kind, RevB), await vcs.HeadsAsync("repo")).Behind);
    }

    [Theory, MemberData(nameof(AllKinds))]
    public async Task AnUnknownBranchOrRevision_IsNeverCalledBehind(string kind)
    {
        var vcs = Fake(kind, RevB);
        var heads = await vcs.HeadsAsync("repo");
        Assert.False(VersionControls.Describe(vcs, null, Rev(kind, RevA), heads).Behind);
        Assert.False(VersionControls.Describe(vcs, "gone", Rev(kind, RevA), heads).Behind);
        Assert.False(VersionControls.Describe(vcs, MainOf(kind), null, heads).Behind);
        Assert.False(VersionControls.Describe(vcs, MainOf(kind), Rev(kind, RevA), null, "couldn't read").Behind);
    }

    [Theory, MemberData(nameof(AllKinds))]
    public void EveryKindHasAShortFormAndAName(string kind)
    {
        var vcs = VersionControls.For(kind, () => "s@cloud");
        var full = Rev(kind, RevA);
        Assert.True(vcs.Short(full).Length is > 0 and <= 12);
        Assert.StartsWith(vcs.Short(full), full);
        Assert.False(string.IsNullOrWhiteSpace(vcs.DisplayName));
    }

    [Theory, MemberData(nameof(AllKinds))]
    public async Task AToolThatFails_SaysWhy(string kind)
    {
        var vcs = VersionControls.For(kind, () => "s@cloud", (exe, _, _) => throw new InvalidOperationException($"{exe}: not signed in"));
        var e = await Assert.ThrowsAsync<InvalidOperationException>(() => vcs.HeadsAsync("repo"));
        Assert.Contains("not signed in", e.Message);
    }

    // ── each kind's own reading ────────────────────────────────────────────────────────────────

    [Fact]
    public void Git_ReadsBranchHeadsFromLsRemote()
    {
        var heads = GitVersionControl.Parse("abc\trefs/heads/main\ndef\trefs/heads/feature/x\n123\trefs/tags/v1\n");
        Assert.Equal("abc", heads["main"]);
        Assert.Equal("def", heads["feature/x"]);
        Assert.False(heads.ContainsKey("v1"));
    }

    [Fact]
    public void Uvcs_TakesEachBranchsHighestChangeset_NotTheLastLine()
    {
        var heads = UvcsVersionControl.Parse("/main|3|g3\n/main|12|g12\n/main|7|g7\n/main/task|5|g5\nnoise\n");
        Assert.Equal("g12", heads["/main"]);
        Assert.Equal("g5", heads["/main/task"]);
        Assert.Equal(2, heads.Count);
    }

    [Fact]
    public async Task Uvcs_AsksForTheRepositoryOnTheOrganizationsServer()
    {
        IReadOnlyList<string>? sent = null;
        var vcs = VersionControls.For("uvcs", () => "3574429749338@cloud", (exe, args, _) => { sent = args; return Task.FromResult(""); });
        await vcs.HeadsAsync("Atrio_demo/Atrio_demo");
        Assert.Contains("on repository 'Atrio_demo/Atrio_demo@3574429749338@cloud'", sent!);
        // A full spec is kept.
        await vcs.HeadsAsync("Game/Game@other@cloud");
        Assert.Contains("on repository 'Game/Game@other@cloud'", sent!);
    }

    // ── the page builds on the contract, not on one kind ──────────────────────────────────────

    [Fact]
    public void ThePage_UpdatesAndPublishesFromTheUpstream_NotFromGitOnly()
    {
        var app = File.ReadAllText(Path.Combine(ToolsDir(), "PipelineExplorer", "wwwroot", "app.js"));
        string Body(string fn)
        {
            var at = app.IndexOf($"function {fn}(", StringComparison.Ordinal);
            Assert.True(at >= 0, $"{fn} not found in app.js");
            var next = app.IndexOf("\nfunction ", at + 10, StringComparison.Ordinal);
            var nextAsync = app.IndexOf("\nasync function ", at + 10, StringComparison.Ordinal);
            var end = new[] { next, nextAsync }.Where(i => i > 0).DefaultIfEmpty(app.Length).Min();
            return app[at..end];
        }
        foreach (var fn in new[] { "renderUpdateButton", "updateWorkbench", "publishWorkbench" })
        {
            var body = Body(fn);
            Assert.Contains("upstream", body);
            Assert.DoesNotContain("App.heads", body);
            Assert.DoesNotContain("gitBranch", body);
        }
        var html = File.ReadAllText(Path.Combine(ToolsDir(), "PipelineExplorer", "wwwroot", "index.html"));
        Assert.DoesNotContain(">Update from git…<", html);
        Assert.DoesNotContain(">Publish to git…<", html);
    }

    [Fact]
    public void Compare_ListsTheBranchesOfEveryVersionControl_NotJustGits()
    {
        var compare = File.ReadAllText(Path.Combine(ToolsDir(), "PipelineExplorer", "wwwroot", "compare.js"));
        // Branches come from every source (allBranchKeys), workbenches by branch key, creation through createWorkbenchOn.
        Assert.Contains("allBranchKeys()", compare);
        Assert.Contains("workbenchesOnKey(", compare);
        Assert.Contains("createWorkbenchOn(", compare);
        Assert.DoesNotContain("App.branches", compare);
        Assert.DoesNotMatch(@"\bworkbenchesOn\(", compare);
        Assert.DoesNotMatch(@"\bworkbenchOptions\(", compare);
        Assert.DoesNotMatch(@"\bcreateWorkbench\(", compare);
        // The server lists every version control's branches as sources, from the same version controls.
        var program = File.ReadAllText(Path.Combine(ToolsDir(), "PipelineExplorer", "Program.cs"));
        Assert.Contains("sources = ", program);
    }

    static string ToolsDir()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "openapi", "asset-pipeline-client-1.0.yaml"))) return d.FullName;
        throw new FileNotFoundException("Tools/openapi/asset-pipeline-client-1.0.yaml not found above the test's folder");
    }

    static string SpecPath() => Path.Combine(ToolsDir(), "openapi", "asset-pipeline-client-1.0.yaml");
}
