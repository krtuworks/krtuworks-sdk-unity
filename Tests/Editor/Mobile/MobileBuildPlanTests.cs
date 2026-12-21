#nullable enable
using System.Collections.Generic;
using System.Linq;
using System.Xml;
using Krtuworks.Mobile;
using Krtuworks.Mobile.EditorTools;
using NUnit.Framework;

namespace Krtuworks.Tests
{
    /// <summary>What a build gets for the phone features that are on, and that nothing at all comes with the ones that are off.</summary>
    public class MobileBuildPlanTests
    {
        static readonly IReadOnlyList<MobileFeature> Every = MobileFeature.All;

        static IReadOnlyList<MobileFeature> On(params MobileFeature[] features) => features;

        static MobileSettings Settings() => MobileSettings.FromJson(@"{
  ""ads"": { ""android"": { ""appId"": ""ca-app-pub-1~2"", ""interstitial"": { ""p"": ""u"" } }, ""ios"": { ""appId"": ""ca-app-pub-1~5"", ""rewarded"": { ""p"": ""u"" } },
    ""skAdNetworkIds"": [ ""4fzdc2evr5.skadnetwork"", ""cstr6suwn9.skadnetwork"" ] },
  ""playGames"": { ""applicationId"": ""123456789"", ""serverClientId"": ""987.apps.googleusercontent.com"" },
  ""deviceProof"": { ""android"": { ""cloudProjectNumber"": ""4815162342"" } } }");

        [Test]
        public void NothingSwitchedOnPutsNothingInTheBuild()
        {
            var none = On();
            var settings = Settings();
            Assert.AreEqual(0, MobileBuildPlan.AndroidDependencies(none).Count);
            Assert.AreEqual(0, MobileBuildPlan.AndroidSources(none).Count);
            Assert.AreEqual(0, MobileBuildPlan.AndroidMetaData(none, settings).Count);
            Assert.AreEqual(0, MobileBuildPlan.IosSources(none).Count);
            Assert.AreEqual(0, MobileBuildPlan.IosFrameworks(none).Count);
            Assert.AreEqual(0, MobileBuildPlan.IosXcframeworks(none).Count);
            Assert.AreEqual(0, MobileBuildPlan.IosPlistText(none, settings).Count);
            Assert.AreEqual(0, MobileBuildPlan.IosEntitlements(none, settings).Count);
            Assert.AreEqual(0, MobileBuildPlan.Problems(none, new MobileSettings(), MobileBuildPlan.Android).Count);
            Assert.AreEqual(0, MobileBuildPlan.Problems(none, new MobileSettings(), MobileBuildPlan.Ios).Count);
        }

        [Test]
        public void EachFeatureBringsItsOwnLibrariesAndNothingOfTheOthers()
        {
            CollectionAssert.AreEqual(new[] { $"com.android.billingclient:billing:{MobileBuildPlan.PlayBillingVersion}" }, MobileBuildPlan.AndroidDependencies(On(MobileFeature.Store)));
            CollectionAssert.AreEqual(new[] { "com.google.android.gms:play-services-ads:23.6.0", "com.google.android.ump:user-messaging-platform:3.1.0" }, MobileBuildPlan.AndroidDependencies(On(MobileFeature.Ads)));
            CollectionAssert.AreEqual(new[] { "com.google.android.gms:play-services-games-v2:20.1.2" }, MobileBuildPlan.AndroidDependencies(On(MobileFeature.Identity)));
            CollectionAssert.AreEqual(new[] { "KrtuActivity.java", "KrtuworksBilling.java", "KrtuPurchaseGate.java" }, MobileBuildPlan.AndroidSources(On(MobileFeature.Store)));
            CollectionAssert.AreEqual(new[] { "KrtuActivity.java", "KrtuworksBilling.java", "KrtuPurchaseGate.java", "KrtuworksAds.java" }, MobileBuildPlan.AndroidSources(On(MobileFeature.Store, MobileFeature.Ads)), "the engine's activity helper comes once");
            CollectionAssert.AreEqual(new[] { "KrtuStoreKit.swift" }, MobileBuildPlan.IosSources(On(MobileFeature.Store)));
            CollectionAssert.AreEqual(new[] { "StoreKit.framework" }, MobileBuildPlan.IosFrameworks(On(MobileFeature.Store)));
            CollectionAssert.AreEqual(new[] { "GameKit.framework" }, MobileBuildPlan.IosFrameworks(On(MobileFeature.Identity)));
            Assert.AreEqual(0, MobileBuildPlan.IosXcframeworks(On(MobileFeature.Store, MobileFeature.Identity)).Count, "only ads need Google's frameworks");
            Assert.AreEqual(0, MobileBuildPlan.AndroidMetaData(On(MobileFeature.Store), Settings()).Count, "buying needs no manifest entry");
        }

