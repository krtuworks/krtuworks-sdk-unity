#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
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

    /// <summary>The device clock as the crash parts read it.</summary>
    internal static class CrashTime
    {
        internal static long NowMs => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        internal static string Iso(long ms) => DateTimeOffset.FromUnixTimeMilliseconds(ms).ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

        /// <summary>Background work whose failure the next tick or launch tries again.</summary>
        internal static async System.Threading.Tasks.Task Quietly(System.Threading.Tasks.Task work)
        {
            try { await work; }
            catch (Exception) { /* background work: the next tick tries again */ }
        }
    }
}
