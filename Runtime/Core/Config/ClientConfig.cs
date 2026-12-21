#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Krtuworks.Internal;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Krtuworks
{
    /// <summary>
    /// The app's remote settings as the player sees them: the config, the owner's gates, the module switches, the player's A/B groups
    /// and the server's status, and what the sessions switch does when the config changes.
    /// </summary>
    internal sealed class ClientConfig
    {
        /// <summary><see cref="KrtuworksClient.State"/> when the SDK is ready.</summary>
        internal const string StateReady = "ready";
        /// <summary>The app asks for the server on the very first launch, there is no player yet, and the server could not be reached.</summary>
        internal const string StateFirstLaunchOffline = "first_launch_offline";

        readonly Resolved options;
        readonly RemoteConfig config;
        readonly Api api;
        readonly Func<string?> subject;
        readonly SessionKeeper sessions;
        readonly CancellationToken stopping;
        readonly Action<bool> announcementsRead;
        readonly Action crashSettingsChanged;
        Dictionary<string, JToken?> experiments = new Dictionary<string, JToken?>();

        /// <param name="announcementsRead">The announcements module's state as a config read named it.</param>
        /// <param name="crashSettingsChanged">The crash reports follow the config's settings.</param>
        internal ClientConfig(Resolved options, RemoteConfig config, Api api, Func<string?> subject, SessionKeeper sessions, CancellationToken stopping,
            Action<bool> announcementsRead, Action crashSettingsChanged)
        {
            this.options = options;
            this.config = config;
            this.api = api;
            this.subject = subject;
            this.sessions = sessions;
            this.stopping = stopping;
            this.announcementsRead = announcementsRead;
            this.crashSettingsChanged = crashSettingsChanged;
        }

        internal string State { get; set; } = StateReady;

        internal async Task RefreshAsync()
        {
            await config.RefreshAsync();
            State = StateReady;
            announcementsRead(config.ModuleOn("announcements"));
            crashSettingsChanged();
            await ApplySessionsSwitchAsync();
        }

        /// <summary>The sessions switch as the config has it now, with no new build: on opens the player's session, off ends it.</summary>
        async Task ApplySessionsSwitchAsync()
        {
            if (!options.Sessions || stopping.IsCancellationRequested) return;
            var on = sessions.Wanted();
            // A failed open is asked again by the tick once its wait is over.
            if (on && subject() != null && sessions.Session == null && !sessions.OpenFailed) await Background.Quietly(sessions.OpenAsync());
            // Off ends the session, and also an open still on its way and a retry waiting: nothing opens or beats after it.
            else if (!on) await sessions.EndAsync();
        }

        /// <summary>The owner's gates for this build: maintenance, a newer minimum version, a switch.</summary>
        internal Gate GetGate()
        {
            var maintenance = config.Get("maintenance") as JObject;
            var minVersion = config.Get("minVersion");
            return new Gate
            {
                Maintenance = maintenance?["enabled"]?.Type == JTokenType.Boolean && (bool)maintenance["enabled"]!,
                MaintenanceMessage = maintenance?["message"]?.Type == JTokenType.String ? (string?)maintenance["message"] : null,
                UpdateRequired = minVersion?.Type == JTokenType.String && RemoteConfig.OlderThan(options.Build, (string)minVersion!),
                SwitchedOff = config.SwitchForBuild(),
            };
        }

        /// <summary>A gate screen comes before any announcement: an update, maintenance, the build switched off, a first launch offline.</summary>
        internal bool GateClosed()
        {
            var gate = GetGate();
            return gate.UpdateRequired || gate.Maintenance || gate.SwitchedOff?.Mode == "ALL" || State == StateFirstLaunchOffline;
        }

        internal async Task<List<Experiment>> RefreshExperimentsAsync()
        {
            var player = subject();
            var answer = await api.PlayerAsync("/v1/me/experiments", new PlayerCall());
            var list = (answer.Json?["experiments"] as JArray)?.ToObject<List<Experiment>>() ?? new List<Experiment>();
            // Another player came in while the answer was on its way: their groups are not these.
            if (subject() == player) experiments = list.ToDictionary(e => e.ConfigKey, e => e.Value);
            return list;
        }

        /// <summary>The next player starts from the app's own values.</summary>
        internal void ForgetExperiments() => experiments = new Dictionary<string, JToken?>();

        internal JToken? Value(string key) => config.ModuleOn("abTests") && experiments.TryGetValue(key, out var value) ? value : config.Get(key);

        internal T Value<T>(string key, T fallback)
        {
            var token = Value(key);
            if (token == null || token.Type == JTokenType.Null) return fallback;
            try { return token.ToObject<T>()!; }
            catch (Exception e) when (e is JsonException || e is ArgumentException || e is FormatException || e is InvalidCastException) { return fallback; }
        }

        internal async Task<JObject> GetStatusAsync()
        {
            var answer = await api.PlayerAsync("/v1/me/status", new PlayerCall { Query = new Dictionary<string, string?> { ["platform"] = options.Platform } });
            return answer.Json ?? new JObject();
        }
    }
}
