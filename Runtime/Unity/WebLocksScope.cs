#nullable enable
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace Krtuworks.Unity
{
    /// <summary>
    /// WebGL: the identity lock across the tabs of one page origin through the browser's Web Locks (Plugins/WebGL/KrtuworksWebLocks.jslib), under the same
    /// name the JS package takes, so a Unity build and a JS page of one app also wait for each other. A browser without Web Locks goes on inside this tab,
    /// as the JS package does. A lock not free within <see cref="ProcessScope.DefaultWait"/> is given up (the tab holding it may be stuck), with the error every store gives.
    /// </summary>
    public sealed class WebLocksScope : ProcessScope
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        delegate void Answered(int ticket, int granted);

        /// <summary>Held in a field: the page keeps the function pointer until the lock is answered.</summary>
        static readonly Answered Handler = OnAnswered;
        static readonly Dictionary<int, TaskCompletionSource<bool>> Waiting = new Dictionary<int, TaskCompletionSource<bool>>();
        static int lastTicket;

#if UNITY_WEBGL && !UNITY_EDITOR
        [DllImport("__Internal")] static extern int KrtuWebLocksAvailable();
        [DllImport("__Internal")] static extern void KrtuWebLockRequest(string name, int timeoutMs, int ticket, Answered answered);
        [DllImport("__Internal")] static extern void KrtuWebLockRelease(int ticket);
#else
        static int KrtuWebLocksAvailable() => 0;
        static void KrtuWebLockRequest(string name, int timeoutMs, int ticket, Answered answered) => throw new PlatformNotSupportedException();
        static void KrtuWebLockRelease(int ticket) { }
#endif

        [AOT.MonoPInvokeCallback(typeof(Answered))]
        static void OnAnswered(int ticket, int granted)
        {
            TaskCompletionSource<bool>? answer;
            lock (Waiting)
            {
                if (!Waiting.TryGetValue(ticket, out answer)) return;
                Waiting.Remove(ticket);
            }
            answer.TrySetResult(granted != 0);
        }

        public override async Task<IDisposable> TakeAsync(string name)
        {
            if (KrtuWebLocksAvailable() == 0) return await Single.TakeAsync(name);
            var answer = new TaskCompletionSource<bool>();
            int ticket;
            lock (Waiting)
            {
                ticket = ++lastTicket;
                Waiting[ticket] = answer;
            }
            KrtuWebLockRequest(name, (int)DefaultWait.TotalMilliseconds, ticket, Handler);
            if (!await answer.Task) throw NotTaken(name, DefaultWait);
            return new Held(ticket);
        }

        sealed class Held : IDisposable
        {
            readonly int ticket;
            bool released;

            internal Held(int ticket) => this.ticket = ticket;

            public void Dispose()
            {
                if (released) return;
                released = true;
                KrtuWebLockRelease(ticket);
            }
        }
    }
}
