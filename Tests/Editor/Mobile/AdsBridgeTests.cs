#nullable enable
using System.Linq;
using System.Threading.Tasks;
using Krtuworks.Mobile;
using NUnit.Framework;

namespace Krtuworks.Tests
{
    /// <summary>The ads bridge over a native helper: the ad unit of the placement, the server's ticket data passed through unchanged, and an ad that cannot show is a result, never an exception.</summary>
    public class AdsBridgeTests
    {
        static AdUnits Units() => new AdUnits
        {
            Units =
            {
                ["level-complete"] = "ca-app-pub-1/interstitial",
                ["bonus"] = "ca-app-pub-1/rewarded",
                ["open"] = "ca-app-pub-1/appopen",
                ["strip"] = "ca-app-pub-1/banner",
            },
        };

        [TestCase("required", AdConsent.Required)]
        [TestCase("obtained", AdConsent.Obtained)]
        [TestCase("not_required", AdConsent.NotRequired)]
        [TestCase("unknown", AdConsent.Unknown)]
        [TestCase("a-state-from-a-newer-helper", AdConsent.Unknown)]
        public async Task ConsentStatesMapOneToOne(string state, AdConsent expected)
        {
            var native = new FakeNative().Answer("consent", $"{{\"state\":\"{state}\"}}").Answer("requestConsent", $"{{\"state\":\"{state}\"}}");
            var bridge = new AdMobBridge(native, Units());
            Assert.AreEqual(expected, await bridge.ConsentAsync());
            Assert.AreEqual(expected, await bridge.RequestConsentAsync());
        }

        [Test]
        public async Task PrivacyOptionsAreReadAndShownThroughTheHelper_AFailureIsFalse()
        {
            var native = new FakeNative().Answer("privacyOptionsRequired", "{\"value\":true}").Answer("showPrivacyOptions", "{\"value\":true}");
            var bridge = new AdMobBridge(native, Units());
            Assert.IsTrue(await bridge.PrivacyOptionsRequiredAsync());
            Assert.IsTrue(await bridge.ShowPrivacyOptionsAsync());
            Assert.IsFalse(await new AdMobBridge(new FakeNative().Answer("privacyOptionsRequired", "{\"value\":false}"), Units()).PrivacyOptionsRequiredAsync());
            Assert.IsFalse(await new AdMobBridge(new FakeNative(), Units()).ShowPrivacyOptionsAsync());
        }

        [Test]
        public async Task AConsentTheHelperCouldNotReadIsUnknownNotAnException()
        {
            var bridge = new AdMobBridge(new FakeNative().Answer("consent", "{\"error\":\"bridge_failed\"}"), Units());
            Assert.AreEqual(AdConsent.Unknown, await bridge.ConsentAsync());
            Assert.AreEqual(AdConsent.Unknown, await new AdMobBridge(new FakeNative(), Units()).RequestConsentAsync());
        }

        [Test]
        public async Task TheInterstitialIsShownWithTheAdUnitOfThePlacement()
        {
            var native = new FakeNative().Answer("showInterstitial", "{\"shown\":true,\"reason\":\"\"}");
            var shown = await new AdMobBridge(native, Units()).ShowInterstitialAsync("level-complete", null, false);
            Assert.AreEqual(AdShowKind.Shown, shown.Kind);
            CollectionAssert.AreEqual(new[] { "ca-app-pub-1/interstitial", "0" }, native.Calls.Single().Args);
        }

        [Test]
        public async Task TheRewardedAdGetsItsUnitTheTicketsCustomDataAndTheUserIdUnchanged()
        {
            var native = new FakeNative().Answer("showRewarded", "{\"shown\":true}");
            var shown = await new AdMobBridge(native, Units()).ShowRewardedAsync("bonus", null, "adt_abc=1&x", "krt_user_9", false);
            Assert.AreEqual(AdShowKind.Shown, shown.Kind);
            CollectionAssert.AreEqual(new[] { "ca-app-pub-1/rewarded", "adt_abc=1&x", "krt_user_9", "0" }, native.Calls.Single().Args);
        }

