using System.Threading;
using UnityEditor;
using UnityEngine;

namespace Unity.Pipeline.Project.PipelineCheck.Editor
{
    /// <summary>
    /// Tools > Pipeline > End-to-End Check: runs <see cref="PipelineCheckRun"/> from a window, with the
    /// settings it will use, each step's state and time, and the log. The same run the
    /// PipelineEndToEndTests test makes.
    /// </summary>
    public sealed class PipelineCheckWindow : EditorWindow
    {
        PipelineCheckOptions options;
        PipelineCheckRun run;
        CancellationTokenSource cancel;
        Vector2 scroll;
        bool showSettings = true;

        [MenuItem("Tools/Pipeline/End-to-End Check")]
        public static void Open() => GetWindow<PipelineCheckWindow>("Pipeline Check").minSize = new Vector2(460, 360);

        void OnEnable()
        {
            options ??= PipelineCheckOptions.Resolve();
            EditorApplication.update += RepaintWhileRunning;
        }

        void OnDisable()
        {
            EditorApplication.update -= RepaintWhileRunning;
            cancel?.Cancel();
        }

        double lastRepaint;

        void RepaintWhileRunning()
        {
            if (run == null || !run.IsRunning || EditorApplication.timeSinceStartup - lastRepaint < 1) return;
            lastRepaint = EditorApplication.timeSinceStartup;
            Repaint();
        }

        void OnGUI()
        {
            var running = run != null && run.IsRunning;

            EditorGUILayout.HelpBox(
                "Creates a workbench from the git branch (or reuses one), waits until it settles, requests the asset's " +
                "content archive and loads it here with the runtime content APIs. Signed in as this Editor's account. " +
                "A new workbench takes 10–40 minutes.", MessageType.None);

            showSettings = EditorGUILayout.Foldout(showSettings, "Settings", true);
            if (showSettings)
            {
                using (new EditorGUI.DisabledScope(running))
                using (new EditorGUI.IndentLevelScope())
                {
                    options.OrganizationId = EditorGUILayout.TextField(new GUIContent("Organization id", "The numeric id Pipeline uses"), options.OrganizationId);
                    options.ProjectId = EditorGUILayout.TextField("Project id", options.ProjectId);
                    options.RepositoryUrl = EditorGUILayout.TextField("Repository URL", options.RepositoryUrl);
                    options.Branch = EditorGUILayout.TextField("Branch", options.Branch);
                    var asset = AssetDatabase.LoadAssetAtPath<Object>(options.AssetPath);
                    var picked = EditorGUILayout.ObjectField("Asset", asset, typeof(Object), false);
                    if (picked != asset) options.AssetPath = picked == null ? "" : AssetDatabase.GetAssetPath(picked);
                    options.ExistingWorkbenchId = EditorGUILayout.TextField(
                        new GUIContent("Reuse workbench", "A workbench id: skips creating and waiting for a new one"), options.ExistingWorkbenchId);
                    options.KeepWorkbench = EditorGUILayout.Toggle(
                        new GUIContent("Keep workbench", "Don't delete the workbench this run creates, even when everything passes"), options.KeepWorkbench);
                    options.UseLocalCache = EditorGUILayout.Toggle(
                        new GUIContent("Use local archive cache", "Take the archive from Library/PipelineArchives when one was built for the same commit and Editor, instead of asking Pipeline"), options.UseLocalCache);
                    using (new EditorGUILayout.HorizontalScope())
                    {
                        GUILayout.FlexibleSpace();
                        if (GUILayout.Button("Reset to defaults", GUILayout.Width(130)))
                        {
                            PipelineCheckOptions.ClearSaved();
                            options = PipelineCheckOptions.Resolve();
                            GUI.FocusControl(null);
                        }
                    }
                }
            }

            var missing = options.Missing();
            if (missing != null) EditorGUILayout.HelpBox($"Needs {missing}.", MessageType.Warning);

            using (new EditorGUILayout.HorizontalScope())
            {
                using (new EditorGUI.DisabledScope(running || missing != null))
                    if (GUILayout.Button("Run check", GUILayout.Height(24))) Run();
                using (new EditorGUI.DisabledScope(!running))
                    if (GUILayout.Button("Cancel", GUILayout.Height(24), GUILayout.Width(80))) cancel?.Cancel();
            }

            if (run == null) return;

            EditorGUILayout.Space();
            foreach (var step in run.Steps)
            {
                using (new EditorGUILayout.HorizontalScope())
                {
                    GUILayout.Label(Icon(step.State), GUILayout.Width(20));
                    GUILayout.Label(step.Name, EditorStyles.boldLabel, GUILayout.Width(190));
                    GUILayout.Label(step.State == CheckStepState.Pending ? "" : $"{(int)step.Elapsed.TotalMinutes}:{step.Elapsed.Seconds:00}", GUILayout.Width(50));
                    GUILayout.Label(step.Detail ?? "", EditorStyles.wordWrappedMiniLabel);
                }
            }
            if (!running)
                EditorGUILayout.HelpBox(run.Passed ? "Passed." : $"Failed at '{run.FailedStep?.Name}'.",
                    run.Passed ? MessageType.Info : MessageType.Error);

            EditorGUILayout.Space();
            using (new EditorGUILayout.HorizontalScope())
            {
                GUILayout.Label("Log", EditorStyles.boldLabel);
                GUILayout.FlexibleSpace();
                if (GUILayout.Button("Copy", EditorStyles.miniButton, GUILayout.Width(50)))
                    EditorGUIUtility.systemCopyBuffer = string.Join("\n", run.Log) + "\n\n" + run.Summary();
            }
            scroll = EditorGUILayout.BeginScrollView(scroll);
            foreach (var line in run.Log)
                EditorGUILayout.SelectableLabel(line, EditorStyles.wordWrappedMiniLabel, GUILayout.MinHeight(14));
            EditorGUILayout.EndScrollView();
        }

        async void Run()
        {
            options.Save();
            cancel = new CancellationTokenSource();
            run = new PipelineCheckRun(options);
            run.Logged += line => Debug.Log("[Pipeline check] " + line);
            run.Changed += Repaint;
            await run.RunAsync(cancel.Token);
            Repaint();
        }

        static GUIContent Icon(CheckStepState state)
        {
            switch (state)
            {
                case CheckStepState.Passed: return EditorGUIUtility.IconContent("TestPassed");
                case CheckStepState.Failed: return EditorGUIUtility.IconContent("TestFailed");
                case CheckStepState.Running: return EditorGUIUtility.IconContent("WaitSpin00");
                case CheckStepState.Skipped: return EditorGUIUtility.IconContent("TestIgnored");
                default: return EditorGUIUtility.IconContent("TestNormal");
            }
        }
    }
}
