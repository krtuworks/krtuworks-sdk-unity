#nullable enable
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace Krtuworks.Mobile
{
    /// <summary>
    /// AdMob over its native helper (Google Mobile Ads with the user messaging platform): all four formats. An ad that cannot be
    /// shown, for whatever reason, is a Failed result, never an exception. The ad unit the server named wins; the game's settings
    /// unit of the placement is the fallback for a server that named none.
    /// </summary>
    public sealed class AdMobBridge : IAdsFormatsBridge
    {
        public const string NetworkName = "ADMOB";

        readonly INativeCall native;
        readonly AdUnits units;

        public AdMobBridge(INativeCall native, AdUnits units)
        {
            this.native = native;
            this.units = units;
        }

        public string Network => NetworkName;

        public IReadOnlyList<string> Formats { get; } = new[] { "FULLSCREEN", "REWARDED", "APP_OPEN", "BANNER" };

        static AdConsent ConsentOf(string? state)
        {
            switch (state)
            {
                case "required": return AdConsent.Required;
                case "obtained": return AdConsent.Obtained;
                case "not_required": return AdConsent.NotRequired;
                default: return AdConsent.Unknown;
            }
        }

        async Task<AdConsent> ConsentCall(string method)
        {
            try
            {
                return ConsentOf(NativeReply.Text(NativeReply.Parse(await native.InvokeAsync(method)), "state"));
            }
            catch (Exception)
            {
                return AdConsent.Unknown;
            }
        }

        public Task<AdConsent> ConsentAsync() => ConsentCall("consent");

        public Task<AdConsent> RequestConsentAsync() => ConsentCall("requestConsent");

        async Task<bool> BoolCall(string method, params string[] args)
        {
            try
            {
                var answer = NativeReply.Parse(await native.InvokeAsync(method, args));
                return answer["value"]?.Type == JTokenType.Boolean && (bool)answer["value"]!;
            }
            catch (Exception)
            {
                return false;
            }
        }

        public Task<bool> PrivacyOptionsRequiredAsync() => BoolCall("privacyOptionsRequired");

        public Task<bool> ShowPrivacyOptionsAsync() => BoolCall("showPrivacyOptions");

        static AdShow Failed(string reason) => new AdShow { Kind = AdShowKind.Failed, Reason = reason };

        async Task<AdShow> Show(string method, params string[] args)
        {
            try
            {
                var answer = NativeReply.Parse(await native.InvokeAsync(method, args));
                var shown = answer["shown"]?.Type == JTokenType.Boolean && (bool)answer["shown"]!;
                return new AdShow { Kind = shown ? AdShowKind.Shown : AdShowKind.Failed, Reason = NativeReply.Text(answer, "reason") ?? "" };
            }
            catch (Exception failure)
            {
                return Failed(failure.Message);
            }
        }

        /// <summary>The helper gets the flag as its last argument: `1` asks the network for ads that are not personalized, `0` for any ad.</summary>
        static string Flag(bool nonPersonalized) => nonPersonalized ? "1" : "0";

        public Task<AdShow> ShowInterstitialAsync(string placement, string? adUnit, bool nonPersonalized)
        {
            var unit = units.For(placement, adUnit);
            return unit != null ? Show("showInterstitial", unit, Flag(nonPersonalized)) : Task.FromResult(Failed("no ad unit for the placement"));
        }

        /// <summary>The ticket's ad unit is the one the server's verified callback is matched with: it wins over the unit of the settings, which is only the fallback for a ticket that named none.</summary>
        public Task<AdShow> ShowRewardedAsync(string placement, string? adUnit, string customData, string userId, bool nonPersonalized)
        {
            var unit = units.For(placement, adUnit);
            return unit != null ? Show("showRewarded", unit, customData, userId, Flag(nonPersonalized)) : Task.FromResult(Failed("no ad unit for the placement"));
        }

        public Task<AdShow> ShowAppOpenAsync(string placement, string? adUnit, bool nonPersonalized)
        {
            var unit = units.For(placement, adUnit);
            return unit != null ? Show("showAppOpen", unit, Flag(nonPersonalized)) : Task.FromResult(Failed("no ad unit for the placement"));
        }

        /// <summary>The helper creates the banner view at the top or bottom edge, as wide as the screen, and keeps it by the placement's name.</summary>
        public Task<AdShow> ShowBannerAsync(string placement, string? adUnit, BannerPosition position, bool nonPersonalized)
        {
            var unit = units.For(placement, adUnit);
            return unit != null ? Show("showBanner", placement, unit, position == BannerPosition.Top ? "top" : "bottom", Flag(nonPersonalized)) : Task.FromResult(Failed("no ad unit for the placement"));
        }

        public Task<bool> HideBannerAsync(string placement) => BoolCall("hideBanner", placement);

        public Task<bool> DestroyBannerAsync(string placement) => BoolCall("destroyBanner", placement);

        public async Task RelayoutBannersAsync()
        {
            try { await native.InvokeAsync("relayoutBanners"); }
            catch (Exception) { /* a banner that cannot be laid out again stays as it is */ }
        }

        public async Task<int> TakeBannerImpressionsAsync(string placement)
        {
            try
            {
                var answer = NativeReply.Parse(await native.InvokeAsync("takeBannerImpressions", placement));
                return answer["value"]?.Type == JTokenType.Integer ? (int)(long)answer["value"]! : 0;
            }
            catch (Exception)
            {
                return 0;
            }
        }
    }
}
