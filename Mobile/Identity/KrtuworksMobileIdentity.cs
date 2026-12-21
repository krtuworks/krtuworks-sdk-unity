#nullable enable
using System.Runtime.InteropServices;

namespace Krtuworks.Mobile
{
    /// <summary>
    /// The platform's game identity for <see cref="KrtuworksOptions.IdentityBridge"/>: Game Center on iOS, Play Games on Android. A new identity is one bridge class and one line here.
    /// Compiled only when the game defines KRTU_MOBILE_IDENTITY; call it under that define too.
    /// </summary>
    public static class KrtuworksMobileIdentity
    {
#if UNITY_IOS && !UNITY_EDITOR
        [DllImport("__Internal")]
        static extern void KrtuGameCenterCall(string method, string argsJson, int request, IosNative.Reply reply);
#endif

        /// <summary>The identity bridge of this phone (Play Games takes its server client id from <paramref name="settings"/>, by default the game's krtuworks-mobile.json), or null where there is none (the Editor, other platforms). Call once, at launch: the game service signs the player in at start.</summary>
        public static IPlatformIdentityBridge? Create(MobileSettings? settings = null)
        {
#if UNITY_IOS && !UNITY_EDITOR
            var native = new IosNative(KrtuGameCenterCall);
            _ = native.InvokeAsync("start");
            return new GameCenterBridge(native);
#elif UNITY_ANDROID && !UNITY_EDITOR
            var native = new AndroidNative("KrtuworksPlayGames");
            _ = native.InvokeAsync("start");
            return new PlayGamesBridge(native, (settings ?? MobileSettingsFile.Load()).PlayGamesServerClientId);
#else
            return null;
#endif
        }
    }
}
