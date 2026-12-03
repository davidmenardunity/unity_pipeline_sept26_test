using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace Unity.Pipeline.Project.PipelineCheck.Editor
{
    /// <summary>
    /// Content archives kept on disk in Library/PipelineArchives/{key}/{guid}.ca, shared with the Pipeline
    /// Explorer (its ArchiveStore writes the same layout and key). An archive is reused only when everything that
    /// goes into it is the same: repository, the commit the workbench was made from, project folder, Editor
    /// version, and pending changes (path, kind and a hash of the file's contents). Pipeline's own Editor writes
    /// some pending changes on every workbench when it imports (Assets/Resources, the URP global settings), so
    /// workbenches with the same ones share archives, and any edit of your own gives another key.
    /// </summary>
    public static class LocalArchiveStore
    {
        public static string Root => Path.Combine(Path.GetDirectoryName(Application.dataPath), "Library", "PipelineArchives");

        /// <summary>Workbenches with more pending changes than this aren't cached (each change's file is read to hash it).</summary>
        const int MaxChanges = 50;

        public sealed class Inputs
        {
            public string Repository;
            public string Commit;
            public string ProjectDirectory;
            public string EditorVersion;
            public List<string> Changes = new List<string>();

            /// <summary>The short commit, then a hash of everything: must match the Explorer's ArchiveStore.Inputs.Key.</summary>
            public string Key
            {
                get
                {
                    var text = $"{Repository.Trim().TrimEnd('/').ToLowerInvariant()}\n{Commit}\n{ProjectDirectory.Trim('/')}\n{EditorVersion}"
                               + string.Concat(Changes.Select(c => "\n" + c));
                    return $"{Commit.Substring(0, Math.Min(12, Commit.Length))}-{Sha256(Encoding.UTF8.GetBytes(text)).Substring(0, 10)}";
                }
            }

            public string Describe() =>
                $"commit {Commit.Substring(0, Math.Min(8, Commit.Length))}, Editor {EditorVersion}, {Changes.Count} pending change{(Changes.Count == 1 ? "" : "s")}";
        }

        /// <summary>What the workbench's archives are built from; null (and why) when that can't be told.</summary>
        public static async Task<(Inputs inputs, string whyNot)> InputsAsync(PipelineApi api, string workbenchId, CancellationToken ct)
        {
            var w = await api.GetWorkbenchAsync(workbenchId, ct);
            if (w == null) return (null, "the project service is starting");
            if (string.IsNullOrEmpty(w.upstreamRevision) || string.IsNullOrEmpty(w.upstreamRepository))
                return (null, "Pipeline didn't say which commit this workbench was made from");
            var pending = await api.ListPendingChangesAsync(workbenchId, MaxChanges + 1, ct);
            if (pending == null) return (null, "the project service is starting");
            if (pending.Length > MaxChanges) return (null, $"the workbench has more than {MaxChanges} pending changes");
            var inputs = new Inputs
            {
                Repository = w.upstreamRepository,
                Commit = w.upstreamRevision,
                ProjectDirectory = w.projectDirectory ?? "",
                EditorVersion = string.IsNullOrEmpty(w.editorVersion) ? "(project's)" : w.editorVersion,
            };
            var entries = pending.Select(c => (Kind: c.kind ?? "", Path: c.path ?? ""))
                .OrderBy(c => c.Path, StringComparer.Ordinal).ThenBy(c => c.Kind, StringComparer.Ordinal);
            foreach (var (kind, path) in entries)
                inputs.Changes.Add($"{kind} {path} {(kind == "removed" ? "-" : LooksLikeFolder(path) ? "folder" : await ContentHashAsync(api, workbenchId, path, ct))}");
            return (inputs, null);
        }

        /// <summary>
        /// A path with no extension in its last part: a folder (Assets/Resources), not read. Unity assets all have
        /// one. Must match the Explorer's ArchiveStore.
        /// </summary>
        static bool LooksLikeFolder(string path) => !Path.GetFileName(path.TrimEnd('/')).Contains(".");

        /// <summary>The file's SHA-256 at the workbench's head; "folder" when it isn't a file after all.</summary>
        static async Task<string> ContentHashAsync(PipelineApi api, string workbenchId, string path, CancellationToken ct)
        {
            var a = await api.GetFileAsync(workbenchId, path, ct);
            if (a.Succeeded) return Sha256(a.Body);
            if (a.Status == 400 || a.Status == 404 || a.Status == 409 || a.Status == 422) return "folder";
            throw new PipelineCheckException($"couldn't read {path} to compare it: {a.Describe()}");
        }

        static string Sha256(byte[] bytes)
        {
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant();
        }

        public static string PathFor(Inputs inputs, string guid) => Path.Combine(Root, inputs.Key, guid.ToLowerInvariant() + ".ca");

        public static byte[] Read(Inputs inputs, string guid)
        {
            var path = PathFor(inputs, guid);
            return File.Exists(path) ? File.ReadAllBytes(path) : null;
        }

        public static void Write(Inputs inputs, string guid, byte[] bytes, string workbenchId)
        {
            var path = PathFor(inputs, guid);
            var folder = Path.GetDirectoryName(path);
            Directory.CreateDirectory(folder);
            var keyFile = Path.Combine(folder, "key.json");
            if (!File.Exists(keyFile))
                File.WriteAllText(keyFile, JsonUtility.ToJson(new KeyFile
                {
                    repository = inputs.Repository, commit = inputs.Commit, projectDirectory = inputs.ProjectDirectory,
                    editorVersion = inputs.EditorVersion, pendingChanges = inputs.Changes.ToArray(), platform = "WebGL",
                }, true));
            // Written beside it and moved in, so a reader never sees half an archive.
            var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllBytes(temp, bytes);
            if (File.Exists(path)) File.Delete(path);
            File.Move(temp, path);
            File.AppendAllText(Path.Combine(folder, "sources.log"), $"{DateTimeOffset.Now:O} {guid} {bytes.Length} from workbench {workbenchId}\n");
        }

        [Serializable]
        class KeyFile
        {
            public string repository;
            public string commit;
            public string projectDirectory;
            public string editorVersion;
            public string[] pendingChanges;
            public string platform;
        }
    }
}
