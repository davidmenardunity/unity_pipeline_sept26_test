using System.Diagnostics;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace CoAuthoring.Tests;

/// <summary>
/// The Unity project these tools live in (the folder above Tools/ with Assets/ and ProjectSettings/), and what
/// the tests read from it: the installed pipeline package, the running Editor's commands, files and GUIDs.
/// Tests that need the project skip when they run somewhere else.
/// </summary>
static class UnityProject
{
    public static readonly string? Root = Find();

    static string? Find()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
            if (Directory.Exists(Path.Combine(d.FullName, "Assets")) && Directory.Exists(Path.Combine(d.FullName, "ProjectSettings"))
                && Directory.Exists(Path.Combine(d.FullName, "Tools")))
                return d.FullName;
        return null;
    }

    public static string RequireRoot()
    {
        Skip.If(Root == null, "not inside the Unity project");
        return Root!;
    }

    public static string PathOf(params string[] parts) => Path.Combine([RequireRoot(), .. parts]);

    /// <summary>The co-authoring sample scene, as a project path.</summary>
    public const string CoAuthoringScene = "Assets/CoAuthoring/CoAuthoring.unity";
    public const string Barrel = "Assets/Toon Gas Station/Prefabs/Barrel_1F.prefab";

    /// <summary>The version of com.unity.pipeline in Packages/ (embedded) or the lock file.</summary>
    public static string? PipelinePackageVersion()
    {
        var embedded = PathOf("Packages", "com.unity.pipeline", "package.json");
        if (File.Exists(embedded)) return JsonNode.Parse(File.ReadAllText(embedded))?["version"]?.GetValue<string>();
        var lockFile = JsonNode.Parse(File.ReadAllText(PathOf("Packages", "packages-lock.json")));
        return lockFile?["dependencies"]?["com.unity.pipeline"]?["version"]?.GetValue<string>();
    }

    public static string EditorVersion() =>
        Regex.Match(File.ReadAllText(PathOf("ProjectSettings", "ProjectVersion.txt")), @"m_EditorVersion: (\S+)").Groups[1].Value;

    static JsonArray? liveCommands;
    static string? liveWhyNot;

    /// <summary>
    /// The running Editor's commands (<c>unity command --detail full</c>): each has <c>command</c> (what you type,
    /// "gameobject create"), <c>name</c>, <c>group</c>, <c>parameters</c>. Skips the test when no Editor answers.
    /// </summary>
    public static JsonArray LiveCommands()
    {
        RequireRoot();
        if (liveCommands == null && liveWhyNot == null)
        {
            try
            {
                var psi = new ProcessStartInfo("unity", ["command", "--detail", "full", "--limit", "2000", "--format", "json", "--no-banner",
                    "--project-path", Root!])
                { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
                using var p = Process.Start(psi)!;
                var stdout = p.StandardOutput.ReadToEndAsync();
                if (!p.WaitForExit(90_000)) { p.Kill(true); liveWhyNot = "the Editor didn't list its commands within 90 s"; }
                else if (p.ExitCode != 0) liveWhyNot = $"no Editor answered (unity command exited {p.ExitCode})";
                else liveCommands = JsonNode.Parse(stdout.Result)?["commands"] as JsonArray ?? throw new InvalidDataException("no commands in the listing");
            }
            catch (System.ComponentModel.Win32Exception) { liveWhyNot = "the unity CLI isn't on PATH"; }
        }
        Skip.If(liveCommands == null, liveWhyNot);
        return liveCommands!;
    }

    /// <summary>The asset's GUID, from its .meta file.</summary>
    public static string GuidOf(string projectPath) =>
        Regex.Match(File.ReadAllText(PathOf(projectPath + ".meta")), @"guid: (\w+)").Groups[1].Value;

    /// <summary>Every GUID in the project's .meta files, once (for reference checks).</summary>
    public static readonly Lazy<HashSet<string>> AllGuids = new(() =>
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var folder in new[] { "Assets", "Packages" })
            foreach (var meta in Directory.EnumerateFiles(PathOf(folder), "*.meta", SearchOption.AllDirectories))
            {
                var m = Regex.Match(File.ReadAllText(meta), @"guid: (\w+)");
                if (m.Success) set.Add(m.Groups[1].Value);
            }
        // Packages resolved from the registry live in Library/PackageCache.
        var cache = PathOf("Library", "PackageCache");
        if (Directory.Exists(cache))
            foreach (var meta in Directory.EnumerateFiles(cache, "*.meta", SearchOption.AllDirectories))
            {
                var m = Regex.Match(File.ReadAllText(meta), @"guid: (\w+)");
                if (m.Success) set.Add(m.Groups[1].Value);
            }
        return set;
    });
}
