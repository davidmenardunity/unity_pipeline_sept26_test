using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using CoAuthoring.Commands;

namespace CoAuthoring.Tests;

// The commands co-authoring takes are meant to be the pipeline package's own: same names, same parameters, typed
// the way `unity command` takes them. These tests hold the service to the package installed in this project and
// to the Editor that's running (the live ones skip when no Editor answers), and check that everything that sends
// commands (the page, the demo crowd, Claude, the MCP server, the README) only sends commands the service takes.
public class PackageContractTests
{
    static readonly Catalog Catalog = Catalog.Builtin();

    static JsonObject CatalogFile() =>
        JsonNode.Parse(File.ReadAllText(UnityProject.PathOf("Tools", "CoAuthoring", "catalog.json")))!.AsObject();

    [SkippableFact]
    public void TheCatalogWasCapturedFromTheInstalledPackage()
    {
        var source = CatalogFile()["source"]!.GetValue<string>();
        var captured = Regex.Match(source, @"com\.unity\.pipeline (\S+?),").Groups[1].Value;
        var installed = UnityProject.PipelinePackageVersion();
        Assert.True(captured == installed,
            $"catalog.json describes com.unity.pipeline {captured} ({source}), but the project has {installed}. " +
            "Capture it again from the running Editor (unity command --detail full --format json).");
    }

    [Fact]
    public void EveryCatalogCommandRunsHere()
    {
        Assert.Empty(Catalog.NotImplemented);
        foreach (var name in Builtins.All.Keys) Assert.NotNull(Catalog.Find(name));
    }

    [SkippableFact]
    public void EveryCommandThisServiceTakesIsThePackagesOwn()
    {
        var live = UnityProject.LiveCommands();
        var typed = live.Select(c => c!["command"]!.GetValue<string>()).ToHashSet(StringComparer.Ordinal);
        var missing = Catalog.All.Where(c => !c.Custom && !typed.Contains(c.Name)).Select(c => $"{c.Name} (the Editor has {Guess(live, c)})").ToList();
        Assert.True(missing.Count == 0,
            $"{missing.Count} of {Catalog.All.Count(c => !c.Custom)} commands aren't the running Editor's (com.unity.pipeline " +
            $"{UnityProject.PipelinePackageVersion()}): {string.Join("; ", missing)}");
    }

    // What the package calls a command now: the same description, else the same short name in some group (the
    // gameobject group first when several groups have it), else a rename whose description changed too.
    static string Guess(JsonArray live, CommandDef c)
    {
        var hits = Counterparts(live, c);
        return hits.Count == 0 ? "nothing like it" : string.Join(" or ", hits.Select(h => $"'{h}'"));
    }

    static readonly Dictionary<string, string> RenamedAndRewritten = new()
    {
        ["set_component_properties"] = "component set_properties",
        ["get_serialized_fields"] = "component get_fields",
        ["set_serialized_field"] = "component set_field",
    };

    static List<string> Counterparts(JsonArray live, CommandDef c)
    {
        string Typed(JsonNode? l) => l!["command"]!.GetValue<string>();
        var byDescription = live.Where(l => l!["description"]?.GetValue<string>() == c.Description).Select(Typed).Distinct().ToList();
        if (byDescription.Count > 0) return byDescription;
        var shortName = c.Name.Contains(' ') ? c.Name[(c.Name.LastIndexOf(' ') + 1)..] : c.Name;
        var byName = live.Where(l => l!["name"]!.GetValue<string>() == shortName).Select(Typed).Distinct().ToList();
        if (byName.Count > 1 && byName.Contains($"gameobject {shortName}")) return [$"gameobject {shortName}"];
        if (byName.Count > 0) return byName;
        return RenamedAndRewritten.TryGetValue(c.Name, out var known) && live.Any(l => Typed(l) == known) ? [known] : [];
    }

