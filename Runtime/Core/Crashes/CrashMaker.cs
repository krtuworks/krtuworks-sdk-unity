#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace Krtuworks.Internal
{
    /// <summary>What happened, as the game or the watch tells it, before it becomes a report.</summary>
    internal sealed class CrashEvent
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

    /// <summary>What a report says of the moment, read at the moment (a player who signs in meanwhile lends it nothing).</summary>
    internal sealed class CrashMoment
    {
        internal Func<string> Owner = () => "";
        /// <summary>Counts every change of player.</summary>
        internal Func<int> Turn = () => 0;
        internal Func<string?> SessionId = () => null;
        internal Func<bool> StatsOn = () => false;
        internal Func<CrashSettings> Settings = () => new CrashSettings();
        internal Func<string?> Level = () => null;
        internal Func<bool> LowMemory = () => false;
    }

    /// <summary>Makes a report of an event and keeps it in the queue: at most one a minute for the same crash, a bounded number per launch and per queue.</summary>
    internal sealed class CrashMaker
    {
        const int MaxWaiting = 50;
        const int MaxPerLaunch = 50;
        const long SameCrashMs = 60_000;
        const int MaxScreenshot = 5 * 1024 * 1024;
        const int RememberedCrashes = 200;

        readonly Resolved opts;
        readonly CrashMoment moment;
        readonly CrashHistory history;
        readonly CrashPictures pictures;
        readonly CrashQueue queue;
        readonly CrashFixedNotes fixedNotes;
        readonly object gate = new object();
        readonly Dictionary<string, long> seen = new Dictionary<string, long>();
        int madeThisLaunch;

        internal CrashMaker(Resolved opts, CrashMoment moment, CrashHistory history, CrashPictures pictures, CrashQueue queue, CrashFixedNotes fixedNotes)
        {
            this.opts = opts;
            this.moment = moment;
            this.history = history;
            this.pictures = pictures;
            this.queue = queue;
            this.fixedNotes = fixedNotes;
        }

        static string ShortType(string? type)
        {
            if (type == null) return "";
            var dot = type.LastIndexOf('.');
            return dot < 0 ? type : type.Substring(dot + 1);
        }

        /// <summary>The id of the report kept; null when the same crash was reported in the last minute, the launch or the queue is full.</summary>
        internal async Task<string?> MakeAsync(CrashEvent r, bool withPicture)
        {
            var now = CrashTime.NowMs;
            if (!Admit(r, now)) return null;
            // Everything the report says of the moment is read now, before any wait.
            var who = moment.Owner();
            var asked = moment.Turn();
            var stats = moment.StatsOn();
            var media = stats && moment.Settings().Media && pictures.Available;
            var session = moment.SessionId();
            var levelNow = r.Level ?? moment.Level();
            var used = (int)Math.Min(int.MaxValue, GC.GetTotalMemory(false) / 1048576);
            var lowMemory = moment.LowMemory();
            var (crumbs, log) = history.Of(who);
            var frames = media ? pictures.FramesOf(who, now) : null;
            // The picture of the screen as it is now: the capture starts before the first wait.
            var shotTask = withPicture && media && r.Kind != "OOM" && r.Kind != "NATIVE" && r.Kind != "HANG" ? pictures.TakeShotAsync() : null;
            if (await queue.CountAsync(who) >= MaxWaiting) return null;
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
                OccurredAt = CrashTime.Iso(now),
                UsedMb = used,
                LowMemory = lowMemory,
                StatsOn = stats,
                Level = levelNow,
                Position = r.Position,
                Breadcrumbs = crumbs,
                Log = log,
            });
            var shot = shotTask == null ? null : await ShotAsync(shotTask, asked);
            await queue.PutAsync(who, new WaitingCrash { ReportId = reportId, MadeAt = now, Body = body, Screenshot = shot, Replay = frames });
            await fixedNotes.KeepRecordAsync(who);
            return reportId;
        }

        /// <summary>Whether this crash is new: the same one within a minute, and a launch past its share, make nothing.</summary>
        bool Admit(CrashEvent r, long now)
        {
            var top = r.Frames.FirstOrDefault(f => f.InApp == true) ?? r.Frames.FirstOrDefault();
            var same = $"{r.Kind}|{ShortType(r.ExceptionType)}|{r.Message}|{top?.Function}:{top?.Line}";
            lock (gate)
            {
                if ((seen.TryGetValue(same, out var until) && until > now) || madeThisLaunch >= MaxPerLaunch) return false;
                if (seen.Count > RememberedCrashes)
                    foreach (var key in seen.Where(s => s.Value <= now).Select(s => s.Key).ToList()) seen.Remove(key);
                seen[same] = now + SameCrashMs;
                return true;
            }
        }

        async Task<WaitingShot?> ShotAsync(Task<byte[]?> shotTask, int asked)
        {
            var bytes = await shotTask;
            // The engine draws the picture at the end of a later frame: when anyone else played in between, it may show them.
            if (moment.Turn() != asked) return null;
            var type = bytes == null ? null : BugReports.ScreenshotType(bytes);
            return bytes != null && type != null && bytes.Length <= MaxScreenshot ? new WaitingShot { Bytes = Convert.ToBase64String(bytes), Type = type } : null;
        }
    }
}
