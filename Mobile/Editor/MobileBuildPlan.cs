#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Xml;

namespace Krtuworks.Mobile.EditorTools
{
    /// <summary>What a feature needs from the Xcode project besides files and frameworks.</summary>
    public enum IosCapability
    {
        InAppPurchase,
        GameCenter,
    }

    /// <summary>
    /// One feature a game switches on with a scripting define symbol, as one row: everything its build needs on each platform. The plan
    /// walks the rows that are on and nothing else, so a new feature is a row here (and its module and native sources), and a feature
    /// that is off adds nothing to the build.
    /// </summary>
    public sealed class MobileFeature
    {
        public string Name = "";
        /// <summary>The scripting define symbol that switches the feature on.</summary>
        public string Define = "";

        public IReadOnlyList<string> AndroidSources = new string[0];
        public IReadOnlyList<string> AndroidDependencies = new string[0];
        /// <summary>The `application` meta-data entries the feature's Android libraries need, from the game's settings.</summary>
        public Func<MobileSettings, IReadOnlyList<KeyValuePair<string, string>>>? AndroidMetaData;
        /// <summary>The lowest Android API level the feature's libraries support, with the library's name for the message; 0 when it has none.</summary>
        public int AndroidMinSdk;
        public string AndroidMinSdkLibrary = "";

        public IReadOnlyList<string> IosSources = new string[0];
        public IReadOnlyList<string> IosFrameworks = new string[0];
        /// <summary>The frameworks the game downloads and puts in `KrtuworksNative/iOS` next to its Assets folder.</summary>
        public IReadOnlyList<string> IosXcframeworks = new string[0];
        public IReadOnlyList<string> IosLinkerFlags = new string[0];
        public IReadOnlyList<string> IosRunpaths = new string[0];
        /// <summary>The text entries of the iOS Info.plist, from the game's settings.</summary>
        public Func<MobileSettings, IReadOnlyList<KeyValuePair<string, string>>>? IosPlistText;
        /// <summary>The text entries of the app's entitlements, from the game's settings.</summary>
        public Func<MobileSettings, IReadOnlyList<KeyValuePair<string, string>>>? IosEntitlements;
        /// <summary>The feature's iOS helper is Swift: the app needs the Swift runtime and the helpers' module.</summary>
        public bool IosSwift;
        /// <summary>The feature needs the SKAdNetwork identifiers in the Info.plist.</summary>
        public bool IosSkAdNetwork;
        public IReadOnlyList<IosCapability> IosCapabilities = new IosCapability[0];

        /// <summary>What is missing from the game's settings for this feature on a platform (<see cref="MobileBuildPlan.Android"/> or <see cref="MobileBuildPlan.Ios"/>): one text per problem.</summary>
        public Func<MobileSettings, string, IReadOnlyList<string>>? Problems;

        public static readonly MobileFeature Store = new MobileFeature
        {
            Name = "store",
            Define = "KRTU_MOBILE_STORE",
            AndroidSources = new[] { "KrtuActivity.java", "KrtuworksBilling.java", "KrtuPurchaseGate.java" },
            AndroidDependencies = new[] { $"com.android.billingclient:billing:{MobileBuildPlan.PlayBillingVersion}" },
            AndroidMinSdk = MobileBuildPlan.PlayBillingMinSdk,
            AndroidMinSdkLibrary = $"Google Play Billing {MobileBuildPlan.PlayBillingVersion}",
            IosSources = new[] { "KrtuStoreKit.swift" },
            IosFrameworks = new[] { "StoreKit.framework" },
            IosSwift = true,
            IosCapabilities = new[] { IosCapability.InAppPurchase },
        };

