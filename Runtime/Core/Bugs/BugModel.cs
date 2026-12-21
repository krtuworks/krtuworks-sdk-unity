#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Krtuworks.Internal;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Krtuworks
{
    /// <summary>A bug report from the player (the categories are a fixed menu).</summary>
    public sealed class BugReportInput
    {
        /// <summary>CRASH, GAMEPLAY, GRAPHICS, AUDIO, PERFORMANCE, CONTROLS, TEXT or OTHER.</summary>
        public string Category = "OTHER";
        /// <summary>What the player wrote, 1-4000 characters.</summary>
        public string Description = "";
        /// <summary>A picture of the screen (PNG, JPEG or WebP, at most 5 MB); the player may leave it out.</summary>
        public byte[]? Screenshot;
        /// <summary>Where the player is; the level in play when not given.</summary>
        public string? Level;
        public EventPosition? Position;
        /// <summary>The frame rate now; the last one the performance family told when not given.</summary>
        public double? Fps;
        /// <summary>The session that ended in a crash this answers "What happened?" about (<c>CrashedLastTime.SessionId</c>): the crash's issue lists the report.</summary>
        public string? CrashSessionId;
    }

    /// <summary>A report as its player sees it: never the notes, the assignee or the labels.</summary>
    public sealed class BugReportView
    {
        [JsonProperty("id")] public string Id = "";
        [JsonProperty("category")] public string Category = "";
        [JsonProperty("description")] public string? Description;
        [JsonProperty("platform")] public string Platform = "";
        [JsonProperty("build")] public string Build = "";
        [JsonProperty("createdAt")] public string CreatedAt = "";
        [JsonProperty("screenshot")] public bool Screenshot;
        /// <summary>NEW, INVESTIGATING, RESOLVED, CANNOT_REPRODUCE or DUPLICATE; a duplicate shows its original's.</summary>
        [JsonProperty("status")] public string Status = "";
        [JsonProperty("fixedIn")] public string? FixedIn;
        [JsonProperty("fixedAt")] public string? FixedAt;
        [JsonProperty("duplicate")] public bool Duplicate;
    }

    public sealed class BugDropped
    {
        public string ReportId = "";
        public string Code = "";
        /// <summary>Only the screenshot was refused; the report is in.</summary>
        public bool ScreenshotOnly;
    }

    public sealed class BugFlushResult
    {
        public int Sent;
        /// <summary>Reports or screenshots the server refused for good; they are not sent again.</summary>
        public List<BugDropped> Dropped = new List<BugDropped>();
        public string? StoppedBy;
    }

}

namespace Krtuworks.Internal
{
    internal sealed class WaitingShot
    {
        [JsonProperty("bytes")] public string Bytes = "";
        [JsonProperty("type")] public string Type = "";
    }

    internal sealed class WaitingBug
    {
        [JsonProperty("reportId")] public string ReportId = "";
        [JsonProperty("madeAt")] public long MadeAt;
        /// <summary>The report as it goes to the server, frozen when made: the same reportId always carries the same body.</summary>
        [JsonProperty("body")] public JObject Body = new JObject();
        [JsonProperty("screenshot")] public WaitingShot? Screenshot;
        /// <summary>The server's id once the report is in (the screenshot follows it).</summary>
        [JsonProperty("bugId")] public string? BugId;
    }

    internal sealed class FixedState
    {
        [JsonProperty("told")] public List<string> Told = new List<string>();
    }
}
