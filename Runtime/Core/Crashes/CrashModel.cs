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

namespace Krtuworks
{
    /// <summary>One line of a stack, the top one first.</summary>
    public sealed class CrashFrame
    {
        /// <summary>The method as <c>Namespace.Class.Method</c>.</summary>
        [JsonProperty("function")] public string? Function;
        [JsonProperty("file")] public string? File;
        [JsonProperty("line")] public int? Line;
        [JsonProperty("column")] public int? Column;
        /// <summary>The game's own code (not the engine's, the framework's or the SDK's).</summary>
        [JsonProperty("inApp")] public bool? InApp;
    }

    public sealed class CrashReportInput
    {
        /// <summary>True when the game caught it and played on (the default of <see cref="KrtuworksClient.ReportCrashAsync"/>); the SDK's own handlers send false.</summary>
        public bool Handled = true;
        /// <summary>The level in play when not given.</summary>
        public string? Level;
        public EventPosition? Position;
    }

    /// <summary>A crash issue as its player sees it: whether it is fixed, and in which build.</summary>
    public sealed class CrashIssueView
    {
        [JsonProperty("id")] public string Id = "";
        [JsonProperty("title")] public string Title = "";
        /// <summary>NEW, INVESTIGATING, RESOLVED or IGNORED.</summary>
        [JsonProperty("status")] public string Status = "";
        [JsonProperty("fixedIn")] public string? FixedIn;
        [JsonProperty("fixedAt")] public string? FixedAt;
        [JsonProperty("lastReportedAt")] public string LastReportedAt = "";
    }

    public sealed class CrashDropped
    {
        public string ReportId = "";
        public string Code = "";
        /// <summary>report, screenshot, replay or dump: what the server refused for good.</summary>
        public string Part = "report";
    }

    public sealed class CrashFlushResult
    {
        public int Sent;
        /// <summary>Reports or their pictures the server refused for good; they are not sent again.</summary>
        public List<CrashDropped> Dropped = new List<CrashDropped>();
        public string? StoppedBy;
    }

    /// <summary>The last launch of this app on this device ended without closing, in front of the player.</summary>
    public sealed class CrashedLastTime
    {
        /// <summary>When it was last seen alive (ISO 8601).</summary>
        public string At = "";
        public string Build = "";
        /// <summary>The report sent for it (an out-of-memory end, or a native crash with a dump), if any.</summary>
        public string? ReportId;
        /// <summary>Two launches in a row ended so within their first 30 seconds: the game may start in a safe mode.</summary>
        public bool CrashLoop;
        /// <summary>The player of that launch, or null when nobody was playing.</summary>
        public string? Subject;
        /// <summary>That launch's session, when it had one: a "What happened?" answer names it.</summary>
        public string? SessionId;
        /// <summary>
        /// False when this was known as the launch started. True when it was judged some seconds into the run, because the
        /// crashed launch was still seen alive (a relaunch within 30 seconds): its report and count are made, but the start has
        /// passed, so the SDK asks nothing about it and the game should not interrupt play (no safe-mode restart).
        /// </summary>
        public bool Late;
    }

}

namespace Krtuworks.Internal
{
    /// <summary>The studio's crash settings, from the remote config.</summary>
    internal sealed class CrashSettings
    {
        internal bool Media = true;
        internal int FramesPerSecond = 1;
        internal int HangSeconds = 5;

        internal static CrashSettings From(JObject? config)
        {
            var c = config?["crash"] as JObject;
            var hang = c?["hangSeconds"];
            return new CrashSettings
            {
                Media = !(c?["media"]?.Type == JTokenType.Boolean && !(bool)c["media"]!),
                FramesPerSecond = c?["framesPerSecond"]?.Type == JTokenType.Integer && (int)c["framesPerSecond"]! == 2 ? 2 : 1,
                HangSeconds = hang != null && (hang.Type == JTokenType.Integer || hang.Type == JTokenType.Float) && (double)hang >= 2 && (double)hang <= 30 ? (int)(double)hang : 5,
            };
        }
    }

    /// <summary>What a thrown value says about itself: its type, message and frames.</summary>
    internal sealed class CrashThrown
    {
        internal string? ExceptionType;
        internal string? Message;
        internal List<CrashFrame> Frames = new List<CrashFrame>();
    }

    internal sealed class CrashBodyInput
    {
        internal string ReportId = "";
        internal string Kind = "EXCEPTION";
        internal bool Handled;
        internal bool Fatal;
        internal string? ExceptionType;
        internal string? Message;
        internal IReadOnlyList<CrashFrame> Frames = new List<CrashFrame>();
        internal Resolved Opts = null!;
        internal string? Build;
        internal string? SessionId;
        internal string OccurredAt = "";
        internal int? UsedMb;
        internal int? AvailableMb;
        internal bool? LowMemory;
        internal bool StatsOn;
        internal string? Level;
        internal EventPosition? Position;
        internal IReadOnlyList<JObject> Breadcrumbs = new List<JObject>();
        internal string Log = "";
    }
}
