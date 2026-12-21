#nullable enable
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Krtuworks.Internal
{
    /// <summary>
    /// Crash reports, the rules of krtuworks-sdk-js/src/crashes.ts: errors the game did not catch (and the
    /// ones it reports), hangs of the main loop, native crashes with a dump, and launches that ended in front of
    /// the player without closing (out of memory only with a low-memory warning just before). A report is kept on
    /// the device first and sent when it can be, its picture, frame sequence and dump right after it when the server
    /// asks for them. The server always takes the crash itself; what the player did and where, the picture and the
    /// frames only while their statistics are on.
    /// The parts in <c>Crashes/</c> each own their state; this class wires them and is the module's one face.
    /// </summary>
    internal sealed class CrashReports : PlayerQueue, IBackoffQueue
    {
        readonly Func<string> owner;
        readonly Func<string?> subject;
        readonly Func<bool> allowed;
        readonly Func<bool> statsOn;
        readonly Func<CrashSettings> settings;
        readonly Resolved opts;
        readonly CrashHistory history = new CrashHistory();
        readonly CrashPictures pictures;
        readonly CrashQueue queue;
        readonly CrashFixedNotes fixedNotes;
        readonly CrashLaunchWatch watch;
        readonly CrashMaker maker;
        readonly CrashSender sender;
        readonly CrashEarlierLaunches earlier;
        readonly CrashDumpFolders dumps;
        CrashedLastTime? lastTime;

        internal CrashReports(Resolved opts, IKrtuStore store, Api api, Func<string> owner, Func<int> turn, Func<string?> subject, Func<string?> sessionId, Func<bool> allowed, Func<bool> statsOn,
            Func<CrashSettings> settings, Func<string?> level, Func<CrashIssueView, bool> fixedTold)
        {
            this.opts = opts;
            this.owner = owner;
            this.subject = subject;
            this.allowed = allowed;
            this.statsOn = statsOn;
            this.settings = settings;
            watch = new CrashLaunchWatch(opts, store, owner, sessionId);
            pictures = new CrashPictures(opts, opts.CrashCapture, () => watch.Foreground, owner, turn);
            queue = new CrashQueue(opts, store);
            fixedNotes = new CrashFixedNotes(opts, store, api, subject, fixedTold);
            var dumps = new CrashDumpFolders(opts, store, opts.CrashDumps, queue, fixedNotes, owner);
            var moment = new CrashMoment { Owner = owner, Turn = turn, SessionId = sessionId, StatsOn = statsOn, Settings = settings, Level = level, LowMemory = watch.LowMemoryRecent };
            maker = new CrashMaker(opts, moment, history, pictures, queue, fixedNotes);
            sender = new CrashSender(api, queue, dumps, subject);
            earlier = new CrashEarlierLaunches(opts, store, queue, fixedNotes, dumps, allowed, owner, watch.Id);
            watch.LoopMayClear = () => !earlier.RecheckPending;
            this.dumps = dumps;
        }

        // ── Starting and stopping ────────────────────────────────────────────

        /// <summary>Reads how earlier launches ended, then starts this launch's beat and the hang watch.</summary>
        internal async Task StartAsync()
        {
            try { lastTime = await earlier.JudgeAsync(); }
            catch (Exception) { /* background work: the next launch judges again */ }
            ApplySettings();
            await watch.StartAsync(opts.HangWatch ? (Func<long, Task>)CheckHangAsync : null);
        }

        /// <summary>The launch closed cleanly (the game shut the SDK down): no crash to tell next time.</summary>
        internal Task EndAsync() => watch.EndAsync(pictures.Stop);

        internal bool Ended => watch.Ended;

        internal void SetForeground(bool inFront) => watch.SetForeground(inFront);

        internal void NoteLowMemory() => watch.NoteLowMemory();

        internal void Stamp() => watch.Stamp();

        /// <summary>
        /// A crash found some seconds into the run, once the launch that was still seen alive at the start was over: the report and the
        /// count are made then, and this tells the game (`Late` is true). A crash the start already knew stays what <see cref="CrashedLastTime"/> says.
        /// </summary>
        internal event Action<CrashedLastTime>? Late;

        /// <summary>Called every second by the client's loop.</summary>
        internal async Task TickAsync()
        {
            try
            {
                var late = await earlier.RecheckAsync(CrashTime.NowMs);
                if (late != null)
                {
                    lastTime ??= late;
                    try { Late?.Invoke(late); }
                    catch (Exception) { /* the game's handler */ }
                }
            }
            catch (Exception) { /* background work: the next launch judges again */ }
            await watch.TickAsync();
        }

        /// <summary>
        /// The main loop has not been stamped for the studio's hang seconds while the app is in front: one HANG
        /// report, at most one a minute. No picture is taken: the loop that would take it is the one that stopped.
        /// </summary>
        internal async Task CheckHangAsync(long now)
        {
            var text = watch.HangNow(now, settings().HangSeconds * 1000L, allowed);
            if (text == null) return;
            await maker.MakeAsync(new CrashEvent { Kind = "HANG", Handled = true, ExceptionType = "Hang", Message = text }, false);
        }

        // ── What the next report carries ─────────────────────────────────────

        /// <summary>An event the SDK kept: the next report's breadcrumbs.</summary>
        internal void NoteEvent(WireEvent e) => history.NoteEvent(owner(), e);

        internal void Log(string message) => history.Log(owner(), message);

        /// <summary>The studio's settings changed (or the player's statistics): the frame sequence follows them.</summary>
        internal void ApplySettings()
        {
            var s = settings();
            var want = pictures.Available && !watch.Ended && allowed() && statsOn() && s.Media ? (int)Math.Round(1000.0 / s.FramesPerSecond) : 0;
            pictures.Follow(want);
        }

        internal Task TakeFrameAsync(int every, CancellationToken stop) => pictures.TakeFrameAsync(every, stop);

        // ── Making a report ──────────────────────────────────────────────────

        /// <summary>An error the game did not catch, or one it reports: one report, at most once a minute for the same crash. Null when none is made.</summary>
        internal async Task<string?> CaptureAsync(CrashThrown thrown, CrashReportInput input, bool fatal = false, string kind = "EXCEPTION", bool pictures = true)
        {
            if (watch.Ended || !allowed()) return null;
            return await maker.MakeAsync(new CrashEvent
            {
                Kind = kind,
                Handled = input.Handled,
                Fatal = fatal,
                ExceptionType = thrown.ExceptionType,
                Message = thrown.Message,
                Frames = thrown.Frames,
                Level = input.Level,
                Position = input.Position,
            }, pictures);
        }

        /// <summary>How the last launch ended, when it ended without closing in front of the player (or left a native dump); null after a clean end.</summary>
        internal CrashedLastTime? CrashedLastTime => lastTime;

        // ── The queue and the send ───────────────────────────────────────────

        internal Task<int> WaitingAsync() => queue.CountAsync(owner());

        /// <summary>Hands one owner's waiting reports and history to another (the anonymous queue to the first player, a confirmed merge).</summary>
        public override async Task MoveAsync(string from, string to)
        {
            if (from == to) return;
            history.Move(from, to);
            await queue.MoveAsync(from, to);
        }

        /// <summary>The player's account is gone: their waiting reports (and the dump folders those wait for), history and fixed-record are dropped.</summary>
        public override async Task DropAsync(string who)
        {
            history.Drop(who);
            await Erasing.AllAsync(() => queue.DropAsync(who, dumps.FinishAsync), () => fixedNotes.ForgetAsync(who));
        }

        public void ResetBackoff() => sender.ResetBackoff();

        internal Task<CrashFlushResult> FlushAsync() => sender.FlushAsync();

        // ── Fixed ────────────────────────────────────────────────────────────

        internal Task<List<CrashIssueView>> MineAsync() => fixedNotes.MineAsync();

        internal Task CheckFixedAsync() => fixedNotes.CheckAsync();
    }
}
