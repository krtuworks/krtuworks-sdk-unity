#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Krtuworks.Internal
{
    /// <summary>
    /// Earlier launches that are over: a crash told, an out-of-memory end reported, a native crash's dump picked up, a crash loop noticed.
    /// A native crash with a dump is the better evidence: it is reported, not a guess at memory.
    /// </summary>
    internal sealed class CrashEarlierLaunches
    {
        readonly Resolved opts;
        readonly IKrtuStore store;
        readonly CrashQueue queue;
        readonly CrashFixedNotes fixedNotes;
        readonly CrashDumpFolders dumps;
        readonly Func<bool> allowed;
        readonly Func<string> owner;
        readonly string currentLaunchId;
        /// <summary>Launches that looked alive when this one started (a relaunch within 30 s of a crash): judged once more when their time is up.</summary>
        HashSet<string> watching = new HashSet<string>();
        long recheckAt;

        internal CrashEarlierLaunches(Resolved opts, IKrtuStore store, CrashQueue queue, CrashFixedNotes fixedNotes, CrashDumpFolders dumps, Func<bool> allowed, Func<string> owner, string currentLaunchId)
        {
            this.opts = opts;
            this.store = store;
            this.queue = queue;
            this.fixedNotes = fixedNotes;
            this.dumps = dumps;
            this.allowed = allowed;
            this.owner = owner;
            this.currentLaunchId = currentLaunchId;
        }

        /// <summary>A launch seen alive at the start still waits to be judged again (the loop memory is not cleared before).</summary>
        internal bool RecheckPending => Interlocked.Read(ref recheckAt) != 0;

        /// <summary>Judges the launches that were seen alive at the start once their time is up (at most once); null when none is due or none crashed.</summary>
        internal async Task<CrashedLastTime?> RecheckAsync(long now)
        {
            var at = Interlocked.Read(ref recheckAt);
            if (at == 0 || now < at) return null;
            Interlocked.Exchange(ref recheckAt, 0);
            return await JudgeAsync(true);
        }

        /// <summary>How the last launch ended; null after a clean end. Judged `late` (some seconds into the run): only the launches that looked alive at the start.</summary>
        internal async Task<CrashedLastTime?> JudgeAsync(bool late = false)
        {
            var prefix = CrashLaunchWatch.LaunchPrefix(opts);
            var loopKey = CrashLaunchWatch.LoopKey(opts);
            using (await Locks.Take(prefix + "lock", store))
            {
                var launches = new List<Launch>();
                foreach (var key in await store.KeysAsync(prefix))
                {
                    var l = await Json.Get<Launch>(store, key);
                    if (l != null && l.Id != currentLaunchId) launches.Add(l);
                }
                var earlier = (await Json.Get<CrashLoopState>(store, loopKey))?.Ends ?? new List<long>();
                var judged = CrashLaunches.Judge(late ? launches.Where(l => watching.Contains(l.Id)) : launches, CrashTime.NowMs, earlier);
                if (!late)
                {
                    // A launch that was seen alive a moment ago may be a crash that has not aged enough yet (or another process): judged again when its time is up.
                    var alive = launches.Where(l => !judged.Dead.Contains(l)).ToList();
                    watching = new HashSet<string>(alive.Select(l => l.Id));
                    Interlocked.Exchange(ref recheckAt, alive.Count == 0 ? 0 : alive.Max(l => l.BeatAt) + CrashLaunches.DeadAfterMs + 1000);
                }
                var pickup = dumps.Configured && allowed() ? await dumps.PickUpAsync(judged.Dead) : new DumpPickup();
                foreach (var l in judged.Oom)
                {
                    if (pickup.ReportOf.ContainsKey(l.Id)) continue;
                    if (!allowed()) break;
                    pickup.ReportOf[l.Id] = await ReportOutOfMemoryAsync(l, late);
                }
                // A player whose launch ended in front of them hears of its fix too (an out-of-memory report, a dump, or none).
                foreach (var l in judged.Crashed) await fixedNotes.KeepRecordAsync(l.Owner);
                foreach (var l in judged.Dead) await store.DeleteAsync(prefix + l.Id);
                if (judged.Ends.Count > 0) await Json.Put(store, loopKey, new CrashLoopState { Ends = judged.Ends });
                else await store.DeleteAsync(loopKey);
                return LastTime(judged, pickup, late);
            }
        }

        async Task<string> ReportOutOfMemoryAsync(Launch l, bool late)
        {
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
                OccurredAt = CrashTime.Iso(l.BeatAt),
                UsedMb = l.UsedMb,
                AvailableMb = l.AvailableMb,
                LowMemory = true,
            });
            // Nobody played in a launch judged at the start: its report goes to the first player. Judged later, someone may play already, and the queue of no one is not moved again.
            await queue.PutAsync(late && l.Owner == PlayerData.Anonymous ? owner() : l.Owner, new WaitingCrash { ReportId = id, MadeAt = CrashTime.NowMs, Body = body });
            return id;
        }

        CrashedLastTime? LastTime(LaunchJudgement judged, DumpPickup pickup, bool late)
        {
            var last = judged.Crashed.LastOrDefault();
            if (last != null)
                return new CrashedLastTime { At = CrashTime.Iso(last.BeatAt), Build = last.Build, ReportId = pickup.ReportOf.TryGetValue(last.Id, out var rid) ? rid : null, CrashLoop = judged.CrashLoop, Subject = last.Owner == PlayerData.Anonymous ? null : last.Owner, SessionId = last.SessionId, Late = late };
            if (pickup.Unmatched is { } unmatched)
                return new CrashedLastTime { At = unmatched.At, Build = opts.Build, ReportId = unmatched.Id, CrashLoop = false, Late = late };
            return null;
        }
    }
}