        [Test]
        public void EveryFeatureOnTakesEachFrameworkOnce()
        {
            var frameworks = MobileBuildPlan.IosFrameworks(Every);
            Assert.AreEqual(frameworks.Count, frameworks.Distinct().Count());
            Assert.Contains("StoreKit.framework", frameworks.ToList());
            Assert.Contains("GameKit.framework", frameworks.ToList());
            Assert.Contains("AppTrackingTransparency.framework", frameworks.ToList());
            CollectionAssert.AreEqual(new[] { "GoogleMobileAds.xcframework", "UserMessagingPlatform.xcframework" }, MobileBuildPlan.IosXcframeworks(Every));
        }

        [Test]
        public void TheAdFrameworksAskForObjCAndTheSwiftRunpath_ControlWithoutAdsNeitherIsAdded()
        {
            CollectionAssert.AreEqual(new[] { "-ObjC" }, MobileBuildPlan.IosLinkerFlags(Every));
            CollectionAssert.AreEqual(new[] { "/usr/lib/swift" }, MobileBuildPlan.IosRunpaths(Every));
            Assert.AreEqual(0, MobileBuildPlan.IosLinkerFlags(On(MobileFeature.Store)).Count);
            Assert.AreEqual(0, MobileBuildPlan.IosRunpaths(On(MobileFeature.Store)).Count);
        }

        [Test]
        public void TheManifestGetsTheAdAndGamesIdsAndTheGamesIdStaysText()
        {
            var meta = MobileBuildPlan.AndroidMetaData(Every, Settings()).ToDictionary(e => e.Key, e => e.Value);
            Assert.AreEqual("ca-app-pub-1~2", meta["com.google.android.gms.ads.APPLICATION_ID"]);
            Assert.AreEqual("\\ 123456789", meta["com.google.android.gms.games.APP_ID"]);
        }

        [Test]
        public void TheInfoPlistGetsTheIosAppIdAndAPromptTextAndTheSkAdNetworkListHasGoogleOnce()
        {
            var text = MobileBuildPlan.IosPlistText(On(MobileFeature.Ads), Settings()).ToDictionary(e => e.Key, e => e.Value);
            Assert.AreEqual("ca-app-pub-1~5", text["GADApplicationIdentifier"]);
            Assert.AreEqual(MobileBuildPlan.DefaultTrackingUsage, text["NSUserTrackingUsageDescription"]);
            var ids = MobileBuildPlan.SkAdNetworkIds(On(MobileFeature.Ads), Settings());
            CollectionAssert.AreEqual(new[] { "cstr6suwn9.skadnetwork", "4fzdc2evr5.skadnetwork" }, ids);
        }

        [Test]
        public void MissingIdsStopTheBuildForTheFeatureThatNeedsThemOnTheirPlatformOnly()
        {
            var empty = new MobileSettings();
            Assert.AreEqual(1, MobileBuildPlan.Problems(On(MobileFeature.Ads), empty, MobileBuildPlan.Android).Count, "the app id; the ad units are the console's");
            Assert.AreEqual(2, MobileBuildPlan.Problems(On(MobileFeature.Identity), empty, MobileBuildPlan.Android).Count);
            Assert.AreEqual(0, MobileBuildPlan.Problems(On(MobileFeature.Identity), empty, MobileBuildPlan.Ios).Count, "Game Center needs no id in the game");
            Assert.AreEqual(0, MobileBuildPlan.Problems(On(MobileFeature.Store), empty, MobileBuildPlan.Android).Count, "buying needs nothing from the file");
            // control: the same features with their ids set are clean
            Assert.AreEqual(0, MobileBuildPlan.Problems(Every, Settings(), MobileBuildPlan.Android).Count);
            Assert.AreEqual(0, MobileBuildPlan.Problems(Every, Settings(), MobileBuildPlan.Ios).Count);
        }

        [Test]
        public void TheAppIdOfTheOtherPlatformDoesNotCountForThisOne()
        {
            var onlyIos = MobileSettings.FromJson("{\"ads\":{\"ios\":{\"appId\":\"a\"}}}");
            Assert.AreEqual(0, MobileBuildPlan.Problems(On(MobileFeature.Ads), onlyIos, MobileBuildPlan.Ios).Count, "no ad units listed: the console names them");
            Assert.AreEqual(1, MobileBuildPlan.Problems(On(MobileFeature.Ads), onlyIos, MobileBuildPlan.Android).Count);
        }

