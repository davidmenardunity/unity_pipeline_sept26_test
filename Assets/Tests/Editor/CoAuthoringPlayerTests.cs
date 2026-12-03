using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using NUnit.Framework;
using LevelEditorComponent = global::Unity.Pipeline.LevelEditor.LevelEditor;
using LevelEditorPresence = global::Unity.Pipeline.LevelEditor.LevelEditorPresence;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace Unity.Pipeline.Project.Tests.Editor
{
    // The co-authoring player (CoAuthoring_WebGL, built from Assets/CoAuthoring/CoAuthoring.unity): the page talks
    // to it with SendMessage("LevelEditor", method, json), so the scene must have that object with the runtime's
    // components, every method the page sends must exist on them, and the build the Explorer serves must be the
    // current code, built with this project's Editor. The scene opens as a preview scene: the scenes open in the
    // Editor are left alone.
    [Category("CoAuthoring")]
    public class CoAuthoringPlayerTests
    {
        const string ScenePath = "Assets/CoAuthoring/CoAuthoring.unity";
        const string Receiver = "LevelEditor";
        static readonly string ProjectRoot = Path.GetDirectoryName(Application.dataPath);
        static readonly string BuildFolder = Path.Combine(ProjectRoot, "Builds", "CoAuthoring_WebGL");
        static readonly string RuntimeFolder = Path.Combine(ProjectRoot, "Assets", "LevelEditor", "Runtime");

        [Test]
        public void TheSceneHasTheObjectThePageSendsMessagesTo()
        {
            var scene = EditorSceneManager.OpenPreviewScene(ScenePath);
            try
            {
                var receivers = scene.GetRootGameObjects().SelectMany(r => r.GetComponentsInChildren<Transform>(true))
                    .Select(t => t.gameObject).Where(g => g.name == Receiver).ToList();
                Assert.AreEqual(1, receivers.Count, $"SendMessage(\"{Receiver}\", …) needs exactly one GameObject named {Receiver} in {ScenePath}");
                Assert.IsNotNull(receivers[0].GetComponent<LevelEditorComponent>(), "no LevelEditor component on it");
                // LevelEditorPresence (the others' cameras) isn't saved in the scene: LevelEditor adds it next to
                // itself in Awake, so SetPresence reaches it through the same object.
                var source = File.ReadAllText(Path.Combine(RuntimeFolder, "LevelEditor.cs"));
                Assert.IsTrue(receivers[0].GetComponent<LevelEditorPresence>() != null || source.Contains("gameObject.AddComponent<LevelEditorPresence>()"),
                    "nothing puts a LevelEditorPresence on the LevelEditor object: the page's SetPresence would reach no one");
            }
            finally { EditorSceneManager.ClosePreviewScene(scene); }
        }

        [Test]
        public void EveryMessageThePageSendsHasAReceiver()
        {
            var page = File.ReadAllText(Path.Combine(ProjectRoot, "Tools", "PipelineExplorer", "wwwroot", "coauthor.js"));
            var sent = Regex.Matches(page, @"\brt\(""(\w+)""").Cast<Match>().Select(m => m.Groups[1].Value).Distinct().OrderBy(n => n).ToList();
            Assert.IsNotEmpty(sent, "found no rt(\"…\") calls in coauthor.js");
            var types = new[] { typeof(LevelEditorComponent), typeof(LevelEditorPresence) };
            var missing = sent.Where(name => !types.Any(t => t.GetMethods(BindingFlags.Public | BindingFlags.Instance)
                .Any(m => m.Name == name && m.ReturnType == typeof(void) && m.GetParameters() is var p && p.Length == 1 && p[0].ParameterType == typeof(string)))).ToList();
            Assert.IsEmpty(missing, $"coauthor.js sends {string.Join(", ", missing)}, but neither LevelEditor nor LevelEditorPresence has a public void M(string) by that name");
        }

        [Test]
        public void ThePlayerBuildIsThere()
        {
            foreach (var ext in new[] { ".loader.js", ".framework.js", ".data", ".wasm" })
                FileAssert.Exists(Path.Combine(BuildFolder, "Build", "CoAuthoring_WebGL" + ext), $"build the CoAuthoring_WebGL profile to Builds/CoAuthoring_WebGL");
        }

        [Test]
        public void ThePlayerWasBuiltWithThisProjectsEditor()
        {
            var data = Path.Combine(BuildFolder, "Build", "CoAuthoring_WebGL.data");
            FileAssert.Exists(data);
            // The data file starts with the Editor version that built it.
            var head = new byte[16 * 1024];
            using (var f = File.OpenRead(data)) f.Read(head, 0, head.Length);
            var built = Regex.Match(Encoding.ASCII.GetString(head), @"\d{4}\.\d+\.\d+[abfp]\d+").Value;
            Assert.AreEqual(Application.unityVersion, built, "Builds/CoAuthoring_WebGL was built with another Editor: build the CoAuthoring_WebGL profile again");
        }

        [Test]
        public void ThePlayerIsNewerThanItsCode()
        {
            var wasm = Path.Combine(BuildFolder, "Build", "CoAuthoring_WebGL.wasm");
            FileAssert.Exists(wasm);
            var builtAt = File.GetLastWriteTimeUtc(wasm);
            var newer = Directory.EnumerateFiles(RuntimeFolder, "*", SearchOption.AllDirectories)
                .Where(p => (p.EndsWith(".cs") || p.EndsWith(".jslib") || p.EndsWith(".asmdef")) && File.GetLastWriteTimeUtc(p) > builtAt)
                .Select(p => p.Substring(ProjectRoot.Length + 1).Replace('\\', '/')).ToList();
            var scene = Path.Combine(ProjectRoot, ScenePath);
            if (File.GetLastWriteTimeUtc(scene) > builtAt) newer.Add(ScenePath);
            Assert.IsEmpty(newer, $"changed after Builds/CoAuthoring_WebGL was built ({builtAt:u}): {string.Join(", ", newer)}. Build the CoAuthoring_WebGL profile again.");
        }
    }
}
