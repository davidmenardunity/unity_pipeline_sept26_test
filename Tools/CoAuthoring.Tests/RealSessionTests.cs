using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using CoAuthoring.Commands;
using CoAuthoring.Engine;
using Unity.DataModel;
using Unity.DataModel.Levels;

namespace CoAuthoring.Tests;

/// <summary>
/// The Unity project itself served as a workbench, read-only: revision "1" is the files on disk, and a save
/// becomes a revision kept in memory (nothing is written to the project or to Pipeline).
/// </summary>
sealed class ProjectWorkbench(string root) : IWorkbenchSource
{
    readonly List<Dictionary<string, string>> revisions = [new()];
    readonly object gate = new();
    readonly Lazy<(Dictionary<string, string> GuidToPath, Dictionary<string, string> PathToGuid)> index = new(() =>
    {
        var g2p = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var p2g = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var meta in Directory.EnumerateFiles(Path.Combine(root, "Assets"), "*.meta", SearchOption.AllDirectories))
        {
            var m = Regex.Match(File.ReadAllText(meta), @"guid: (\w+)");
            if (!m.Success) continue;
            var path = Path.GetRelativePath(root, meta[..^5]).Replace('\\', '/');
            g2p[m.Groups[1].Value] = path;
            p2g[path] = m.Groups[1].Value;
        }
        return (g2p, p2g);
    });

    public List<(string Revision, string Message, string[] Paths)> Commits { get; } = [];
    string Head { get { lock (gate) return revisions.Count.ToString(); } }

    public Task<string> HeadAsync(string workbench, CancellationToken ct) => Task.FromResult(Head);

    public Task<string?> ReadTextAsync(string workbench, string revision, string path, CancellationToken ct)
    {
        lock (gate)
            for (var r = int.Parse(revision) - 1; r >= 0; r--)
                if (revisions[r].TryGetValue(path, out var t)) return Task.FromResult<string?>(t);
        var file = Path.Combine(root, path);
        return Task.FromResult(File.Exists(file) ? File.ReadAllText(file) : null);
    }

    public Task<string?> GuidOfAsync(string workbench, string revision, string path, CancellationToken ct) =>
        Task.FromResult(index.Value.PathToGuid.TryGetValue(path, out var g) ? g : null);

    public Task<string?> PathOfAsync(string workbench, string revision, string guid, CancellationToken ct) =>
        Task.FromResult(index.Value.GuidToPath.TryGetValue(guid, out var p) ? p : null);

    public Task<string?> FindScriptAsync(string workbench, string revision, string typeName, CancellationToken ct) =>
        Task.FromResult(index.Value.PathToGuid.FirstOrDefault(kv => kv.Key.EndsWith("/" + typeName + ".cs")).Value);

    public Task<string> CommitAsync(string workbench, string baseRevision, IReadOnlyList<(string Path, string Text)> files, string message, CancellationToken ct)
    {
        lock (gate)
        {
            if (baseRevision != Head) throw new InvalidOperationException($"commit on {baseRevision}, but the head is {Head}");
            revisions.Add(files.ToDictionary(f => f.Path, f => f.Text));
            Commits.Add((Head, message, files.Select(f => f.Path).ToArray()));
            return Task.FromResult(Head);
        }
    }
}

// Co-authoring on the real project: its co-authoring scene, its prefabs, its custom commands (as the Editor
// compiled them), and a save, all through the same queue the Explorer uses. Nothing leaves this process.
public sealed class RealSessionTests : IDisposable
{
    const string Scene = UnityProject.CoAuthoringScene;
    readonly string data = Path.Combine(Path.GetTempPath(), "coauthor-real-tests", Guid.NewGuid().ToString("N"));
    readonly ProjectWorkbench workbench;
    readonly Sessions sessions;
    readonly Runner runner;
    readonly Catalog catalog = Catalog.Builtin();

    public RealSessionTests()
    {
        workbench = new ProjectWorkbench(UnityProject.Root ?? Path.GetTempPath());
        sessions = new Sessions(workbench, data);
        var compiled = UnityProject.Root == null ? null : Path.Combine(UnityProject.Root, "Library", "ScriptAssemblies");
        if (compiled != null) catalog.LoadCustom(compiled);
        runner = new Runner(catalog);
    }

    public void Dispose()
    {
        sessions.Dispose();
        try { Directory.Delete(data, true); } catch (IOException) { }
    }

    async Task<JsonObject> Run(string actor, params string[] lines)
    {
        var body = new JsonObject { ["commands"] = new JsonArray(lines.Select(l => (JsonNode)l).ToArray()) };
        return await runner.RunAsync(await sessions.GetAsync("project"), new Runner.Request(actor, "human", Scene, body, null), CancellationToken.None);
    }

    static void AllOk(JsonObject answer, string[] lines)
    {
        var failed = answer["results"]!.AsArray().Select((r, i) => (Line: lines[i], R: r!))
            .Where(x => x.R["status"]!.GetValue<string>() != "ok").Select(x => $"{x.Line} → {x.R["code"]} {x.R["message"]}").ToList();
        Assert.True(failed.Count == 0, string.Join("\n", failed));
    }

    async Task<UnityFile> Draft() =>
        UnityFile.Parse((await (await sessions.GetAsync("project")).DraftTextAsync(Scene, CancellationToken.None))!);