        [Test]
        public void GradleLibrariesAreAddedAsOneBlockAndOnlyOnce()
        {
            const string gradle = "apply plugin: 'com.android.library'\ndependencies {\n    implementation 'androidx.core:core:1.0.0'\n}\n";
            var libraries = MobileBuildPlan.AndroidDependencies(On(MobileFeature.Store, MobileFeature.Identity));
            var added = MobileBuildPlan.AddGradleDependencies(gradle, libraries);
            StringAssert.Contains($"    implementation 'com.android.billingclient:billing:{MobileBuildPlan.PlayBillingVersion}'", added);
            StringAssert.Contains("    implementation 'com.google.android.gms:play-services-games-v2:20.1.2'", added);
            StringAssert.StartsWith(gradle, added, "what the project had stays as it was");
            Assert.AreEqual(added, MobileBuildPlan.AddGradleDependencies(added, libraries), "a second pass changes nothing");
            Assert.AreEqual(gradle, MobileBuildPlan.AddGradleDependencies(gradle, new string[0]));
            StringAssert.DoesNotContain("play-services-ads", added);
        }

        [Test]
        public void ManifestEntriesAreAddedOnceAndChangedWhenTheValueChanged()
        {
            var manifest = new XmlDocument();
            manifest.LoadXml("<manifest xmlns:android=\"http://schemas.android.com/apk/res/android\"><application android:label=\"x\"/></manifest>");
            Assert.IsTrue(MobileBuildPlan.SetMetaData(manifest, "com.google.android.gms.ads.APPLICATION_ID", "ca-app-pub-1~2"));
            Assert.IsFalse(MobileBuildPlan.SetMetaData(manifest, "com.google.android.gms.ads.APPLICATION_ID", "ca-app-pub-1~2"));
            Assert.IsTrue(MobileBuildPlan.SetMetaData(manifest, "com.google.android.gms.ads.APPLICATION_ID", "ca-app-pub-1~9"));
            var entries = manifest.GetElementsByTagName("meta-data");
            Assert.AreEqual(1, entries.Count);
            Assert.AreEqual("ca-app-pub-1~9", ((XmlElement)entries[0]!).GetAttribute("value", "http://schemas.android.com/apk/res/android"));
            Assert.Throws<System.InvalidOperationException>(() =>
            {
                var bare = new XmlDocument();
                bare.LoadXml("<manifest/>");
                MobileBuildPlan.SetMetaData(bare, "a", "b");
            });
        }

        [Test]
        public void TheKeepRuleIsAddedOnce()
        {
            var once = MobileBuildPlan.AddKeepRule("-dontwarn x");
            StringAssert.Contains(MobileBuildPlan.AndroidKeepRule, once);
            Assert.AreEqual(once, MobileBuildPlan.AddKeepRule(once));
        }

        [Test]
        public void FeaturesAreTheRowsWhoseDefineIsSet_AnUnknownDefineSwitchesNothingOn()
        {
            CollectionAssert.AreEqual(new[] { MobileFeature.Store, MobileFeature.Ads }, MobileBuildPlan.FeaturesOn("UNITY_ANDROID; KRTU_MOBILE_ADS;KRTU_MOBILE_STORE"));
            Assert.AreEqual(0, MobileBuildPlan.FeaturesOn("UNITY_ANDROID;KRTU_MOBILE_NOTHING").Count);
            Assert.AreEqual(0, MobileBuildPlan.FeaturesOn("").Count);
            Assert.AreEqual(MobileFeature.All.Count, MobileFeature.All.Select(f => f.Define).Distinct().Count(), "one define per row");
        }

        [Test]
        public void AFeatureInventedHereRidesThePlanWithoutAChangeToIt_AndLeavesTheBuildWhenOff()
        {
            var invented = new MobileFeature
            {
                Name = "invented",
                Define = "KRTU_MOBILE_INVENTED",
                AndroidSources = new[] { "KrtuworksInvented.java" },
                AndroidDependencies = new[] { "com.example:invented:1.0" },
                AndroidMetaData = _ => new[] { new System.Collections.Generic.KeyValuePair<string, string>("com.example.INVENTED", "yes") },
                AndroidMinSdk = 26,
                AndroidMinSdkLibrary = "Invented 1.0",
                IosSources = new[] { "KrtuInvented.m" },
                IosFrameworks = new[] { "Invented.framework" },
                IosCapabilities = new[] { IosCapability.GameCenter },
                Problems = (settings, platform) => platform == MobileBuildPlan.Android ? new[] { "needs an invented id" } : new string[0],
            };
            var on = new[] { MobileFeature.Store, invented };
            CollectionAssert.Contains(MobileBuildPlan.AndroidSources(on), "KrtuworksInvented.java");
            CollectionAssert.Contains(MobileBuildPlan.AndroidDependencies(on), "com.example:invented:1.0");
            CollectionAssert.Contains(MobileBuildPlan.IosFrameworks(on), "Invented.framework");
            CollectionAssert.Contains(MobileBuildPlan.IosSources(on), "KrtuInvented.m");
            Assert.AreEqual("yes", MobileBuildPlan.AndroidMetaData(on, Settings()).Single(e => e.Key == "com.example.INVENTED").Value);
            CollectionAssert.AreEqual(new[] { IosCapability.InAppPurchase, IosCapability.GameCenter }, MobileBuildPlan.IosCapabilities(on));
            Assert.AreEqual(1, MobileBuildPlan.Problems(on, Settings(), MobileBuildPlan.Android).Count);
            Assert.AreEqual(0, MobileBuildPlan.Problems(on, Settings(), MobileBuildPlan.Ios).Count);
            // control: the plan of the other rows holds nothing of it
            var off = new[] { MobileFeature.Store };
            CollectionAssert.DoesNotContain(MobileBuildPlan.AndroidSources(off), "KrtuworksInvented.java");
            Assert.AreEqual(0, MobileBuildPlan.AndroidMetaData(off, Settings()).Count);
        }