        public static readonly MobileFeature Ads = new MobileFeature
        {
            Name = "ads",
            Define = "KRTU_MOBILE_ADS",
            AndroidSources = new[] { "KrtuActivity.java", "KrtuworksAds.java" },
            AndroidDependencies = new[] { "com.google.android.gms:play-services-ads:23.6.0", "com.google.android.ump:user-messaging-platform:3.1.0" },
            AndroidMetaData = settings => new[] { new KeyValuePair<string, string>("com.google.android.gms.ads.APPLICATION_ID", settings.AndroidAds.AppId) },
            IosSources = new[] { "KrtuAds.m" },
            IosFrameworks = new[]
            {
                "AdSupport.framework", "AppTrackingTransparency.framework", "AudioToolbox.framework", "AVFoundation.framework", "CoreMedia.framework",
                "CoreTelephony.framework", "MessageUI.framework", "SafariServices.framework", "StoreKit.framework", "WebKit.framework",
            },
            IosXcframeworks = new[] { "GoogleMobileAds.xcframework", "UserMessagingPlatform.xcframework" },
            // The linker flag and the runpath are what Google's manual download asks for: "-ObjC" and the system Swift runtime.
            IosLinkerFlags = new[] { "-ObjC" },
            IosRunpaths = new[] { "/usr/lib/swift" },
            IosPlistText = settings => new[]
            {
                new KeyValuePair<string, string>("GADApplicationIdentifier", settings.IosAds.AppId),
                new KeyValuePair<string, string>("NSUserTrackingUsageDescription", settings.IosAds.TrackingUsage.Length > 0 ? settings.IosAds.TrackingUsage : MobileBuildPlan.DefaultTrackingUsage),
            },
            IosSkAdNetwork = true,
            Problems = (settings, platform) =>
            {
                var list = new List<string>();
                const string file = MobileBuildPlan.SettingsFile;
                var units = platform == MobileBuildPlan.Android ? settings.AndroidAds : settings.IosAds;
                var key = platform == MobileBuildPlan.Android ? "ads.android" : "ads.ios";
                // The ad unit of a placement is the console's (the server names it with the placement); the file's units are only a fallback, so none is required.
                if (units.AppId.Length == 0) list.Add($"{file} needs {key}.appId, the Mobile Ads app id (an app that starts the ad library without it crashes at launch).");
                return list;
            },
        };

        public static readonly MobileFeature Identity = new MobileFeature
        {
            Name = "identity",
            Define = "KRTU_MOBILE_IDENTITY",
            AndroidSources = new[] { "KrtuActivity.java", "KrtuworksPlayGames.java" },
            AndroidDependencies = new[] { "com.google.android.gms:play-services-games-v2:20.1.2" },
            // A leading backslash-space keeps the numeric id a string: Android would otherwise read it as an integer.
            AndroidMetaData = settings => new[] { new KeyValuePair<string, string>("com.google.android.gms.games.APP_ID", "\\ " + settings.PlayGamesApplicationId) },
            IosSources = new[] { "KrtuGameCenter.m" },
            IosFrameworks = new[] { "GameKit.framework" },
            IosCapabilities = new[] { IosCapability.GameCenter },
            Problems = (settings, platform) =>
            {
                var list = new List<string>();
                if (platform != MobileBuildPlan.Android) return list;
                if (settings.PlayGamesApplicationId.Length == 0) list.Add($"{MobileBuildPlan.SettingsFile} needs playGames.applicationId, the Play Games application id (Play Games services cannot start without it).");
                if (settings.PlayGamesServerClientId.Length == 0) list.Add($"{MobileBuildPlan.SettingsFile} needs playGames.serverClientId, the OAuth web client id the server exchanges the Play Games auth code with.");
                return list;
            },
        };

        public static readonly MobileFeature DeviceProof = new MobileFeature
        {
            Name = "deviceProof",
            Define = "KRTU_MOBILE_DEVICE_PROOF",
            AndroidSources = new[] { "KrtuActivity.java", "KrtuworksIntegrity.java" },
            AndroidDependencies = new[] { "com.google.android.play:integrity:1.4.0" },
            IosSources = new[] { "KrtuAppAttest.m" },
            IosFrameworks = new[] { "DeviceCheck.framework" },
            IosEntitlements = settings => new[] { new KeyValuePair<string, string>("com.apple.developer.devicecheck.appattest-environment", settings.AppAttestEnvironment) },
            Problems = (settings, platform) =>
            {
                var list = new List<string>();
                if (platform == MobileBuildPlan.Android && !IsNumber(settings.PlayIntegrityCloudProjectNumber))
                    list.Add($"{MobileBuildPlan.SettingsFile} needs deviceProof.android.cloudProjectNumber, the number of the Google Cloud project linked to the app in the Play Console (Play Integrity answers no token without it).");
                if (platform == MobileBuildPlan.Ios && settings.AppAttestEnvironment != "production" && settings.AppAttestEnvironment != "development")
                    list.Add($"{MobileBuildPlan.SettingsFile} deviceProof.ios.environment is production or development.");
                return list;
            },
        };

