using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;

namespace Unity.Pipeline.Project.PipelineCheck.Editor
{
    public enum CheckStepState { Pending, Running, Passed, Failed, Skipped }

    public sealed class CheckStep
    {
        public readonly string Name;
        public CheckStepState State { get; internal set; }
        public string Detail { get; internal set; }
        public TimeSpan Elapsed => watch.Elapsed;
        internal readonly Stopwatch watch = new Stopwatch();

        public CheckStep(string name) => Name = name;
    }

    /// <summary>
    /// The whole workflow the Explorer and the player go through, without them: create a workbench from the
    /// git branch (or reuse one), wait until it settles, request the asset's content archive (.ca) and wait
    /// it out, then load the archive with the runtime content APIs in this Editor. Each step records what it
    /// saw; the first failure stops the run. Await <see cref="RunAsync"/> from the main thread.
    /// </summary>
    public sealed class PipelineCheckRun
    {
        public readonly PipelineCheckOptions Options;
        public readonly CheckStep Create = new CheckStep("Create workbench");
        public readonly CheckStep Settle = new CheckStep("Workbench settles");
        public readonly CheckStep Archive = new CheckStep("Content archive (.ca)");
        public readonly CheckStep Load = new CheckStep("Load in the Editor runtime");
        public readonly CheckStep Cleanup = new CheckStep("Delete workbench");

        public IReadOnlyList<CheckStep> Steps => new[] { Create, Settle, Archive, Load, Cleanup };

        public string WorkbenchId { get; private set; }
        public string ArchivePath { get; private set; }
        public string LoadSummary { get; private set; }
        public bool IsRunning { get; private set; }

        /// <summary>True when every step passed (or was skipped on purpose).</summary>
        public bool Passed => Steps.All(s => s.State == CheckStepState.Passed || s.State == CheckStepState.Skipped);

        public CheckStep FailedStep => Steps.FirstOrDefault(s => s.State == CheckStepState.Failed);

        /// <summary>A line for the log, as it happens.</summary>
        public event Action<string> Logged;

        /// <summary>A step changed (for repainting).</summary>
        public event Action Changed;

        readonly List<string> log = new List<string>();
        public IReadOnlyList<string> Log => log;

        const int MaxPollFailures = 5;   // transport errors or 5xx in a row before a wait gives up

        public PipelineCheckRun(PipelineCheckOptions options) => Options = options;

        public async Task RunAsync(CancellationToken ct)
        {
            IsRunning = true;
            var created = false;
            try
            {
                var missing = Options.Missing();
                if (missing != null) throw new PipelineCheckException($"the check needs {missing}");
                var guid = AssetDatabase.AssetPathToGUID(Options.AssetPath);
                if (string.IsNullOrEmpty(guid)) throw new PipelineCheckException($"{Options.AssetPath} isn't an asset in this project");

                Write($"Org {Options.OrganizationId}, project {Options.ProjectId}; asset {Options.AssetPath} ({guid}).");
                using (var api = new PipelineApi(Options.OrganizationId, Options.ProjectId))
                {
                    created = await Step(Create, () => CreateAsync(api, ct));
                    await Step(Settle, () => SettleAsync(api, ct));
                    await Step(Archive, () => ArchiveAsync(api, guid, ct));
                    await Step(Load, () => LoadAsync());
                    await CleanupAsync(api, created);
                }
            }
            catch (StepFailed)
            {
                // Recorded on the step; the rest stay pending.
            }
            catch (OperationCanceledException)
            {
                var running = Steps.FirstOrDefault(s => s.State == CheckStepState.Running);
                if (running != null) Finish(running, CheckStepState.Failed, "cancelled");
                Write("Cancelled.");
            }
            catch (Exception e)
            {
                // Before any step (missing settings, not signed in).
                Finish(Create, CheckStepState.Failed, e.Message);
                Write("Failed: " + e.Message);
            }
            finally
            {
                if (!Passed && created && !string.IsNullOrEmpty(WorkbenchId))
                    Write($"Kept workbench {WorkbenchId} to look at. Delete it from the Explorer when you're done.");
                IsRunning = false;
                Write(Summary());
                Changed?.Invoke();
            }
        }

        // ── steps ──────────────────────────────────────────────────────────────

        async Task<string> CreateAsync(PipelineApi api, CancellationToken ct)
        {
            if (!string.IsNullOrWhiteSpace(Options.ExistingWorkbenchId))
            {
                WorkbenchId = Options.ExistingWorkbenchId.Trim();
                throw new SkipStep($"reusing workbench {WorkbenchId}");
            }
            var head = PipelineCheckOptions.Git("rev-parse --short HEAD");
            var upstream = PipelineCheckOptions.Git($"rev-parse --short origin/{Options.Branch}");
            if (head != null && upstream != null && head != upstream)
                Write($"Note: this checkout is at {head} but origin/{Options.Branch} is at {upstream}. The workbench gets what's pushed, not local changes.");
            var name = $"check-{DateTime.Now:MMdd-HHmm}";
            Write($"Creating workbench '{name}' from {Options.RepositoryUrl} @ {Options.Branch}…");
            var w = await api.CreateWorkbenchAsync(Options.RepositoryUrl, Options.Branch, name, Write, ct);
            if (string.IsNullOrEmpty(w.workbenchId)) throw new PipelineCheckException("the workbench was created, but the answer has no workbenchId");
            WorkbenchId = w.workbenchId;
            return $"{name} · {WorkbenchId}";
        }

