#nullable enable
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace Krtuworks.Mobile
{
    /// <summary>
    /// The platform's ad networks for <see cref="KrtuworksOptions.AdsBridges"/>: AdMob (Google Mobile Ads with the user messaging platform's consent). A new network is one bridge class and one line here.
    /// Compiled only when the game defines KRTU_MOBILE_ADS; call it under that define too.
    /// </summary>
    public static class KrtuworksMobileAds
    {
#if UNITY_IOS && !UNITY_EDITOR
        [DllImport("__Internal")]
        static extern void KrtuAdsCall(string method, string argsJson, int request, IosNative.Reply reply);
#endif

        /// <summary>The ad bridges of this platform with the ad units of <paramref name="settings"/> (by default the game's krtuworks-mobile.json); none where there is none (the Editor, other platforms).</summary>
        public static IReadOnlyList<IAdsBridge> Create(MobileSettings? settings = null)
        {
#if UNITY_IOS && !UNITY_EDITOR
            return new IAdsBridge[] { new AdMobBridge(new IosNative(KrtuAdsCall), (settings ?? MobileSettingsFile.Load()).IosAds) };
#elif UNITY_ANDROID && !UNITY_EDITOR
            return new IAdsBridge[] { new AdMobBridge(new AndroidNative("KrtuworksAds"), (settings ?? MobileSettingsFile.Load()).AndroidAds) };
#else
            return System.Array.Empty<IAdsBridge>();
#endif
        }
    }
}