        [Test]
        public async Task TheTicketsAdUnitWinsOverTheSettingsUnit_AnEmptyOneFallsBackAndAPlacementWithNeitherAsksNothing()
        {
            var native = new FakeNative().Answer("showRewarded", "{\"shown\":true}");
            var bridge = new AdMobBridge(native, Units());
            await bridge.ShowRewardedAsync("bonus", "ca-app-pub-1/from-ticket", "cd", "uid", false);
            CollectionAssert.AreEqual(new[] { "ca-app-pub-1/from-ticket", "cd", "uid", "0" }, native.Calls[0].Args);
            // the ticket's unit counts even for a placement the settings do not know
            Assert.AreEqual(AdShowKind.Shown, (await bridge.ShowRewardedAsync("unlisted", "ca-app-pub-1/from-ticket", "cd", "uid", false)).Kind);
            Assert.AreEqual("ca-app-pub-1/from-ticket", native.Calls[1].Args[0]);
            // fallback only when the ticket named none
            await bridge.ShowRewardedAsync("bonus", null, "cd", "uid", false);
            await bridge.ShowRewardedAsync("bonus", "", "cd", "uid", false);
            Assert.AreEqual("ca-app-pub-1/rewarded", native.Calls[2].Args[0]);
            Assert.AreEqual("ca-app-pub-1/rewarded", native.Calls[3].Args[0]);
            Assert.AreEqual(AdShowKind.Failed, (await bridge.ShowRewardedAsync("unlisted", null, "cd", "uid", false)).Kind);
            Assert.AreEqual(4, native.Calls.Count);
        }

        [Test]
        public async Task TheServersAdUnitWinsOverTheUnitOfTheSettings_ControlWithoutOneTheSettingsUnitServes()
        {
            var native = new FakeNative().Answer("showInterstitial", "{\"shown\":true}");
            var bridge = new AdMobBridge(native, Units());
            await bridge.ShowInterstitialAsync("level-complete", "ca-app-pub-9/server", false);
            await bridge.ShowInterstitialAsync("level-complete", "", false);
            await bridge.ShowInterstitialAsync("level-complete", null, false);
            Assert.AreEqual("ca-app-pub-9/server", native.Calls[0].Args[0]);
            Assert.AreEqual("ca-app-pub-1/interstitial", native.Calls[1].Args[0]);
            Assert.AreEqual("ca-app-pub-1/interstitial", native.Calls[2].Args[0]);
            // a placement with neither unit asks the network for nothing
            Assert.AreEqual(AdShowKind.Failed, (await bridge.ShowInterstitialAsync("other", null, false)).Kind);
            Assert.AreEqual(3, native.Calls.Count);
            // the server's unit serves a placement the settings do not know
            Assert.AreEqual(AdShowKind.Shown, (await bridge.ShowInterstitialAsync("other", "ca-app-pub-9/server", false)).Kind);
        }

        [Test]
        public async Task ANonPersonalizedAdIsAskedForWithTheLastArgumentSet_ControlStandardIsZero()
        {
            var native = new FakeNative().Answer("showInterstitial", "{\"shown\":true}").Answer("showRewarded", "{\"shown\":true}");
            var bridge = new AdMobBridge(native, Units());
            await bridge.ShowInterstitialAsync("level-complete", null, true);
            await bridge.ShowRewardedAsync("bonus", null, "cd", "uid", true);
            CollectionAssert.AreEqual(new[] { "ca-app-pub-1/interstitial", "1" }, native.Calls[0].Args);
            CollectionAssert.AreEqual(new[] { "ca-app-pub-1/rewarded", "cd", "uid", "1" }, native.Calls[1].Args);
            await bridge.ShowInterstitialAsync("level-complete", null, false);
            Assert.AreEqual("0", native.Calls[2].Args.Last());
        }

        [Test]
        public async Task AnAdTheNetworkCouldNotShowIsFailedWithItsReason()
        {
            var native = new FakeNative().Answer("showInterstitial", "{\"shown\":false,\"reason\":\"load failed: 3 no fill\"}");
            var shown = await new AdMobBridge(native, Units()).ShowInterstitialAsync("level-complete", null, false);
            Assert.AreEqual(AdShowKind.Failed, shown.Kind);
            Assert.AreEqual("load failed: 3 no fill", shown.Reason);
        }

        [Test]
        public async Task AHelperThatBreaksIsAFailedShowNotAnException()
        {
            var shown = await new AdMobBridge(new FakeNative().Answer("showRewarded", "{\"error\":\"bridge_failed\"}"), Units()).ShowRewardedAsync("bonus", null, "c", "u", false);
            Assert.AreEqual(AdShowKind.Failed, shown.Kind);
            var silent = await new AdMobBridge(new FakeNative(), Units()).ShowInterstitialAsync("level-complete", null, false);
            Assert.AreEqual(AdShowKind.Failed, silent.Kind);
        }