        [Test]
        public void ALibrarysMinimumApiLevelStopsABuildBelowIt_ControlTheLevelItNeedsAndAnUnsetOneGoOn()
        {
            Assert.AreEqual(1, MobileBuildPlan.Problems(On(MobileFeature.Store), Settings(), MobileBuildPlan.Android, 21).Count);
            Assert.AreEqual(0, MobileBuildPlan.Problems(On(MobileFeature.Store), Settings(), MobileBuildPlan.Android, MobileBuildPlan.PlayBillingMinSdk).Count);
            Assert.AreEqual(0, MobileBuildPlan.Problems(On(MobileFeature.Store), Settings(), MobileBuildPlan.Android, 0).Count);
            Assert.AreEqual(0, MobileBuildPlan.Problems(On(MobileFeature.Ads), Settings(), MobileBuildPlan.Android, 21).Count, "only the feature whose library needs it");
            Assert.IsTrue(MobileBuildPlan.NeedsSwift(On(MobileFeature.Store)));
            Assert.IsFalse(MobileBuildPlan.NeedsSwift(On(MobileFeature.Ads, MobileFeature.Identity)));
        }
    
        [Test]
        public void TheDeviceProofBringsPlayIntegrityAndAppAttest_AndAsksForTheCloudProjectOnAndroidOnly()
        {
            var proof = On(MobileFeature.DeviceProof);
            CollectionAssert.AreEqual(new[] { "com.google.android.play:integrity:1.4.0" }, MobileBuildPlan.AndroidDependencies(proof));
            CollectionAssert.AreEqual(new[] { "KrtuActivity.java", "KrtuworksIntegrity.java" }, MobileBuildPlan.AndroidSources(proof));
            CollectionAssert.AreEqual(new[] { "KrtuAppAttest.m" }, MobileBuildPlan.IosSources(proof));
            CollectionAssert.AreEqual(new[] { "DeviceCheck.framework" }, MobileBuildPlan.IosFrameworks(proof));
            var entitlements = MobileBuildPlan.IosEntitlements(proof, new MobileSettings());
            Assert.AreEqual(1, entitlements.Count);
            Assert.AreEqual("com.apple.developer.devicecheck.appattest-environment", entitlements[0].Key);
            Assert.AreEqual("production", entitlements[0].Value, "the store's environment unless the game says otherwise");
            Assert.AreEqual(1, MobileBuildPlan.Problems(proof, new MobileSettings(), MobileBuildPlan.Android).Count, "Play Integrity needs the Cloud project");
            Assert.AreEqual(1, MobileBuildPlan.Problems(proof, MobileSettings.FromJson("{\"deviceProof\":{\"android\":{\"cloudProjectNumber\":\"12ab\"}}}"), MobileBuildPlan.Android).Count, "a number");
            Assert.AreEqual(0, MobileBuildPlan.Problems(proof, MobileSettings.FromJson("{\"deviceProof\":{\"android\":{\"cloudProjectNumber\":\"123456\"}}}"), MobileBuildPlan.Android).Count, "control: a project number");
            Assert.AreEqual(0, MobileBuildPlan.Problems(proof, new MobileSettings(), MobileBuildPlan.Ios).Count, "App Attest needs nothing from the game");
            Assert.AreEqual(1, MobileBuildPlan.Problems(proof, MobileSettings.FromJson("{\"deviceProof\":{\"ios\":{\"environment\":\"staging\"}}}"), MobileBuildPlan.Ios).Count);
            Assert.AreEqual(0, MobileBuildPlan.AndroidDependencies(On(MobileFeature.Store, MobileFeature.Ads, MobileFeature.Identity)).Count(d => d.Contains("integrity")), "control: no other feature brings it");
        }
    }
}