    [SkippableFact]
    public void ParametersMatchThePackage()
    {
        var all = UnityProject.LiveCommands();
        var live = all.ToDictionary(c => c!["command"]!.GetValue<string>(), c => c!.AsObject());
        var problems = new List<string>();
        foreach (var def in Catalog.All.Where(c => !c.Custom))
        {
            // The same command, or (renamed) its one unambiguous counterpart: compared under the package's name.
            var name = def.Name;
            if (!live.ContainsKey(name))
            {
                var guess = Counterparts(all, def);
                if (guess.Count != 1) { problems.Add($"{def.Name}: no single package command to compare with ({(guess.Count == 0 ? "none" : string.Join(", ", guess))})"); continue; }
                name = guess[0];
            }
            var cmd = live[name];
            var label = name == def.Name ? def.Name : $"{def.Name} (now '{name}')";
            var theirs = cmd["parameters"]!.AsArray().ToDictionary(p => p!["name"]!.GetValue<string>(), p => p!.AsObject());
            foreach (var p in def.Params)
            {
                if (!theirs.TryGetValue(p.Name, out var t)) { problems.Add($"{label} --{p.Name}: the package has no such parameter"); continue; }
                if (t["type"]!.GetValue<string>() != p.Type) problems.Add($"{label} --{p.Name}: {p.Type} here, {t["type"]} in the package");
                if ((t["required"]?.GetValue<bool>() ?? false) != p.Required) problems.Add($"{label} --{p.Name}: required={p.Required} here, {t["required"]} in the package");
            }
            foreach (var extra in theirs.Keys.Where(n => def.Params.All(p => p.Name != n)))
                problems.Add($"{label} --{extra}: the package takes it, this service doesn't");
        }
        Assert.True(problems.Count == 0, string.Join("\n", problems));
    }

    // The lines a person or agent would type for the package (com.unity.pipeline 1.1), run against the service.
    public static readonly string[] PackageLines =
    [
        "scene open --path Assets/Scenes/Level.unity",
        "gameobject create --name Crate --primitive cube",
        "gameobject set_transform --target /Crate --position [1,2,3] --rotation [0,90,0]",
        "component add --target /Crate --type Rigidbody",
        "component set_properties --target /Crate --type Rigidbody --properties {\"m_Mass\": 3.5}",
        "component get_properties --target /Crate --type Rigidbody",
        "gameobject rename --target /Crate --name Box",
        "gameobject find --name Box",
        "prefab instantiate --prefab Assets/Prefabs/Barrel.prefab --name Keg",
        "gameobject set_parent --target /Keg --parent /Box",
        "gameobject set_active --target /Box/Keg --active false",
        "gameobject delete --target /Box/Keg",
        "scene get_hierarchy",
        "scene list_open",
    ];

    [SkippableFact]
    public void ThoseLinesAreThePackagesCommands()
    {
        var typed = UnityProject.LiveCommands().Select(c => c!["command"]!.GetValue<string>()).ToHashSet();
        foreach (var line in PackageLines)
        {
            var words = line.Split(' ');
            Assert.True(typed.Contains($"{words[0]} {words[1]}"), $"'{words[0]} {words[1]}' isn't a command of the running Editor: update {nameof(PackageLines)}");
        }
    }

    [Fact]
    public async Task TakesThePackagesCommandLines()
    {
        using var h = new Harness();
        var r = await h.Run("ana", PackageLines);
        var failed = r["results"]!.AsArray().Select((x, i) => (Line: PackageLines[i], Result: x!.AsObject()))
            .Where(x => x.Result["status"]!.GetValue<string>() != "ok")
            .Select(x => $"{x.Line} → {x.Result["status"]} {x.Result["code"]} {x.Result["message"]}").ToList();
        Assert.True(failed.Count == 0, $"{failed.Count} of {PackageLines.Length} lines didn't run:\n{string.Join("\n", failed)}");
    }

    [Fact]
    public async Task TakesTheFullUnityCommandLine()
    {
        using var h = new Harness();
        Assert.Equal("ok", Harness.Status(await h.Run("ana", "unity command gameobject create --name Crate")));
    }

    // ── callers ───────────────────────────────────────────────────────────

