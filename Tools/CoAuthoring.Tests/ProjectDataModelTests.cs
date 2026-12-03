using System.Reflection;
using System.Runtime.Loader;
using System.Text.RegularExpressions;
using CoAuthoring.Commands;
using Unity.DataModel;
using Unity.DataModel.Levels;

namespace CoAuthoring.Tests;

// Is the data model still a faithful model of this project? Co-authoring writes scenes through it, so it has to
// read every scene and prefab the project's Editor (Unity 7) writes, make new objects the way that Editor would,
// and the copy of it that custom commands compile against has to be the one the service runs.
// (Unity.DataModel.Tests already checks that every file round-trips byte for byte.)
public class ProjectDataModelTests
{
    static IEnumerable<string> ProjectFiles(params string[] extensions) =>
        Directory.EnumerateFiles(UnityProject.PathOf("Assets"), "*.*", SearchOption.AllDirectories)
            .Where(p => extensions.Any(e => p.EndsWith(e, StringComparison.OrdinalIgnoreCase)));

    static string Rel(string path) => Path.GetRelativePath(UnityProject.RequireRoot(), path).Replace('\\', '/');

    static UnityFile? Read(string path)
    {
        var text = File.ReadAllText(path);
        return UnityFile.IsYaml(text) ? UnityFile.Parse(text) : null;
    }

    [SkippableFact]
    public void TheHierarchyHasEveryGameObjectOfEveryScene()
    {
        var problems = new List<string>();
        var scenes = 0;
        foreach (var path in ProjectFiles(".unity"))
        {
            var file = Read(path);
            if (file == null) continue;
            scenes++;
            var h = file.Hierarchy;
            foreach (var go in file.Objects.OfType<GameObject>().Where(g => !g.IsStripped))
                if (h.NodeOf(go.FileId) == null) problems.Add($"{Rel(path)}: {go}");
            foreach (var inst in file.Objects.OfType<PrefabInstance>().Where(i => !i.IsStripped))
                if (h.NodeOf(inst.FileId) == null) problems.Add($"{Rel(path)}: {inst}");
        }
        Assert.True(scenes > 0, "no scenes found");
        Assert.True(problems.Count == 0, $"{problems.Count} objects aren't in their scene's hierarchy:\n{string.Join("\n", problems.Take(30))}");
    }

    [SkippableFact]
    public void PrefabInstancesInTheProjectsOwnScenesPointAtAssetsThatExist()
    {
        // The project's own scenes (Asset Store packs' demo scenes are theirs to keep straight).
        var own = new[] { "Assets/Scenes/", "Assets/CoAuthoring/", "Assets/LevelEditor/", "Assets/SceneViewer/", "Assets/AnimationViewer/" };
        var problems = new List<string>();
        foreach (var path in ProjectFiles(".unity").Where(p => own.Any(o => Rel(p).StartsWith(o))))
        {
            var file = Read(path);
            if (file == null) continue;
            foreach (var inst in file.Objects.OfType<PrefabInstance>().Where(i => !i.IsStripped))
                if (inst.SourcePrefab.Guid is { } guid && !UnityProject.AllGuids.Value.Contains(guid))
                    problems.Add($"{Rel(path)}: {inst.Name ?? inst.ToString()} → missing asset {guid}");
        }
        Assert.True(problems.Count == 0, $"{problems.Count} prefab instances point at assets the project doesn't have:\n{string.Join("\n", problems.Take(30))}");
    }

