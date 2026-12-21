#nullable enable
using Krtuworks.Internal;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace Krtuworks
{
    /// <summary>The app's leaderboards: the boards with the player's score and rank, a page of one in its order, its finished periods.</summary>
    internal sealed class LeaderboardReads
    {
        readonly Resolved options;
        readonly Api api;
        readonly RemoteConfig config;
        readonly ProgressQueue progress;

        internal LeaderboardReads(Resolved options, Api api, RemoteConfig config, ProgressQueue progress)
        {
            this.options = options;
            this.api = api;
            this.config = config;
            this.progress = progress;
        }

        internal async Task<List<LeaderboardView>> GetAsync(string? locale)
        {
            Require();
            var answer = await api.PlayerAsync("/v1/me/leaderboards", new PlayerCall { Query = new Dictionary<string, string?> { ["locale"] = locale ?? options.Locale } });
            var boards = (answer.Json?["leaderboards"] as JArray ?? new JArray()).Select(b => b.ToObject<LeaderboardView>() ?? new LeaderboardView()).ToList();
            await progress.LearnBoardsAsync(boards.Select(b => (b.Key, b.SortOrder, b.UploadMethod)));
            return boards;
        }

        internal async Task<LeaderboardEntries> EntriesAsync(string key, string scope, int limit, int offset, string? period)
        {
            if (period != null && period.Length == 0) throw new ArgumentException("period is the key of a finished period, or null");
            if (scope != "global" && scope != "around") throw new ArgumentException("scope is global or around");
            if (limit < 1 || limit > 100) throw new ArgumentException("limit is 1 to 100");
            if (offset < 0 || (scope == "around" && offset != 0)) throw new ArgumentException("offset is 0 or more, and 0 for around");
            Require();
            var answer = await api.PlayerAsync($"/v1/leaderboards/{Uri.EscapeDataString(key)}/entries", new PlayerCall
            {
                Query = new Dictionary<string, string?> { ["scope"] = scope, ["limit"] = limit.ToString(), ["offset"] = offset.ToString(), ["period"] = period },
            });
            return answer.Json?.ToObject<LeaderboardEntries>() ?? new LeaderboardEntries();
        }

        internal async Task<LeaderboardPeriods> PeriodsAsync(string key, int limit, int offset)
        {
            if (limit < 1 || limit > 100) throw new ArgumentException("limit is 1 to 100");
            if (offset < 0) throw new ArgumentException("offset is 0 or more");
            Require();
            var answer = await api.PlayerAsync($"/v1/leaderboards/{Uri.EscapeDataString(key)}/periods", new PlayerCall
            {
                Query = new Dictionary<string, string?> { ["limit"] = limit.ToString(), ["offset"] = offset.ToString() },
            });
            return answer.Json?.ToObject<LeaderboardPeriods>() ?? new LeaderboardPeriods();
        }

        void Require()
        {
            if (!config.ModuleOn("leaderboards")) throw new KrtuworksException("module_disabled", "Leaderboards are off in this app.", 403);
        }
    }
}
