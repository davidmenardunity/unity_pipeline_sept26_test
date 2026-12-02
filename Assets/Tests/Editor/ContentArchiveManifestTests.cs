using System;
using System.IO;
using System.Linq;
using System.Reflection;
using NUnit.Framework;
using Unity.Pipeline.Samples.ScenePreview;
using Unity.Pipeline.Samples.ScenePreview.Importer;
using UnityEngine;
using UnityEngine.TestTools;

namespace Unity.Pipeline.Project.Tests.Editor
{
    // The archive manifest: the sample's reader and writer, and their agreement with com.unity.pipeline 1.1.
    // The reader goes through AsyncReadManager, which reads a plain folder the same way as a mounted archive,
    // so a temporary folder stands in for the archive.
    public class ContentArchiveManifestTests
    {
        string folder;

        [SetUp]
        public void SetUp()
        {
            folder = Path.Combine(Path.GetTempPath(), "manifest_" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(folder);
        }

        [TearDown]
        public void TearDown() => Directory.Delete(folder, true);

        string MountPath => folder.Replace('\\', '/') + "/";
        string ManifestPath => Path.Combine(folder, ContentArchiveManifest.ManifestFileName);

        [Test]
        public void Writer_ThenReader_RoundTrips([Values] bool requiresDefaults)
        {
            ContentArchiveManifestBuilder.WriteManifest(folder, requiresDefaults, "barrel_1f");
            var manifest = ContentArchiveManifest.ReadManifest(MountPath);
            Assert.AreEqual("barrel_1f", manifest.contentFileName);
            Assert.AreEqual(requiresDefaults, manifest.requiresDefaultResources);
        }

        [Test]
        public void Writer_UsesThe11KeysAndFormat()
        {
            ContentArchiveManifestBuilder.WriteManifest(folder, true, "barrel_1f");
            var text = File.ReadAllText(ManifestPath);
            StringAssert.Contains("\"m_Version\": 1", text);
            StringAssert.Contains("\"m_ContentFileName\": \"barrel_1f\"", text);
            StringAssert.Contains("\"m_RequiresDefaultResources\": true", text);
            // The bool is last, so losing the final byte (see below) only loses the closing brace.
            Assert.Greater(text.IndexOf("m_RequiresDefaultResources", StringComparison.Ordinal),
                text.IndexOf("m_ContentFileName", StringComparison.Ordinal));
        }

        [Test]
        public void Reader_Takes11Json_AsThePackageWritesIt()
        {
            // JsonUtility.ToJson(manifest, prettyPrint: true) of com.unity.pipeline 1.1's ContentArchiveManifest.
            File.WriteAllText(ManifestPath, "{\n    \"m_Version\": 1,\n    \"m_ContentFileName\": \"barrel_1f\",\n    \"m_RequiresDefaultResources\": true\n}");
            var manifest = ContentArchiveManifest.ReadManifest(MountPath);
            Assert.AreEqual("barrel_1f", manifest.contentFileName);
            Assert.IsTrue(manifest.requiresDefaultResources);
        }

        [Test]
        public void Reader_SurvivesTheVfsDroppingTheLastByte()
        {
            File.WriteAllText(ManifestPath, "{\"m_Version\":1,\"m_ContentFileName\":\"barrel_1f\",\"m_RequiresDefaultResources\":true");
            var manifest = ContentArchiveManifest.ReadManifest(MountPath);
            Assert.AreEqual("barrel_1f", manifest.contentFileName);
            Assert.IsTrue(manifest.requiresDefaultResources);
        }

        [Test]
        public void Reader_IgnoresTheOldKeys()
        {
            // The sample's old spelling: the bug was a reader that knew only these, against 1.1 archives.
            File.WriteAllText(ManifestPath, "{\"contentFileName\":\"barrel_1f\",\"requiresDefaultResources\":true}");
            var manifest = ContentArchiveManifest.ReadManifest(MountPath);
            Assert.IsNull(manifest.contentFileName);
            Assert.IsFalse(manifest.requiresDefaultResources);
        }

        [Test]
        public void Reader_WithoutAManifest_WarnsAndAssumesDefaults()
        {
            LogAssert.Expect(LogType.Warning, new System.Text.RegularExpressions.Regex("No manifest"));
            var manifest = ContentArchiveManifest.ReadManifest(MountPath);
            Assert.IsNull(manifest.contentFileName);
            Assert.IsFalse(manifest.requiresDefaultResources);
        }

        [Test]
        public void PackageReader_TakesWhatTheSampleWrites()
        {
            ContentArchiveManifestBuilder.WriteManifest(folder, true, "barrel_1f");
            var type = AppDomain.CurrentDomain.GetAssemblies()
                .Select(a => a.GetType("Unity.Pipeline.ScenePreview.ContentArchiveManifest", false))
                .FirstOrDefault(t => t != null);
            Assert.IsNotNull(type, "com.unity.pipeline 1.1's ContentArchiveManifest is not loaded (is ENABLE_PIPELINE_SCENE_PREVIEW set?)");
            const BindingFlags any = BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            var manifest = type.GetMethod("Read", any).Invoke(null, new object[] { MountPath });
            Assert.IsNotNull(manifest);
            Assert.AreEqual(1, type.GetProperty("Version", any).GetValue(manifest));
            Assert.AreEqual("barrel_1f", type.GetProperty("ContentFileName", any).GetValue(manifest));
            Assert.AreEqual(true, type.GetProperty("RequiresDefaultResources", any).GetValue(manifest));
        }
    }
}