    [SkippableFact]
    public void NewObjectsAreWrittenTheWayThisProjectsEditorWritesThem()
    {
        // The templates new objects are cloned from (saved by an Editor once), against every object of the same
        // class in the project: a newer serializedVersion, or a field Unity writes that the template lacks, means
        // the Editor has moved on and co-authoring writes stale objects.
        var templates = TemplateObjects();
        var newest = new Dictionary<int, (int Version, UnityObject Object, string Path)>();
        foreach (var path in ProjectFiles(".unity", ".prefab"))
        {
            var file = Read(path);
            if (file == null) continue;
            foreach (var o in file.Objects.Where(o => !o.IsStripped && templates.ContainsKey(o.ClassId)))
            {
                var v = (int)(o.GetNumber("serializedVersion") ?? 0);
                if (!newest.TryGetValue(o.ClassId, out var n) || v > n.Version) newest[o.ClassId] = (v, o, Rel(path));
            }
        }
        var problems = new List<string>();
        foreach (var (classId, t) in templates)
        {
            if (!newest.TryGetValue(classId, out var n)) continue;
            var tv = (int)(t.GetNumber("serializedVersion") ?? 0);
            if (n.Version > tv) { problems.Add($"{t.TypeName}: serializedVersion {n.Version} in {n.Path}, {tv} in the template"); continue; }
            if (n.Version < tv) continue;
            var extra = Keys(n.Object).Except(Keys(t)).ToList();
            if (extra.Count > 0) problems.Add($"{t.TypeName}: {n.Path} has {string.Join(", ", extra)}, the template doesn't");
        }
        Assert.True(problems.Count == 0, $"The templates (Unity.DataModel/Templates) are older than what {UnityProject.EditorVersion()} writes:\n{string.Join("\n", problems)}");
    }

    static IEnumerable<string> Keys(UnityObject o) => o.Root.Children.Select(c => c.Key);

    static Dictionary<int, UnityObject> TemplateObjects()
    {
        var assembly = typeof(UnityFile).Assembly;
        var name = assembly.GetManifestResourceNames().Single(n => n.StartsWith("Unity.DataModel.Templates.") && n.EndsWith(".unity"));
        using var reader = new StreamReader(assembly.GetManifestResourceStream(name)!);
        var file = UnityFile.Parse(reader.ReadToEnd().Replace("\r\n", "\n"));
        var byClass = new Dictionary<int, UnityObject>();
        foreach (var o in file.Objects) byClass.TryAdd(o.ClassId, o);
        return byClass;
    }

    [SkippableFact]
    public void TheCoAuthoringSceneReadsAsALevel()
    {
        var file = UnityFile.Parse(File.ReadAllText(UnityProject.PathOf(UnityProject.CoAuthoringScene)));
        var prefabs = LevelScene.PrefabGuids(file).ToDictionary(g => g, g =>
        {
            var path = PrefabPath(g);
            return path == null ? null : PrefabRoot.Read(UnityFile.Parse(File.ReadAllText(UnityProject.PathOf(path))));
        });
        var level = new LevelScene(file, prefabs);
        var (items, skipped) = level.Placeables();
        Assert.NotEmpty(items);
        Assert.True(skipped.Count == 0, string.Join("\n", skipped.Select(s => $"{s.Id}: {s.Reason}")));
        Assert.All(items, i => Assert.False(double.IsNaN(i.World.Position.X), $"{i.Name} has no world position"));
    }

    static string? PrefabPath(string guid)
    {
        foreach (var meta in Directory.EnumerateFiles(UnityProject.PathOf("Assets"), "*.prefab.meta", SearchOption.AllDirectories))
            if (File.ReadAllText(meta).Contains("guid: " + guid)) return Rel(meta[..^5]);
        return null;
    }

    // ── the copy custom commands compile against ───────────────────────────