    [SkippableFact]
    public async Task OpensTheCoAuthoringSceneAndReadsIt()
    {
        UnityProject.RequireRoot();
        var lines = new[] { $"open_scene --path {Scene}", "get_scene_hierarchy", "list_open_scenes" };
        var r = await Run("ana", lines);
        AllOk(r, lines);
        Assert.Equal(0, r["seq"]!.GetValue<long>());   // reading changes nothing
        var roots = r["results"]![1]!["result"]!["roots"]!.AsArray();
        Assert.NotEmpty(roots);
        // Every root in the answer is in the scene file the Editor wrote.
        var file = UnityFile.Parse(File.ReadAllText(UnityProject.PathOf(Scene)));
        foreach (var root in roots) Assert.Single(file.Hierarchy.FindPath("/" + root!["name"]!.GetValue<string>()));
    }

    [SkippableFact]
    public async Task PlacesTheProjectsPrefabsAndSavesOneCommit()
    {
        UnityProject.RequireRoot();
        var lines = new[]
        {
            $"open_scene --path {Scene}",
            $"instantiate_prefab --prefab \"{UnityProject.Barrel}\" --name \"Test Barrel\"",
            "set_transform --target \"/Test Barrel\" --position [3,0,-2] --rotation [0,30,0]",
            "create_gameobject --name \"Test Crate\" --primitive cube",
            "add_component --target \"/Test Crate\" --type Rigidbody",
        };
        AllOk(await Run("ana", lines), lines);
        AllOk(await Run("ben", "rename_gameobject --target \"/Test Crate\" --name \"Test Box\""), ["rename"]);

        var scene = await Draft();
        var barrel = (PrefabInstance)Assert.Single(scene.Hierarchy.FindPath("/Test Barrel")).Object;
        Assert.Equal(UnityProject.GuidOf(UnityProject.Barrel), barrel.SourcePrefab.Guid);
        Assert.Single(scene.Hierarchy.FindPath("/Test Box"));
        // What the Explorer's /scene shows (and the player places): the barrel where it was put.
        var prefabs = LevelScene.PrefabGuids(scene).ToDictionary(g => g, g =>
        {
            var p = workbench.PathOfAsync("project", "1", g, default).Result;
            return p == null || !p.EndsWith(".prefab") ? null : PrefabRoot.Read(UnityFile.Parse(File.ReadAllText(UnityProject.PathOf(p))));
        });
        var level = new LevelScene(scene, prefabs);
        var placed = level.Placeables().Items.Single(i => i.Name == "Test Barrel");
        Assert.Equal(3, placed.World.Position.X, 3);
        Assert.Equal(-2, placed.World.Position.Z, 3);

        var session = await sessions.GetAsync("project");
        var saved = await session.SaveAsync("ana", null, CancellationToken.None);
        var commit = Assert.Single(workbench.Commits);
        Assert.Equal([Scene], commit.Paths);
        Assert.Contains("ana", commit.Message);
        Assert.Contains("ben", commit.Message);
        Assert.Equal("2", saved["revision"]!.GetValue<string>());
        // The saved text is a scene the model (and so Unity's YAML reader) reads back with everything in it.
        var text = (await workbench.ReadTextAsync("project", "2", Scene, default))!;
        var reread = UnityFile.Parse(text);
        Assert.Equal(text, reread.ToText());
        Assert.Single(reread.Hierarchy.FindPath("/Test Barrel"));
        Assert.Single(reread.Hierarchy.FindPath("/Test Box"));
        // The project on disk is untouched.
        Assert.DoesNotContain("Test Barrel", File.ReadAllText(UnityProject.PathOf(Scene)));
    }

    [SkippableFact]
    public async Task RunsTheProjectsOwnCustomCommand()
    {
        UnityProject.RequireRoot();
        Skip.If(catalog.Find("scatter_prefab") == null, "the Editor hasn't compiled Assets/CoAuthoringCommands");
        var lines = new[] { $"open_scene --path {Scene}", $"scatter_prefab --prefab \"{UnityProject.Barrel}\" --count 4 --radius 6 --center [10,0,0] --name Ring" };
        var r = await Run("ana", lines);
        AllOk(r, lines);
        Assert.Equal(4, r["results"]![1]!["result"]!["created"]!.AsArray().Count);
        var scene = await Draft();
        Assert.Equal(4, scene.Objects.OfType<PrefabInstance>().Count(i => i.Name?.StartsWith("Ring ") == true));
    }

    [SkippableFact]
    public async Task TheDemoCrowdPlacesTheProjectsPrefabs()
    {
        UnityProject.RequireRoot();
        var session = await sessions.GetAsync("project");
        var crowd = new DemoCrowd(session, runner);
        crowd.Start(Scene, 2, TimeSpan.FromSeconds(6), new DemoCrowd.Vector(0, 0, 0), [UnityProject.Barrel]);
        await Task.Delay(TimeSpan.FromSeconds(7));
        Assert.False(crowd.IsRunning);
        var scene = await Draft();
        Assert.Contains(scene.Objects.OfType<PrefabInstance>(), i => i.Name?.StartsWith("Alex ") == true || i.Name?.StartsWith("Bea ") == true);
        Assert.DoesNotContain(session.Describe()["changes"]!.AsArray(), c => c!["actor"]!.GetValue<string>() == "anonymous");
    }
}
