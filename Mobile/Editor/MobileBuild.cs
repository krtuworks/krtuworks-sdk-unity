#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEngine;

namespace Krtuworks.Mobile.EditorTools
{
    /// <summary>
    /// The build steps of the phone features (<see cref="MobileFeature"/>): what a game switches on with the features' define symbols
    /// (KRTU_MOBILE_STORE, KRTU_MOBILE_ADS, KRTU_MOBILE_IDENTITY) is put into the Android and Xcode projects, and a game that switches nothing on gets nothing.
    /// </summary>
    public sealed class MobileBuildCheck : IPreprocessBuildWithReport
    {
        public int callbackOrder => 10;

        /// <summary>The features switched on in the player settings of the active build target.</summary>
        internal static IReadOnlyList<MobileFeature> Features()
        {
            var group = BuildPipeline.GetBuildTargetGroup(EditorUserBuildSettings.activeBuildTarget);
            return MobileBuildPlan.FeaturesOn(PlayerSettings.GetScriptingDefineSymbols(NamedBuildTarget.FromBuildTargetGroup(group)));
        }

        internal static MobileSettings Settings()
        {
            var asset = Resources.Load<TextAsset>("krtuworks-mobile");
            return asset == null ? new MobileSettings() : MobileSettings.FromJson(asset.text);
        }

        /// <summary>The package's `Mobile/Native~` folder: the helpers' sources, which Unity itself never imports.</summary>
        internal static string NativeFolder()
        {
            var assetPath = AssetDatabase.FindAssets("MobileBuildPlan t:MonoScript").Select(AssetDatabase.GUIDToAssetPath)
                .FirstOrDefault(path => path.EndsWith("Mobile/Editor/MobileBuildPlan.cs", StringComparison.Ordinal))
                ?? throw new BuildFailedException("Krtuworks SDK: cannot find the package's Mobile folder.");
            var package = UnityEditor.PackageManager.PackageInfo.FindForAssetPath(assetPath);
            var full = package != null ? Path.Combine(package.resolvedPath, assetPath.Substring(package.assetPath.Length + 1)) : Path.GetFullPath(assetPath);
            return Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(full))!, "Native~");
        }

        internal static string IosFrameworksFolder() => Path.GetFullPath(Path.Combine(Application.dataPath, "..", "KrtuworksNative", "iOS"));

        public void OnPreprocessBuild(BuildReport report)
        {
            var features = Features();
            if (features.Count == 0) return;
            var platform = report.summary.platform == BuildTarget.Android ? MobileBuildPlan.Android : report.summary.platform == BuildTarget.iOS ? MobileBuildPlan.Ios : null;
            if (platform == null) return;
            var problems = MobileBuildPlan.Problems(features, Settings(), platform, (int)PlayerSettings.Android.minSdkVersion).ToList();
            if (platform == MobileBuildPlan.Ios)
                problems.AddRange(MobileBuildPlan.IosXcframeworks(features).Where(name => !Directory.Exists(Path.Combine(IosFrameworksFolder(), name)))
                    .Select(name => $"Put {name} (from Google) in {IosFrameworksFolder()}."));
            if (problems.Count > 0) throw new BuildFailedException("Krtuworks SDK phone features:\n" + string.Join("\n", problems));
        }
    }

