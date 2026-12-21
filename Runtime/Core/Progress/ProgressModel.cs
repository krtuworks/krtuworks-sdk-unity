#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Krtuworks
{
    /// <summary>A stat or achievement op the server refused for good (it left the queue).</summary>
    public sealed class ProgressRefusal
    {
        /// <summary>`stat`, `unlock` or `score`.</summary>
        public string Type = "";
        public string Key = "";
        public string Code = "";
    }

    public sealed class ProgressFlushResult
    {
        public int Applied;
        public string? StoppedBy;
        /// <summary>The stats' values after the ops the server applied.</summary>
        public Dictionary<string, double> Values = new Dictionary<string, double>();
        /// <summary>The player's score on each leaderboard after the score ops the server applied.</summary>
        public Dictionary<string, long> Scores = new Dictionary<string, long>();
    }

}

namespace Krtuworks.Internal
{
    internal sealed class FrozenOp
    {
        [JsonProperty("opId")] public string OpId = "";
        /// <summary>`stat`, `unlock` or `score`.</summary>
        [JsonProperty("type")] public string Type = "";
        [JsonProperty("key")] public string Key = "";
        [JsonProperty("value", NullValueHandling = NullValueHandling.Ignore)] public double? Value;
        /// <summary>Score ops only: base64 of the bytes the game keeps with the score.</summary>
        [JsonProperty("details", NullValueHandling = NullValueHandling.Ignore)] public string? Details;
        /// <summary>Score ops only: the platform's own row of the player (set only when true).</summary>
        [JsonProperty("fromPlatform", NullValueHandling = NullValueHandling.Ignore)] public bool? FromPlatform;
    }

    /// <summary>A value the game reported and not yet frozen into an op: an increase (`add`), or a value to keep (`set`).</summary>
    internal sealed class Contribution
    {
        [JsonProperty("op")] public string Op = "add";
        [JsonProperty("value")] public double Value;
        internal Contribution Copy() => new Contribution { Op = Op, Value = Value };
    }

    internal sealed class StatEntry
    {
        [JsonProperty("inFlight")] public List<FrozenOp> InFlight = new List<FrozenOp>();
        [JsonProperty("pending")] public List<Contribution> Pending = new List<Contribution>();
    }

    /// <summary>A score the game reported and not yet frozen into an op.</summary>
    internal sealed class ScoreContribution
    {
        [JsonProperty("value")] public long Value;
        [JsonProperty("details")] public string? Details;
        [JsonProperty("fromPlatform")] public bool FromPlatform;
        internal ScoreContribution Copy() => new ScoreContribution { Value = Value, Details = Details, FromPlatform = FromPlatform };
    }

    internal sealed class ScoreEntry
    {
        [JsonProperty("inFlight")] public List<FrozenOp> InFlight = new List<FrozenOp>();
        [JsonProperty("pending")] public List<ScoreContribution> Pending = new List<ScoreContribution>();
    }

    /// <summary>What decides whether a leaderboard's waiting scores fold (from <c>GET /v1/me/leaderboards</c>).</summary>
    internal sealed class BoardRule
    {
        /// <summary>`ASC` (lower is better) or `DESC`.</summary>
        [JsonProperty("sortOrder")] public string SortOrder = "";
        /// <summary>`KEEP_BEST` or `FORCE_UPDATE`; null while the server has not said.</summary>
        [JsonProperty("uploadMethod")] public string? UploadMethod;
    }

    internal sealed class UnlockEntry
    {
        [JsonProperty("inFlight")] public List<FrozenOp> InFlight = new List<FrozenOp>();
        [JsonProperty("pending")] public bool Pending;
    }

    /// <summary>Per stat, achievement or leaderboard: the ops frozen with their ids (normally one; a merge can bring a second) and what waits behind them.</summary>
    internal sealed class ProgressState
    {
        [JsonProperty("stats")] public Dictionary<string, StatEntry> Stats = new Dictionary<string, StatEntry>();
        [JsonProperty("unlocks")] public Dictionary<string, UnlockEntry> Unlocks = new Dictionary<string, UnlockEntry>();
        [JsonProperty("scores")] public Dictionary<string, ScoreEntry> Scores = new Dictionary<string, ScoreEntry>();
    }
}