    // A command line inside a string: one or two lowercase words, then an option ("set_transform --target",
    // "gameobject create --name"), or a {command: "…"} object.
    static readonly Regex LineInText = new(@"[""'`]((?:unity command )?[a-z][a-z_.]*(?: [a-z][a-z_]*)?) --[a-z]", RegexOptions.Compiled);
    static readonly Regex CommandField = new(@"[""']?command[""']?\s*[:=]\s*[""']([a-z][a-z_.]*(?: [a-z][a-z_]*)?)[""']", RegexOptions.Compiled);
    // Commands named in prose (Claude's system prompt): a verb_noun word like get_scene_hierarchy. The MCP tools
    // Claude calls them through (unity_command, list_commands, find_assets) aren't commands.
    static readonly Regex CommandWord = new(@"(?<!(?:gameobject|component|scene|prefab|job) )\b((?:create|find|set|get|delete|rename|add|remove|instantiate|open|list)_[a-z_]+)\b", RegexOptions.Compiled);
    static readonly HashSet<string> NotCommands = ["find_assets", "unity_command", "list_commands"];
    // A package command named in prose: "gameobject create", "component set_properties", "job batch".
    static readonly Regex GroupedWord = new(@"\b((?:gameobject|component|scene|prefab|job) (?:create|find|delete|rename|add|remove|instantiate|open|batch|(?:create|set|get|list)_[a-z_]+))\b", RegexOptions.Compiled);

    public static TheoryData<string> Callers() =>
    [
        "Tools/PipelineExplorer/wwwroot/coauthor.js",
        "Tools/CoAuthoring/Engine/DemoCrowd.cs",
        "Tools/PipelineExplorer/ClaudeAssistant.cs",
        "Tools/CoAuthoring/mcp/coauthor-mcp.mjs",
        "Tools/CoAuthoring/README.md",
    ];

    [SkippableTheory]
    [MemberData(nameof(Callers))]
    public void CallersOnlySendCommandsTheServiceTakes(string file)
    {
        var text = File.ReadAllText(UnityProject.PathOf(file.Split('/')));
        var known = Catalog.All.Select(c => c.Name).Concat(["scatter_prefab"]).ToHashSet();
        // The README explains that the names from before 1.0 still work; everything else uses the 1.1 names.
        if (file.EndsWith("README.md")) known.UnionWith(Catalog.All.SelectMany(c => c.Aliases));
        var used = LineInText.Matches(text).Select(m => m.Groups[1].Value).Concat(CommandField.Matches(text).Select(m => m.Groups[1].Value))
            .Concat(CommandWord.Matches(text).Select(m => m.Groups[1].Value).Where(w => !NotCommands.Contains(w)))
            .Concat(GroupedWord.Matches(text).Select(m => m.Groups[1].Value))
            .Select(n => n.StartsWith("unity command ") ? n["unity command ".Length..] : n)
            // "gameobject create --name": two words; "set_transform /Root --position": the first word is the command.
            .Select(n => known.Contains(n) ? n : n.Split(' ')[0])
            // "unity command test run": the Editor's own test runner, not a co-authoring command.
            .Where(n => n is not ("unity" or "test")).Distinct().ToList();
        Assert.NotEmpty(used);
        var unknown = used.Where(n => !known.Contains(n)).ToList();
        Assert.True(unknown.Count == 0, $"{file} sends commands the service doesn't take: {string.Join(", ", unknown)}");
    }

    // ── custom commands declared with the package's attribute ─────────────

    [Fact]
    public void CustomCommandsDeclaredThePackagesWaysAreNamedLikeThePackageNamesThem()
    {
        var c = Catalog.Builtin();
        c.AddCustom(typeof(PackageShaped.Commands).Assembly);
        var names = c.All.Where(d => d.Custom && d.Package == typeof(PackageShaped.Commands).Assembly.GetName().Name).Select(d => d.Name).ToList();
        // [CliCommand("demo", "ring", …)] is typed `unity command demo ring`; [CliCommand("demo.tools.line", …)] is
        // `demo.tools line`; [CliCommand("plain_name", …)] stays `plain_name` (the global group).
        Assert.Contains("demo ring", names);
        Assert.Contains("demo.tools line", names);
        Assert.Contains("plain_name", names);
        // A description is never taken for a name.
        Assert.DoesNotContain(names, n => n.Contains("Place copies"));
    }
}
