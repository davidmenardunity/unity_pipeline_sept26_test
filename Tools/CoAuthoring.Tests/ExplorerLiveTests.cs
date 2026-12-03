using System.Net;
using System.Text;
using System.Text.Json.Nodes;

namespace CoAuthoring.Tests;

// The co-authoring service as the Explorer runs it (http://127.0.0.1:5280, or PIPELINE_EXPLORER_URL), on a real
// workbench. Read-only: it lists commands, reads the draft, the scene and its hierarchy, listens to the events,
// and reports presence as a test participant, then leaves. It never sends a command, saves or discards (someone's
// draft may be open). Skips when the Explorer isn't running. The workbench is COAUTHOR_TEST_WORKBENCH, else the
// newest ready one.
public sealed class ExplorerLiveTests : IDisposable
{
    static readonly string Base = (Environment.GetEnvironmentVariable("PIPELINE_EXPLORER_URL") ?? "http://127.0.0.1:5280").TrimEnd('/');
    const string Actor = "coauthor-live-test";
    readonly HttpClient http = new() { Timeout = TimeSpan.FromMinutes(3) };

    public ExplorerLiveTests()
    {
        http.DefaultRequestHeaders.Add("X-Pipeline-Explorer", "1");
        http.DefaultRequestHeaders.Add("X-Actor", Actor);
        http.DefaultRequestHeaders.Add("X-Actor-Kind", "agent");
    }

    public void Dispose() => http.Dispose();

    static string? workbench;
    static string? whyNot;

    async Task<string> Workbench()
    {
        if (workbench == null && whyNot == null)
        {
            try
            {
                using var probe = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                (await http.GetAsync($"{Base}/api/config", probe.Token)).EnsureSuccessStatusCode();
                workbench = Environment.GetEnvironmentVariable("COAUTHOR_TEST_WORKBENCH");
                if (string.IsNullOrEmpty(workbench))
                {
                    // The newest validated workbench that has the co-authoring scene (older ones predate it).
                    var list = JsonNode.Parse(await http.GetStringAsync($"{Base}/api/workbenches"))!.AsArray();
                    var candidates = list.Where(w => w!["validation"]?["status"]?.GetValue<string>() == "validated")
                        .OrderByDescending(w => w!["createdAt"]?.GetValue<string>()).Select(w => w!["workbenchId"]!.GetValue<string>()).Take(5).ToList();
                    foreach (var id in candidates)
                    {
                        var scene = await http.GetAsync($"{Base}/api/coauthor/v1/workbenches/{id}/scene?path={Uri.EscapeDataString(UnityProject.CoAuthoringScene)}");
                        if (scene.IsSuccessStatusCode) { workbench = id; break; }
                    }
                    if (workbench == null)
                        whyNot = candidates.Count == 0 ? "no validated workbench"
                            : $"none of the {candidates.Count} newest validated workbenches has {UnityProject.CoAuthoringScene}";
                }
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException) { whyNot = $"the Explorer isn't running at {Base}"; }
        }
        Skip.If(workbench == null, whyNot);
        return workbench!;
    }

    async Task<string> Route(string rest) => $"{Base}/api/coauthor/v1/workbenches/{await Workbench()}{rest}";

    async Task<JsonNode> GetJson(string rest)
    {
        var url = await Route(rest);
        var r = await http.GetAsync(url);
        var body = await r.Content.ReadAsStringAsync();
        Assert.True(r.IsSuccessStatusCode, $"GET {url}: {(int)r.StatusCode} {body}");
        return JsonNode.Parse(body)!;
    }

    [SkippableFact]
    public async Task ListsThePackagesCommandsAndTheProjectsOwn()
    {
        var c = await GetJson("/commands?detail=full");
        Assert.Empty(c["notImplemented"]!.AsArray());
        Assert.True(c["loadErrors"]!.AsArray().Count == 0, c["loadErrors"]!.ToJsonString());
        var commands = c["commands"]!.AsArray();
        // What the running Explorer serves is what this checkout's catalog says.
        var served = commands.Where(x => x!["custom"]?.GetValue<bool>() != true).Select(x => x!["name"]!.GetValue<string>()).Order().ToList();
        Assert.Equal(CoAuthoring.Commands.Catalog.Builtin().All.Select(d => d.Name).Order(), served);
        Assert.Contains(commands, x => x!["name"]!.GetValue<string>() == "scatter_prefab" && x["custom"]?.GetValue<bool>() == true);
    }

