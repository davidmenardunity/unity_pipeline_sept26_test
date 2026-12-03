using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Pipeline.Client;

/// <summary>
/// Content archives kept on disk, shared with the Unity project's Pipeline check (Tools > Pipeline >
/// End-to-End Check), which writes the same layout: Library/PipelineArchives/{key}/{guid}.ca.
/// </summary>
/// <remarks>
/// Pipeline builds an archive per workbench and doesn't reuse one across workbenches, so a new workbench at
/// the same commit spends many minutes rebuilding what another already made. Here an archive is reused when
/// everything that goes into it is the same: the repository, the commit the workbench was made from, its
/// project folder, its Editor version, and its pending changes (path, kind and a hash of the file's contents).
/// The pending changes count because Pipeline's own Editor writes some on every workbench when it imports
/// (Assets/Resources, the URP global settings): workbenches with the same ones share archives, and any edit
/// of your own gives another key. The key is a hash of all that; key.json beside the archives says what it was.
/// </remarks>
sealed class ArchiveStore
{
    readonly string root;
    readonly ILogger log;

    ArchiveStore(string root, ILogger log)
    {
        this.root = root;
        this.log = log;
    }

    public string Root => root;

    /// <summary>The store in the Unity project this app lives in (the folder with Assets and ProjectSettings above it).</summary>
    public static ArchiveStore ForProject(string contentRoot, ILogger log)
    {
        for (var dir = new DirectoryInfo(contentRoot); dir is not null; dir = dir.Parent)
            if (Directory.Exists(Path.Combine(dir.FullName, "Assets")) && Directory.Exists(Path.Combine(dir.FullName, "ProjectSettings")))
                return new ArchiveStore(Path.Combine(dir.FullName, "Library", "PipelineArchives"), log);
        // Not inside a Unity project: keep them beside the app's other local data.
        return new ArchiveStore(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "PipelineExplorer", "archives"), log);
    }

    /// <summary>What an archive on this workbench is built from.</summary>
    public sealed record Inputs(string Repository, string Commit, string ProjectDirectory, string EditorVersion,
        IReadOnlyList<string> Changes)
    {
        /// <summary>
        /// The folder name: the short commit, then a hash of everything, so the same commit with another Editor or
        /// other pending changes differs. Must match the Unity check's LocalArchiveStore.Inputs.Key.
        /// </summary>
        public string Key
        {
            get
            {
                var text = $"{Repository.Trim().TrimEnd('/').ToLowerInvariant()}\n{Commit}\n{ProjectDirectory.Trim('/')}\n{EditorVersion}"
                           + string.Concat(Changes.Select(c => "\n" + c));
                var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
                return $"{Commit[..Math.Min(12, Commit.Length)]}-{hash[..10]}";
            }
        }

        public string Describe() =>
            $"commit {Commit[..Math.Min(8, Commit.Length)]}, Editor {EditorVersion}, {Changes.Count} pending change{(Changes.Count == 1 ? "" : "s")}";
    }

    /// <summary>Workbenches with more pending changes than this aren't cached (each change's file is read to hash it).</summary>
    const int MaxChanges = 50;

    /// <summary>
    /// What the workbench's archives are built from, else null and why it can't tell: Pipeline didn't say which
    /// commit, or there are too many pending changes to compare.
    /// </summary>
    public async Task<(Inputs? Inputs, string? WhyNot)> InputsAsync(PipelineClient client, string workbenchId, CancellationToken ct)
    {
        try
        {
            var w = await client.GetWorkbenchAsync(workbenchId, ct);
            if (string.IsNullOrEmpty(w.UpstreamRevision) || string.IsNullOrEmpty(w.UpstreamRepository))
                return (null, "Pipeline didn't say which commit this workbench was made from");
            // Waits out a project service that's starting, a few minutes at most.
            var pending = await client.ListPendingChangesAsync(workbenchId, ct, limit: MaxChanges + 1, budget: TimeSpan.FromMinutes(3));
            var entries = (pending["changes"] as JsonArray ?? [])
                .Select(n => (Kind: n?["kind"]?.GetValue<string>() ?? "", Path: n?["path"]?.GetValue<string>() ?? ""))
                .OrderBy(c => c.Path, StringComparer.Ordinal).ThenBy(c => c.Kind, StringComparer.Ordinal).ToList();
            if (entries.Count > MaxChanges)
                return (null, $"the workbench has more than {MaxChanges} pending changes");
            var changes = new List<string>();
            foreach (var (kind, path) in entries)
                changes.Add($"{kind} {path} {(kind == "removed" ? "-" : LooksLikeFolder(path) ? "folder" : await ContentHashAsync(client, workbenchId, path, ct))}");
            return (new Inputs(w.UpstreamRepository, w.UpstreamRevision, w.ProjectDirectory ?? "",
                string.IsNullOrEmpty(w.EditorVersion) ? "(project's)" : w.EditorVersion, changes), null);
        }
        catch (PipelineApiException e)
        {
            return (null, $"couldn't tell what it's built from ({e.Status} {e.Code ?? e.Detail})");
        }
    }

    /// <summary>
    /// A path with no extension in its last part: a folder (Assets/Resources), not read. Unity assets all have one.
    /// Must match the Unity check's LocalArchiveStore.
    /// </summary>
    static bool LooksLikeFolder(string path) => !Path.GetFileName(path.TrimEnd('/')).Contains('.');

    /// <summary>The file's SHA-256 at the workbench's head; "folder" when it isn't a file after all.</summary>
    static async Task<string> ContentHashAsync(PipelineClient client, string workbenchId, string path, CancellationToken ct)
    {
        try
        {
            var bytes = await client.GetFileAsync(workbenchId, "", path, null, ct);
            return Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        }
        catch (PipelineApiException e) when (e.Status is 400 or 404 or 409 or 422)
        {
            return "folder";
        }
    }

    string PathFor(Inputs inputs, string guid) => Path.Combine(root, inputs.Key, $"{guid.ToLowerInvariant()}.ca");

    public byte[]? Read(Inputs inputs, string guid)
    {
        var path = PathFor(inputs, guid);
        try { return File.Exists(path) ? File.ReadAllBytes(path) : null; }
        catch (IOException e)
        {
            log.LogWarning("Couldn't read the cached archive {Path} ({Message}).", path, e.Message);
            return null;
        }
    }

    public void Write(Inputs inputs, string guid, byte[] bytes, string workbenchId)
    {
        var path = PathFor(inputs, guid);
        try
        {
            var folder = Path.GetDirectoryName(path)!;
            Directory.CreateDirectory(folder);
            var keyFile = Path.Combine(folder, "key.json");
            if (!File.Exists(keyFile))
                File.WriteAllText(keyFile, System.Text.Json.JsonSerializer.Serialize(new
                {
                    repository = inputs.Repository, commit = inputs.Commit, projectDirectory = inputs.ProjectDirectory,
                    editorVersion = inputs.EditorVersion, pendingChanges = inputs.Changes, platform = "WebGL",
                }, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
            // Written beside it and moved in, so a reader never sees half an archive.
            var temp = path + $".{Guid.NewGuid():N}.tmp";
            File.WriteAllBytes(temp, bytes);
            File.Move(temp, path, overwrite: true);
            File.AppendAllText(Path.Combine(folder, "sources.log"), $"{DateTimeOffset.Now:O} {guid} {bytes.Length} from workbench {workbenchId}\n");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            log.LogWarning("Couldn't keep the archive in {Path} ({Message}).", path, e.Message);
        }
    }

    /// <summary>
    /// The asset's archive: from the store when this workbench's inputs match one already built, else from
    /// Pipeline (and then kept). <paramref name="steps"/> says which.
    /// </summary>
    public async Task<byte[]> GetAsync(PipelineClient client, string workbenchId, string guid, List<string> steps, CancellationToken ct)
    {
        var (inputs, whyNot) = await InputsAsync(client, workbenchId, ct);
        if (inputs is not null && Read(inputs, guid) is { } cached)
        {
            steps.Add($"from the local archive cache: {cached.Length:N0} bytes, built earlier for the same inputs ({inputs.Describe()})");
            return cached;
        }
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var bytes = await client.GetContentArchiveAsync(workbenchId, guid, null, ct);
        steps.Add($"GET …/assets/{guid}/content-archive: {bytes.Length:N0} bytes in {watch.Elapsed.TotalSeconds:0.0} s");
        if (inputs is not null)
        {
            Write(inputs, guid, bytes, workbenchId);
            steps.Add($"kept in the local archive cache for {inputs.Describe()}");
        }
        else steps.Add($"not kept in the local archive cache: {whyNot}");
        return bytes;
    }
}
