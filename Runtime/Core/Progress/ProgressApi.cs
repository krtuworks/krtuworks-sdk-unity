#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Krtuworks.Internal;

namespace Krtuworks
{
    /// <summary>The player's stats and achievements: reported (kept on the device until the server has them), read, and mirrored to the platform's own achievement when its id is known.</summary>
    internal sealed class ProgressApi
    {
        readonly Resolved options;
        readonly Api api;
        readonly IKrtuStore store;
        readonly ProgressQueue progress;
        readonly SessionKeeper sessions;
        readonly IPlatformServices? platform;
        readonly Action scheduleFlush;
        readonly Func<string, Task> remind;

        /// <param name="scheduleFlush">What was reported is sent soon.</param>
        /// <param name="remind">A guest's reminder to link a Krtuworks ID, for a reason.</param>
        internal ProgressApi(Resolved options, Api api, IKrtuStore store, ProgressQueue progress, SessionKeeper sessions, IPlatformServices? platform, Action scheduleFlush, Func<string, Task> remind)
        {
            this.options = options;
            this.api = api;
            this.store = store;
            this.progress = progress;
            this.sessions = sessions;
            this.platform = platform;
            this.scheduleFlush = scheduleFlush;
            this.remind = remind;
        }

        internal string PlatformIdsKey => $"krtu:{options.ClientId}:platformIds:{options.Platform}";

        internal string StatIdsKey => $"krtu:{options.ClientId}:statIds:{options.Platform}";

        internal async Task IncrementStatAsync(string key, double by)
        {
            await progress.ReportAsync("add", key, by);
            scheduleFlush();
        }

        internal async Task SetStatAsync(string key, double value)
        {
            await progress.ReportAsync("set", key, value);
            scheduleFlush();
        }

        internal async Task SubmitScoreAsync(string key, long value, byte[]? details)
        {
            await progress.ReportScoreAsync(key, value, details, false);
            scheduleFlush();
        }

        internal async Task UnlockAchievementAsync(string key)
        {
            await progress.UnlockAsync(key);
            scheduleFlush();
            if (platform != null && PlatformMirror.IsMirroring(sessions.Session))
            {
                var ids = await Json.Get<Dictionary<string, string>>(store, PlatformIdsKey);
                if (ids != null && ids.TryGetValue(key, out var platformId)) await Background.Quietly(platform.UnlockAchievementAsync(platformId));
            }
            await Background.Quietly(remind("first_achievement"));
        }

        internal async Task<ProgressView> GetProgressAsync()
        {
            var answer = await api.PlayerAsync("/v1/me/progress", new PlayerCall { Query = new Dictionary<string, string?> { ["locale"] = options.Locale } });
            var view = answer.Json?.ToObject<ProgressView>() ?? new ProgressView();
            await progress.LearnKindsAsync(view.Stats.Select(s => (s.Key, s.Kind)));
            var ids = view.Achievements.Where(a => a.PlatformIds.ContainsKey(options.Platform)).ToDictionary(a => a.Key, a => a.PlatformIds[options.Platform]);
            await Json.Put(store, PlatformIdsKey, ids);
            var statIds = view.Stats.Where(st => st.PlatformIds.ContainsKey(options.Platform))
                .ToDictionary(st => st.Key, st => new StatPlatformId { Id = st.PlatformIds[options.Platform], Type = st.ValueType == "integer" ? "INT" : "FLOAT" });
            await Json.Put(store, StatIdsKey, statIds);
            return view;
        }
    }
}