        async Task<string> SettleAsync(PipelineApi api, CancellationToken ct)
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromMinutes(Options.SettleTimeoutMinutes);
            string last = null;
            var failures = 0;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                string now;
                try
                {
                    now = await SettleStateAsync(api, ct);
                    failures = 0;
                }
                catch (Exception e) when (IsTransient(e) && ++failures < MaxPollFailures)
                {
                    now = $"call failed ({e.Message}); asking again";
                }
                if (now == null)
                {
                    var r = await api.GetRevisionsAsync(WorkbenchId, ct);
                    return $"revision {r.validatedRevision} validated";
                }
                if (now != last) Write($"[{Settle.Elapsed:mm\\:ss}] {now}");
                last = now;
                if (DateTime.UtcNow > deadline)
                    throw new PipelineCheckException($"not settled after {Options.SettleTimeoutMinutes} min; last: {now}");
                Settle.Detail = now;
                Changed?.Invoke();
                await Task.Delay(TimeSpan.FromSeconds(10), ct);
            }
        }

        /// <summary>Null when settled; else what it's waiting on. Throws when the workbench failed.</summary>
        async Task<string> SettleStateAsync(PipelineApi api, CancellationToken ct)
        {
            var w = await api.GetWorkbenchAsync(WorkbenchId, ct);
            if (w == null) return "the project service is starting";
            if (w.state != "ready") return $"workbench is {(string.IsNullOrEmpty(w.state) ? "starting" : w.state)}";
            if (w.processing != null && w.processing.outcome == "failed")
                throw new PipelineCheckException("processing failed: " + Describe(w.processing.error));
            var r = await api.GetRevisionsAsync(WorkbenchId, ct);
            if (r == null) return "the project service is starting";
            var head = r.Head();
            if (head != null && head.state == "failed")
                throw new PipelineCheckException($"revision {head.revision} failed validation: {Describe(head.error)}");
            if (string.IsNullOrEmpty(r.validatedRevision) || head == null || head.state == "pending")
                return $"revision {(string.IsNullOrEmpty(r.head) ? "?" : r.head)} is {(head == null || string.IsNullOrEmpty(head.state) ? "processing" : head.state)}" +
                       (w.processing == null || string.IsNullOrEmpty(w.processing.outcome) ? "" : $" (processing {w.processing.outcome})");
            return null;
        }

        async Task<string> ArchiveAsync(PipelineApi api, string guid, CancellationToken ct)
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromMinutes(Options.ArchiveTimeoutMinutes);
            var failures = 0;
            var polls = 0;
            var nextNote = TimeSpan.FromMinutes(1);
            // What the archive is built from, for the local archive cache shared with the Explorer.
            LocalArchiveStore.Inputs inputs = null;
            string whyNot;
            try { (inputs, whyNot) = await LocalArchiveStore.InputsAsync(api, WorkbenchId, ct); }
            catch (Exception e) when (!(e is OperationCanceledException)) { whyNot = e.Message; }
            if (Options.UseLocalCache && inputs != null && LocalArchiveStore.Read(inputs, guid) is byte[] cached)
            {
                SaveArchive(guid, cached);
                return $"{cached.Length:N0} bytes from the local archive cache ({inputs.Describe()}); Pipeline wasn't asked";
            }
            Write($"Requesting the content archive of {Path.GetFileName(Options.AssetPath)}…");
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                ApiAnswer a;
                try
                {
                    a = await api.RequestContentArchiveAsync(WorkbenchId, guid, ct);
                }
                catch (Exception e) when (IsTransient(e) && ++failures < MaxPollFailures)
                {
                    Write($"Call failed ({e.Message}); asking again.");
                    await Task.Delay(TimeSpan.FromSeconds(5), ct);
                    continue;
                }
                polls++;
                if (a.Status == 200)
                {
                    if (a.Body.Length == 0) throw new PipelineCheckException("200 with an empty archive");
                    SaveArchive(guid, a.Body);
                    if (inputs != null)
                    {
                        LocalArchiveStore.Write(inputs, guid, a.Body, WorkbenchId);
                        Write($"Kept in the local archive cache for {inputs.Describe()}.");
                    }
                    else Write($"Not kept in the local archive cache: {whyNot}.");
                    return $"{a.Body.Length:N0} bytes after {polls} request{(polls == 1 ? "" : "s")}";
                }
                if (a.Status == 202)
                {
                    failures = 0;
                    if (Archive.Elapsed >= nextNote)
                    {
                        Write($"[{Archive.Elapsed:mm\\:ss}] still being made ({polls} requests so far)");
                        nextNote += TimeSpan.FromMinutes(1);
                    }
                    if (DateTime.UtcNow > deadline)
                        throw new PipelineCheckException($"still 202 after {Options.ArchiveTimeoutMinutes} min ({polls} requests)");
                    Archive.Detail = $"being made ({polls} requests)";
                    Changed?.Invoke();
                    await Task.Delay(a.Wait(3), ct);
                    continue;
                }
                if (a.Status >= 500 && ++failures < MaxPollFailures)
                {
                    Write($"{a.Describe()}; asking again.");
                    await Task.Delay(a.Wait(5), ct);
                    continue;
                }
                // Anything else is the answer: a 409 like editor_start_failed_repeatedly, a 404, a 422…
                throw new PipelineCheckException($"GET …/content-archive answered {a.Describe()}");
            }
        }

        void SaveArchive(string guid, byte[] bytes)
        {
            var folder = Path.Combine(Path.GetDirectoryName(Application.dataPath), "Temp", "PipelineCheck");
            Directory.CreateDirectory(folder);
            ArchivePath = Path.Combine(folder, $"{Path.GetFileNameWithoutExtension(Options.AssetPath)}_{guid.Substring(0, 8)}.ca");
            File.WriteAllBytes(ArchivePath, bytes);
        }

        Task<string> LoadAsync()
        {
            using (var loaded = LoadedArchive.Load(ArchivePath))
            {
                LoadSummary = loaded.Summary();
                Write("Loaded " + LoadSummary);
                if (loaded.Problems.Count > 0)
                    throw new PipelineCheckException(string.Join("; ", loaded.Problems));
                return Task.FromResult(LoadSummary);
            }
        }

        async Task CleanupAsync(PipelineApi api, bool created)
        {
            if (!created)
            {
                Finish(Cleanup, CheckStepState.Skipped, "not created by this run");
                return;
            }
            if (Options.KeepWorkbench)
            {
                Finish(Cleanup, CheckStepState.Skipped, $"kept {WorkbenchId} (Keep workbench is on)");
                return;
            }
            await Step(Cleanup, async () =>
            {
                await api.DeleteWorkbenchAsync(WorkbenchId, CancellationToken.None);
                return $"deleted {WorkbenchId}";
            });
        }

        // ── plumbing ───────────────────────────────────────────────────────────

        sealed class StepFailed : Exception { }

        sealed class SkipStep : Exception
        {
            public SkipStep(string reason) : base(reason) { }
        }

        /// <summary>Run one step: Passed with what it returned, Skipped, or Failed (and the run stops).</summary>
        async Task<bool> Step(CheckStep step, Func<Task<string>> body)
        {
            step.State = CheckStepState.Running;
            step.Detail = null;
            step.watch.Restart();
            Write($"▶ {step.Name}");
            Changed?.Invoke();
            try
            {
                Finish(step, CheckStepState.Passed, await body());
                return true;
            }
            catch (SkipStep s)
            {
                Finish(step, CheckStepState.Skipped, s.Message);
                return false;
            }
            catch (OperationCanceledException oce) when (oce.CancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception e)
            {
                // An HttpClient timeout is a TaskCanceledException too, but nobody cancelled: it fails the step.
                Finish(step, CheckStepState.Failed, e is PipelineCheckException ? e.Message : e.ToString());
                throw new StepFailed();
            }
        }

        void Finish(CheckStep step, CheckStepState state, string detail)
        {
            step.watch.Stop();
            step.State = state;
            step.Detail = detail;
            var mark = state == CheckStepState.Passed ? "✔" : state == CheckStepState.Skipped ? "–" : "✘";
            Write($"{mark} {step.Name} ({step.Elapsed.TotalSeconds:0}s): {detail}");
            Changed?.Invoke();
        }

        void Write(string line)
        {
            log.Add($"{DateTime.Now:HH:mm:ss} {line}");
            Logged?.Invoke(line);
        }

        static bool IsTransient(Exception e) =>
            e is System.Net.Http.HttpRequestException || (e is TaskCanceledException && !(e is OperationCanceledException oce && oce.CancellationToken.IsCancellationRequested));

        static string Describe(ProblemDto p) => p == null || p.IsEmpty ? "(no detail)" : p.Describe();

        public string Summary()
        {
            var sb = new StringBuilder();
            sb.AppendLine(Passed ? "Pipeline check passed." : $"Pipeline check failed at '{FailedStep?.Name ?? "?"}'.");
            foreach (var s in Steps)
                sb.AppendLine($"  {s.State,-8} {s.Name,-28} {(s.State == CheckStepState.Pending ? "" : $"{s.Elapsed.TotalSeconds,5:0}s")}  {s.Detail}");
            if (!string.IsNullOrEmpty(WorkbenchId)) sb.AppendLine($"  workbench {WorkbenchId}");
            return sb.ToString().TrimEnd();
        }
    }
}
