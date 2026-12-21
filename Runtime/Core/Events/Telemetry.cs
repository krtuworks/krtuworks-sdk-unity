#nullable enable
using System;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Krtuworks.Internal;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Krtuworks
{
    /// <summary>What the app tells about play: events, levels and deaths, positions, errors and the log line of the next report.</summary>
    internal sealed class Telemetry
    {
        static readonly Regex EventType = new Regex("^[a-z][a-z0-9_]{0,63}$");

        readonly Resolved options;
        readonly EventQueue events;
        readonly BugReports bugs;
        readonly CrashReports crashes;
        readonly SessionKeeper sessions;
        readonly RemoteConfig config;
        readonly ProgressionTracker levels;
        readonly PositionSampler positions;
        readonly PresenceKeeper presence;
        readonly StatsConsent consent;

        internal Telemetry(Resolved options, EventQueue events, BugReports bugs, CrashReports crashes, SessionKeeper sessions, RemoteConfig config, ProgressionTracker levels,
            PositionSampler positions, PresenceKeeper presence, StatsConsent consent)
        {
            this.options = options;
            this.events = events;
            this.bugs = bugs;
            this.crashes = crashes;
            this.sessions = sessions;
            this.config = config;
            this.levels = levels;
            this.positions = positions;
            this.presence = presence;
            this.consent = consent;
        }

        static JObject? DataOf(object? data) => data switch
        {
            null => null,
            JObject j => j,
            _ => JObject.FromObject(data, JsonSerializer.Create(Json.Settings)),
        };

        /// <summary>
        /// Records an event (a ready-made family like `screen_view` or `economy`, or the app's own type).
        /// Nothing is made when its module is off, the owner switched this build's telemetry off, or the
        /// player turned statistics off. Returns whether the event was kept.
        /// </summary>
        internal bool Track(string type, object? data, EventPosition? position, int? schemaVersion)
        {
            if (!EventType.IsMatch(type)) throw new ArgumentException($"\"{type}\" is not an event type (a lowercase letter, then lowercase letters, digits and _; at most 64)");
            if (!TelemetryAllowed(Modules.Of(type))) return false;
            var json = DataOf(data);
            var made = events.Add(type, json != null && json.Count > 0 ? json : null, position, sessions.Session?.Id, schemaVersion);
            bugs.NoteEvent(made);
            crashes.NoteEvent(made);
            return true;
        }

        bool TelemetryAllowed(string module) => !consent.OptedOut && config.SwitchForBuild() == null && config.ModuleOn(module);

        internal async Task LevelStartAsync(LevelRef level)
        {
            if (!options.Game) return;
            await levels.StartAsync(level);
            presence.ReapplyAuto(true);
        }

        internal void LevelFinish(string how, double? score)
        {
            if (options.Game) levels.Finish(how, score);
        }

        internal void LevelCheckpoint(string name)
        {
            if (options.Game) levels.Checkpoint(name);
        }

        internal Task LevelRestartAsync() => options.Game ? levels.RestartAsync() : Task.CompletedTask;

        /// <summary>A death, counted toward the level in play and told with its place. Games only: false in an app.</summary>
        internal bool Death(string cause, string? enemy, EventPosition? position)
        {
            if (!options.Game) return false;
            var place = levels.NoteDeath();
            var data = new JObject { ["cause"] = cause };
            if (enemy != null) data["enemy"] = enemy;
            if (!string.IsNullOrEmpty(place?.World)) data["world"] = place!.World;
            if (!string.IsNullOrEmpty(place?.Level)) data["level"] = place!.Level;
            return Track("death", data, position, null);
        }

        /// <summary>
        /// Where the player is now; at most one `position_sample` goes out per <see cref="KrtuworksOptions.PositionSampleSeconds"/> of
        /// active play, carrying the seconds since the one before, with the level in play. Games only, with the positions module on.
        /// </summary>
        internal bool SamplePosition(EventPosition position)
        {
            if (!options.Game) return false;
            if (position == null || (position.Space != "world" && position.Space != "screen") || string.IsNullOrEmpty(position.Area))
                throw new ArgumentException("position is {Space: world|screen, Area, X, Y, Z?}");
            if (!IsFinite(position.X) || !IsFinite(position.Y) || !IsFinite(position.Z ?? 0)) throw new ArgumentException("position X, Y and Z are finite numbers");
            var seconds = positions.Due(sessions.ActiveSeconds);
            if (seconds == null) return false;
            var place = levels.InPlay;
            var data = new JObject { ["seconds"] = seconds.Value };
            if (!string.IsNullOrEmpty(place?.World)) data["world"] = place!.World;
            if (!string.IsNullOrEmpty(place?.Level)) data["level"] = place!.Level;
            return Track("position_sample", data, position, null);
        }

        static bool IsFinite(double n) => !double.IsNaN(n) && !double.IsInfinity(n);

        internal bool Error(string message, string kind, string? fingerprint, bool handled)
        {
            bugs.Log($"error {message}");
            crashes.Log($"error {message}");
            var place = levels.InPlay;
            var data = new JObject { ["kind"] = kind, ["message"] = TextLimits.Clip(message, 500), ["handled"] = handled };
            if (fingerprint != null) data["fingerprint"] = TextLimits.Clip(fingerprint, 100);
            if (!string.IsNullOrEmpty(place?.World)) data["world"] = place!.World;
            if (!string.IsNullOrEmpty(place?.Level)) data["level"] = place!.Level;
            return Track("error", data, null, null);
        }

        /// <summary>A line for the log of the next bug or crash report.</summary>
        internal void Log(string message)
        {
            bugs.Log(message);
            crashes.Log(message);
        }

        /// <summary>The level in play as a label (`world/level/part`), or null.</summary>
        internal string? LevelLabel()
        {
            var place = levels.InPlay;
            return place == null ? null : string.Join("/", new[] { place.World, place.Level, place.Part }.Where(x => !string.IsNullOrEmpty(x)));
        }
    }
}
