#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Krtuworks.Internal
{
    internal sealed class ReplayFrame
    {
        [JsonProperty("at")] public string At = "";
        [JsonProperty("image")] public string Image = "";
    }

    /// <summary>What the server's answer to a report asks the game to send after it.</summary>
    internal sealed class CrashWants
    {
        [JsonProperty("screenshot")] public bool Screenshot;
        [JsonProperty("replay")] public bool Replay;
        [JsonProperty("dump")] public bool Dump;
    }

    internal sealed class WaitingCrash
    {
        [JsonProperty("reportId")] public string ReportId = "";
        [JsonProperty("madeAt")] public long MadeAt;
        /// <summary>Frozen when made: the same reportId always carries the same body.</summary>
        [JsonProperty("body")] public JObject Body = new JObject();
        [JsonProperty("screenshot")] public WaitingShot? Screenshot;
        [JsonProperty("replay")] public List<ReplayFrame>? Replay;
        /// <summary>The server's id once the report is in (the files follow it), and what it asked for.</summary>
        [JsonProperty("crashId")] public string? CrashId;
        [JsonProperty("wants")] public CrashWants? Wants;
        /// <summary>The crash folder whose dump follows a native report; it is removed when the dump is taken or refused for good.</summary>
        [JsonProperty("dumpId")] public string? DumpId;
    }

    internal sealed class DumpsDone
    {
        /// <summary>Folders whose dump was taken by the server or refused for good (or that never held one): only these are deleted.</summary>
        [JsonProperty("done")] public List<string> Done = new List<string>();
        /// <summary>Folders whose report is in the durable queue and still waits: left alone until its dump is taken or refused.</summary>
        [JsonProperty("queued")] public List<string> Queued = new List<string>();
    }

    /// <summary>A frame of the ring with the player it was taken for.</summary>
    internal sealed class RingFrame
    {
        internal string Owner = "";
        /// <summary>When it was taken (device clock, ms): the ring keeps the last seconds, not the last frames.</summary>
        internal long TakenMs;
        internal ReplayFrame Frame = new ReplayFrame();
    }

    /// <summary>
    /// Crash reports, the rules of krtuworks-sdk-js/src/crashes.ts: errors the game did not catch (and the
    /// ones it reports), hangs of the main loop, native crashes with a dump, and launches that ended in front of
    /// the player without closing (out of memory only with a low-memory warning just before). A report is kept on
    /// the device first and sent when it can be, its picture, frame sequence and dump right after it when the server
    /// asks for them. The server always takes the crash itself; what the player did and where, the picture and the
    /// frames only while their statistics are on.
    /// </summary>
    internal sealed class CrashReports
    {
        const int MaxWaiting = 50;
        const int MaxPerLaunch = 50;
        const long SameCrashMs = 60_000;
        const long RetryMs = 60_000;
        const long BeatMs = 5_000;
        const long LowMemoryMs = 60_000;
        const long CaptureWaitMs = 3_000;
        const int ReplaySeconds = 15;
        const int MaxReplayFrame = 512 * 1024;
        const int MaxScreenshot = 5 * 1024 * 1024;
        const int ToldKept = 200;
        const int DumpsKept = 200;
        const long OldestDumpMs = 29L * 86_400_000;
        static readonly HashSet<int> ReportRefused = new HashSet<int> { 400, 413 };
        static readonly HashSet<string> ReportRefusedCodes = new HashSet<string> { "report_id_reused" };
        /// <summary>A file the server can never take (too late, too big, not wanted, the report gone); `<part>_exists` is done.</summary>
        static readonly HashSet<int> FileRefused = new HashSet<int> { 400, 404, 409, 411, 413, 415 };
        static readonly HashSet<string> FileLater = new HashSet<string> { "app_transferring", "account_merging" };

        sealed class Noted<T>
        {
            internal string Owner = "";
            internal T Item = default!;
        }

        sealed class Made
        {
            internal string Kind = "EXCEPTION";
            internal bool Handled;
            internal bool Fatal;
            internal string? ExceptionType;
            internal string? Message;
            internal IReadOnlyList<CrashFrame> Frames = new List<CrashFrame>();
            internal string? Level;
            internal EventPosition? Position;
        }

        readonly Resolved opts;
        readonly IKrtuStore store;
        readonly Api api;
        readonly Func<string> owner;
        /// <summary>Counts every change of player: equal before and after a wait, no one else played meanwhile (A to B and back to A included).</summary>
        readonly Func<int> turn;
        readonly Func<string?> subject;
        readonly Func<string?> sessionId;
        /// <summary>The crash module is on and the build is not switched off.</summary>
        readonly Func<bool> allowed;
        /// <summary>The player's statistics are on and the build's telemetry is not switched off.</summary>
        readonly Func<bool> statsOn;
        readonly Func<CrashSettings> settings;
        readonly Func<string?> level;
        /// <summary>Tells the game a fix; false when no one listens (the fix then waits for the next look).</summary>
        readonly Func<CrashIssueView, bool> fixedTold;
        readonly ICrashCapture? capture;
        readonly ICrashDumpSource? dumps;

        readonly object gate = new object();
        readonly List<Noted<JObject>> breadcrumbs = new List<Noted<JObject>>();
        readonly List<Noted<string>> logLines = new List<Noted<string>>();
        int logChars;
        readonly List<RingFrame> replay = new List<RingFrame>();
        readonly SemaphoreSlim dumpsGate = new SemaphoreSlim(1, 1);
        CancellationTokenSource? replayStop;
        int replayEvery;
        bool capturing;
        readonly Dictionary<string, long> seen = new Dictionary<string, long>();
        int madeThisLaunch;
        readonly Dictionary<string, long> waitUntil = new Dictionary<string, long>();
        CrashedLastTime? lastTime;
        readonly Launch launch;
        readonly SemaphoreSlim beatGate = new SemaphoreSlim(1, 1);
        readonly SemaphoreSlim telling = new SemaphoreSlim(1, 1);
        Timer? watch;
        volatile bool foreground = true;
        volatile bool ended;
        bool loopCleared;
        long stamp;
        long hungUntil;
        long lowMemoryAt;

        internal CrashReports(Resolved opts, IKrtuStore store, Api api, Func<string> owner, Func<int> turn, Func<string?> subject, Func<string?> sessionId, Func<bool> allowed, Func<bool> statsOn,
            Func<CrashSettings> settings, Func<string?> level, Func<CrashIssueView, bool> fixedTold)
        {
            this.opts = opts;
            this.store = store;
            this.api = api;
            this.owner = owner;
            this.turn = turn;
            this.subject = subject;
            this.sessionId = sessionId;
            this.allowed = allowed;
            this.statsOn = statsOn;
            this.settings = settings;
            this.level = level;
            this.fixedTold = fixedTold;
            capture = opts.CrashCapture;
            dumps = opts.CrashDumps;
            var now = NowMs;
            launch = new Launch { Id = Ids.UuidV4(), Owner = owner(), Build = opts.Build, StartedAt = now, BeatAt = now, Foreground = true };
        }

        static long NowMs => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        static string Iso(long ms) => DateTimeOffset.FromUnixTimeMilliseconds(ms).ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

        string Prefix(string who) => $"krtu:{opts.ClientId}:crashes:{who}:";
        string LaunchPrefix => $"krtu:{opts.ClientId}:launch:";
        string LoopKey => $"krtu:{opts.ClientId}:crashLoop";
        string DumpsKey => $"krtu:{opts.ClientId}:crashDumps";
        string FixedKey(string who) => $"krtu:{opts.ClientId}:crashesFixed:{who}";

        static async Task Quietly(Task work)
        {
            try { await work; }
            catch (Exception) { /* background work: the next tick tries again */ }
        }

        static string ShortType(string? type)
        {
            if (type == null) return "";
            var dot = type.LastIndexOf('.');
            return dot < 0 ? type : type.Substring(dot + 1);
        }

        // ── Starting and stopping ────────────────────────────────────────────

        /// <summary>Reads how earlier launches ended, then starts this launch's beat and the hang watch.</summary>
        internal async Task StartAsync()
        {
            await Quietly(JudgeEarlierLaunchesAsync());
            await Quietly(BeatAsync());
            ApplySettings();
            // The watch runs on its own thread: a main loop that stopped cannot report itself.
            if (opts.HangWatch) watch = new Timer(state => { _ = Quietly(CheckHangAsync(NowMs)); }, null, 1000, 1000);
        }

        /// <summary>The launch closed cleanly (the game shut the SDK down): no crash to tell next time.</summary>
        internal async Task EndAsync()
        {
            await beatGate.WaitAsync();
            try
            {
                ended = true;
                watch?.Dispose();
                watch = null;
                StopReplay();
                await store.DeleteAsync(LaunchPrefix + launch.Id);
                await store.DeleteAsync(LoopKey);
            }
            finally
            {
                beatGate.Release();
            }
        }

        internal bool Ended => ended;

        /// <summary>The app is in front of the player or not; one in the background is neither watched for hangs nor counted as crashed when it is closed.</summary>
        internal void SetForeground(bool inFront)
        {
            foreground = inFront;
            Stamp();
            _ = Quietly(BeatAsync());
        }

        /// <summary>The system warned that memory is low: a launch that ends just after is out of memory.</summary>
        internal void NoteLowMemory() => Interlocked.Exchange(ref lowMemoryAt, NowMs);

        bool LowMemoryRecent()
        {
            var at = Interlocked.Read(ref lowMemoryAt);
            return at != 0 && NowMs - at < LowMemoryMs;
        }

        /// <summary>The main loop is alive (called every frame).</summary>
        internal void Stamp() => Interlocked.Exchange(ref stamp, NowMs);

        /// <summary>Called every second by the client's loop.</summary>
        internal async Task TickAsync()
        {
            if (ended) return;
            var now = NowMs;
            if (now - Interlocked.Read(ref launch.BeatAt) >= BeatMs) await BeatAsync();
            // Past its first seconds this launch is no early end: earlier early ends no longer make a loop.
            if (!loopCleared && now - launch.StartedAt > CrashLaunches.EarlyMs)
            {
                loopCleared = true;
                await store.DeleteAsync(LoopKey);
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
                    launch.BeatAt = NowMs;
                    launch.Foreground = foreground;
                    launch.LowMemory = LowMemoryRecent();
                    launch.UsedMb = used;
                    text = Json.Write(launch);
                }
                await store.SetAsync(LaunchPrefix + launch.Id, text);
            }
            finally
            {
                beatGate.Release();
            }
        }

        /// <summary>
        /// The main loop has not been stamped for the studio's hang seconds while the app is in front: one HANG
        /// report, at most one a minute. No picture is taken: the loop that would take it is the one that stopped.
        /// </summary>
        internal Task CheckHangAsync(long now)
        {
            var last = Interlocked.Read(ref stamp);
            if (last == 0 || ended || !foreground) return Task.CompletedTask;
            var gap = now - last;
            if (gap < settings().HangSeconds * 1000L || now <= hungUntil || !allowed()) return Task.CompletedTask;
            hungUntil = now + SameCrashMs;
            var seconds = Math.Round(gap / 1000.0, 1);
            return MakeAsync(new Made { Kind = "HANG", Handled = true, ExceptionType = "Hang", Message = $"The main loop stopped for {seconds.ToString(CultureInfo.InvariantCulture)} s" }, false);
        }

        // ── What the next report carries ─────────────────────────────────────

        /// <summary>An event the SDK kept: the next report's breadcrumbs.</summary>
        internal void NoteEvent(WireEvent e)
        {
            var entry = new JObject { ["at"] = e.CreatedAt, ["type"] = e.Type };
            if (e.Data != null && e.Data.ToString(Formatting.None).Length <= CrashBody.BreadcrumbDataChars) entry["data"] = e.Data.DeepClone();
            var who = owner();
            lock (breadcrumbs)
            {
                breadcrumbs.Add(new Noted<JObject> { Owner = who, Item = entry });
                if (breadcrumbs.Count > CrashBody.Breadcrumbs) breadcrumbs.RemoveAt(0);
            }
        }

        internal void Log(string message)
        {
            var text = message ?? "";
            var line = $"{Clock.IsoNow()} {(text.Length > 1000 ? text.Substring(0, 1000) : text)}";
            var who = owner();
            lock (logLines)
            {
                logLines.Add(new Noted<string> { Owner = who, Item = line });
                logChars += line.Length + 1;
                while (logChars > CrashBody.LogChars && logLines.Count > 0)
                {
                    logChars -= logLines[0].Item.Length + 1;
                    logLines.RemoveAt(0);
                }
            }
        }

        /// <summary>The studio's settings changed (or the player's statistics): the frame sequence follows them.</summary>
        internal void ApplySettings()
        {
            var s = settings();
            var want = capture != null && !ended && allowed() && statsOn() && s.Media ? (int)Math.Round(1000.0 / s.FramesPerSecond) : 0;
            lock (gate)
            {
                if (want == replayEvery) return;
                StopReplayLocked();
                replayEvery = want;
                if (want == 0) return;
                replayStop = new CancellationTokenSource();
                _ = FrameLoop(want, replayStop.Token);
            }
        }

        void StopReplay()
        {
            lock (gate) StopReplayLocked();
        }

        void StopReplayLocked()
        {
            replayStop?.Cancel();
            replayStop = null;
            replayEvery = 0;
            replay.Clear();
        }

        async Task FrameLoop(int every, CancellationToken stop)
        {
            while (!stop.IsCancellationRequested)
            {
                try { await opts.Delay(TimeSpan.FromMilliseconds(every), stop); }
                catch (OperationCanceledException) { return; }
                await Quietly(TakeFrameAsync(every, stop));
            }
        }

        /// <summary>One small frame of the game, into the ring of the last 15 seconds.</summary>
        internal async Task TakeFrameAsync(int every, CancellationToken stop)
        {
            lock (gate)
            {
                if (capturing || !foreground || capture == null) return;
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
                var now = NowMs;
                lock (gate)
                {
                    if (replayEvery == 0) return;
                    // Another player's frames and frames older than the ring's seconds never stay.
                    replay.RemoveAll(f => f.Owner != who || !Fresh(f, now));
                    replay.Add(new RingFrame { Owner = who, TakenMs = now, Frame = new ReplayFrame { At = Clock.IsoNow(), Image = Convert.ToBase64String(picture) } });
                    var keep = (int)Math.Round(ReplaySeconds * 1000.0 / every);
                    if (replay.Count > keep) replay.RemoveRange(0, replay.Count - keep);
                }
            }
            finally
            {
                lock (gate) capturing = false;
            }
        }

        /// <summary>A frame of the last <see cref="ReplaySeconds"/> before <paramref name="now"/>: after minutes in the background the ring holds no frames of the crash.</summary>
        internal static bool Fresh(RingFrame f, long now) => f.TakenMs > now - ReplaySeconds * 1000L && f.TakenMs <= now;

        /// <summary>Waits for a picture at most <see cref="CaptureWaitMs"/>: an engine that cannot answer must not hold the report back.</summary>
        async Task<byte[]?> TakeShotAsync()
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

        // ── Making a report ──────────────────────────────────────────────────

        /// <summary>An error the game did not catch, or one it reports: one report, at most once a minute for the same crash. Null when none is made.</summary>
        internal async Task<string?> CaptureAsync(CrashThrown thrown, CrashReportInput input, bool fatal = false, string kind = "EXCEPTION", bool pictures = true)
        {
            if (ended || !allowed()) return null;
            return await MakeAsync(new Made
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

        async Task<string?> MakeAsync(Made r, bool pictures)
        {
            var now = NowMs;
            var top = r.Frames.FirstOrDefault(f => f.InApp == true) ?? r.Frames.FirstOrDefault();
            var same = $"{r.Kind}|{ShortType(r.ExceptionType)}|{r.Message}|{top?.Function}:{top?.Line}";
            lock (gate)
            {
                if ((seen.TryGetValue(same, out var until) && until > now) || madeThisLaunch >= MaxPerLaunch) return null;
                if (seen.Count > 200)
                    foreach (var key in seen.Where(s => s.Value <= now).Select(s => s.Key).ToList()) seen.Remove(key);
                seen[same] = now + SameCrashMs;
            }
            // Everything the report says of the moment is read now, before any wait: a player who signs in
            // meanwhile lends it nothing (their session, level, choice or frames).
            var who = owner();
            var asked = turn();
            var stats = statsOn();
            var media = stats && settings().Media && capture != null;
            var session = sessionId();
            var levelNow = r.Level ?? level();
            var used = (int)Math.Min(int.MaxValue, GC.GetTotalMemory(false) / 1048576);
            var lowMemory = LowMemoryRecent();
            List<JObject> crumbs;
            string log;
            List<ReplayFrame>? frames = null;
            lock (breadcrumbs) crumbs = breadcrumbs.Where(b => b.Owner == who).Select(b => b.Item).ToList();
            lock (logLines) log = string.Join("\n", logLines.Where(l => l.Owner == who).Select(l => l.Item));
            lock (gate)
            {
                if (media && replay.Count > 0) frames = replay.Where(f => f.Owner == who && Fresh(f, now)).Select(f => f.Frame).ToList();
            }
            if (frames != null && frames.Count == 0) frames = null;
            // The picture of the screen as it is now: the capture starts before the first wait.
            var shotTask = pictures && media && r.Kind != "OOM" && r.Kind != "NATIVE" && r.Kind != "HANG" ? TakeShotAsync() : null;
            if ((await store.KeysAsync(Prefix(who))).Count >= MaxWaiting) return null;
            lock (gate) madeThisLaunch += 1;
            var reportId = Ids.UuidV4();
            var body = CrashBody.Make(new CrashBodyInput
            {
                ReportId = reportId,
                Kind = r.Kind,
                Handled = r.Handled,
                Fatal = r.Fatal,
                ExceptionType = r.ExceptionType,
                Message = r.Message,
                Frames = r.Frames,
                Opts = opts,
                SessionId = session,
                OccurredAt = Iso(now),
                UsedMb = used,
                LowMemory = lowMemory,
                StatsOn = stats,
                Level = levelNow,
                Position = r.Position,
                Breadcrumbs = crumbs,
                Log = log,
            });
            // The frames before the crash are in the ring; the picture of the screen as it is, where the engine can take it.
            WaitingShot? shot = null;
            if (shotTask != null)
            {
                var bytes = await shotTask;
                // The engine draws the picture at the end of a later frame: when anyone else played in between, it may show them.
                if (turn() != asked) bytes = null;
                var type = bytes == null ? null : BugReports.ScreenshotType(bytes);
                if (bytes != null && type != null && bytes.Length <= MaxScreenshot) shot = new WaitingShot { Bytes = Convert.ToBase64String(bytes), Type = type };
            }
            await Json.Put(store, Prefix(who) + reportId, new WaitingCrash { ReportId = reportId, MadeAt = now, Body = body, Screenshot = shot, Replay = frames });
            await KeepFixedRecordAsync(who);
            return reportId;
        }

        /// <summary>This device keeps a record of the player's fixes once a crash of theirs is known here (a report made, a launch that ended in front of them): its fixes are then told.</summary>
        async Task KeepFixedRecordAsync(string who)
        {
            if (who != EventQueue.Anon && await store.GetAsync(FixedKey(who)) == null) await Json.Put(store, FixedKey(who), new FixedState());
        }

        // ── Launches and dumps ───────────────────────────────────────────────

        /// <summary>Earlier launches that are over: a crash told, an out-of-memory end reported, a native crash's dump picked up, a crash loop noticed.</summary>
        async Task JudgeEarlierLaunchesAsync()
        {
            using (await Locks.Take(LaunchPrefix + "lock"))
            {
                var launches = new List<Launch>();
                foreach (var key in await store.KeysAsync(LaunchPrefix))
                {
                    var l = await Json.Get<Launch>(store, key);
                    if (l != null && l.Id != launch.Id) launches.Add(l);
                }
                var earlier = (await Json.Get<CrashLoopState>(store, LoopKey))?.Ends ?? new List<long>();
                var judged = CrashLaunches.Judge(launches, NowMs, earlier);
                var reportOf = new Dictionary<string, string>();
                string? unmatched = null;
                string? unmatchedAt = null;
                if (dumps != null && allowed()) await PickUpDumpsAsync(judged.Dead, reportOf, (id, at) => { unmatched = id; unmatchedAt = at; });
                foreach (var l in judged.Oom)
                {
                    // A native crash with a dump is the better evidence: it is reported, not a guess.
                    if (reportOf.ContainsKey(l.Id)) continue;
                    if (!allowed()) break;
                    var id = Ids.UuidV4();
                    var body = CrashBody.Make(new CrashBodyInput
                    {
                        ReportId = id,
                        Kind = "OOM",
                        Handled = false,
                        Fatal = true,
                        ExceptionType = "OutOfMemory",
                        Message = "The app ended after a low-memory warning",
                        Opts = opts,
                        Build = l.Build,
                        SessionId = l.SessionId,
                        OccurredAt = Iso(l.BeatAt),
                        UsedMb = l.UsedMb,
                        AvailableMb = l.AvailableMb,
                        LowMemory = true,
                    });
                    await Json.Put(store, Prefix(l.Owner) + id, new WaitingCrash { ReportId = id, MadeAt = NowMs, Body = body });
                    reportOf[l.Id] = id;
                }
                // A player whose launch ended in front of them hears of its fix too (an out-of-memory report, a dump, or none).
                foreach (var l in judged.Crashed) await KeepFixedRecordAsync(l.Owner);
                foreach (var l in judged.Dead) await store.DeleteAsync(LaunchPrefix + l.Id);
                if (judged.Ends.Count > 0) await Json.Put(store, LoopKey, new CrashLoopState { Ends = judged.Ends });
                else await store.DeleteAsync(LoopKey);
                var last = judged.Crashed.LastOrDefault();
                if (last != null)
                    lastTime = new CrashedLastTime { At = Iso(last.BeatAt), Build = last.Build, ReportId = reportOf.TryGetValue(last.Id, out var rid) ? rid : null, CrashLoop = judged.CrashLoop, Subject = last.Owner == EventQueue.Anon ? null : last.Owner, SessionId = last.SessionId };
                else if (unmatched != null)
                    lastTime = new CrashedLastTime { At = unmatchedAt!, Build = opts.Build, ReportId = unmatched, CrashLoop = false };
            }
        }

        static bool IsDump(byte[] head) => head.Length >= 4 && head[0] == (byte)'M' && head[1] == (byte)'D' && head[2] == (byte)'M' && head[3] == (byte)'P';

        /// <summary>Changes the dump folders' state under one hold: the launch and the sender both write it.</summary>
        async Task ChangeDumpsAsync(Action<DumpsDone> change)
        {
            await dumpsGate.WaitAsync();
            try
            {
                var state = await Json.Get<DumpsDone>(store, DumpsKey) ?? new DumpsDone();
                change(state);
                if (state.Done.Count > DumpsKept) state.Done.RemoveRange(0, state.Done.Count - DumpsKept);
                await Json.Put(store, DumpsKey, state);
            }
            finally
            {
                dumpsGate.Release();
            }
        }

        /// <summary>The folder's dump was taken by the server or refused for good (or there was none to send): the folder goes and is marked done, so a folder the system would not release is removed again, never reported.</summary>
        async Task FinishDumpAsync(string id)
        {
            await DiscardDumpAsync(id);
            await ChangeDumpsAsync(d =>
            {
                d.Queued.Remove(id);
                if (!d.Done.Contains(id)) d.Done.Add(id);
            });
        }

        /// <summary>The crash folders the waiting reports of every player still need.</summary>
        async Task<HashSet<string>> WaitingDumpIdsAsync()
        {
            var ids = new HashSet<string>();
            foreach (var key in await store.KeysAsync($"krtu:{opts.ClientId}:crashes:"))
            {
                var w = await Json.Get<WaitingCrash>(store, key);
                if (w?.DumpId != null) ids.Add(w.DumpId);
            }
            return ids;
        }

        /// <summary>
        /// The engine's crash folders not handled before: each with a real dump becomes a NATIVE report (no frames: the
        /// server groups it once it has read the dump) for the launch that died just before it, else for this player and
        /// build; the dump follows the report. The report is in the durable queue first, then the folder is recorded as
        /// queued; a queued folder is left alone (not reported twice, not deleted) until its dump is taken or refused for
        /// good, and only then is it deleted and marked done. A kill before the report was kept reports the folder at the next launch.
        /// </summary>
        async Task PickUpDumpsAsync(List<Launch> dead, Dictionary<string, string> reportOf, Action<string, string> unmatched)
        {
            IReadOnlyList<CrashDump> found;
            try { found = await dumps!.FindAsync(); }
            catch (Exception) { return; }
            if (found.Count == 0) return;
            var waiting = await WaitingDumpIdsAsync();
            foreach (var d in found)
            {
                var state = await Json.Get<DumpsDone>(store, DumpsKey) ?? new DumpsDone();
                if (state.Done.Contains(d.Id))
                {
                    await Quietly(dumps!.DiscardAsync(d.Id));
                    continue;
                }
                if (waiting.Contains(d.Id))
                {
                    // Its report waits (offline, or a kill came between keeping it and recording the folder): the folder stays for its dump.
                    if (!state.Queued.Contains(d.Id)) await ChangeDumpsAsync(x => x.Queued.Add(d.Id));
                    continue;
                }
                var at = d.At.ToUnixTimeMilliseconds();
                if (d.Bytes > CrashFolderSource.MaxDumpBytes || !IsDump(d.Head) || NowMs - at > OldestDumpMs)
                {
                    await FinishDumpAsync(d.Id);
                    continue;
                }
                var match = dead.Where(l => l.BeatAt <= at).OrderBy(l => l.BeatAt).LastOrDefault();
                var who = match?.Owner ?? owner();
                var id = Ids.UuidV4();
                var body = CrashBody.Make(new CrashBodyInput
                {
                    ReportId = id,
                    Kind = "NATIVE",
                    Handled = false,
                    Fatal = true,
                    Opts = opts,
                    Build = match?.Build,
                    SessionId = match?.SessionId,
                    OccurredAt = Iso(at),
                    UsedMb = match?.UsedMb,
                    AvailableMb = match?.AvailableMb,
                    LowMemory = match?.LowMemory,
                });
                await Json.Put(store, Prefix(who) + id, new WaitingCrash { ReportId = id, MadeAt = NowMs, Body = body, DumpId = d.Id });
                await ChangeDumpsAsync(x => { if (!x.Queued.Contains(d.Id)) x.Queued.Add(d.Id); });
                await KeepFixedRecordAsync(who);
                if (match != null) reportOf[match.Id] = id;
                else unmatched(id, Iso(at));
            }
        }

        /// <summary>How the last launch ended, when it ended without closing in front of the player (or left a native dump); null after a clean end.</summary>
        internal CrashedLastTime? CrashedLastTime => lastTime;

        // ── Sending ──────────────────────────────────────────────────────────

        internal async Task<int> WaitingAsync() => (await store.KeysAsync(Prefix(owner()))).Count;

        /// <summary>Hands one owner's waiting reports and history to another (the anonymous queue to the first player, a confirmed merge).</summary>
        internal async Task MoveAsync(string from, string to)
        {
            if (from == to) return;
            lock (breadcrumbs)
                foreach (var b in breadcrumbs.Where(b => b.Owner == from)) b.Owner = to;
            lock (logLines)
                foreach (var l in logLines.Where(l => l.Owner == from)) l.Owner = to;
            foreach (var key in await store.KeysAsync(Prefix(from)))
            {
                var w = await Json.Get<WaitingCrash>(store, key);
                if (w != null) await Json.Put(store, Prefix(to) + w.ReportId, w);
                await store.DeleteAsync(key);
            }
        }

        /// <summary>The player's account is gone: their waiting reports (and the dump folders those wait for), history and fixed-record are dropped.</summary>
        internal async Task DropAsync(string who)
        {
            lock (breadcrumbs) breadcrumbs.RemoveAll(b => b.Owner == who);
            lock (logLines)
            {
                logLines.RemoveAll(l => l.Owner == who);
                logChars = logLines.Sum(l => l.Item.Length + 1);
            }
            foreach (var key in await store.KeysAsync(Prefix(who)))
            {
                var w = await Json.Get<WaitingCrash>(store, key);
                if (w?.DumpId != null) await FinishDumpAsync(w.DumpId);
                await store.DeleteAsync(key);
            }
            await store.DeleteAsync(FixedKey(who));
        }

        async Task DiscardDumpAsync(string id)
        {
            if (dumps != null) await Quietly(dumps.DiscardAsync(id));
        }

        internal void ResetBackoff()
        {
            lock (waitUntil) waitUntil.Clear();
        }

        static bool Flag(JToken? from, string name) => from?[name]?.Type == JTokenType.Boolean && (bool)from[name]!;

        internal async Task<CrashFlushResult> FlushAsync()
        {
            var result = new CrashFlushResult();
            var player = subject();
            if (player == null) return result;
            var now = NowMs;
            var queue = new List<(string Key, WaitingCrash W)>();
            foreach (var key in await store.KeysAsync(Prefix(player)))
            {
                var w = await Json.Get<WaitingCrash>(store, key);
                if (w != null) queue.Add((key, w));
            }
            lock (waitUntil)
                foreach (var id in waitUntil.Keys.Where(id => queue.All(q => q.W.ReportId != id)).ToList()) waitUntil.Remove(id);
            foreach (var (key, w) in queue.OrderBy(q => q.W.MadeAt))
            {
                lock (waitUntil)
                {
                    if (waitUntil.TryGetValue(w.ReportId, out var until) && until > now) continue;
                }
                try
                {
                    if (w.CrashId == null)
                    {
                        var answer = await api.PlayerAsync("/v1/me/crashes", new PlayerCall { Method = "POST", Json = w.Body, Owner = player });
                        var report = answer.Json?["report"];
                        w.CrashId = (string?)report?["id"] ?? throw new KrtuworksException("invalid_answer", "The server answered without the report.");
                        var asks = report?["wants"];
                        w.Wants = new CrashWants { Screenshot = Flag(asks, "screenshot"), Replay = Flag(asks, "replay"), Dump = Flag(asks, "dump") };
                        if (Pending(w)) await Json.Put(store, key, w);
                    }
                    var wants = w.Wants ?? new CrashWants();
                    if (w.Screenshot != null && wants.Screenshot)
                    {
                        await SendFileAsync(w, "screenshot", player, result);
                        w.Screenshot = null;
                        if (Pending(w)) await Json.Put(store, key, w);
                    }
                    if (w.Replay != null && wants.Replay)
                    {
                        await SendFileAsync(w, "replay", player, result);
                        w.Replay = null;
                        if (Pending(w)) await Json.Put(store, key, w);
                    }
                    if (w.DumpId != null) await SendDumpAsync(w, wants.Dump, player, result);
                    await store.DeleteAsync(key);
                    lock (waitUntil) waitUntil.Remove(w.ReportId);
                    result.Sent += 1;
                }
                catch (Exception e)
                {
                    var failure = e as KrtuworksException;
                    if (failure != null && w.CrashId == null && !failure.KeepsQueued && (ReportRefused.Contains(failure.Status) || ReportRefusedCodes.Contains(failure.Code)))
                    {
                        if (w.DumpId != null) await FinishDumpAsync(w.DumpId);
                        await store.DeleteAsync(key);
                        lock (waitUntil) waitUntil.Remove(w.ReportId);
                        result.Dropped.Add(new CrashDropped { ReportId = w.ReportId, Code = failure.Code, Part = "report" });
                        continue;
                    }
                    // Anything else (no answer, a busy or closed server, a player in a merge, a ban, the module off for now,
                    // a token that could not be had, a store that failed) keeps the report for later.
                    var code = failure?.Code ?? "network_error";
                    if (code != "context_changed")
                    {
                        var wait = failure == null ? RetryMs : failure.RetryAfter.HasValue ? (long)(failure.RetryAfter.Value * 1000) : failure.Waiting ? Retry.WaitingMs : RetryMs;
                        lock (waitUntil) waitUntil[w.ReportId] = now + wait;
                    }
                    result.StoppedBy = code;
                    return result;
                }
            }
            return result;
        }

        static bool Pending(WaitingCrash w) =>
            (w.Screenshot != null && w.Wants?.Screenshot == true) || (w.Replay != null && w.Wants?.Replay == true) || w.DumpId != null;

        /// <summary>A picture the report asked for; one it already has is done, one refused for good is let go.</summary>
        async Task SendFileAsync(WaitingCrash w, string part, string player, CrashFlushResult result)
        {
            var path = $"/v1/me/crashes/{Uri.EscapeDataString(w.CrashId!)}/{part}";
            PlayerCall call;
            if (part == "screenshot")
            {
                byte[] bytes;
                try { bytes = Convert.FromBase64String(w.Screenshot!.Bytes); }
                catch (FormatException)
                {
                    // A picture that cannot be read back can never be sent: the report goes without it.
                    result.Dropped.Add(new CrashDropped { ReportId = w.ReportId, Code = "invalid_screenshot", Part = part });
                    return;
                }
                call = new PlayerCall { Method = "PUT", Body = bytes, Headers = new Dictionary<string, string> { ["content-type"] = w.Screenshot.Type }, Owner = player };
            }
            else
            {
                var frames = new JArray(w.Replay!.Select(f => (JToken)new JObject { ["at"] = f.At, ["image"] = f.Image }));
                call = new PlayerCall { Method = "PUT", Json = new JObject { ["frames"] = frames }, Owner = player };
            }
            await PutFileAsync(w, part, path, call, result);
        }

        /// <summary>The native crash's dump: sent when the report's answer asks for it; the crash folder goes once the dump is taken or refused for good.</summary>
        async Task SendDumpAsync(WaitingCrash w, bool wanted, string player, CrashFlushResult result)
        {
            var id = w.DumpId!;
            if (!wanted)
            {
                await FinishDumpAsync(id);
                return;
            }
            var bytes = dumps != null ? await dumps.ReadAsync(id) : null;
            if (bytes == null || bytes.Length > CrashFolderSource.MaxDumpBytes || !IsDump(bytes))
            {
                result.Dropped.Add(new CrashDropped { ReportId = w.ReportId, Code = bytes == null ? "dump_missing" : "invalid_dump", Part = "dump" });
                await FinishDumpAsync(id);
                return;
            }
            var path = $"/v1/me/crashes/{Uri.EscapeDataString(w.CrashId!)}/dump";
            var call = new PlayerCall { Method = "PUT", Body = bytes, Headers = new Dictionary<string, string> { ["content-type"] = "application/octet-stream" }, Owner = player };
            await PutFileAsync(w, "dump", path, call, result);
            await FinishDumpAsync(id);
        }

        async Task PutFileAsync(WaitingCrash w, string part, string path, PlayerCall call, CrashFlushResult result)
        {
            try
            {
                await api.PlayerAsync(path, call);
            }
            catch (KrtuworksException e) when (FileRefused.Contains(e.Status) && !e.KeepsQueued && !FileLater.Contains(e.Code))
            {
                // A file the report already has is done; one refused for good is let go.
                if (e.Code != $"{part}_exists" && e.Code != $"{part}_not_wanted") result.Dropped.Add(new CrashDropped { ReportId = w.ReportId, Code = e.Code, Part = part });
            }
        }

        // ── Fixed ────────────────────────────────────────────────────────────

        /// <summary>The issues fixed since the last look; the first look of a player on this device only learns what was already fixed.</summary>
        internal static (List<CrashIssueView> Fixed, FixedState State) NewlyFixed(List<CrashIssueView> issues, FixedState? state)
        {
            var fixedIds = issues.Where(i => i.Status == "RESOLVED").Select(i => i.Id).ToList();
            if (state == null) return (new List<CrashIssueView>(), new FixedState { Told = fixedIds.Take(ToldKept).ToList() });
            var told = new HashSet<string>(state.Told);
            var newly = issues.Where(i => i.Status == "RESOLVED" && !told.Contains(i.Id)).ToList();
            return (newly, new FixedState { Told = fixedIds.Concat(state.Told).Distinct().Take(ToldKept).ToList() });
        }

        /// <summary>The player's crash issues in this app, newest first; fixes not told yet are told.</summary>
        internal async Task<List<CrashIssueView>> MineAsync()
        {
            var player = subject();
            var answer = await api.PlayerAsync("/v1/me/crashes", new PlayerCall());
            var issues = (answer.Json?["issues"] as JArray)?.ToObject<List<CrashIssueView>>(JsonSerializer.Create(Json.Settings)) ?? new List<CrashIssueView>();
            if (player != null) await TellFixed(player, issues);
            if (subject() != player) throw new KrtuworksException("context_changed", "The player changed while the crashes were read; they were dropped.");
            return issues;
        }

        /// <summary>At a player's arrival: only when this device keeps a record for them (they crashed here, or the app read their crashes).</summary>
        internal async Task CheckFixedAsync()
        {
            var player = subject();
            if (player != null && await store.GetAsync(FixedKey(player)) != null) await MineAsync();
        }

        /// <summary>One look at a time: two looks at once tell a fix once.</summary>
        async Task TellFixed(string player, List<CrashIssueView> issues)
        {
            await telling.WaitAsync();
            try
            {
                var kept = await Json.Get<FixedState>(store, FixedKey(player));
                // Another player came in while the record was read: the fixes are theirs to hear when they are back.
                if (subject() != player) return;
                var (newly, state) = NewlyFixed(issues, kept);
                var untold = new HashSet<string>();
                foreach (var issue in newly)
                {
                    // A fix counts as told only when the game listens; otherwise it waits for the next look.
                    try { if (!fixedTold(issue)) untold.Add(issue.Id); }
                    catch (Exception) { /* the app's listener */ }
                }
                await Json.Put(store, FixedKey(player), new FixedState { Told = state.Told.Where(id => !untold.Contains(id)).ToList() });
            }
            finally
            {
                telling.Release();
            }
        }
    }
}
