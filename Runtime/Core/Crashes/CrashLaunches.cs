#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Krtuworks.Internal;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Krtuworks.Internal
{
    /// <summary>One launch of the app on this device, kept while it runs: the next launch reads how it ended.</summary>
    internal sealed class Launch
    {
        [JsonProperty("id")] public string Id = "";
        [JsonProperty("owner")] public string Owner = "";
        [JsonProperty("build")] public string Build = "";
        [JsonProperty("sessionId")] public string? SessionId;
        [JsonProperty("startedAt")] public long StartedAt;
        [JsonProperty("beatAt")] public long BeatAt;
        /// <summary>In front of the player at the last beat (an app in the background may be closed by the system).</summary>
        [JsonProperty("foreground")] public bool Foreground;
        /// <summary>The system warned about low memory shortly before the last beat.</summary>
        [JsonProperty("lowMemory")] public bool LowMemory;
        [JsonProperty("usedMb")] public int? UsedMb;
        [JsonProperty("availableMb")] public int? AvailableMb;
    }

    internal sealed class LaunchJudgement
    {
        internal List<Launch> Dead = new List<Launch>();
        internal List<Launch> Crashed = new List<Launch>();
        internal List<Launch> Oom = new List<Launch>();
        internal List<long> Ends = new List<long>();
        internal bool CrashLoop;
    }

    internal sealed class CrashLoopState
    {
        [JsonProperty("ends")] public List<long> Ends = new List<long>();
    }

    internal static class CrashLaunches
    {
        /// <summary>A launch not seen for this long is over.</summary>
        internal const long DeadAfterMs = 30_000;
        /// <summary>A launch that ends within this is an early end; two in a row are a crash loop.</summary>
        internal const long EarlyMs = 30_000;
        internal const long LoopWindowMs = 10 * 60_000;

        /// <summary>
        /// Launches of earlier runs that are over (not seen for 30 s): which ended in front of the player without
        /// closing, which of those had a low-memory warning just before (the only evidence of an out-of-memory end),
        /// and whether the last two such ends came within their first seconds (a crash loop).
        /// </summary>
        internal static LaunchJudgement Judge(IEnumerable<Launch> launches, long now, IEnumerable<long> earlierEnds)
        {
            var dead = launches.Where(l => now - l.BeatAt > DeadAfterMs).OrderBy(l => l.BeatAt).ToList();
            var crashed = dead.Where(l => l.Foreground).ToList();
            var oom = crashed.Where(l => l.LowMemory).ToList();
            var ends = earlierEnds.Where(t => now - t < LoopWindowMs).ToList();
            foreach (var l in crashed)
            {
                if (l.BeatAt - l.StartedAt < EarlyMs) ends.Add(l.BeatAt);
                else ends.Clear();
            }
            if (ends.Count > 5) ends = ends.Skip(ends.Count - 5).ToList();
            return new LaunchJudgement { Dead = dead, Crashed = crashed, Oom = oom, Ends = ends, CrashLoop = ends.Count >= 2 };
        }
    }
}
