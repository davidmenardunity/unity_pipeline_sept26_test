using System;
using System.Collections;
using System.IO;
using System.Threading;
using NUnit.Framework;
using Unity.Pipeline.Editor.Previews;
using Unity.Pipeline.Project.PipelineCheck.Editor;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;

namespace Unity.Pipeline.Project.Tests.Editor
{
    // The whole preview workflow against the real Asset Pipeline API, without the Explorer or a player build:
    // create a workbench from the pushed branch, wait until it settles, request the barrel's content archive
    // (.ca) and load it in this Editor with the runtime content APIs (the player's steps).
    //
    // Explicit: it makes a cloud workbench and takes 10–40 minutes, so it runs only when picked by name, e.g.
    //   unity test --mode EditMode --filter PipelineEndToEndTests
    // Signed in as this Editor's account. The org and project come from the Pipeline Explorer's last pick or its
    // Tools/.env (only ORG_ID and PROJECT_ID are read there, never the token); these
    // environment variables override them and the rest (see PipelineCheckOptions):
    //   PIPELINE_CHECK_ORG_ID, PIPELINE_CHECK_PROJECT_ID, PIPELINE_CHECK_REPO, PIPELINE_CHECK_BRANCH,
    //   PIPELINE_CHECK_ASSET, PIPELINE_CHECK_WORKBENCH (reuse one: skips create and settle), PIPELINE_CHECK_KEEP=1,
    //   PIPELINE_CHECK_USE_CACHE=1 (take the archive from Library/PipelineArchives when the inputs match; off by default).
    // Tools > Pipeline > End-to-End Check runs the same thing from a window.
    [Explicit("Creates a cloud workbench and takes 10–40 minutes: run it on its own.")]
    [Category("PipelineEndToEnd")]
    public class PipelineEndToEndTests
    {
        [UnityTest, Timeout(100 * 60 * 1000)]
        public IEnumerator NewWorkbench_Settles_AndTheBarrelArchive_LoadsInTheEditor()
        {
            var run = new PipelineCheckRun(PipelineCheckOptions.Resolve());
            run.Logged += line => Debug.Log("[Pipeline check] " + line);
            var task = run.RunAsync(CancellationToken.None);
            while (!task.IsCompleted) yield return null;
            if (task.IsFaulted) throw task.Exception.GetBaseException();

            Debug.Log(run.Summary());
            Assert.IsTrue(run.Passed, run.Summary());
            Assert.IsNotNull(run.LoadSummary);
        }
    }

    // The last step on its own, on an archive this Editor builds the way the project service does: the
    // loader the end-to-end check uses must load a good archive. No cloud calls. Slow (compiles shaders).
    [Category("Archives")]
    public class LoadedArchiveTests
    {
        const string Barrel = PipelineCheckOptions.DefaultAsset;

        [Test]
        public void LocallyBuiltBarrel_LoadsAndInstantiates_LikeThePlayer()
        {
            Assert.IsTrue(PreviewSceneArtifactImporter.Produce(Barrel), "the archive wasn't produced");
            var source = PreviewSceneArtifactImporter.GetArchivePath(Barrel);
            Assert.IsNotNull(source, "no archive path");
            // Copied out first: the artifact path can be virtual, and the mount keeps the file open.
            var copy = Path.Combine(Path.GetTempPath(), $"loaded_archive_test_{Guid.NewGuid():N}.ca");
            FileUtil.ReplaceFile(source, copy);
            try
            {
                using (var loaded = LoadedArchive.Load(copy))
                {
                    Debug.Log(loaded.Summary());
                    Assert.AreEqual("barrel_1f", loaded.ContentFileName);
                    Assert.AreEqual(nameof(GameObject), loaded.PrimaryType);
                    Assert.AreEqual("Barrel_1F", loaded.PrimaryName);
                    Assert.IsNotNull(loaded.Instance);
                    Assert.Greater(loaded.RendererCount, 0);
                    Assert.Greater(loaded.VertexCount, 0);
                    CollectionAssert.IsEmpty(loaded.Problems);
                }
            }
            finally { File.Delete(copy); }
        }

        [Test]
        public void NotAnArchive_FailsWithAClearMessage()
        {
            var junk = Path.Combine(Path.GetTempPath(), $"not_an_archive_{Guid.NewGuid():N}.ca");
            File.WriteAllText(junk, "not an archive");
            try
            {
                LogAssert.ignoreFailingMessages = true;
                var e = Assert.Throws<PipelineCheckException>(() => LoadedArchive.Load(junk).Dispose());
                StringAssert.Contains("didn't mount", e.Message);
            }
            finally { File.Delete(junk); }
        }
    }
}
