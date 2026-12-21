#nullable enable
using System.Runtime.InteropServices;

namespace Krtuworks.Mobile
{
    /// <summary>
    /// The platform's device proof for <see cref="KrtuworksOptions.DeviceProofBridge"/>: App Attest on iOS, Play Integrity on Android. A new
    /// platform's proof is one bridge class and one line here. Compiled only when the game defines KRTU_MOBILE_DEVICE_PROOF; call it under that define too.
    /// </summary>
    public static class KrtuworksMobileDeviceProof
    {
#if UNITY_IOS && !UNITY_EDITOR
        [DllImport("__Internal")]
        static extern void KrtuAppAttestCall(string method, string argsJson, int request, IosNative.Reply reply);
#endif

        /// <summary>The device proof bridge of this phone (Play Integrity takes the Cloud project number from <paramref name="settings"/>, by default the game's krtuworks-mobile.json), or null where there is none (the Editor, other platforms).</summary>
        public static IDeviceProofBridge? Create(MobileSettings? settings = null)
        {
#if UNITY_IOS && !UNITY_EDITOR
            return new AppAttestBridge(new IosNative(KrtuAppAttestCall));
#elif UNITY_ANDROID && !UNITY_EDITOR
            return new PlayIntegrityBridge(new AndroidNative("KrtuworksIntegrity"), (settings ?? MobileSettingsFile.Load()).PlayIntegrityCloudProjectNumber);
#else
            return null;
#endif
        }
    }
}
