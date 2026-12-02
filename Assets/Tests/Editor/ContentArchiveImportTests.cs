using System;
using System.IO;
using System.Linq;
using System.Text;
using NUnit.Framework;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Content;
using Unity.IO.Archive;
using Unity.IO.LowLevel.Unsafe;
using Unity.Pipeline.Editor.Previews;
using Unity.Pipeline.Samples.ScenePreview;
using Unity.Pipeline.SceneViewer.Editor;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace Unity.Pipeline.Project.Tests.Editor
{
    // Builds real archives in this Editor, the way Project Service does (ProduceArtifact on the importer the
    // content-archive route runs), then mounts them and reads them back like the players do.
    // Slow: each build compiles shader variants. Category "Archives" to run them on their own.
    [Category("Archives")]
    public class ContentArchiveImportTests
    {
        const string Prefab = "Assets/Toon Gas Station/Prefabs/Barrel_1F.prefab";
        const string TempFolder = "Assets/Tests/Editor/Temp";
        const string TempScene = TempFolder + "/ArchiveTestScene.unity";

        [OneTimeSetUp]
        public void CreateScene()
        {
            if (!AssetDatabase.IsValidFolder(TempFolder))
                AssetDatabase.CreateFolder("Assets/Tests/Editor", "Temp");
            var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
            GameObject.CreatePrimitive(PrimitiveType.Cube).name = "Cube";
            var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(Prefab);
            if (prefab != null) PrefabUtility.InstantiatePrefab(prefab, scene);
            EditorSceneManager.SaveScene(scene, TempScene);
            EditorSceneManager.CloseScene(scene, true);
            AssetDatabase.ImportAsset(TempScene);
        }

        [OneTimeTearDown]
        public void DeleteScene() => AssetDatabase.DeleteAsset(TempFolder);

        [Test]
        public void SceneBuilder_IsRegisteredWithThePackage()
        {
            Assert.IsNotNull(PreviewSceneArtifactImporter.SceneArchiveBuilder,
                "SceneArchiveRegistration didn't run: the content-archive route can't archive scenes.");
        }

        [Test]
        public void OldSceneImporter_IsGone()
        {
            var old = AppDomain.CurrentDomain.GetAssemblies()
                .Select(a => a.GetType("Unity.Pipeline.SceneViewer.Editor.PreviewSceneImporter", false))
                .FirstOrDefault(t => t != null);
            Assert.IsNull(old);
        }

        [Test]
        public void Prefab_ArchiveNamesItsContentFile_AndTheSampleReaderFindsIt()
        {
            // The prefab bug: 1.1 names the content file after the asset (barrel_1f); the reader must find it.
            Assert.IsTrue(PreviewSceneArtifactImporter.Produce(Prefab));
            using var archive = Mounted.Open(PreviewSceneArtifactImporter.GetArchivePath(Prefab));
            var manifest = ContentArchiveManifest.ReadManifest(archive.MountPath);
            Assert.AreEqual("barrel_1f", manifest.contentFileName);
            Assert.IsTrue(archive.Exists(manifest.contentFileName), "the content file the manifest names isn't in the archive");
        }

        [Test]
        public void Scene_ThroughThePackageImporter_HasTheSceneLayout()
        {
            // What /content-archive runs for a .unity: the package importer, handing the scene to SceneArchiveBuilder.
            Assert.IsTrue(PreviewSceneArtifactImporter.Produce(TempScene));
            AssertSceneArchive(PreviewSceneArtifactImporter.GetArchivePath(TempScene));
        }

        [Test]
        public void Scene_ThroughSceneArchiveImporter_HasTheSceneLayout()
        {
            AssertSceneArchive(SceneArchiveImporter.Produce(TempScene));
        }

        static void AssertSceneArchive(string path)
        {
            Assert.IsNotNull(path, "no archive was produced");
            using var archive = Mounted.Open(path);

            var scene = archive.ReadKeyValues(SceneArchiveImporter.SceneManifestFileName);
            Assert.AreEqual("archivetestscene_scene", scene["sceneFile"]);
            Assert.AreEqual("archivetestscene_deps", scene["depsFile"]);
            Assert.AreEqual("ArchiveTestScene", scene["sceneName"]);
            Assert.IsTrue(archive.Exists(scene["sceneFile"]));
            Assert.IsTrue(archive.Exists(scene["depsFile"]));
            Assert.That(scene["sceneDependencies"], Does.Contain("deps"));
            Assert.Greater(int.Parse(scene["objects"]), 0);

            // The 1.1 manifest names the dependencies file, so a 1.1 reader sees a valid archive too.
            var manifest = ContentArchiveManifest.ReadManifest(archive.MountPath);
            Assert.AreEqual(scene["depsFile"], manifest.contentFileName);
        }

        // A mounted archive, read through Unity's virtual file system.
        sealed class Mounted : IDisposable
        {
            static int next;
            ArchiveHandle handle;
            public string MountPath { get; private set; }

            public static Mounted Open(string archivePath)
            {
                Assert.IsNotNull(archivePath, "no archive path");
                // Copied out first: the artifact path can be virtual, and the mount keeps the file open.
                var copy = Path.Combine(Path.GetTempPath(), $"archive_test_{Guid.NewGuid():N}.ca");
                FileUtil.ReplaceFile(archivePath, copy);
                var m = new Mounted { handle = ArchiveFileInterface.MountAsync(ContentNamespace.Default, copy, $"t{next++}{Guid.NewGuid():N}".Substring(0, 12)) };
                m.handle.JobHandle.Complete();
                Assert.AreEqual(ArchiveStatus.Complete, m.handle.Status, "the archive didn't mount");
                m.MountPath = m.handle.GetMountPath();
                return m;
            }

            public unsafe bool Exists(string name)
            {
                FileInfoResult info;
                var h = AsyncReadManager.GetFileInfo(MountPath + name, &info);
                h.JobHandle.Complete();
                h.Dispose();
                return info.FileState == FileState.Exists && info.FileSize > 0;
            }

            public unsafe System.Collections.Generic.Dictionary<string, string> ReadKeyValues(string name)
            {
                FileInfoResult info;
                var h = AsyncReadManager.GetFileInfo(MountPath + name, &info);
                h.JobHandle.Complete();
                h.Dispose();
                Assert.AreEqual(FileState.Exists, info.FileState, $"{name} is not in the archive");
                var buffer = new NativeArray<byte>((int)info.FileSize, Allocator.Temp);
                try
                {
                    var cmd = new ReadCommand { Buffer = NativeArrayUnsafeUtility.GetUnsafePtr(buffer), Offset = 0, Size = info.FileSize };
                    var read = AsyncReadManager.Read(MountPath + name, &cmd, 1);
                    read.JobHandle.Complete();
                    read.Dispose();
                    return Encoding.UTF8.GetString(buffer.ToArray())
                        .Split('\n')
                        .Select(l => l.Split(new[] { '=' }, 2))
                        .Where(p => p.Length == 2)
                        .ToDictionary(p => p[0], p => p[1].Trim());
                }
                finally { buffer.Dispose(); }
            }

            public void Dispose() => handle.Unmount().Complete();
        }
    }
}
