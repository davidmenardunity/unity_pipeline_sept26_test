using System.IO;
using System.Linq;
using System.Reflection;
using System.Xml.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;

namespace Unity.Pipeline.Project.Tests.Editor
{
    // Project settings that each broke a viewer build or the service's Editor at some point.
    public class ProjectSetupTests
    {
        static readonly string[] Viewers = { "ScenePreview", "SceneViewer", "LevelEditor", "CoAuthoring", "AnimationViewer" };

        [Test]
        public void ProjectVersion_IsThisEditor()
        {
            // The service makes .ca files with the project's Editor version; a viewer built with another can't load them.
            var text = File.ReadAllText("ProjectSettings/ProjectVersion.txt");
            StringAssert.Contains($"m_EditorVersion: {Application.unityVersion}\n", text.Replace("\r", ""));
        }

        [Test]
        public void ViewerBuildProfiles_DefineScenePreview([ValueSource(nameof(Viewers))] string viewer)
        {
            // com.unity.pipeline 1.1 compiles its Scene Preview runtime only with this define.
            var text = File.ReadAllText($"Assets/Settings/Build Profiles/{viewer}_WebGL.asset");
            StringAssert.Contains("ENABLE_PIPELINE_SCENE_PREVIEW", text);
        }

        [Test]
        public void LinkXml_PreservesTheEngineModulesStrippingRemoved()
        {
            // IL2CPP failed with MissingAssembly: link.xml kept the UnityEngine facade, stripping removed these modules.
            var preserved = XDocument.Load("Assets/link.xml").Descendants("assembly")
                .Select(a => (string)a.Attribute("fullname")).ToHashSet();
            foreach (var module in new[]
                     {
                         "UnityEngine.WebGLModule", "UnityEngine.AnimationCoreModule", "UnityEngine.CommandStateObserverModule",
                         "UnityEngine.EntitiesPropertiesModule", "UnityEngine.LocalizationRuntimeModule", "UnityEngine.ScriptingReflectionModule",
                         "UnityEngine.SmartStringsModule", "UnityEngine.TimelineFoundationModule", "UnityEngine.TLSModule",
                     })
                Assert.That(preserved, Does.Contain(module));
        }

        [Test]
        public void UrpGlobalSettings_AreAtThisVersion()
        {
            // A build refuses to start while the URP global settings need an upgrade (a23 saved 18; a22 knows 17).
            var settings = GraphicsSettings.GetSettingsForRenderPipeline<UnityEngine.Rendering.Universal.UniversalRenderPipeline>();
            Assert.IsNotNull(settings, "no URP global settings");
            var isAtLast = settings.GetType().GetMethod("IsAtLastVersion", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            Assert.IsNotNull(isAtLast, "URP's IsAtLastVersion moved: update this test");
            Assert.IsTrue((bool)isAtLast.Invoke(settings, null), "the URP global settings need upgrading for this Editor");
        }

        [Test]
        public void Manifest_HasNoRemovedPackages()
        {
            var manifest = File.ReadAllText("Packages/manifest.json");
            StringAssert.DoesNotContain("com.unity.visualscripting", manifest);   // its two errors on Unity 7
            StringAssert.DoesNotContain("openimagedenoise", manifest);           // not published for a22
        }

        [Test]
        public void PipelinePackage_Is11OrNewer()
        {
            var info = UnityEditor.PackageManager.PackageInfo.FindForAssembly(typeof(Unity.Pipeline.Editor.Previews.PreviewSceneArtifactImporter).Assembly);
            Assert.IsNotNull(info);
            Assert.That(new System.Version(info.version.Split('-')[0]), Is.GreaterThanOrEqualTo(new System.Version(1, 1, 0)),
                "the a22 Editor on the service needs com.unity.pipeline 1.1's importers");
        }
    }
}