        static bool IsNumber(string text) => text.Length > 0 && text.All(char.IsDigit);

        /// <summary>Every feature the SDK has: the one list the plan and the build steps walk.</summary>
        public static readonly IReadOnlyList<MobileFeature> All = new[] { Store, Ads, Identity, DeviceProof };
    }

    /// <summary>
    /// What a build holds for the features that are on, and nothing for the ones that are off: the Java helpers and their Gradle
    /// libraries, manifest entries and R8 rules on Android; the Swift and Objective-C helpers, system frameworks, ad frameworks
    /// and Info.plist entries on iOS. The Unity build steps (<c>MobileBuild</c>) apply the plan.
    /// </summary>
    public static class MobileBuildPlan
    {
        public const string Android = "ANDROID";
        public const string Ios = "IOS";
        public const string SettingsFile = "Assets/Resources/krtuworks-mobile.json";

        /// <summary>Google's own SKAdNetwork identifier, which the Mobile Ads SDK needs in every app.</summary>
        public const string GoogleSkAdNetworkId = "cstr6suwn9.skadnetwork";

        /// <summary>The Google Play Billing library the Android build adds.</summary>
        public const string PlayBillingVersion = "9.1.0";

        /// <summary>The lowest Android API level the Play Billing library supports; a lower one fails the manifest merge.</summary>
        public const int PlayBillingMinSdk = 23;

        public const string AndroidPackage = "com.krtuworks.sdk.mobile";
        public const string DefaultTrackingUsage = "This lets us show you ads that are more relevant to you.";

        /// <summary>The rows of the features whose define symbol is in <paramref name="defines"/> (a semicolon list, as the player settings keep it).</summary>
        public static IReadOnlyList<MobileFeature> FeaturesOn(string defines)
        {
            var symbols = defines.Split(';').Select(d => d.Trim()).ToList();
            return MobileFeature.All.Where(f => symbols.Contains(f.Define)).ToList();
        }

        static IReadOnlyList<T> Collect<T>(IEnumerable<MobileFeature> features, Func<MobileFeature, IEnumerable<T>> pick) => features.SelectMany(pick).Distinct().ToList();

        static IReadOnlyList<KeyValuePair<string, string>> Entries(IEnumerable<MobileFeature> features, Func<MobileFeature, Func<MobileSettings, IReadOnlyList<KeyValuePair<string, string>>>?> pick, MobileSettings settings) =>
            features.SelectMany(f => pick(f)?.Invoke(settings) ?? new KeyValuePair<string, string>[0]).ToList();

        public static IReadOnlyList<string> AndroidDependencies(IEnumerable<MobileFeature> features) => Collect(features, f => f.AndroidDependencies);

        public static IReadOnlyList<string> AndroidSources(IEnumerable<MobileFeature> features) => Collect(features, f => f.AndroidSources);

        /// <summary>The `application` meta-data entries of the manifest.</summary>
        public static IReadOnlyList<KeyValuePair<string, string>> AndroidMetaData(IEnumerable<MobileFeature> features, MobileSettings settings) => Entries(features, f => f.AndroidMetaData, settings);

        public const string AndroidKeepRule = "-keep class com.krtuworks.sdk.mobile.** { *; }";

        public static IReadOnlyList<string> IosSources(IEnumerable<MobileFeature> features) => Collect(features, f => f.IosSources);

        public static IReadOnlyList<string> IosFrameworks(IEnumerable<MobileFeature> features) => Collect(features, f => f.IosFrameworks);

        /// <summary>The Google frameworks the game downloads and puts in `KrtuworksNative/iOS` next to its Assets folder.</summary>
        public static IReadOnlyList<string> IosXcframeworks(IEnumerable<MobileFeature> features) => Collect(features, f => f.IosXcframeworks);

        public static IReadOnlyList<string> IosLinkerFlags(IEnumerable<MobileFeature> features) => Collect(features, f => f.IosLinkerFlags);

        public static IReadOnlyList<string> IosRunpaths(IEnumerable<MobileFeature> features) => Collect(features, f => f.IosRunpaths);

