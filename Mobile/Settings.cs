#nullable enable
using System.Collections.Generic;
using Newtonsoft.Json.Linq;

namespace Krtuworks.Mobile
{
    /// <summary>The ad network's side of one platform: the app id and the optional fallback ad unit of each placement (the server names the unit on the placement; the build requires only the app id).</summary>
    public sealed class AdUnits
    {
        public string AppId = "";
        /// <summary>Placement name to ad unit id, for every format: the unit a placement is shown with when the server named none.</summary>
        public Dictionary<string, string> Units = new Dictionary<string, string>();
        /// <summary>iOS: the text of the system's tracking permission prompt.</summary>
        public string TrackingUsage = "";

        /// <summary>The unit a placement is shown with: the server's, else the settings' one; null when there is none.</summary>
        public string? For(string placement, string? serverUnit) =>
            !string.IsNullOrEmpty(serverUnit) ? serverUnit : Units.TryGetValue(placement, out var unit) && unit.Length > 0 ? unit : null;
    }

    /// <summary>
    /// What the phone helpers and the build need from the game: the Mobile Ads ids and ad units, the Play Games ids, Google's
    /// SKAdNetwork identifiers and the device proof's settings. The game keeps it in `Assets/Resources/krtuworks-mobile.json`:
    /// <code>
    /// { "ads": { "android": { "appId": "ca-app-pub-…~…", "interstitial": { "level-complete": "ca-app-pub-…/…" }, "rewarded": { … } },
    ///            "ios": { "appId": "…", "interstitial": { … }, "rewarded": { … }, "trackingUsage": "…" }, "skAdNetworkIds": [ "…" ] },
    ///   "playGames": { "applicationId": "…", "serverClientId": "…" },
    ///   "deviceProof": { "android": { "cloudProjectNumber": "…" }, "ios": { "environment": "production" } } }
    /// </code>
    /// </summary>
    public sealed class MobileSettings
    {
        public AdUnits AndroidAds = new AdUnits();
        public AdUnits IosAds = new AdUnits();
        public List<string> SkAdNetworkIds = new List<string>();
        public string PlayGamesApplicationId = "";
        public string PlayGamesServerClientId = "";
        /// <summary>The number of the Google Cloud project linked to the app in the Play Console, for Play Integrity.</summary>
        public string PlayIntegrityCloudProjectNumber = "";
        /// <summary>The App Attest environment the app's entitlement names: `production` (the default) or `development`.</summary>
        public string AppAttestEnvironment = "production";

        public static MobileSettings FromJson(string json)
        {
            var root = JObject.Parse(json);
            var ads = root["ads"] as JObject;
            return new MobileSettings
            {
                AndroidAds = UnitsOf(ads?["android"] as JObject),
                IosAds = UnitsOf(ads?["ios"] as JObject),
                SkAdNetworkIds = Strings(ads?["skAdNetworkIds"]),
                PlayGamesApplicationId = NativeReply.Text(root["playGames"], "applicationId") ?? "",
                PlayGamesServerClientId = NativeReply.Text(root["playGames"], "serverClientId") ?? "",
                PlayIntegrityCloudProjectNumber = NativeReply.Text(root["deviceProof"]?["android"], "cloudProjectNumber") ?? "",
                AppAttestEnvironment = NativeReply.Text(root["deviceProof"]?["ios"], "environment") ?? "production",
            };
        }

        static AdUnits UnitsOf(JObject? json) => new AdUnits
        {
            AppId = NativeReply.Text(json, "appId") ?? "",
            Units = Map(json?["interstitial"], Map(json?["rewarded"], Map(json?["appOpen"], Map(json?["banner"], new Dictionary<string, string>())))),
            TrackingUsage = NativeReply.Text(json, "trackingUsage") ?? "",
        };

        /// <summary>Adds the format's placements to <paramref name="map"/> (a placement has one format, so its name is in one list).</summary>
        static Dictionary<string, string> Map(JToken? json, Dictionary<string, string> map)
        {
            if (json is JObject entries)
                foreach (var entry in entries)
                    if (entry.Value?.Type == JTokenType.String) map[entry.Key] = (string)entry.Value!;
            return map;
        }

        static List<string> Strings(JToken? json)
        {
            var list = new List<string>();
            if (json is JArray items)
                foreach (var item in items)
                    if (item.Type == JTokenType.String) list.Add((string)item!);
            return list;
        }
    }
}
