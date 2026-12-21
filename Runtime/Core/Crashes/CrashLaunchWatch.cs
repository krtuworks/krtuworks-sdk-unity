#nullable enable
using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

namespace Krtuworks.Internal
{
    /// <summary>
    /// This launch's marker in the store (beat every few seconds: where, for whom and how it stands), the main loop's stamp and
    /// the hang watch, whether the app is in front, and the low-memory warning. A clean end removes the marker; a marker that
    /// stops beating is how the next launch learns this one ended without closing.
    /// </summary>
    internal sealed class CrashLaunchWatch
    {
        const long BeatMs = 5_000;
        const long LowMemoryMs = 60_000;
        const long SameHangMs = 60_000;

        readonly IKrtuStore store;
        readonly string markerPrefix;
        readonly string loopKey;
        readonly Func<string> owner;
        readonly Func<string?> sessionId;
        readonly Func<long> now;
        readonly Launch launch;
        readonly SemaphoreSlim beatGate = new SemaphoreSlim(1, 1);
        readonly object gate = new object();
        Timer? watch;
        volatile bool foreground = true;
        volatile bool ended;
        bool loopCleared;
        long stamp;
        long hungUntil;
        long lowMemoryAt;

        /// <summary>False while an earlier launch seen alive at the start is yet to be judged: the loop memory it needs stays.</summary>
        internal Func<bool> LoopMayClear { get; set; } = () => true;

        internal CrashLaunchWatch(Resolved opts, IKrtuStore store, Func<string> owner, Func<string?> sessionId, Func<long>? now = null)
        {
            this.store = store;
            this.owner = owner;
            this.sessionId = sessionId;
            this.now = now ?? (() => CrashTime.NowMs);
            markerPrefix = LaunchPrefix(opts);
            loopKey = LoopKey(opts);
            var at = this.now();
            launch = new Launch { Id = Ids.UuidV4(), Owner = owner(), Build = opts.Build, StartedAt = at, BeatAt = at, Foreground = true };
        }

        internal static string LaunchPrefix(Resolved opts) => $"krtu:{opts.ClientId}:launch:";

        internal static string LoopKey(Resolved opts) => $"krtu:{opts.ClientId}:crashLoop";

        internal string Id => launch.Id;

        internal bool Ended => ended;

        internal bool Foreground => foreground;

        /// <summary>Writes the first beat, then (with <paramref name="hangCheck"/>) starts the hang watch on its own thread: a main loop that stopped cannot report itself.</summary>
        internal async Task StartAsync(Func<long, Task>? hangCheck)
        {
            await CrashTime.Quietly(BeatAsync());
            if (hangCheck != null) watch = new Timer(state => { _ = CrashTime.Quietly(hangCheck(CrashTime.NowMs)); }, null, 1000, 1000);
        }

        /// <summary>The launch closed cleanly: its marker and the loop record go.</summary>
        internal async Task EndAsync(Action stopped)
        {
            await beatGate.WaitAsync();
            try
            {
                ended = true;
                watch?.Dispose();
                watch = null;
                stopped();
                await store.DeleteAsync(markerPrefix + launch.Id);
                await store.DeleteAsync(loopKey);
            }
            finally
            {
                beatGate.Release();
            }
        }

        /// <summary>The app is in front of the player or not; one in the background is neither watched for hangs nor counted as crashed when it is closed.</summary>
        internal void SetForeground(bool inFront)
        {
            foreground = inFront;
            Stamp();
            _ = CrashTime.Quietly(BeatAsync());
        }

        /// <summary>The system warned that memory is low: a launch that ends just after is out of memory.</summary>
        internal void NoteLowMemory() => Interlocked.Exchange(ref lowMemoryAt, now());

        internal bool LowMemoryRecent()
        {
            var at = Interlocked.Read(ref lowMemoryAt);
            return at != 0 && now() - at < LowMemoryMs;
        }

        /// <summary>The main loop is alive (called every frame).</summary>
        internal void Stamp() => Interlocked.Exchange(ref stamp, now());

        /// <summary>Called every second by the client's loop: the beat when it is due, and the end of the launch's early seconds.</summary>
        internal async Task TickAsync()
        {
            if (ended) return;
            var at = now();
            if (at - Interlocked.Read(ref launch.BeatAt) >= BeatMs) await BeatAsync();
            // Past its first seconds this launch is no early end: earlier early ends no longer make a loop.
            if (!loopCleared && at - launch.StartedAt > CrashLaunches.EarlyMs && LoopMayClear())
            {
                loopCleared = true;
                await store.DeleteAsync(loopKey);
            }
        }

        async Task BeatAsync()
        {
            await beatGate.WaitAsync();
            try
            {
                if (ended) return;
                var used = (int)Math.Min(int.MaxValue, GC.GetTotalMemory(false) / 1048576);
                string text;
                lock (gate)
                {
                    launch.Owner = owner();
                    launch.SessionId = sessionId();
                    launch.BeatAt = now();
                    launch.Foreground = foreground;
                    launch.LowMemory = LowMemoryRecent();
                    launch.UsedMb = used;
                    text = Json.Write(launch);
                }
                await store.SetAsync(markerPrefix + launch.Id, text);
            }
            finally
            {
                beatGate.Release();
            }
        }

        /// <summary>
        /// The text of a hang report when the main loop has not been stamped for <paramref name="hangMs"/> while the app is in front
        /// and no hang was reported in the last minute (the hang is then marked reported); null otherwise.
        /// </summary>
        internal string? HangNow(long at, long hangMs, Func<bool> allowed)
        {
            var last = Interlocked.Read(ref stamp);
            if (last == 0 || ended || !foreground) return null;
            var gap = at - last;
            if (gap < hangMs || at <= hungUntil || !allowed()) return null;
            hungUntil = at + SameHangMs;
            return $"The main loop stopped for {Math.Round(gap / 1000.0, 1).ToString(CultureInfo.InvariantCulture)} s";
        }
    }
}
