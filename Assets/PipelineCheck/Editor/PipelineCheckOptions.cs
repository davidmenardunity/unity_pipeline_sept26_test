using System;
using System.Diagnostics;
using System.IO;
using UnityEditor;
using UnityEngine;

namespace Unity.Pipeline.Project.PipelineCheck.Editor
{
    /// <summary>
    /// What one end-to-end check runs against. <see cref="Resolve"/> fills it in this order: environment
    /// variables (for CI and the command line), what the check window saved, the Pipeline Explorer's last
    /// org/project pick (else the ORG_ID and PROJECT_ID in its Tools/.env), and this checkout's git remote
    /// and branch.
    /// </summary>
    [Serializable]
    public sealed class PipelineCheckOptions
    {
        public const string DefaultAsset = "Assets/Toon Gas Station/Prefabs/Barrel_1F.prefab";

        public string OrganizationId;
        public string ProjectId;
        public string RepositoryUrl;
        public string Branch;
        public string AssetPath = DefaultAsset;

        /// <summary>Use this workbench instead of creating one (skips the slow create and settle).</summary>
        public string ExistingWorkbenchId;

        /// <summary>Keep a workbench the check created, even when everything passed.</summary>
        public bool KeepWorkbench;

        /// <summary>
        /// Take the archive from the local archive cache when one was built for the same inputs, instead of asking
        /// Pipeline. Off by default: the check is there to test Pipeline. Archives it gets are always kept.
        /// </summary>
        public bool UseLocalCache;

        public int SettleTimeoutMinutes = 45;
        public int ArchiveTimeoutMinutes = 30;

        const string PrefsPrefix = "PipelineCheck.";

        static readonly string ExplorerSelectionPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PipelineExplorer", "selection.json");

        [Serializable]
        class ExplorerSelection
        {
            public string OrganizationId;
            public string ProjectId;
        }

        public static PipelineCheckOptions Resolve()
        {
            var explorer = ReadExplorerSelection();
            var o = new PipelineCheckOptions
            {
                OrganizationId = Pick("PIPELINE_CHECK_ORG_ID", "OrganizationId", explorer?.OrganizationId ?? ReadExplorerEnv("ORG_ID")),
                ProjectId = Pick("PIPELINE_CHECK_PROJECT_ID", "ProjectId", explorer?.ProjectId ?? ReadExplorerEnv("PROJECT_ID")),
                RepositoryUrl = Pick("PIPELINE_CHECK_REPO", "RepositoryUrl", Git("remote get-url origin")),
                Branch = Pick("PIPELINE_CHECK_BRANCH", "Branch", Git("rev-parse --abbrev-ref HEAD")),
                AssetPath = Pick("PIPELINE_CHECK_ASSET", "AssetPath", DefaultAsset),
                ExistingWorkbenchId = Pick("PIPELINE_CHECK_WORKBENCH", "ExistingWorkbenchId", null),
            };
            var keep = Environment.GetEnvironmentVariable("PIPELINE_CHECK_KEEP");
            o.KeepWorkbench = string.IsNullOrEmpty(keep) ? EditorPrefs.GetBool(PrefsPrefix + "KeepWorkbench", false) : keep != "0";
            var cache = Environment.GetEnvironmentVariable("PIPELINE_CHECK_USE_CACHE");
            o.UseLocalCache = string.IsNullOrEmpty(cache) ? EditorPrefs.GetBool(PrefsPrefix + "UseLocalCache", false) : cache != "0";
            return o;
        }

        /// <summary>Remember what the window shows (not used when an environment variable is set).</summary>
        public void Save()
        {
            EditorPrefs.SetString(PrefsPrefix + "OrganizationId", OrganizationId ?? "");
            EditorPrefs.SetString(PrefsPrefix + "ProjectId", ProjectId ?? "");
            EditorPrefs.SetString(PrefsPrefix + "RepositoryUrl", RepositoryUrl ?? "");
            EditorPrefs.SetString(PrefsPrefix + "Branch", Branch ?? "");
            EditorPrefs.SetString(PrefsPrefix + "AssetPath", AssetPath ?? "");
            EditorPrefs.SetString(PrefsPrefix + "ExistingWorkbenchId", ExistingWorkbenchId ?? "");
            EditorPrefs.SetBool(PrefsPrefix + "KeepWorkbench", KeepWorkbench);
            EditorPrefs.SetBool(PrefsPrefix + "UseLocalCache", UseLocalCache);
        }

        /// <summary>Forget what the window saved, so the defaults apply again.</summary>
        public static void ClearSaved()
        {
            foreach (var key in new[] { "OrganizationId", "ProjectId", "RepositoryUrl", "Branch", "AssetPath", "ExistingWorkbenchId", "KeepWorkbench", "UseLocalCache" })
                EditorPrefs.DeleteKey(PrefsPrefix + key);
        }

        /// <summary>What's missing to run, or null.</summary>
        public string Missing()
        {
            if (string.IsNullOrWhiteSpace(OrganizationId)) return "an organization id (the numeric one Pipeline uses)";
            if (string.IsNullOrWhiteSpace(ProjectId)) return "a Unity Cloud project id";
            if (string.IsNullOrWhiteSpace(AssetPath)) return "an asset to preview";
            if (string.IsNullOrWhiteSpace(ExistingWorkbenchId))
            {
                if (string.IsNullOrWhiteSpace(RepositoryUrl)) return "the git repository URL to make the workbench from";
                if (string.IsNullOrWhiteSpace(Branch)) return "the branch to make the workbench from";
            }
            return null;
        }

        static string Pick(string envVar, string prefsKey, string fallback)
        {
            var env = Environment.GetEnvironmentVariable(envVar);
            if (!string.IsNullOrWhiteSpace(env)) return env.Trim();
            var saved = EditorPrefs.GetString(PrefsPrefix + prefsKey, "");
            return !string.IsNullOrWhiteSpace(saved) ? saved.Trim() : fallback;
        }

        static ExplorerSelection ReadExplorerSelection()
        {
            try
            {
                return File.Exists(ExplorerSelectionPath)
                    ? JsonUtility.FromJson<ExplorerSelection>(File.ReadAllText(ExplorerSelectionPath)) : null;
            }
            catch (Exception) { return null; }
        }

        /// <summary>
        /// One setting from the Explorer's Tools/.env (KEY=value lines, git-ignored), or null. Only the ids are
        /// read from it: the check signs in as the Editor's account, never with the token kept there.
        /// </summary>
        static string ReadExplorerEnv(string key)
        {
            try
            {
                var path = Path.Combine(Path.GetDirectoryName(Application.dataPath), "Tools", ".env");
                if (!File.Exists(path)) return null;
                foreach (var raw in File.ReadAllLines(path))
                {
                    var line = raw.Trim();
                    if (!line.StartsWith(key + "=", StringComparison.Ordinal)) continue;
                    var value = line.Substring(key.Length + 1).Trim().Trim('"');
                    return value.Length > 0 ? value : null;
                }
            }
            catch (Exception) { }
            return null;
        }

        /// <summary>One line of git's output in the project folder, or null.</summary>
        internal static string Git(string arguments)
        {
            try
            {
                var info = new ProcessStartInfo("git", arguments)
                {
                    WorkingDirectory = Path.GetDirectoryName(Application.dataPath),
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                };
                using (var p = Process.Start(info))
                {
                    var output = p.StandardOutput.ReadToEnd().Trim();
                    p.WaitForExit(10000);
                    return p.ExitCode == 0 && output.Length > 0 ? output.Split('\n')[0].Trim() : null;
                }
            }
            catch (Exception) { return null; }
        }
    }
}