#if UNITY_ANDROID
    public sealed class MobileAndroidBuild : UnityEditor.Android.IPostGenerateGradleAndroidProject
    {
        public int callbackOrder => 10;

        /// <summary>Adds the Java helpers, their Gradle libraries, the manifest entries and the R8 rule of the features that are on to the generated unityLibrary module.</summary>
        public void OnPostGenerateGradleAndroidProject(string path)
        {
            var features = MobileBuildCheck.Features();
            if (features.Count == 0) return;
            var java = Path.Combine(path, "src", "main", "java", MobileBuildPlan.AndroidPackage.Replace('.', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(java);
            foreach (var source in MobileBuildPlan.AndroidSources(features))
                File.Copy(Path.Combine(MobileBuildCheck.NativeFolder(), "Android", source), Path.Combine(java, source), true);

            var gradle = Path.Combine(path, "build.gradle");
            File.WriteAllText(gradle, MobileBuildPlan.AddGradleDependencies(File.ReadAllText(gradle), MobileBuildPlan.AndroidDependencies(features)));

            var manifestPath = Path.Combine(path, "src", "main", "AndroidManifest.xml");
            var manifest = new XmlDocument();
            manifest.Load(manifestPath);
            var changed = false;
            foreach (var entry in MobileBuildPlan.AndroidMetaData(features, MobileBuildCheck.Settings())) changed |= MobileBuildPlan.SetMetaData(manifest, entry.Key, entry.Value);
            if (changed) manifest.Save(manifestPath);

            var rules = Path.Combine(path, "proguard-unity.txt");
            File.WriteAllText(rules, MobileBuildPlan.AddKeepRule(File.Exists(rules) ? File.ReadAllText(rules) : ""));
        }
    }
#endif

#if UNITY_IOS
    public static class MobileIosBuild
    {
        const string Group = "Libraries/Krtuworks";

        /// <summary>
        /// Adds the Swift and Objective-C helpers of the features that are on to the UnityFramework target, links their system frameworks
        /// and Google's ad frameworks, writes the Info.plist entries and switches on the In-App Purchase and Game Center capabilities.
        /// </summary>
        [UnityEditor.Callbacks.PostProcessBuild(101)]
        public static void Apply(BuildTarget target, string path)
        {
            var features = MobileBuildCheck.Features();
            if (target != BuildTarget.iOS || features.Count == 0) return;
            var settings = MobileBuildCheck.Settings();
            var projectPath = UnityEditor.iOS.Xcode.PBXProject.GetPBXProjectPath(path);
            var project = new UnityEditor.iOS.Xcode.PBXProject();
            project.ReadFromFile(projectPath);
            var framework = project.GetUnityFrameworkTargetGuid();
            var main = project.GetUnityMainTargetGuid();

            Directory.CreateDirectory(Path.Combine(path, Group));
            foreach (var source in MobileBuildPlan.IosSources(features))
            {
                File.Copy(Path.Combine(MobileBuildCheck.NativeFolder(), "iOS", source), Path.Combine(path, Group, source), true);
                var file = project.AddFile($"{Group}/{source}", $"{Group}/{source}", UnityEditor.iOS.Xcode.PBXSourceTree.Source);
                if (source.EndsWith(".m", StringComparison.Ordinal)) project.AddFileToBuildWithFlags(framework, file, "-fobjc-arc");
                else project.AddFileToBuild(framework, file);
            }
            foreach (var name in MobileBuildPlan.IosFrameworks(features)) project.AddFrameworkToProject(framework, name, false);
            foreach (var name in MobileBuildPlan.IosXcframeworks(features))
            {
                CopyDirectory(Path.Combine(MobileBuildCheck.IosFrameworksFolder(), name), Path.Combine(path, "Frameworks", "KrtuworksNative", name));
                var file = project.AddFile($"Frameworks/KrtuworksNative/{name}", $"Frameworks/KrtuworksNative/{name}", UnityEditor.iOS.Xcode.PBXSourceTree.Source);
                project.AddFileToBuild(framework, file);
                UnityEditor.iOS.Xcode.Extensions.PBXProjectExtensions.AddFileToEmbedFrameworks(project, main, file);
            }
            // Google's frameworks are embedded and signed (above); its manual download also asks for -ObjC and the system Swift runtime path.
            foreach (var flag in MobileBuildPlan.IosLinkerFlags(features))
            {
                project.AddBuildProperty(framework, "OTHER_LDFLAGS", flag);
                project.AddBuildProperty(main, "OTHER_LDFLAGS", flag);
            }
            foreach (var runpath in MobileBuildPlan.IosRunpaths(features)) project.AddBuildProperty(main, "LD_RUNPATH_SEARCH_PATHS", runpath);
            // A Swift helper (StoreKit 2 is a Swift API): the app needs the Swift runtime and the helpers' module.
            if (MobileBuildPlan.NeedsSwift(features))
            {
                project.SetBuildProperty(framework, "SWIFT_VERSION", "5.0");
                project.SetBuildProperty(framework, "CLANG_ENABLE_MODULES", "YES");
                project.SetBuildProperty(main, "ALWAYS_EMBED_SWIFT_STANDARD_LIBRARIES", "YES");
            }
            project.WriteToFile(projectPath);

            var plistPath = Path.Combine(path, "Info.plist");
            var plist = new UnityEditor.iOS.Xcode.PlistDocument();
            plist.ReadFromFile(plistPath);
            foreach (var entry in MobileBuildPlan.IosPlistText(features, settings)) plist.root.SetString(entry.Key, entry.Value);
            var adNetworks = MobileBuildPlan.SkAdNetworkIds(features, settings);
            if (adNetworks.Count > 0)
            {
                var items = plist.root["SKAdNetworkItems"]?.AsArray() ?? plist.root.CreateArray("SKAdNetworkItems");
                var known = items.values.Select(item => item.AsDict()["SKAdNetworkIdentifier"]?.AsString()).ToList();
                foreach (var id in adNetworks)
                    if (!known.Contains(id)) items.AddDict().SetString("SKAdNetworkIdentifier", id);
            }
            plist.WriteToFile(plistPath);

            var capabilities = new UnityEditor.iOS.Xcode.ProjectCapabilityManager(projectPath, "Unity-iPhone.entitlements", null, main);
            foreach (var capability in MobileBuildPlan.IosCapabilities(features))
            {
                switch (capability)
                {
                    case IosCapability.InAppPurchase: capabilities.AddInAppPurchase(); break;
                    case IosCapability.GameCenter: capabilities.AddGameCenter(); break;
                }
            }
            capabilities.WriteToFile();
            WriteEntitlements(path, projectPath, main, MobileBuildPlan.IosEntitlements(features, settings));
        }

        /// <summary>Entitlements no capability of Unity's manager names (App Attest's environment): set in the app's entitlements file, which the main target signs with.</summary>
        static void WriteEntitlements(string path, string projectPath, string main, IReadOnlyList<KeyValuePair<string, string>> entries)
        {
            if (entries.Count == 0) return;
            const string name = "Unity-iPhone.entitlements";
            var file = Path.Combine(path, name);
            var entitlements = new UnityEditor.iOS.Xcode.PlistDocument();
            if (File.Exists(file)) entitlements.ReadFromFile(file);
            foreach (var entry in entries) entitlements.root.SetString(entry.Key, entry.Value);
            entitlements.WriteToFile(file);
            var project = new UnityEditor.iOS.Xcode.PBXProject();
            project.ReadFromFile(projectPath);
            if (string.IsNullOrEmpty(project.GetBuildPropertyForAnyConfig(main, "CODE_SIGN_ENTITLEMENTS")))
            {
                project.AddFile(name, name, UnityEditor.iOS.Xcode.PBXSourceTree.Source);
                project.SetBuildProperty(main, "CODE_SIGN_ENTITLEMENTS", name);
            }
            project.WriteToFile(projectPath);
        }

        static void CopyDirectory(string from, string to)
        {
            Directory.CreateDirectory(to);
            foreach (var file in Directory.GetFiles(from)) File.Copy(file, Path.Combine(to, Path.GetFileName(file)), true);
            foreach (var directory in Directory.GetDirectories(from)) CopyDirectory(directory, Path.Combine(to, Path.GetFileName(directory)));
        }
    }
#endif
}
