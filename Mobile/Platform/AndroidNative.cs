#nullable enable
using System;
using System.Threading.Tasks;
using UnityEngine;

namespace Krtuworks.Mobile
{
    /// <summary>
    /// A native helper on Android: a Java class of this package (`com.krtuworks.sdk.mobile.*`) whose static methods take text and
    /// answer JSON text. They block until the store, ad network or game service has answered, so each call runs on its own thread,
    /// attached to the Java VM for the call.
    /// </summary>
    public sealed class AndroidNative : INativeCall
    {
        const string Package = "com.krtuworks.sdk.mobile.";

        readonly string className;

        public AndroidNative(string className) => this.className = Package + className;

        public Task<string> InvokeAsync(string method, params string[] args)
        {
#if UNITY_ANDROID && !UNITY_EDITOR
            return Task.Run(() => Call(method, args));
#else
            return Task.FromException<string>(new PlatformNotSupportedException("The Android helpers exist only in an Android player."));
#endif
        }

#if UNITY_ANDROID && !UNITY_EDITOR
        string Call(string method, string[] args)
        {
            AndroidJNI.AttachCurrentThread();
            try
            {
                using (var helper = new AndroidJavaClass(className))
                    return helper.CallStatic<string>(method, (object[])args) ?? "{}";
            }
            catch (AndroidJavaException failure)
            {
                throw new KrtuworksException("bridge_failed", $"The Android helper {className}.{method} failed: {failure.Message}", inner: failure);
            }
            finally
            {
                AndroidJNI.DetachCurrentThread();
            }
        }
#endif
    }
}
