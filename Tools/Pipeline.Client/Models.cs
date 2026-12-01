using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Pipeline.Client;

// Wire shapes of the Asset Pipeline Client API 1.0 (Tools/openapi/asset-pipeline-client-1.0.yaml), and the
// records the app works with. Unknown fields are ignored, so extra fields upstream don't break anything.

/// <summary>An org as the legacy Unity API serves it; <c>GenesisId</c> is the numeric id (ORG_ID).</summary>
public sealed record Organization(string Id, string? GenesisId, string? Name);

/// <summary>A Unity Cloud project; <c>Id</c> is the UUID the pipeline routes take (PROJECT_ID).</summary>
public sealed record CloudProject(string Id, string? GenesisId, string? Name, DateTimeOffset? CreatedAt, DateTimeOffset? ArchivedAt);

public sealed record ProjectPage(IReadOnlyList<CloudProject> Results, int Total, int Limit, int Offset);

// ── workbenches ─────────────────────────────────────────────────────────────

/// <summary>GET …/workbenches: the caller's workbenches and the project service's state.</summary>
public sealed record WorkbenchListing(string? ProjectService, IReadOnlyList<WorkbenchSummary>? Workbenches, string? NextCursor);

/// <summary>One row of the workbench list. <c>UpstreamBranch</c> is the git branch it was made from.</summary>
public sealed record WorkbenchSummary(bool Ready, bool HeadReady, string? WorkbenchId, string? Name, string? Type,
    string? UpstreamRepository, string? UpstreamRevision, string? VcsConnectionId, string? ProjectDirectory,
    string? UpstreamBranch, string? Owner, DateTimeOffset? LastActivityAt, DateTimeOffset? CreatedAt);

/// <summary>GET …/workbenches/{id}: one workbench and its state.</summary>
public sealed record WorkbenchDetails(string WorkbenchId, string? Name, string? Type, string? UpstreamRepository,
    string? UpstreamRevision, string? VcsConnectionId, string? ProjectDirectory, string? EditorVersion, string? State,
    WorkbenchProcessing? Processing, JsonObject? LastAction);

/// <summary>How the project service is processing the latest revision: running, succeeded or failed.</summary>
public sealed record WorkbenchProcessing(string? Outcome, Problem? Error);

/// <summary>1.0's error body (problem+json). <c>Cause</c> carries the project service's own answer.</summary>
public sealed record Problem(string? Type, string? Title, int? Status, string? Detail, string? Category, string? Service,
    string? Code, bool? Retryable, ProblemCause? Cause, string? RequestId);

public sealed record ProblemCause(int? Status, string? Code, JsonObject? Body);

/// <summary>
/// A workbench as the page sees it. The 1.0 fields come in as init properties; <c>Validation.Status</c> is
/// the processing outcome in the page's words (validated, in_progress, failed, starting).
/// </summary>
public sealed record Workbench(
    string WorkbenchId,
    string? Name,
    string? Owner,
    string? BranchName,
    string? Type,
    string? UpstreamRepository,
    string? UpstreamRevision,
    DateTimeOffset? CreatedAt,
    DateTimeOffset? RetiredAt,
    IReadOnlyDictionary<string, WorkbenchBranch>? Branches,
    WorkbenchValidation? Validation,
    bool? DefaultHeadValidated,
    string? ValidatedRevision = null,
    string? EditorVersion = null)
{
    /// <summary>The git branch the workbench was made from (1.0 says so in the list).</summary>
    public string? UpstreamBranch { get; init; }
    public string? ProjectDirectory { get; init; }
    public string? VcsConnectionId { get; init; }
    /// <summary>starting, ready, stopping, failed.</summary>
    public string? State { get; init; }
    /// <summary>Your last create, pull or publish on it, as 1.0 reports it.</summary>
    public JsonObject? LastAction { get; init; }
    public DateTimeOffset? LastActivityAt { get; init; }
}

public sealed record WorkbenchBranch(string? Head, string? TransactionId, string? VerifiedRevision, string? ValidatedRevision = null);

public sealed record WorkbenchValidation(string? Status, ValidationError? Error, ValidationError? PreviousError);

public sealed record ValidationError(string? Category, string? Message, string? Cause = null, string? Detail = null,
    DateTimeOffset? RetryNotBefore = null);

/// <summary><c>readiness</c> is one of settled / settling / unknown.</summary>
public sealed record WorkbenchReadiness(string WorkbenchId, string Readiness, string? Branch, string? SettledRevision, string? Head)
{
    public bool IsSettled => Readiness == "settled";
}

/// <summary>GET …/workbenches/{id}/revisions: newest first.</summary>
public sealed record RevisionList(string? Head, string? ValidatedRevision, IReadOnlyList<RevisionEntry>? Revisions, string? NextCursor);

/// <summary>One revision; <c>State</c> is validated, superseded, failed, pending or never_validated.</summary>
public sealed record RevisionEntry(string Revision, string? Parent, string? Author, string? Message, DateTimeOffset? Date,
    string? AuthorName, string? Agent, string? State, string? ValidatedRevision, string? SupersededBy, Problem? Error);

/// <summary>The one environment the page shows: 1.0 manages a WebGL environment per workbench itself.</summary>
public sealed record PipelineEnvironment(string EnvironmentId, string? Platform, string? ProfileId, string? WorkbenchId, string? Name,
    DateTimeOffset? CreatedAt = null);

public sealed record EditorVersionListing(IReadOnlyList<string>? EditorVersions);

/// <summary>A repository connection, flattened from Integration Manager's shapes.</summary>
public sealed record VcsConnection(string Id, string Name, string? Type, string? Url, string? Scope, bool Revoked);

