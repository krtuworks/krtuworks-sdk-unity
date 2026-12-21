#nullable enable
using System;
using System.Diagnostics;
using System.Threading.Tasks;
using Krtuworks.Internal;

namespace Krtuworks
{
    /// <summary>Sending what waits: progress first (it must not wait behind telemetry), then crash and bug reports, then events and announcements; one send at a time, every 30 s and 2 s after progress.</summary>
    internal sealed class Flusher
    {
        const long FlushMs = 30_000;
        const long FlushSoonMs = 2_000;

        readonly Stopwatch uptime;
        readonly ProgressQueue progress;
        readonly CrashReports crashes;
        readonly BugReports bugs;
        readonly EventQueue events;
        readonly Announcements announcements;
        readonly RemoteConfig config;
        readonly Func<System.Collections.Generic.Dictionary<string, double>, Task> mirrorStats;
        readonly Func<string, Task> remind;
        readonly Func<string?> subject;
        readonly SingleFlight<SendResult> flushing = new SingleFlight<SendResult>();
        long flushSoonAt = long.MaxValue;
        long lastFlushAt;

        /// <param name="mirrorStats">The stats the server just gave values to, set on the platform.</param>
        /// <param name="remind">A guest's reminder to link a Krtuworks ID, for a reason.</param>
        internal Flusher(Stopwatch uptime, ProgressQueue progress, CrashReports crashes, BugReports bugs, EventQueue events, Announcements announcements, RemoteConfig config,
            Func<System.Collections.Generic.Dictionary<string, double>, Task> mirrorStats, Func<string, Task> remind, Func<string?> subject)
        {
            this.uptime = uptime;
            this.progress = progress;
            this.crashes = crashes;
            this.bugs = bugs;
            this.events = events;
            this.announcements = announcements;
            this.config = config;
            this.mirrorStats = mirrorStats;
            this.remind = remind;
            this.subject = subject;
        }

        /// <summary>The first send is due 30 s after the start.</summary>
        internal void Start() => lastFlushAt = uptime.ElapsedMilliseconds;

        internal void ScheduleSoon()
        {
            var at = uptime.ElapsedMilliseconds + FlushSoonMs;
            if (at < flushSoonAt) flushSoonAt = at;
        }

        /// <summary>The tick sends now: progress asked for it, 30 s passed, or a deferred announcement event is due.</summary>
        internal bool Due(long now) => now >= flushSoonAt || now - lastFlushAt >= FlushMs || announcements.Due;

        internal Task<SendResult> FlushAsync() => flushing.Run(FlushOnce);

        async Task<SendResult> FlushOnce()
        {
            lastFlushAt = uptime.ElapsedMilliseconds;
            flushSoonAt = long.MaxValue;
            await Background.Quietly(remind("play_time"));
            var result = new SendResult { Progress = await progress.FlushAsync() };
            await Background.Quietly(mirrorStats(result.Progress.Values));
            var blocked = config.SwitchForBuild()?.Mode == "ALL";
            result.Crashes = blocked ? new CrashFlushResult { StoppedBy = "switched_off" } : await crashes.FlushAsync();
            result.Bugs = blocked ? new BugFlushResult { StoppedBy = "switched_off" } : await bugs.FlushAsync();
            result.Events = blocked ? new FlushResult { StoppedBy = "switched_off" } : await events.FlushAsync(config.ModuleOn("errors"));
            result.Announcements = blocked ? new AnnouncementsFlushResult { StoppedBy = "switched_off" } : await announcements.FlushAsync();
            return result;
        }

        /// <summary>What waits on this device for the signed-in player (or the anonymous queue).</summary>
        internal async Task<(int Events, int Progress, int BugReports, int CrashReports)> WaitingAsync()
        {
            var owner = subject() ?? PlayerData.Anonymous;
            return (await events.SizeAsync(owner), await progress.WaitingAsync(owner), await bugs.WaitingAsync(), await crashes.WaitingAsync());
        }
    }
}
