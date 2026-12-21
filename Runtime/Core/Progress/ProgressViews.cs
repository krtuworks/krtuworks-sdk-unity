#nullable enable
using System.Collections.Generic;
using Newtonsoft.Json;

namespace Krtuworks
{
    public sealed class StatView
    {
        [JsonProperty("key")] public string Key = "";
        [JsonProperty("name")] public string Name = "";
        [JsonProperty("description")] public string? Description;
        /// <summary>SUM, MAX, MIN or LATEST.</summary>
        [JsonProperty("kind")] public string Kind = "";
        [JsonProperty("valueType")] public string ValueType = "";
        [JsonProperty("value")] public double? Value;
        [JsonProperty("updatedAt")] public string? UpdatedAt;
        /// <summary>The stat on each platform (a Steam stat's API name); its Steam type follows <see cref="ValueType"/>.</summary>
        [JsonProperty("platformIds")] public Dictionary<string, string> PlatformIds = new Dictionary<string, string>();
    }

    public sealed class AchievementView
    {
        [JsonProperty("key")] public string Key = "";
        [JsonProperty("id")] public string Id = "";
        [JsonProperty("name")] public string? Name;
        [JsonProperty("description")] public string? Description;
        [JsonProperty("hidden")] public bool Hidden;
        [JsonProperty("retired")] public bool Retired;
        [JsonProperty("unlocked")] public bool Unlocked;
        [JsonProperty("unlockedAt")] public string? UnlockedAt;
        [JsonProperty("platformIds")] public Dictionary<string, string> PlatformIds = new Dictionary<string, string>();
        [JsonProperty("iconUrl")] public string? IconUrl;
        [JsonProperty("lockedIconUrl")] public string? LockedIconUrl;
    }

    public sealed class ProgressView
    {
        [JsonProperty("locale")] public string? Locale;
        [JsonProperty("stats")] public List<StatView> Stats = new List<StatView>();
        [JsonProperty("achievements")] public List<AchievementView> Achievements = new List<AchievementView>();
    }
}
