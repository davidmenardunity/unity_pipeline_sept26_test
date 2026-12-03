using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Unity.Collections;
using Unity.Content;
using Unity.IO.Archive;
using Unity.Loading;
using Unity.Pipeline.Samples.ScenePreview;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace Unity.Pipeline.Project.PipelineCheck.Editor
{
    /// <summary>
    /// Loads a content archive (.ca) with the runtime content APIs, the steps the WebGL player's PreviewLoader
    /// takes, done synchronously so it runs in the Editor without a build or Play mode: mount, read the
    /// manifest, load the content file it names (with the default-resources table when it asks for it), pick
    /// the GameObject (else a Material), and instantiate it, here into a preview scene. Dispose to unload.
    /// </summary>
    public sealed class LoadedArchive : IDisposable
    {
        public string ArchivePath { get; private set; }
        public string ContentFileName { get; private set; }
        public bool RequiresDefaultResources { get; private set; }
        public int ObjectCount { get; private set; }
        public string PrimaryName { get; private set; }
        public string PrimaryType { get; private set; }
        public GameObject Instance { get; private set; }
        public int RendererCount { get; private set; }
        public int MeshCount { get; private set; }
        public int VertexCount { get; private set; }
        public int MaterialCount { get; private set; }
        public Bounds Bounds { get; private set; }
        public IReadOnlyList<string> Shaders { get; private set; } = Array.Empty<string>();

        /// <summary>What a player would show wrongly or not at all; empty when it loaded fine.</summary>
        public IReadOnlyList<string> Problems => problems;

        readonly List<string> problems = new List<string>();
        ArchiveHandle archive;
        bool mounted;
        ContentFile contentFile;
        bool loaded;
        Scene scene;

        static int next;

        public static LoadedArchive Load(string archivePath, int timeoutMs = 60000)
        {
            var result = new LoadedArchive { ArchivePath = archivePath };
            try
            {
                result.LoadInto(timeoutMs);
            }
            catch
            {
                result.Dispose();
                throw;
            }
            return result;
        }

        void LoadInto(int timeoutMs)
        {
            if (!File.Exists(ArchivePath)) throw new PipelineCheckException($"no archive at {ArchivePath}");

            var prefix = ("pc" + next++ + Guid.NewGuid().ToString("N")).Substring(0, 12);
            archive = ArchiveFileInterface.MountAsync(ContentNamespace.Default, ArchivePath, prefix);
            mounted = true;
            archive.JobHandle.Complete();
            if (archive.Status != ArchiveStatus.Complete)
                throw new PipelineCheckException($"the archive didn't mount (status {archive.Status}): it may not be a content archive");

            var mountPath = archive.GetMountPath();
            var manifest = ContentArchiveManifest.ReadManifest(mountPath);
            ContentFileName = string.IsNullOrEmpty(manifest.contentFileName) ? "previewcontent" : manifest.contentFileName;
            RequiresDefaultResources = manifest.requiresDefaultResources;

            var deps = new NativeArray<ContentFile>(RequiresDefaultResources ? 1 : 0, Allocator.Temp);
            if (RequiresDefaultResources) deps[0] = ContentFile.GlobalTableDependency;
            contentFile = ContentLoadInterface.LoadContentFileAsync(ContentNamespace.Default, mountPath + ContentFileName, deps);
            loaded = true;
            deps.Dispose();
            contentFile.WaitForCompletion(timeoutMs);
            if (contentFile.LoadingStatus != LoadingStatus.Completed)
                throw new PipelineCheckException($"the content file '{ContentFileName}' didn't load (status {contentFile.LoadingStatus})");

            var objects = contentFile.GetObjects();
            ObjectCount = objects.Length;
            var primary = objects.OfType<GameObject>().FirstOrDefault(g => g.transform.parent == null)
                          ?? objects.OfType<GameObject>().FirstOrDefault()
                          ?? (Object)objects.OfType<Material>().FirstOrDefault()
                          ?? objects.FirstOrDefault();
            if (primary == null) throw new PipelineCheckException("the archive loaded but holds no objects");
            PrimaryName = primary.name;
            PrimaryType = primary.GetType().Name;

            scene = EditorSceneManager.NewPreviewScene();
            switch (primary)
            {
                case GameObject go:
                    Instance = Object.Instantiate(go);
                    break;
                case Material mat:
                    Instance = GameObject.CreatePrimitive(PrimitiveType.Sphere);
                    Instance.GetComponent<Renderer>().sharedMaterial = mat;
                    break;
                default:
                    throw new PipelineCheckException($"'{primary.name}' is a {PrimaryType}; the player shows only models and materials");
            }
            Instance.name = primary.name;
            SceneManager.MoveGameObjectToScene(Instance, scene);
            Inspect();
        }

        void Inspect()
        {
            var renderers = Instance.GetComponentsInChildren<Renderer>(true);
            RendererCount = renderers.Length;
            var meshes = new HashSet<Mesh>();
            foreach (var f in Instance.GetComponentsInChildren<MeshFilter>(true))
                if (f.sharedMesh != null) meshes.Add(f.sharedMesh);
            foreach (var s in Instance.GetComponentsInChildren<SkinnedMeshRenderer>(true))
                if (s.sharedMesh != null) meshes.Add(s.sharedMesh);
            MeshCount = meshes.Count;
            VertexCount = meshes.Sum(m => m.vertexCount);

            var materials = renderers.SelectMany(r => r.sharedMaterials).Where(m => m != null).Distinct().ToList();
            MaterialCount = materials.Count;
            Shaders = materials.Select(m => m.shader == null ? "(none)" : m.shader.name).Distinct().ToList();

            var bounds = new Bounds();
            var first = true;
            foreach (var r in renderers)
            {
                if (first) bounds = r.bounds;
                else bounds.Encapsulate(r.bounds);
                first = false;
            }
            Bounds = bounds;

            if (PrimaryType == nameof(GameObject))
            {
                if (RendererCount == 0) problems.Add("no renderers: nothing would show");
                if (VertexCount == 0) problems.Add("no mesh vertices: the meshes are missing or empty");
            }
            if (renderers.Any(r => r.sharedMaterials.Any(m => m == null))) problems.Add("a renderer has a missing material");
            foreach (var m in materials)
                if (m.shader == null || m.shader.name == "Hidden/InternalErrorShader" || !m.shader.isSupported)
                    problems.Add($"material '{m.name}' has a shader that can't render ({(m.shader == null ? "none" : m.shader.name)})");
        }

        public string Summary() =>
            $"'{PrimaryName}' ({PrimaryType}) from content file '{ContentFileName}'" +
            $"{(RequiresDefaultResources ? " with default resources" : "")}: {ObjectCount} objects, {RendererCount} renderers, " +
            $"{MeshCount} meshes ({VertexCount:N0} vertices), {MaterialCount} materials ({string.Join(", ", Shaders)}), size {Bounds.size}";

        public void Dispose()
        {
            if (Instance != null) Object.DestroyImmediate(Instance);
            Instance = null;
            if (scene.IsValid()) EditorSceneManager.ClosePreviewScene(scene);
            scene = default;
            if (loaded)
            {
                contentFile.UnloadAsync().WaitForCompletion(10000);
                loaded = false;
            }
            if (mounted)
            {
                archive.Unmount().Complete();
                mounted = false;
            }
        }
    }
}
