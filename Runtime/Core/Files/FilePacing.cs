#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Krtuworks
{
    /// <summary>
    /// The pace of the saves that are not important enough to go at once: SETTINGS and DEVICE_SETTINGS are written at most once per
    /// lane in <see cref="SettingsGapMs"/> (the newest content is the one written), and a save the server rate-limited is sent again once
    /// per lane. Owns its own state; the saves themselves stay with <see cref="Files"/>.
    /// </summary>
    internal sealed class FilePacing
    {
        const long SettingsGapMs = 30_000;

        readonly Func<TimeSpan, CancellationToken, Task> delay;
        readonly object gate = new object();
        readonly Stopwatch monotonic = Stopwatch.StartNew();
        /// <summary>Per lane: when its next settings write may go.</summary>
        readonly Dictionary<string, long> nextAt = new Dictionary<string, long>();
        readonly List<Task> writes = new List<Task>();
        CancellationTokenSource released = new CancellationTokenSource();
        /// <summary>Lanes with a retry already waiting for a rate limit to pass.</summary>
        readonly HashSet<string> retrying = new HashSet<string>();

        internal FilePacing(Func<TimeSpan, CancellationToken, Task> delay) => this.delay = delay;

        /// <summary>Waits for the lane's turn (30 s after its last write, or until <see cref="ReleaseAsync"/>), then sends.</summary>
        internal async Task<T> WhenDueAsync<T>(string lane, Func<Task<T>> send)
        {
            long wait;
            CancellationToken flush;
            lock (gate)
            {
                wait = (nextAt.TryGetValue(lane, out var next) ? next : 0) - monotonic.ElapsedMilliseconds;
                flush = released.Token;
            }
            if (wait > 0)
            {
                try { await delay(TimeSpan.FromMilliseconds(wait), flush); }
                catch (OperationCanceledException) { /* flushed: the app is pausing or ending, so it goes now */ }
            }
            lock (gate) nextAt[lane] = monotonic.ElapsedMilliseconds + SettingsGapMs;
            return await send();
        }

        /// <summary>A settings write that waits for its turn, so a release can wait for it.</summary>
        internal void Add(Task write)
        {
            lock (gate) writes.Add(write);
        }

        internal void Remove(Task write)
        {
            lock (gate) writes.Remove(write);
        }

        /// <summary>The app pauses or ends: the writes that wait for their turn go now, and are waited for.</summary>
        internal async Task ReleaseAsync()
        {
            Task[] running;
            CancellationTokenSource old;
            lock (gate)
            {
                old = released;
                released = new CancellationTokenSource();
                running = writes.ToArray();
            }
            old.Cancel();
            foreach (var write in running)
            {
                try { await write; }
                catch (Exception) { /* the caller of that save heard of it */ }
            }
        }

        /// <summary>One retry per lane at a time: false when the lane already has one waiting.</summary>
        internal bool BeginRetry(string lane)
        {
            lock (gate) return retrying.Add(lane);
        }

        internal void EndRetry(string lane)
        {
            lock (gate) retrying.Remove(lane);
        }
    }
}
