#nullable enable
using System.IO;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEditor.UnityLinker;

namespace Krtuworks.EditorTools
{
    /// <summary>
    /// Keeps the SDK whole when a build strips unused code. Unity does not read a link.xml that sits inside a
    /// package, so the SDK hands its own to the linker here. Without it a stripped build cannot create the
    /// types the SDK's JSON is read into, and the SDK fails to start.
    /// </summary>
    public sealed class KrtuworksLinker : IUnityLinkerProcessor
    {
        const string AssemblyDefinition = "Krtuworks.Sdk";

        public int callbackOrder => 0;

        public string GenerateAdditionalLinkXmlFile(BuildReport report, UnityLinkerBuildPipelineData data) => LinkXmlPath() ?? "";

        /// <summary>The full path of the SDK's link.xml, found through the SDK's assembly definition so it works from a package and from a copy in Assets; null when it is not there.</summary>
        public static string? LinkXmlPath()
        {
            foreach (var guid in AssetDatabase.FindAssets("t:AssemblyDefinitionAsset " + AssemblyDefinition))
            {
                var asset = AssetDatabase.GUIDToAssetPath(guid);
                if (Path.GetFileNameWithoutExtension(asset) != AssemblyDefinition) continue;
                var directory = Path.GetDirectoryName(asset);
                if (directory == null) continue;
                var file = Path.GetFullPath(Path.Combine(directory, "link.xml"));
                if (File.Exists(file)) return file;
            }
            return null;
        }
    }
}