    [SkippableFact]
    public async Task ReadsTheDraftTheSceneAndItsHierarchy()
    {
        var draft = await GetJson("/draft");
        Assert.False(string.IsNullOrEmpty(draft["baseRevision"]?.GetValue<string>()), draft.ToJsonString());
        var scene = await GetJson($"/scene?path={Uri.EscapeDataString(UnityProject.CoAuthoringScene)}");
        var items = scene["items"]!.AsArray();
        Assert.NotEmpty(items);
        Assert.True(scene["skipped"]!.AsArray().Count == 0, scene["skipped"]!.ToJsonString());
        Assert.All(items, i => Assert.NotNull(i!["world"]));
        var hierarchy = await GetJson($"/hierarchy?path={Uri.EscapeDataString(UnityProject.CoAuthoringScene)}");
        var roots = hierarchy["roots"]!.AsArray();
        Assert.NotEmpty(roots);
        // Everything the viewer places is somewhere in the hierarchy.
        var paths = new HashSet<string>();
        void Walk(JsonNode n) { paths.Add(n["hierarchyPath"]!.GetValue<string>()); foreach (var c in n["children"]!.AsArray()) Walk(c!); }
        foreach (var r in roots) Walk(r!);
        Assert.All(items, i => Assert.Contains(i!["hierarchyPath"]!.GetValue<string>(), paths));
    }

    [SkippableFact]
    public async Task EventsSayHelloAndPresenceComesAndGoes()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        using var stream = await http.GetStreamAsync(await Route("/events"), cts.Token);
        using var reader = new StreamReader(stream);
        var first = await reader.ReadLineAsync(cts.Token);
        Assert.Equal("event: hello", first);
        var data = await reader.ReadLineAsync(cts.Token);
        Assert.StartsWith("data: ", data);
        Assert.NotNull(JsonNode.Parse(data!["data: ".Length..])!["seq"]);

        var presence = new JsonObject
        {
            ["scene"] = UnityProject.CoAuthoringScene,
            ["camera"] = new JsonObject { ["p"] = new JsonArray(0, 2, -8), ["q"] = new JsonArray(0, 0, 0, 1), ["fov"] = 60, ["aspect"] = 1.6 },
        };
        try
        {
            var put = await http.PutAsync(await Route("/presence"), new StringContent(presence.ToJsonString(), Encoding.UTF8, "application/json"));
            Assert.True(put.IsSuccessStatusCode, await put.Content.ReadAsStringAsync());
            // The stream tells everyone.
            string? line;
            var sawPresence = false;
            while (!sawPresence && (line = await reader.ReadLineAsync(cts.Token)) != null)
                if (line == "event: presence") sawPresence = (await reader.ReadLineAsync(cts.Token))!.Contains(Actor);
            Assert.True(sawPresence, "no presence event named the test participant");
        }
        finally
        {
            var left = await http.DeleteAsync(await Route("/presence"));
            Assert.True(left.IsSuccessStatusCode || left.StatusCode == HttpStatusCode.NotFound);
        }
        var after = await GetJson("/draft");
        Assert.DoesNotContain(Actor, after["participants"]?.ToJsonString() ?? "");
    }

    [SkippableFact]
    public async Task ServesTheCoAuthoringPlayer()
    {
        await Workbench();
        var info = JsonNode.Parse(await http.GetStringAsync($"{Base}/api/coauthor-player"))!;
        Assert.True(info["available"]!.GetValue<bool>(), info["message"]?.GetValue<string>());
        foreach (var key in new[] { "loaderUrl", "dataUrl", "frameworkUrl", "codeUrl" })
        {
            var url = $"{Base}/{info[key]!.GetValue<string>()}";
            using var r = await http.SendAsync(new HttpRequestMessage(HttpMethod.Get, url), HttpCompletionOption.ResponseHeadersRead);
            Assert.True(r.IsSuccessStatusCode, $"{key}: GET {url} → {(int)r.StatusCode}");
        }
        var page = await http.GetStringAsync($"{Base}/levelplayer.html?player=coauthor");
        Assert.Contains("coauthor-player", page);
        Assert.Contains("SendMessage(\"LevelEditor\"", page);
    }
}
