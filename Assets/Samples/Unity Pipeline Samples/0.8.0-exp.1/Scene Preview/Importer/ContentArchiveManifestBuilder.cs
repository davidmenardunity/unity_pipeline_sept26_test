using System.IO;
using UnityEditor.Build.Content;
using UnityEngine;

namespace Unity.Pipeline.Samples.ScenePreview.Importer
{
    // Writes the small JSON manifest (ContentArchiveManifest) to disk and wraps it as a ResourceFile
    // so the content-archive importer can pack it into the .ca alongside the content file.
    public static class ContentArchiveManifestBuilder
    {
        public static string WriteManifest(string outputFolder, bool requiresDefaultResources, string contentFileName)
        {
            // The same keys and order as com.unity.pipeline 1.1, ending with the bool: the archive's VFS read
            // drops the final byte, so only the closing brace is lost.
            var json = "{\n" +
                $"    \"{ContentArchiveManifest.VersionKey}\": {ContentArchiveManifest.Version},\n" +
                $"    \"{ContentArchiveManifest.ContentFileNameKey}\": \"{contentFileName}\",\n" +
                $"    \"{ContentArchiveManifest.RequiresDefaultResourcesKey}\": {(requiresDefaultResources ? "true" : "false")}\n" +
                "}";
            var manifestPath = Path.Combine(outputFolder, ContentArchiveManifest.ManifestFileName);
            File.WriteAllText(manifestPath, json);
            return manifestPath;
        }

        public static ResourceFile CreateManifestResourceFile(string manifestPath)
        {
            return new ResourceFile
            {
                fileName = manifestPath,
                fileAlias = ContentArchiveManifest.ManifestFileName
            };
        }
    }
}
