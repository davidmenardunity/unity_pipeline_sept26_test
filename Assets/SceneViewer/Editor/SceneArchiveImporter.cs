using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using UnityEditor;
using UnityEditor.AssetImporters;
using UnityEditor.Build.Content;
using UnityEditor.Experimental;
using UnityEditorInternal;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace Unity.Pipeline.SceneViewer.Editor
{
    /// <summary>
    /// Builds a content archive (.ca) of a whole scene (.unity) for the Scene Viewer player, in the way
    /// com.unity.pipeline 1.1's <c>PreviewSceneArtifactImporter</c> builds one for a single asset. That
    /// importer archives the objects in an asset, and a scene has none, so scenes need this one.
    /// </summary>
    /// <remarks>
    /// The archive holds:
    /// <list type="bullet">
    /// <item><c>{name}_deps</c>: every object the scene references and what those pull in.</item>
    /// <item><c>{name}_scene</c>: the scene (WriteSceneSerializedFile), referring to the first file.</item>
    /// <item><c>archive_manifest.json</c>: the 1.1 manifest (format 1), naming the dependencies file.</item>
    /// <item><c>scene_manifest.txt</c>: the scene file, and the order LoadSceneAsync takes its dependencies in.</item>
    /// </list>
    /// Shader variants are kept for the scene's own feature usage (fog, lightmaps…), so it renders as in the
    /// editor. Non-primary, like 1.1's importer: its only extension is override-only, so it never claims a
    /// file. Run it by type name, <c>T:{guid}+Unity.Pipeline.SceneViewer.Editor.SceneArchiveImporter</c>,
    /// artifact <c>ca</c>. Bump <see cref="Version"/> when the archive changes, so cached results are rebuilt.
    /// </remarks>
    // Registers the scene builder with com.unity.pipeline, so the content-archive route archives scenes too.
    // Import workers run [InitializeOnLoad] as well, before they import.
    [InitializeOnLoad]
    static class SceneArchiveRegistration
    {
        static SceneArchiveRegistration()
        {
            Unity.Pipeline.Editor.Previews.PreviewSceneArtifactImporter.SceneArchiveBuilder = SceneArchiveImporter.Build;
            AssetDatabase.RegisterCustomDependency(SceneArchiveImporter.VersionDependency,
                Hash128.Compute($"{SceneArchiveImporter.VersionDependency}/{SceneArchiveImporter.Version}"));
        }
    }

    [ScriptedImporter(Version, exts: new string[0], overrideExts: new[] { Extension }, AllowCaching = true)]
    public sealed class SceneArchiveImporter : ScriptedImporter
    {
        internal const string Extension = "sceneviewer_scene";
        internal const int Version = 1;
        internal const string VersionDependency = "SceneViewer/SceneArchive";

        /// <summary>Name of the import result file holding the archive.</summary>
        public const string ArchiveArtifactName = "ca";

        /// <summary>The scene's file names and dependency order, read by the Scene Viewer player.</summary>
        public const string SceneManifestFileName = "scene_manifest.txt";

        // com.unity.pipeline 1.1's ContentArchiveManifest (internal there): file name, format and keys.
        const string ArchiveManifestFileName = "archive_manifest.json";
        const int ArchiveManifestVersion = 1;

        const string GraphicsSettingsPath = "ProjectSettings/GraphicsSettings.asset";
        const string QualitySettingsPath = "ProjectSettings/QualitySettings.asset";

        /// <summary>Build the archive. Called by the AssetDatabase.</summary>
        public override void OnImportAsset(AssetImportContext ctx)
        {
            var archive = Build(ctx, ctx.assetPath, ctx.selectedBuildTarget);
            if (archive != null)
                ctx.SetOutputArtifactData(ArchiveArtifactName, archive);
        }

        /// <summary>
        /// Build a scene's archive inside an import (this one's, or com.unity.pipeline's
        /// PreviewSceneArtifactImporter's, which the Asset Pipeline API's content-archive route runs), recording
        /// its dependencies on <paramref name="ctx"/>. Returns the bytes, or null after logging an import error.
        /// </summary>
        public static byte[] Build(AssetImportContext ctx, string scenePath, BuildTarget target)
        {
            // Changing how archives are built (Version) reimports every scene archive, whichever importer ran it.
            ctx.DependsOnCustomDependency(VersionDependency);
            if (!scenePath.EndsWith(".unity", StringComparison.OrdinalIgnoreCase))
            {
                ctx.LogImportError($"Not a scene: {scenePath}");
                return null;
            }
            var sceneGuid = AssetDatabase.GUIDFromAssetPath(scenePath);
            if (sceneGuid.Empty())
            {
                ctx.LogImportError($"Scene not found: {scenePath}");
                return null;
            }
            // A scene has no import result of its own to depend on: its source file is the dependency.
            ctx.DependsOnSourceAsset(sceneGuid);

            // Reading the target also records it as a dependency, so platforms never share a result.
            _ = ctx.selectedBuildTarget;

            // Variant stripping reads these settings: depend on them, and make a worker's copies current.
            ctx.DependsOnSourceAsset(GraphicsSettingsPath);
            ctx.DependsOnSourceAsset(QualitySettingsPath);
            SyncSettingsFromFile(ctx, "GraphicsSettings", GraphicsSettingsPath);
            SyncSettingsFromFile(ctx, "QualitySettings", QualitySettingsPath);
            DependOnRenderPipelineAssets(ctx);

            return WithShaderStrippingCallbacks(ctx, () => BuildSceneArchive(ctx, scenePath, target));
        }

        static byte[] BuildSceneArchive(AssetImportContext ctx, string scenePath, BuildTarget target)
        {
            var folder = Path.Combine("Temp", "SceneArchive_" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(folder);
            try
            {
                var settings = new BuildSettings { target = target, group = BuildPipeline.GetBuildTargetGroup(target), typeDB = null };
                var usageSet = new BuildUsageTagSet();
                var info = ContentBuildInterface.CalculatePlayerDependenciesForScene(scenePath, settings, usageSet);
                var globalUsage = info.globalUsage;   // the scene's own fog, lightmap and probe usage

                // Default resources ship with every player: map them rather than serialize them.
                static bool IsDefault(ObjectIdentifier o) => o.filePath.Contains("unity default resources");
                var referenced = info.referencedObjects.ToArray();
                var direct = referenced.Where(o => !IsDefault(o)).ToArray();
                var closure = ContentBuildInterface.GetPlayerDependenciesForObjects(direct, target, null);
                var defaults = referenced.Concat(closure).Where(IsDefault).Distinct().ToArray();
                var depsObjects = direct.Concat(closure.Where(o => !IsDefault(o))).Distinct().ToArray();

                // A referenced asset changing does not reimport the scene, so depend on each one.
                foreach (var guid in depsObjects.Select(o => o.guid).Distinct())
                {
                    if (guid.Empty())
                        continue;
                    var path = AssetDatabase.GUIDToAssetPath(guid);
                    if (string.IsNullOrEmpty(path) || path.StartsWith("Resources/"))
                        continue;
                    ctx.DependsOnArtifact(guid);
                    // The AssetDatabase drops an artifact dependency the import never loads.
                    AssetDatabase.LoadMainAssetAtPath(path);
                }

                // internalName and fileName must match, or the archived .resS alias differs from the one the content file references.
                var name = SanitizeName(Path.GetFileNameWithoutExtension(scenePath));
                var depsName = name + "_deps";
                var sceneName = name + "_scene";
                var resources = new List<ResourceFile>();

                // 1. The scene's dependencies, as one content file. Serialization index 0 is reserved for null.
                var depsCommand = new WriteCommand { internalName = depsName, fileName = depsName, serializeObjects = new List<SerializationInfo>() };
                for (var i = 0; i < depsObjects.Length; i++)
                    depsCommand.serializeObjects.Add(new SerializationInfo { serializationObject = depsObjects[i], serializationIndex = i + 1 });
                ContentBuildInterface.CalculateBuildUsageTags(depsObjects, depsObjects, globalUsage, usageSet);
                var depsMap = new BuildReferenceMap();
                depsMap.AddMappings(depsName, depsCommand.serializeObjects.ToArray());
                foreach (var d in defaults)
                    depsMap.AddMapping(d.filePath, d.localIdentifierInFile, d);
                var depsResult = ContentBuildInterface.WriteSerializedFile(folder, new WriteParameters
                {
                    writeCommand = depsCommand, settings = settings, globalUsage = globalUsage,
                    usageSet = usageSet, referenceMap = depsMap,
                });
                resources.AddRange(depsResult.resourceFiles);

                // 2. The scene, referring to the dependencies' file by its serialization indices.
                var sceneCommand = new WriteCommand { internalName = sceneName, fileName = sceneName, serializeObjects = new List<SerializationInfo>() };
                var sceneMap = new BuildReferenceMap();
                sceneMap.AddMappings(depsName, depsCommand.serializeObjects.ToArray());
                foreach (var d in defaults)
                    sceneMap.AddMapping(d.filePath, d.localIdentifierInFile, d);
                var sceneResult = ContentBuildInterface.WriteSceneSerializedFile(folder, new WriteSceneParameters
                {
                    scenePath = info.scene, writeCommand = sceneCommand, settings = settings,
                    globalUsage = globalUsage, usageSet = usageSet, referenceMap = sceneMap,
                });
                resources.AddRange(sceneResult.resourceFiles);

                // 3. The manifests. The player passes the scene's dependencies in exactly this order.
                string Slot(string filePath) => filePath == depsName ? "deps" : filePath.Contains("unity default resources") ? "global" : "?" + filePath;
                var sceneDeps = sceneResult.externalFileReferences.Select(r => Slot(r.filePath)).ToArray();
                var depsDeps = depsResult.externalFileReferences.Select(r => Slot(r.filePath)).ToArray();
                if (sceneDeps.Concat(depsDeps).FirstOrDefault(s => s.StartsWith("?")) is { } unknown)
                {
                    ctx.LogImportError($"The scene references a file the archive doesn't hold: {unknown.Substring(1)}");
                    return null;
                }
                resources.Add(WriteArchiveManifest(folder, depsName, depsDeps.Contains("global")));
                resources.Add(WriteSceneManifest(folder, scenePath, sceneName, depsName, sceneDeps, depsDeps, depsObjects.Length));

                var missing = resources.Where(r => !File.Exists(r.fileName)).ToList();
                if (missing.Count > 0)
                {
                    ctx.LogImportError("Cannot archive; resource files not on disk: " + string.Join(", ", missing.Select(m => Path.GetFileName(m.fileName))));
                    return null;
                }

                var archivePath = Path.Combine(folder, name + ".ca");
                if (ContentBuildInterface.ArchiveAndCompress(resources.ToArray(), archivePath, UnityEngine.BuildCompression.LZ4) == 0)
                {
                    ctx.LogImportError("Failed to archive the scene.");
                    return null;
                }
                return File.ReadAllBytes(archivePath);
            }
            catch (Exception e)
            {
                ctx.LogImportError($"Couldn't build the scene archive for {scenePath}: {e}");
                return null;
            }
            finally
            {
                if (Directory.Exists(folder))
                    Directory.Delete(folder, true);
            }
        }

        // The 1.1 format, keys in the order its JsonUtility writes them, so any 1.1 reader takes it.
        static ResourceFile WriteArchiveManifest(string folder, string contentFileName, bool requiresDefaultResources)
        {
            var json = "{\n" +
                $"    \"m_Version\": {ArchiveManifestVersion},\n" +
                $"    \"m_ContentFileName\": \"{contentFileName}\",\n" +
                $"    \"m_RequiresDefaultResources\": {(requiresDefaultResources ? "true" : "false")}\n" +
                "}";
            var path = Path.Combine(folder, ArchiveManifestFileName);
            File.WriteAllText(path, json);
            return new ResourceFile { fileName = path, fileAlias = ArchiveManifestFileName };
        }

        static ResourceFile WriteSceneManifest(string folder, string scenePath, string sceneFile, string depsFile,
            string[] sceneDeps, string[] depsDeps, int objectCount)
        {
            var text = new StringBuilder()
                .Append("sceneFile=").Append(sceneFile).Append('\n')
                .Append("sceneName=").Append(Path.GetFileNameWithoutExtension(scenePath)).Append('\n')
                .Append("depsFile=").Append(depsFile).Append('\n')
                .Append("sceneDependencies=").Append(string.Join(",", sceneDeps)).Append('\n')
                .Append("depsDependencies=").Append(string.Join(",", depsDeps)).Append('\n')
                .Append("objects=").Append(objectCount).Append('\n')
                .Append("end\n\n")   // the archive's VFS read drops the last byte: only padding is lost
                .ToString();
            var path = Path.Combine(folder, SceneManifestFileName);
            File.WriteAllText(path, text);
            return new ResourceFile { fileName = path, fileAlias = SceneManifestFileName };
        }

        // As 1.1's ScenePreviewEngine: register the shader and compute-shader build callbacks so render
        // pipeline variant stripping applies, and build without them (warning) when they can't run here.
        static byte[] WithShaderStrippingCallbacks(AssetImportContext ctx, Func<byte[]> build)
        {
            var buildPipelineType = Type.GetType("UnityEditor.Build.BuildPipelineInterfaces, UnityEditor");
            var initialize = buildPipelineType?.GetMethod("InitializeBuildCallbacks", BindingFlags.NonPublic | BindingFlags.Static);
            var cleanup = buildPipelineType?.GetMethod("CleanupBuildCallbacks", BindingFlags.NonPublic | BindingFlags.Static);
            if (initialize == null || cleanup == null)
            {
                ctx.LogImportWarning("Building without render pipeline shader variant stripping: the editor's build callbacks are not available.");
                return build();
            }

            try
            {
                initialize.Invoke(null, new object[] { 272 }); // ShaderProcessors | ComputeShaderProcessors
            }
            catch (TargetInvocationException e)
            {
                cleanup.Invoke(null, null);
                ctx.LogImportWarning($"Building without render pipeline shader variant stripping: {e.GetBaseException().Message}");
            }

            try
            {
                return build();
            }
            finally
            {
                cleanup.Invoke(null, null);
            }
        }

        // As 1.1's PreviewSceneUsage: stripping reads the render pipeline assets and what they reference.
        static void DependOnRenderPipelineAssets(AssetImportContext ctx)
        {
            var roots = new List<Object> { GraphicsSettings.defaultRenderPipeline };
            for (var i = 0; i < QualitySettings.count; i++)
                roots.Add(QualitySettings.GetRenderPipelineAssetAt(i));
            roots.Add(Unsupported.GetSerializedAssetInterfaceSingleton("GraphicsSettings"));

            var visited = new HashSet<string>();
            foreach (var root in roots.Where(r => r != null).Distinct())
            {
                var rootPath = AssetDatabase.GetAssetPath(root);
                if (IsProjectAsset(rootPath) && visited.Add(rootPath))
                    ctx.DependsOnSourceAsset(rootPath);

                var property = new SerializedObject(root).GetIterator();
                while (property.Next(true))
                {
                    if (property.propertyType != SerializedPropertyType.ObjectReference || !(property.objectReferenceValue is ScriptableObject referenced))
                        continue;
                    var path = AssetDatabase.GetAssetPath(referenced);
                    if (IsProjectAsset(path) && visited.Add(path))
                        ctx.DependsOnSourceAsset(path);
                }
            }
        }

        static bool IsProjectAsset(string path) =>
            !string.IsNullOrEmpty(path) && (path.StartsWith("Assets/") || path.StartsWith("Packages/"));

        // An import worker loads the settings singletons once, at startup, and never reloads them, so make
        // them match the files this import depends on. In the main editor the live settings are the freshest.
        static void SyncSettingsFromFile(AssetImportContext ctx, string singletonName, string path)
        {
            if (!AssetDatabase.IsAssetImportWorkerProcess())
                return;
            var liveSettings = Unsupported.GetSerializedAssetInterfaceSingleton(singletonName);
            var fileSettings = InternalEditorUtility.LoadSerializedFileAndForget(path)?.FirstOrDefault(o => o != null);
            if (liveSettings == null || fileSettings == null)
            {
                ctx.LogImportWarning($"Could not sync {singletonName} from {path}; using the worker's copy.");
                return;
            }
            try
            {
                EditorUtility.CopySerialized(fileSettings, liveSettings);
            }
            finally
            {
                Object.DestroyImmediate(fileSettings, true);
            }
        }

        // Content file names are aliases inside the archive, so keep them lower-case and path-safe.
        static string SanitizeName(string name) =>
            string.IsNullOrEmpty(name) ? "scene"
                : new string(name.ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) || c == '_' || c == '-' ? c : '_').ToArray());

        /// <summary>Produce a scene's archive now, in this editor. Returns its path (copy it out with FileUtil.ReplaceFile), or null.</summary>
        public static string Produce(string scenePath)
        {
            var guid = AssetDatabase.GUIDFromAssetPath(scenePath);
            if (guid.Empty())
                return null;
            var key = new ArtifactKey(guid, typeof(SceneArchiveImporter));
            if (!AssetDatabaseExperimental.ProduceArtifact(key).isValid)
                return null;
            return GetArchivePath(scenePath);
        }

        /// <summary>Path of a scene's produced archive, or null if it has not been produced.</summary>
        public static string GetArchivePath(string scenePath)
        {
            var guid = AssetDatabase.GUIDFromAssetPath(scenePath);
            if (guid.Empty())
                return null;
            var id = AssetDatabaseExperimental.LookupArtifact(new ArtifactKey(guid, typeof(SceneArchiveImporter)));
            if (!id.isValid || !AssetDatabaseExperimental.GetArtifactPaths(id, out var paths))
                return null;
            return paths.FirstOrDefault(p => p.EndsWith("." + ArchiveArtifactName, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>
        /// Batch mode: -executeMethod Unity.Pipeline.SceneViewer.Editor.SceneArchiveImporter.ProduceFromCommandLine
        /// -scene Assets/….unity -out path/to/file.ca
        /// </summary>
        public static void ProduceFromCommandLine()
        {
            var args = Environment.GetCommandLineArgs();
            string Arg(string key) { var i = Array.IndexOf(args, key); return i >= 0 && i + 1 < args.Length ? args[i + 1] : null; }
            var scene = Arg("-scene");
            var output = Arg("-out");
            var produced = scene != null ? Produce(scene) : null;
            if (produced == null)
            {
                Debug.LogError($"SceneArchiveImporter: no archive for {scene}");
                EditorApplication.Exit(1);
                return;
            }
            if (output != null)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(output)));
                FileUtil.ReplaceFile(produced, output);
            }
            Debug.Log($"SceneArchiveImporter: {scene} -> {output ?? produced}");
        }
    }
}
