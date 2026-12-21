#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Krtuworks.Internal;
using Newtonsoft.Json.Linq;

namespace Krtuworks
{
    /// <summary>
    /// The session's platform account (Steam) and what is mirrored with it: achievements and stats, scores, and the cloud saves.
    /// Everything here runs only while the session's platform account is mirrored for the player.
    /// </summary>
    internal sealed class PlatformMirror : PlayerData
    {
        readonly Resolved options;
        readonly Api api;
        readonly IKrtuStore store;
        readonly SessionKeeper sessions;
        readonly RemoteConfig config;
        readonly IPlatformServices? platform;
        readonly StatMirror? statMirror;
        readonly CloudMirror? cloudMirror;
        readonly LeaderboardImport? leaderboardImport;
        readonly ProgressApi progressApi;
        readonly ProgressQueue progress;
        readonly LeaderboardReads leaderboards;
        readonly Func<string?> subject;
        readonly Action scheduleFlush;
        readonly Action<PlatformLink> notice;
        bool synced;

        /// <param name="notice">The game is told of an account the player should hear about (waiting for their answer, a third one, another Krtuworks ID's).</param>
        internal PlatformMirror(Resolved options, Api api, IKrtuStore store, SessionKeeper sessions, RemoteConfig config, IPlatformServices? platform, StatMirror? statMirror,
            CloudMirror? cloudMirror, LeaderboardImport? leaderboardImport, ProgressApi progressApi, ProgressQueue progress, LeaderboardReads leaderboards,
            Func<string?> subject, Action scheduleFlush, Action<PlatformLink> notice)
        {
            this.options = options;
            this.api = api;
            this.store = store;
            this.sessions = sessions;
            this.config = config;
            this.platform = platform;
            this.statMirror = statMirror;
            this.cloudMirror = cloudMirror;
            this.leaderboardImport = leaderboardImport;
            this.progressApi = progressApi;
            this.progress = progress;
            this.leaderboards = leaderboards;
            this.subject = subject;
            this.scheduleFlush = scheduleFlush;
            this.notice = notice;
        }

        /// <summary>The session proved a platform account this player mirrors with: the platform may be written to.</summary>
        internal static bool IsMirroring(SessionInfo? session) => session?.PlatformLink?.State == "ACTIVE";

        /// <summary>The next player's achievements line up again.</summary>
        internal void Forget() => synced = false;

        /// <summary>The account is gone: what the platform mirrors kept for it goes (the cloud agreements and the imported leaderboard rows).</summary>
        internal override async Task DeleteAsync(string owner)
        {
            await Erasing.AllAsync(
                () => cloudMirror != null ? cloudMirror.DeleteAsync(owner) : Task.CompletedTask,
                () => leaderboardImport != null ? leaderboardImport.DeleteAsync(owner) : Task.CompletedTask);
        }

        /// <summary>The stats the server just gave values to, set on the platform (the server's value, never an increase).</summary>
        internal async Task MirrorStats(Dictionary<string, double> values)
        {
            if (statMirror == null || values.Count == 0 || !IsMirroring(sessions.Session)) return;
            var ids = await Json.Get<Dictionary<string, StatPlatformId>>(store, progressApi.StatIdsKey);
            if (ids == null) return;
            foreach (var pair in values)
                if (ids.TryGetValue(pair.Key, out var stat)) await statMirror.SetAsync(stat, pair.Value);
            await statMirror.StoreAsync(false);
        }

        /// <summary>
        /// The session's platform account: mirrored, the achievements line up once per player and launch; waiting for the
        /// player's answer, a third account or another Krtuworks ID's, the game is told. None of those, a refused
        /// one or none proved mirrors nothing, so nothing is sent.
        /// </summary>
        internal async Task SettleLinkAsync()
        {
            var link = sessions.Session?.PlatformLink;
            if (link != null && (link.State == "PENDING_CONSENT" || link.State == "LIMIT" || link.State == "MISMATCH"))
            {
                notice(link);
                return;
            }
            if (link?.State != "ACTIVE" || synced) return;
            synced = true;
            await LineUpAsync();
        }

        async Task LineUpAsync()
        {
            await Background.Quietly(SyncAchievementsAsync());
            await MirrorFilesAsync(null);
            await Background.Quietly(ImportScoresAsync());
        }

        /// <summary>
        /// Brings the player's own row of each platform leaderboard that takes it in (a Steam name, import on) in as a score,
        /// once per board and platform account. Only with the session's platform account mirrored; the platform is only read.
        /// </summary>
        async Task ImportScoresAsync()
        {
            var link = sessions.Session?.PlatformLink;
            var owner = subject();
            if (leaderboardImport == null || link?.State != "ACTIVE" || owner == null || !config.ModuleOn("leaderboards")) return;
            var boards = await leaderboards.GetAsync(null);
            if (await leaderboardImport.RunAsync(owner, link.Platform, link.PlatformAccountId, boards, (key, score) => progress.ReportScoreAsync(key, score, null, true)) > 0) scheduleFlush();
        }

