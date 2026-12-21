#nullable enable
using System.Runtime.InteropServices;

namespace Krtuworks.Mobile
{
    /// <summary>
    /// The platform's store for <see cref="KrtuworksOptions.StoreBridge"/>: the App Store (StoreKit 2) on iOS, Google Play (Play Billing) on Android. A new store is one bridge class and one line here. Compiled only
    /// when the game defines KRTU_MOBILE_STORE; call it under that define too.
    /// </summary>
    public static class KrtuworksMobileStore
    {
#if UNITY_IOS && !UNITY_EDITOR
        [DllImport("__Internal")]
        static extern void KrtuStoreKitCall(string method, string argsJson, int request, IosNative.Reply reply);
#endif

        /// <summary>The store bridge of this phone, or null where there is none (the Editor, other platforms). Call once, at launch: it also starts listening for transactions the store delivers later.</summary>
        public static IMobileStoreBridge? Create()
        {
#if UNITY_IOS && !UNITY_EDITOR
            var native = new IosNative(KrtuStoreKitCall);
            _ = native.InvokeAsync("start");
            return new AppStoreBridge(native);
#elif UNITY_ANDROID && !UNITY_EDITOR
            return new GooglePlayBridge(new AndroidNative("KrtuworksBilling"));
#else
            return null;
#endif
        }
    }
}
