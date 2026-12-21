#nullable enable
using System;
using System.Threading;
using System.Threading.Tasks;

namespace Krtuworks.Internal
{
    /// <summary>
    /// Full-screen, app-open and rewarded ads never show at the same time: one holds the screen, and the time the last one closed
    /// and the last app-open request are kept for the app-open rules.
    /// </summary>
    internal sealed class AdsScreen
    {
        int busy;
        long lastEndTicks;
        long lastAppOpenAskTicks;

        bool Enter() => Interlocked.CompareExchange(ref busy, 1, 0) == 0;

        void Leave()
        {
            Interlocked.Exchange(ref lastEndTicks, DateTime.UtcNow.Ticks);
            Volatile.Write(ref busy, 0);
        }

        /// <summary>Runs an ad flow while it holds the screen; another one asking meanwhile is told so.</summary>
        internal async Task<AdResult> HoldAsync(Func<Task<AdResult>> flow)
        {
            if (!Enter()) return AdsWire.Unavailable("another_ad_showing");
            try { return await flow(); }
            finally { Leave(); }
        }

        /// <summary>Whether an app-open request may be made: not this soon after another ad closed, nor after the last app-open request.</summary>
        internal bool AppOpenDue(TimeSpan quiet, TimeSpan cooldown)
        {
            var now = DateTime.UtcNow.Ticks;
            return now - Interlocked.Read(ref lastEndTicks) >= quiet.Ticks && now - Interlocked.Read(ref lastAppOpenAskTicks) >= cooldown.Ticks;
        }

        internal void NoteAppOpenAsk() => Interlocked.Exchange(ref lastAppOpenAskTicks, DateTime.UtcNow.Ticks);
    }
}
