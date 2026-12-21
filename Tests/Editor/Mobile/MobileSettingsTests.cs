#nullable enable
using System.Linq;
using Krtuworks.Mobile;
using NUnit.Framework;

namespace Krtuworks.Tests
{
    public class MobileSettingsTests
    {
        const string Full = @"{
  ""ads"": {
    ""android"": { ""appId"": ""ca-app-pub-1~2"", ""interstitial"": { ""level-complete"": ""ca-app-pub-1/3"" }, ""rewarded"": { ""bonus"": ""ca-app-pub-1/4"" } },
    ""ios"": { ""appId"": ""ca-app-pub-1~5"", ""interstitial"": { ""level-complete"": ""ca-app-pub-1/6"" }, ""trackingUsage"": ""Ads that fit you."" },
    ""skAdNetworkIds"": [ ""4fzdc2evr5.skadnetwork"", ""4fzdc2evr5.skadnetwork"" ]
  },
  ""playGames"": { ""applicationId"": ""123456789"", ""serverClientId"": ""987.apps.googleusercontent.com"" },
  ""deviceProof"": { ""android"": { ""cloudProjectNumber"": ""4815162342"" }, ""ios"": { ""environment"": ""development"" } }
}";

        [Test]
        public void TheGamesFileGivesEachPlatformItsOwnAdsAndTheGameIdentityIds()
        {
            var settings = MobileSettings.FromJson(Full);
            Assert.AreEqual("ca-app-pub-1~2", settings.AndroidAds.AppId);
            Assert.AreEqual("ca-app-pub-1/3", settings.AndroidAds.Units["level-complete"]);
            Assert.AreEqual("ca-app-pub-1/4", settings.AndroidAds.Units["bonus"]);
            Assert.AreEqual("ca-app-pub-1~5", settings.IosAds.AppId);
            Assert.AreEqual("ca-app-pub-1/6", settings.IosAds.Units["level-complete"]);
            Assert.AreEqual(1, settings.IosAds.Units.Count);
            Assert.AreEqual("Ads that fit you.", settings.IosAds.TrackingUsage);
            Assert.AreEqual("123456789", settings.PlayGamesApplicationId);
            Assert.AreEqual("987.apps.googleusercontent.com", settings.PlayGamesServerClientId);
            Assert.AreEqual("4815162342", settings.PlayIntegrityCloudProjectNumber);
            Assert.AreEqual("development", settings.AppAttestEnvironment);
        }

        [Test]
        public void AnEmptyFileIsEmptySettingsAndNotAnError()
        {
            var settings = MobileSettings.FromJson("{}");
            Assert.AreEqual("", settings.AndroidAds.AppId);
            Assert.AreEqual(0, settings.IosAds.Units.Count);
            Assert.AreEqual("", settings.PlayGamesServerClientId);
            Assert.AreEqual("", settings.PlayIntegrityCloudProjectNumber);
            Assert.AreEqual("production", settings.AppAttestEnvironment);
            Assert.AreEqual(0, settings.SkAdNetworkIds.Count);
        }

        [Test]
        public void AdUnitsThatAreNotTextAreLeftOut()
        {
            var settings = MobileSettings.FromJson("{\"ads\":{\"android\":{\"interstitial\":{\"a\":\"u1\",\"b\":7,\"c\":null}}}}");
            CollectionAssert.AreEqual(new[] { "a" }, settings.AndroidAds.Units.Keys.ToList());
        }
    }
}
