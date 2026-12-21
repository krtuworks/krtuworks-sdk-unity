#nullable enable
using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Krtuworks.Internal;
using Newtonsoft.Json.Linq;

namespace Krtuworks
{
    /// <summary>The player's statistics choice in this app (on by default): read from the server, kept on the device per player, set by the player.</summary>
    internal sealed class StatsConsent : PlayerData
    {
        readonly Resolved options;
        readonly IKrtuStore store;
        readonly Api api;
        readonly Func<string?> subject;
        readonly Action applyCrashSettings;
        bool optedOut;
        /// <summary>Whether this device knows the player's statistics choice (kept or read); unknown counts in no announcement statistics.</summary>
        bool known;
        /// <summary>The choice's version as last read from the server (announcement events carry it).</summary>
        long? version;
        /// <summary>Bumped by each read, set and player change: a read that is overtaken leaves the choice alone.</summary>
        int turn;
        /// <summary>The choice's saves on this device, one after another: a later save is never overtaken by an earlier one.</summary>
        readonly SemaphoreSlim saves = new SemaphoreSlim(1, 1);

        /// <param name="applyCrashSettings">The frame sequence follows the choice: it runs only while the player's statistics are on.</param>
        internal StatsConsent(Resolved options, IKrtuStore store, Api api, Func<string?> subject, Action applyCrashSettings)
        {
            this.options = options;
            this.store = store;
            this.api = api;
            this.subject = subject;
            this.applyCrashSettings = applyCrashSettings;
        }

        internal bool OptedOut => optedOut;

        /// <summary>What an announcement event says of the choice: statistics allowed only when the choice is known and on, and its version.</summary>
        internal (bool StatsAllowed, long? ConsentVersion) ForAnnouncements() => (known && !optedOut, known ? version : null);

        /// <summary>The player's statistics choice in this app (on by default). Off: no event is made or kept.</summary>
        internal async Task<bool> GetAsync()
        {
            await ReadAsync();
            return optedOut;
        }

        internal async Task SetAsync(bool optOut)
        {
            var key = Key;
            var answer = await api.PlayerAsync("/v1/me/telemetry-opt-out", new PlayerCall { Method = "PUT", Json = new JObject { ["optedOut"] = optOut } });
            var newVersion = answer.Json?["consentVersion"]?.Type == JTokenType.Integer ? (long?)answer.Json["consentVersion"] : null;
            Interlocked.Increment(ref turn);
            // The choice is the player's who made it: one who signed in meanwhile keeps their own.
            if (Key == key)
            {
                optedOut = optOut;
                known = true;
                version = newVersion;
            }
            await SaveAsync(key, optOut, newVersion, () => true);
            applyCrashSettings();
        }

        /// <summary>What the last player's choice left in memory: the next player starts from the app's own values.</summary>
        internal void Forget()
        {
            Interlocked.Increment(ref turn);
            optedOut = false;
            known = false;
            version = null;
        }

        /// <summary>Saves the choice in turn; <paramref name="still"/> is asked when its turn comes, so a save made stale meanwhile is skipped.</summary>
        async Task SaveAsync(string key, bool value, long? valueVersion, Func<bool> still)
        {
            await saves.WaitAsync();
            try
            {
                if (!still()) return;
                await store.SetAsync(key, value ? "true" : "false");
                if (valueVersion.HasValue) await store.SetAsync($"{key}:version", valueVersion.Value.ToString(CultureInfo.InvariantCulture));
                else await store.DeleteAsync($"{key}:version");
            }
            finally
            {
                saves.Release();
            }
        }

        string Key => KeyOf(subject() ?? Anonymous);
        string KeyOf(string who) => $"krtu:{options.ClientId}:optout:{who}";

        /// <summary>The account is gone: its statistics choice goes.</summary>
        internal override async Task DeleteAsync(string owner)
        {
            await Erasing.AllAsync(() => store.DeleteAsync(KeyOf(owner)), () => store.DeleteAsync($"{KeyOf(owner)}:version"));
        }

        /// <summary>The frame sequence follows the player's choice: it runs only while their statistics are on.</summary>
        internal async Task ReadAsync()
        {
            try { await ReadOnceAsync(); }
            finally { applyCrashSettings(); }
        }

        async Task ReadOnceAsync()
        {
            var key = Key;
            var mine = Interlocked.Increment(ref turn);
            // Another player came in, the choice was set, or a newer read started while this one waited: it is not theirs.
            bool Current() => Key == key && Volatile.Read(ref turn) == mine;
            var kept = await store.GetAsync(key);
            var keptVersion = await store.GetAsync($"{key}:version");
            if (!Current()) return;
            // A player with nothing kept on this device is on until the server says otherwise (and counts in no announcement statistics).
            optedOut = kept == "true";
            known = kept != null;
            version = long.TryParse(keptVersion, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : (long?)null;
            if (subject() == null) return;
            var answer = await api.PlayerAsync("/v1/me/telemetry-opt-out", new PlayerCall());
            if (!Current()) return;
            var value = answer.Json?["optedOut"]?.Type == JTokenType.Boolean && (bool)answer.Json["optedOut"]!;
            var answeredVersion = answer.Json?["consentVersion"]?.Type == JTokenType.Integer ? (long?)answer.Json["consentVersion"] : null;
            optedOut = value;
            known = true;
            version = answeredVersion;
            await SaveAsync(key, value, answeredVersion, Current);
        }
    }
}