        /// <summary>
        /// The platform's cloud lines up with the mirrored slots (all of them, or one after a save): only while the
        /// session's platform account is mirrored for this player and the cloudSave module is on.
        /// </summary>
        internal async Task MirrorFilesAsync(string? slot)
        {
            var session = sessions.Session;
            var owner = subject();
            if (cloudMirror == null || session?.PlatformLink?.State != "ACTIVE" || owner == null || !config.ModuleOn("cloudSave")) return;
            await Background.Quietly(cloudMirror.SyncAsync(owner, session.PlatformLink.PlatformAccountId, session.Id, slot));
        }

        /// <summary>The player chose between a slot's two versions: the kept one goes to the platform's cloud too.</summary>
        internal async Task AfterChoiceAsync(string slot)
        {
            var session = sessions.Session;
            var owner = subject();
            if (cloudMirror != null && session?.PlatformLink?.State == "ACTIVE" && owner != null && config.ModuleOn("cloudSave"))
                await Background.Quietly(cloudMirror.AfterChoiceAsync(owner, session.PlatformLink.PlatformAccountId, session.Id, slot));
        }

        internal async Task<(List<string> UnlockedHere, List<string> ToPlatform, List<string> ToClear, List<string> StatsImported, List<string> StatsToPlatform)> SyncAchievementsAsync()
        {
            if (platform == null) throw new InvalidOperationException("No platform services were given (or this is not a game)");
            var session = sessions.Session ?? (options.Sessions && config.ModuleOn("sessions") ? await sessions.OpenAsync() : null);
            var unlocked = await platform.UnlockedAchievementsAsync();
            var body = new JObject { ["platform"] = options.Platform, ["build"] = options.Build, ["unlocked"] = new JArray(unlocked.ToArray()) };
            var statIds = new Dictionary<string, StatPlatformId>();
            if (statMirror != null)
            {
                await progressApi.GetProgressAsync();
                statIds = await Json.Get<Dictionary<string, StatPlatformId>>(store, progressApi.StatIdsKey) ?? statIds;
                body["stats"] = await HeldStatsAsync(statIds);
            }
            if (session != null) body["sessionId"] = session.Id;
            var answer = await api.PlayerAsync("/v1/me/progress/platform-sync", new PlayerCall { Method = "POST", Json = body });
            List<string> Ids(string name) => (answer.Json?[name] as JArray ?? new JArray()).Select(v => (string?)v ?? "").ToList();
            var here = Ids("unlockedHere");
            var there = Ids("toPlatform");
            var clear = Ids("toClear");
            var imported = Ids("statsImported");
            foreach (var id in there) await Background.Quietly(platform.UnlockAchievementAsync(id));
            foreach (var id in clear) await Background.Quietly(platform.ClearAchievementAsync(id));
            var statsThere = statMirror != null ? await SetServerStatsAsync(statIds, answer.Json?["statsToPlatform"] as JArray ?? new JArray()) : new List<string>();
            return (here, there, clear, imported, statsThere);
        }

        /// <summary>The stats the platform holds, as the server takes them in.</summary>
        async Task<JArray> HeldStatsAsync(Dictionary<string, StatPlatformId> statIds)
        {
            var held = new JArray();
            foreach (var stat in statIds.Values)
            {
                var value = await statMirror!.ReadAsync(stat);
                if (value.HasValue) held.Add(new JObject { ["id"] = stat.Id, ["value"] = value.Value });
            }
            return held;
        }

        /// <summary>The values the server names for the platform's stats, set and stored at once; the ids that were set.</summary>
        async Task<List<string>> SetServerStatsAsync(Dictionary<string, StatPlatformId> statIds, JArray items)
        {
            var statsThere = new List<string>();
            var byId = statIds.Values.ToDictionary(st => st.Id);
            foreach (var item in items)
            {
                var id = (string?)item["id"] ?? "";
                if (!byId.TryGetValue(id, out var stat) || (item["value"]?.Type != JTokenType.Integer && item["value"]?.Type != JTokenType.Float)) continue;
                await Background.Quietly(statMirror!.SetAsync(stat, (double)item["value"]!));
                statsThere.Add(id);
            }
            await Background.Quietly(statMirror!.StoreAsync(true));
            return statsThere;
        }

        internal async Task<PlatformLink> AnswerConsentAsync(bool allow)
        {
            var session = sessions.Session;
            var link = session?.PlatformLink;
            if (session == null || link == null || link.State != "PENDING_CONSENT")
                throw new KrtuworksException("consent_not_pending", "No Steam account is waiting for the player's answer in this session.");
            var answer = await api.PlayerAsync("/v1/me/platform-links/consent", new PlayerCall
            {
                Method = "POST",
                Json = new JObject { ["platform"] = link.Platform, ["platformAccountId"] = link.PlatformAccountId, ["allow"] = allow, ["sessionId"] = session.Id },
            });
            var after = SessionKeeper.LinkOf(answer.Json?["platformLink"]) ?? throw new KrtuworksException("unknown", "The server's answer carried no platform link.");
            session.PlatformLink = after;
            if (after.State == "ACTIVE" && platform != null)
            {
                synced = true;
                await LineUpAsync();
            }
            return after;
        }
    }
}
