#nullable enable
using System;
using System.Threading.Tasks;
using Krtuworks.Internal;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Krtuworks
{
    /// <summary>When the SDK suggests a guest links a Krtuworks ID: the first achievement, the first save, a while of play; each shown at most once in the app's quiet time.</summary>
    internal sealed class LinkReminders : PlayerData
    {
        sealed class State
        {
            [JsonProperty("shownAt")] public long? ShownAt;
            [JsonProperty("achievement")] public bool Achievement;
            [JsonProperty("save")] public bool Save;
            [JsonProperty("playSeconds")] public long PlaySeconds;
        }

        readonly Resolved options;
        readonly IKrtuStore store;
        readonly Identity identity;
        readonly RemoteConfig config;
        readonly SessionKeeper sessions;
        readonly Func<bool> hasListener;
        readonly Action<string> tell;
        long countedActive;

        string KeyOf(string subject) => $"krtu:{options.ClientId}:linkReminder:{subject}";

        /// <summary>The account is gone: what was counted toward its reminders goes.</summary>
        internal override Task DeleteAsync(string owner) => store.DeleteAsync(KeyOf(owner));

        /// <param name="hasListener">The app listens for reminders.</param>
        /// <param name="tell">Tells the app's listener why a guest should link now.</param>
        internal LinkReminders(Resolved options, IKrtuStore store, Identity identity, RemoteConfig config, SessionKeeper sessions, Func<bool> hasListener, Action<string> tell)
        {
            this.options = options;
            this.store = store;
            this.identity = identity;
            this.config = config;
            this.sessions = sessions;
            this.hasListener = hasListener;
            this.tell = tell;
        }

        internal async Task RemindAsync(string reason)
        {
            var player = identity.Player;
            if (player?.Kind != PlayerKind.Guest || !hasListener()) return;
            var setting = config.Get("linkReminder") as JObject ?? new JObject();
            if (setting["enabled"]?.Type == JTokenType.Boolean && !(bool)setting["enabled"]!) return;
            var key = KeyOf(player.Subject);
            bool show;
            // The counted play time and the shown mark are one record: read and written back under the lock of every copy of the game on this store.
            using (await Locks.Take($"{key}:lock", store))
            {
                var state = await Json.Get<State>(store, key) ?? new State();
                var active = sessions.ActiveSeconds;
                state.PlaySeconds += Math.Max(0, active - countedActive);
                countedActive = active;
                var due = false;
                if (reason == "first_achievement" && !state.Achievement) due = state.Achievement = true;
                if (reason == "first_save" && !state.Save) due = state.Save = true;
                if (reason == "play_time") due = state.PlaySeconds >= ((double?)setting["afterMinutes"] ?? 30) * 60;
                var quietMs = (long)(((double?)setting["everyDays"] ?? 3) * 86_400_000);
                var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                show = due && (state.ShownAt == null || nowMs - state.ShownAt.Value >= quietMs);
                if (show) state.ShownAt = nowMs;
                await Json.Put(store, key, state);
            }
            if (!show) return;
            tell(reason);
        }
    }
}
