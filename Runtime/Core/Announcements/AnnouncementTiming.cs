#nullable enable
using Krtuworks.Internal;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Krtuworks
{
    /// <summary>The time of the announcements: server and device clocks, bounded waits, the order stamps of queued events, and when the queue next has something to send.</summary>
    internal sealed class AnnouncementTiming
    {
        readonly Clock clock;
        readonly Func<long> wallClockMs;
        readonly Func<TimeSpan, CancellationToken, Task> delay;
        readonly Stopwatch since = Stopwatch.StartNew();
        readonly object gate = new object();
        long backoffUntil;
        long lastMade;
        long? wakeAt;

        internal AnnouncementTiming(Clock clock, Func<long> wallClockMs, Func<TimeSpan, CancellationToken, Task> delay)
        {
            this.clock = clock;
            this.wallClockMs = wallClockMs;
            this.delay = delay;
        }

        internal long NowSeconds => clock.ServerNowMs / 1000;
        internal long ServerNowMs => clock.ServerNowMs;
        /// <summary>The device's wall clock (unix ms).</summary>
        internal long Wall => wallClockMs();
        /// <summary>Milliseconds since the SDK started; for waits, never for stamps.</summary>
        internal long ElapsedMs => since.ElapsedMilliseconds;

        /// <summary>Whether the task ends within <paramref name="ms"/> (it runs on either way); waits through the SDK's own delay.</summary>
        internal async Task<bool> EndsWithin(Task task, long ms)
        {
            if (task.IsCompleted) return true;
            if (ms <= 0) return false;
            using var cancel = new CancellationTokenSource();
            var wait = delay(TimeSpan.FromMilliseconds(ms), cancel.Token);
            var first = await Task.WhenAny(task, wait);
            cancel.Cancel();
            _ = Background.Quietly(wait);
            return first == task;
        }

        /// <summary>Strictly growing on this device: two events of one millisecond keep the order they were made in.</summary>
        internal long NextStamp()
        {
            lock (gate)
            {
                lastMade = Math.Max(Wall, lastMade + 1);
                return lastMade;
            }
        }

        internal bool BackedOffAt(long now)
        {
            lock (gate) return now < backoffUntil;
        }

        internal void BackOff(long untilMs)
        {
            lock (gate) backoffUntil = untilMs;
        }

        internal void SetWake(long? at)
        {
            lock (gate) wakeAt = at;
        }

        /// <summary>A deferred event or the rate limit's wait is over: the client's tick sends now (one timer for them all).</summary>
        internal bool Due
        {
            get { lock (gate) return wakeAt.HasValue && Wall >= wakeAt.Value; }
        }

        /// <summary>The earliest moment a deferred event (the given times) or the rate limit's wait ends (device wall clock); null when nothing waits for one.</summary>
        internal long? NextWake(List<long> deferredTimes)
        {
            var times = deferredTimes.ToList();
            lock (gate)
            {
                if (backoffUntil > Wall) times.Add(backoffUntil);
            }
            return times.Count == 0 ? (long?)null : times.Min();
        }
    }
}
