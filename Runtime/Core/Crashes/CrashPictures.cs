#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Krtuworks.Internal
{
    /// <summary>
    /// The pictures a report may carry: a ring of small frames of the last seconds (taken for the player who plays, one at a
    /// time, only while the app is in front), and the picture of the screen as it is when a report is made.
    /// </summary>
    internal sealed class CrashPictures
    {
        internal const int ReplaySeconds = 15;
        const int MaxReplayFrame = 512 * 1024;
        const long CaptureWaitMs = 3_000;

        readonly Resolved opts;
        readonly ICrashCapture? capture;
        readonly Func<bool> foreground;
        readonly Func<string> owner;
        /// <summary>Counts every change of player: equal before and after a wait, no one else played meanwhile (A to B and back to A included).</summary>
        readonly Func<int> turn;
        readonly object gate = new object();
        readonly List<RingFrame> ring = new List<RingFrame>();
        CancellationTokenSource? loopStop;
        int every;
        bool capturing;

        internal CrashPictures(Resolved opts, ICrashCapture? capture, Func<bool> foreground, Func<string> owner, Func<int> turn)
        {
            this.opts = opts;
            this.capture = capture;
            this.foreground = foreground;
            this.owner = owner;
            this.turn = turn;
        }

        /// <summary>Whether the engine can take pictures at all.</summary>
        internal bool Available => capture != null;

        /// <summary>The frame sequence runs every <paramref name="everyMs"/> ms; 0 stops it and empties the ring. The same interval changes nothing.</summary>
        internal void Follow(int everyMs)
        {
            lock (gate)
            {
                if (everyMs == every) return;
                StopLocked();
                every = everyMs;
                if (everyMs == 0) return;
                loopStop = new CancellationTokenSource();
                _ = FrameLoop(everyMs, loopStop.Token);
            }
        }

        internal void Stop()
        {
            lock (gate) StopLocked();
        }

        void StopLocked()
        {
            loopStop?.Cancel();
            loopStop = null;
            every = 0;
            ring.Clear();
        }

        async Task FrameLoop(int everyMs, CancellationToken stop)
        {
            while (!stop.IsCancellationRequested)
            {
                try { await opts.Delay(TimeSpan.FromMilliseconds(everyMs), stop); }
                catch (OperationCanceledException) { return; }
                await CrashTime.Quietly(TakeFrameAsync(everyMs, stop));
            }
        }

        /// <summary>One small frame of the game, into the ring of the last 15 seconds.</summary>
        internal async Task TakeFrameAsync(int everyMs, CancellationToken stop)
        {
            lock (gate)
            {
                if (capturing || !foreground() || capture == null) return;
                capturing = true;
            }
            try
            {
                // The frame is for the player who plays as it is asked for. The engine draws it at the end of a
                // later frame: when anyone else played in between, the picture may show them and it is dropped.
                var who = owner();
                var asked = turn();
                var picture = await capture!.FrameAsync();
                if (picture == null || picture.Length == 0 || picture.Length > MaxReplayFrame || stop.IsCancellationRequested || turn() != asked) return;
                var now = CrashTime.NowMs;
                lock (gate)
                {
                    if (every == 0) return;
                    // Another player's frames and frames older than the ring's seconds never stay.
                    ring.RemoveAll(f => f.Owner != who || !Fresh(f, now));
                    ring.Add(new RingFrame { Owner = who, TakenMs = now, Frame = new ReplayFrame { At = Clock.IsoNow(), Image = Convert.ToBase64String(picture) } });
                    var keep = (int)Math.Round(ReplaySeconds * 1000.0 / everyMs);
                    if (ring.Count > keep) ring.RemoveRange(0, ring.Count - keep);
                }
            }
            finally
            {
                lock (gate) capturing = false;
            }
        }

        /// <summary>A frame of the last <see cref="ReplaySeconds"/> before <paramref name="now"/>: after minutes in the background the ring holds no frames of the crash.</summary>
        internal static bool Fresh(RingFrame f, long now) => f.TakenMs > now - ReplaySeconds * 1000L && f.TakenMs <= now;

        /// <summary>The frames of <paramref name="who"/> before <paramref name="now"/>; null when there are none.</summary>
        internal List<ReplayFrame>? FramesOf(string who, long now)
        {
            lock (gate)
            {
                if (ring.Count == 0) return null;
                var frames = ring.Where(f => f.Owner == who && Fresh(f, now)).Select(f => f.Frame).ToList();
                return frames.Count == 0 ? null : frames;
            }
        }

        /// <summary>The picture of the screen as it is now; waits for it at most <see cref="CaptureWaitMs"/>: an engine that cannot answer must not hold the report back.</summary>
        internal async Task<byte[]?> TakeShotAsync()
        {
            try
            {
                using var cancel = new CancellationTokenSource();
                var shot = capture!.ScreenshotAsync();
                // A picture that fails after the wait is over is nobody's to hear about.
                _ = shot.ContinueWith(t => { _ = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
                var done = await Task.WhenAny(shot, opts.Delay(TimeSpan.FromMilliseconds(CaptureWaitMs), cancel.Token));
                cancel.Cancel();
                return done == shot ? await shot : null;
            }
            catch (Exception)
            {
                return null;
            }
        }
    }
}