        [Test]
        public async Task APlacementWithoutAnAdUnitAsksTheNetworkForNothing()
        {
            var native = new FakeNative().Answer("showInterstitial", "{\"shown\":true}").Answer("showRewarded", "{\"shown\":true}");
            var bridge = new AdMobBridge(native, Units());
            Assert.AreEqual(AdShowKind.Failed, (await bridge.ShowInterstitialAsync("other", null, true)).Kind);
            Assert.AreEqual(AdShowKind.Failed, (await bridge.ShowRewardedAsync("other", null, "c", "u", true)).Kind);
            Assert.AreEqual(0, native.Calls.Count);
            // control: the placement the game configured does go to the network
            Assert.AreEqual(AdShowKind.Shown, (await bridge.ShowInterstitialAsync("level-complete", null, false)).Kind);
            Assert.AreEqual(1, native.Calls.Count);
        }

        [Test]
        public void TheBridgeReportsAdMobWithAllFourFormats()
        {
            var bridge = new AdMobBridge(new FakeNative(), Units());
            Assert.AreEqual("ADMOB", bridge.Network);
            CollectionAssert.AreEquivalent(new[] { "FULLSCREEN", "REWARDED", "APP_OPEN", "BANNER" }, bridge.Formats);
        }

        [Test]
        public async Task AnAppOpenAdGetsTheServersUnit_TheSettingsUnitIsTheFallback_NoUnitAsksNothing()
        {
            var native = new FakeNative().Answer("showAppOpen", "{\"shown\":true}");
            var bridge = new AdMobBridge(native, Units());
            Assert.AreEqual(AdShowKind.Shown, (await bridge.ShowAppOpenAsync("open", "ca-app-pub-1/from-server", false)).Kind);
            CollectionAssert.AreEqual(new[] { "ca-app-pub-1/from-server", "0" }, native.Calls[0].Args);
            await bridge.ShowAppOpenAsync("open", null, true);
            CollectionAssert.AreEqual(new[] { "ca-app-pub-1/appopen", "1" }, native.Calls[1].Args);
            Assert.AreEqual(AdShowKind.Failed, (await bridge.ShowAppOpenAsync("unlisted", null, false)).Kind);
            Assert.AreEqual(2, native.Calls.Count);
        }

        [Test]
        public async Task ABannerIsCreatedWithItsPlacementUnitPositionAndFlag_AFailureIsAResult()
        {
            var native = new FakeNative().Answer("showBanner", "{\"shown\":true}");
            var bridge = new AdMobBridge(native, Units());
            Assert.AreEqual(AdShowKind.Shown, (await bridge.ShowBannerAsync("strip", null, BannerPosition.Top, true)).Kind);
            CollectionAssert.AreEqual(new[] { "strip", "ca-app-pub-1/banner", "top", "1" }, native.Calls[0].Args);
            await bridge.ShowBannerAsync("strip", "ca-app-pub-1/from-server", BannerPosition.Bottom, false);
            CollectionAssert.AreEqual(new[] { "strip", "ca-app-pub-1/from-server", "bottom", "0" }, native.Calls[1].Args);
            Assert.AreEqual(AdShowKind.Failed, (await bridge.ShowBannerAsync("unlisted", null, BannerPosition.Top, false)).Kind);
            var broken = await new AdMobBridge(new FakeNative().Answer("showBanner", "{\"shown\":false,\"reason\":\"load failed: 3 no fill\"}"), Units()).ShowBannerAsync("strip", null, BannerPosition.Top, false);
            Assert.AreEqual("load failed: 3 no fill", broken.Reason);
            Assert.AreEqual(AdShowKind.Failed, (await new AdMobBridge(new FakeNative(), Units()).ShowBannerAsync("strip", null, BannerPosition.Top, false)).Kind);
        }

        [Test]
        public async Task HideDestroyRelayoutAndTheImpressionCountGoThroughTheHelper_AnUnknownOrBrokenAnswerIsFalseOrZero()
        {
            var native = new FakeNative().Answer("hideBanner", "{\"value\":true}").Answer("destroyBanner", "{\"value\":true}").Answer("relayoutBanners", "{\"value\":true}").Answer("takeBannerImpressions", "{\"value\":12}");
            var bridge = new AdMobBridge(native, Units());
            Assert.IsTrue(await bridge.HideBannerAsync("strip"));
            Assert.IsTrue(await bridge.DestroyBannerAsync("strip"));
            await bridge.RelayoutBannersAsync();
            Assert.AreEqual(12, await bridge.TakeBannerImpressionsAsync("strip"));
            CollectionAssert.AreEqual(new[] { "hideBanner", "destroyBanner", "relayoutBanners", "takeBannerImpressions" }, native.Calls.Select(c => c.Method).ToArray());
            var silent = new AdMobBridge(new FakeNative(), Units());
            Assert.IsFalse(await silent.HideBannerAsync("strip"));
            Assert.IsFalse(await silent.DestroyBannerAsync("strip"));
            Assert.AreEqual(0, await silent.TakeBannerImpressionsAsync("strip"));
            await silent.RelayoutBannersAsync();
        }
    }
}
