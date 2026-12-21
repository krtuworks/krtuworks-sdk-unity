#nullable enable
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Krtuworks
{
    public sealed class Gate
    {
        public bool Maintenance;
        public string? MaintenanceMessage;
        /// <summary>The owner's minimum version is newer than this build: the player must update from the store.</summary>
        public bool UpdateRequired;
        public BuildSwitch? SwitchedOff;
    }

    public sealed class Experiment
    {
        [JsonProperty("key")] public string Key = "";
        [JsonProperty("configKey")] public string ConfigKey = "";
        [JsonProperty("group")] public string Group = "";
        [JsonProperty("value")] public JToken? Value;
    }
}