        public static IReadOnlyList<IosCapability> IosCapabilities(IEnumerable<MobileFeature> features) => Collect(features, f => f.IosCapabilities);

        /// <summary>Whether a feature that is on has a Swift helper.</summary>
        public static bool NeedsSwift(IEnumerable<MobileFeature> features) => features.Any(f => f.IosSwift);

        /// <summary>The SKAdNetwork identifiers of the Info.plist: Google's own and the game's list, once each; none when no feature that is on needs them.</summary>
        public static IReadOnlyList<string> SkAdNetworkIds(IEnumerable<MobileFeature> features, MobileSettings settings) =>
            features.Any(f => f.IosSkAdNetwork)
                ? new[] { GoogleSkAdNetworkId }.Concat(settings.SkAdNetworkIds).Where(id => id.Length > 0).Distinct().ToList()
                : new List<string>();

        /// <summary>The text entries of the iOS Info.plist (the SKAdNetwork list is <see cref="SkAdNetworkIds"/>).</summary>
        public static IReadOnlyList<KeyValuePair<string, string>> IosPlistText(IEnumerable<MobileFeature> features, MobileSettings settings) => Entries(features, f => f.IosPlistText, settings);

        /// <summary>The text entries of the app's entitlements.</summary>
        public static IReadOnlyList<KeyValuePair<string, string>> IosEntitlements(IEnumerable<MobileFeature> features, MobileSettings settings) => Entries(features, f => f.IosEntitlements, settings);

        /// <summary>What is missing from the game's settings or the player settings for the features on: one text per problem, empty when the build can go on. <paramref name="androidMinSdk"/> is the project's minimum API level (0 when it does not say).</summary>
        public static IReadOnlyList<string> Problems(IEnumerable<MobileFeature> features, MobileSettings settings, string platform, int androidMinSdk = 0)
        {
            var list = new List<string>();
            foreach (var feature in features)
            {
                if (feature.Problems != null) list.AddRange(feature.Problems(settings, platform));
                if (platform == Android && feature.AndroidMinSdk > 0 && androidMinSdk != 0 && androidMinSdk < feature.AndroidMinSdk)
                    list.Add($"Set Player Settings > Other Settings > Minimum API Level to {feature.AndroidMinSdk} or higher: {feature.AndroidMinSdkLibrary} needs it.");
            }
            return list;
        }

        /// <summary>The Gradle file with the libraries added as one more dependencies block; unchanged when they are all in it already.</summary>
        public static string AddGradleDependencies(string gradle, IReadOnlyList<string> libraries)
        {
            var missing = libraries.Where(library => !gradle.Contains($"'{library}'")).ToList();
            if (missing.Count == 0) return gradle;
            var block = "\n// Added by the Krtuworks SDK for the phone features that are switched on.\ndependencies {\n" +
                        string.Concat(missing.Select(library => $"    implementation '{library}'\n")) + "}\n";
            return gradle.EndsWith("\n") ? gradle + block : gradle + "\n" + block;
        }

        /// <summary>Adds an `application` meta-data entry to a manifest, or sets its value when the name is there. True when the manifest changed.</summary>
        public static bool SetMetaData(XmlDocument manifest, string name, string value)
        {
            const string ns = "http://schemas.android.com/apk/res/android";
            var names = new XmlNamespaceManager(manifest.NameTable);
            names.AddNamespace("android", ns);
            var application = manifest.SelectSingleNode("/manifest/application") as XmlElement ?? throw new InvalidOperationException("The manifest has no application element.");
            if (application.SelectSingleNode($"meta-data[@android:name='{name}']", names) is XmlElement existing)
            {
                if (existing.GetAttribute("value", ns) == value) return false;
                existing.SetAttribute("value", ns, value);
                return true;
            }
            var entry = manifest.CreateElement("meta-data");
            entry.SetAttribute("name", ns, name);
            entry.SetAttribute("value", ns, value);
            application.AppendChild(entry);
            return true;
        }

        /// <summary>The R8 rules file with the SDK's keep rule added once.</summary>
        public static string AddKeepRule(string rules) => rules.Contains(AndroidKeepRule) ? rules : rules + "\n" + AndroidKeepRule + "\n";
    }
}