// ── assets ──────────────────────────────────────────────────────────────────

/// <summary>GET …/assets: a folder page or a search page.</summary>
public sealed record AssetListPage(string? WorkbenchVersion, IReadOnlyList<AssetEntry>? Results, string? NextCursor);

/// <summary>One listed asset; <c>Path</c> starts with '/', <c>Type</c> is file or folder.</summary>
public sealed record AssetEntry(string? Path, string? Guid, string? Name, string? Type);

public sealed record FileTreeEntry(string Path, bool IsFolder, string? Kind)
{
    /// <summary>Path without the leading '/', as the other routes take it.</summary>
    [JsonIgnore] public string RelativePath => Path.TrimStart('/');
    [JsonIgnore] public string Name => System.IO.Path.GetFileName(RelativePath);
}

public sealed record FileTree(IReadOnlyList<FileTreeEntry> Entries, string? Revision);

public sealed record SearchHit(string Path, string? AssetGuid, string? Name, bool IsFolder, string? Type)
{
    [JsonIgnore] public string RelativePath => Path.TrimStart('/');
}

public sealed record AssetInfo(
    string Path,
    string? AssetGuid,
    string? Name,
    bool IsFolder,
    string? FileHash,
    string? MetafileHash,
    long? Size,
    string? Revision,
    long? Timestamp);

public sealed record GuidResult(string? AssetGuid, BatchItemError? Error);

/// <summary>A per-item error in a batch answer ({code, detail}).</summary>
public sealed record BatchItemError(string? Code, string? Message, string? Detail = null);

public sealed record GuidResults(IReadOnlyList<GuidResult>? Results);

/// <summary>POST …/revisions/{rev}/assets: one entry per GUID asked for.</summary>
public sealed record AssetBatch(IReadOnlyList<AssetBatchResult>? Results);

public sealed record AssetBatchResult(AssetRecord? Asset, BatchItemError? Error);

public sealed record AssetRecord(string? Guid, string? Path, string? Type, string? Name, long? Timestamp, string? MetafileHash,
    string? FileHash, long? FileSize);

/// <summary>An asset's import: the manifest (which names the artifacts), or why there isn't one.</summary>
public sealed record ImportSlot(JsonElement? Manifest, BatchItemError? Error)
{
    /// <summary>The manifest's content hash for one artifact (files[].contentHash), or null.</summary>
    public string? ContentHashOf(string name)
    {
        if (Manifest is not { ValueKind: JsonValueKind.Object } m
            || !m.TryGetProperty("files", out var files) || files.ValueKind != JsonValueKind.Array)
            return null;
        foreach (var f in files.EnumerateArray())
            if (f.TryGetProperty("name", out var n) && n.GetString() == name && f.TryGetProperty("contentHash", out var h))
                return h.GetString();
        return null;
    }

    /// <summary>The artifact names in the manifest's <c>artifacts</c> ("" is the primary one).</summary>
    public IReadOnlyList<string> ArtifactNames()
    {
        if (Manifest is not { ValueKind: JsonValueKind.Object } m
            || !m.TryGetProperty("artifacts", out var arts) || arts.ValueKind != JsonValueKind.Array)
            return [];
        var names = new List<string>();
        foreach (var a in arts.EnumerateArray())
        {
            if (a.ValueKind == JsonValueKind.String) names.Add(a.GetString()!);
            else if (a.ValueKind == JsonValueKind.Object)
                foreach (var key in (string[])["name", "path", "fileName"])
                    if (a.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String)
                    {
                        names.Add(v.GetString()!);
                        break;
                    }
        }
        return names;
    }
}

/// <summary>
/// The project service's state as the workbench list reports it: not_provisioned, starting, ready,
/// stopping or failed. 1.0 starts it when a workbench is created or read.
/// </summary>
public sealed record ProjectServiceStatus(string? Status, string? Message, object? ProjectService)
{
    public bool IsReady => Status == "ready";

    public bool IsStarting => Status is "starting" or "stopping";

    /// <summary>Not running, and it will start on the next create or read.</summary>
    public bool IsIdle => Status == "not_provisioned";

    public bool IsStopped => !IsReady && !IsStarting;

    /// <summary>For the header: "project service ready" / "starting…" / "idle" / "stopped".</summary>
    public string Describe() =>
        IsReady ? "project service ready" : IsStarting ? "project service starting…"
        : IsIdle ? "project service idle (starts on first use)" : $"project service {Status ?? "unknown"}";
}

/// <summary>An API call that has just been sent (its <see cref="ApiCall"/> follows with the same id).</summary>
public sealed record ApiCallStarted(long Id, DateTimeOffset At, string Method, string Path, bool IsPoll = false,
    ApiExchange? Exchange = null);

/// <summary>One finished API call, for the activity panel.</summary>
public sealed record ApiCall(
    long Id,
    DateTimeOffset At,
    string Method,
    string Path,
    int Status,
    TimeSpan Duration,
    string? RequestId,
    string? ErrorCode,
    string? ErrorDetail,
    bool IsPoll = false,
    ApiExchange? Exchange = null);

/// <summary>The revision a commit produced (or the one that already had the changes).</summary>
public sealed record CommitResult(string? RevisionId, bool? NoNewRevision);

/// <summary>What an upload hands back; the handle goes in a save change.</summary>
public sealed record UploadResult(string UploadHandle, long? ByteCount, string? Sha256);

/// <summary>What a publish did: published, drafted (on a new branch), and the raw answer.</summary>
public sealed record PublishResult(string Outcome, int Status, string Body);
