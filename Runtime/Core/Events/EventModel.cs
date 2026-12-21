#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Krtuworks
{
    /// <summary>Where an event happened: a world position (x, y, z in a scene) or a screen position.</summary>
    public sealed class EventPosition
    {
        /// <summary>`world` or `screen`.</summary>
        [JsonProperty("space")] public string Space = "world";
        /// <summary>The scene or screen name.</summary>
        [JsonProperty("area")] public string Area = "";
        [JsonProperty("x")] public double X;
        [JsonProperty("y")] public double Y;
        [JsonProperty("z", NullValueHandling = NullValueHandling.Ignore)] public double? Z;
    }

    public sealed class FlushResult
    {
        public int Sent;
        public List<(string Id, string Code)> Rejected = new List<(string, string)>();
        /// <summary>Why the queue stopped early (network_error, switched_off …), null when it emptied.</summary>
        public string? StoppedBy;
    }

}

namespace Krtuworks.Internal
{
    /// <summary>An event as `/v1/events` takes it.</summary>
    internal sealed class WireEvent
    {
        [JsonProperty("id")] public string Id = "";
        [JsonProperty("type")] public string Type = "";
        [JsonProperty("createdAt")] public string CreatedAt = "";
        [JsonProperty("launchId")] public string LaunchId = "";
        [JsonProperty("monotonicMs")] public long MonotonicMs;
        [JsonProperty("serverOffsetMs")] public long? ServerOffsetMs;
        [JsonProperty("sessionId")] public string? SessionId;
        [JsonProperty("build")] public string? Build;
        [JsonProperty("schemaVersion")] public int? SchemaVersion;
        [JsonProperty("position")] public EventPosition? Position;
        [JsonProperty("data")] public JObject? Data;
    }

    /// <summary>A batch frozen before its first send: the same id always carries the same platform, build and events.</summary>
    internal sealed class FrozenBatch
    {
        [JsonProperty("batchId")] public string BatchId = "";
        [JsonProperty("platform")] public string Platform = "";
        [JsonProperty("build")] public string Build = "";
        [JsonProperty("events")] public List<WireEvent> Events = new List<WireEvent>();
        /// <summary>How many times in a row the server refused it with an error of its own.</summary>
        [JsonProperty("failures")] public int Failures;
    }

    internal sealed class EventQueueState
    {
        [JsonProperty("pending")] public List<WireEvent> Pending = new List<WireEvent>();
        [JsonProperty("batch")] public FrozenBatch? Batch;
        /// <summary>Events dropped here (queue full, too old, refused); the count is reported once with an error event.</summary>
        [JsonProperty("dropped")] public int Dropped;
        [JsonProperty("reported")] public int Reported;
        /// <summary>After the server refused a batch for good: the most events the next batches carry, while the one it chokes on is looked for.</summary>
        [JsonProperty("limit")] public int? Limit;
        /// <summary>Events refused alone with a server error, by id: how often, and when last.</summary>
        [JsonProperty("suspects")] public Dictionary<string, Suspect> Suspects = new Dictionary<string, Suspect>();
        /// <summary>When the server last answered a batch of this queue.</summary>
        [JsonProperty("okAt")] public long OkAt;
    }
}