    [SkippableFact]
    public void ThePluginCopyOfTheDataModelIsTheCurrentOne()
    {
        var plugin = UnityProject.PathOf("Assets", "CoAuthoringCommands", "Plugins", "Unity.DataModel.dll");
        Assert.True(File.Exists(plugin), "no Unity.DataModel.dll in Assets/CoAuthoringCommands/Plugins");
        var context = new AssemblyLoadContext("plugin-copy", isCollectible: true);
        try
        {
            using var image = new MemoryStream(File.ReadAllBytes(plugin));
            var theirs = PublicApi(context.LoadFromStream(image));
            var ours = PublicApi(typeof(UnityFile).Assembly);
            var missing = ours.Except(theirs).OrderBy(x => x).ToList();
            var gone = theirs.Except(ours).OrderBy(x => x).ToList();
            Assert.True(missing.Count == 0 && gone.Count == 0,
                "Assets/CoAuthoringCommands/Plugins/Unity.DataModel.dll isn't the current Unity.DataModel: build it in Release and copy " +
                $"bin/Release/netstandard2.1/Unity.DataModel.dll there.\nNot in the copy: {string.Join(", ", missing.Take(20))}\nOnly in the copy: {string.Join(", ", gone.Take(20))}");
        }
        finally { context.Unload(); }
    }

    static HashSet<string> PublicApi(Assembly a)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (var t in a.GetExportedTypes())
        {
            set.Add(t.FullName!);
            foreach (var m in t.GetMembers(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
                set.Add($"{t.FullName}.{m.Name}{(m is MethodBase mb ? "(" + string.Join(",", mb.GetParameters().Select(p => p.ParameterType.Name)) + ")" : "")}");
        }
        return set;
    }

    [SkippableFact]
    public void TheProjectsCustomCommandsLoadFromTheEditorsBuild()
    {
        var folder = UnityProject.PathOf("Library", "ScriptAssemblies");
        Skip.IfNot(File.Exists(Path.Combine(folder, "Unity.Pipeline.CoAuthoringCommands.dll")), "the Editor hasn't compiled Assets/CoAuthoringCommands");
        var catalog = Catalog.Builtin();
        catalog.LoadCustom(folder);
        Assert.True(catalog.LoadErrors.Count == 0, string.Join("\n", catalog.LoadErrors));
        var scatter = catalog.Find("scatter_prefab");
        Assert.NotNull(scatter);
        Assert.True(scatter!.Custom);
        Assert.Equal(["prefab", "count", "radius", "center", "name"], scatter.Params.Select(p => p.Name));
        Assert.True(scatter.Params[0].Required);
    }

    [SkippableFact]
    public void TheEditorsBuildOfTheCustomCommandsIsUpToDate()
    {
        var dll = UnityProject.PathOf("Library", "ScriptAssemblies", "Unity.Pipeline.CoAuthoringCommands.dll");
        Skip.IfNot(File.Exists(dll), "the Editor hasn't compiled Assets/CoAuthoringCommands");
        var newestSource = Directory.EnumerateFiles(UnityProject.PathOf("Assets", "CoAuthoringCommands"), "*", SearchOption.AllDirectories)
            .Where(p => !p.EndsWith(".meta")).Max(File.GetLastWriteTimeUtc);
        Assert.True(File.GetLastWriteTimeUtc(dll) >= newestSource,
            "Assets/CoAuthoringCommands changed after the Editor last compiled it: the Explorer would load old commands (open the Editor to recompile).");
    }

    [SkippableFact]
    public void ProjectScenesSaySoWhenTheyUseObjectsTheModelDoesntType()
    {
        // Not a failure for every unknown class (components are kept as text), but the classes co-authoring edits
        // have to come back typed: GameObject, Transform/RectTransform, PrefabInstance.
        var file = UnityFile.Parse(File.ReadAllText(UnityProject.PathOf(UnityProject.CoAuthoringScene)));
        foreach (var o in file.Objects)
        {
            if (o.ClassId == ClassId.GameObject) Assert.IsType<GameObject>(o);
            if (o.ClassId is ClassId.Transform or ClassId.RectTransform) Assert.IsType<Transform>(o);
            if (o.ClassId == ClassId.PrefabInstance) Assert.IsType<PrefabInstance>(o);
        }
        Assert.Matches(new Regex("^%YAML 1.1"), file.Text);
    }
}
