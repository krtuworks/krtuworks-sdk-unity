#nullable enable
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace Krtuworks.Internal
{
    /// <summary>What the server's answer to a batch of progress ops means for each op: settled and applied, refused (kept for the game's diagnostics), or parked for a wait that can lift.</summary>
    internal sealed class ProgressSettlement
    {
        /// <summary>Refusals that say the stat, achievement or leaderboard itself is gone: what waits for it goes too.</summary>
        static readonly HashSet<string> KeyGone = new HashSet<string> { "unknown_stat", "stat_retired", "unknown_achievement", "achievement_retired", "unknown_leaderboard", "leaderboard_retired" };
        /// <summary>Refusals kept for the game's diagnostics: the newest ones.</summary>
        const int RefusalsKept = 100;

        internal readonly List<ProgressRefusal> Refusals = new List<ProgressRefusal>();

        /// <summary>The ops the server refused to take for now (a wait, not a verdict): not sent again in this flush.</summary>
        internal sealed class Parked
        {
            internal readonly HashSet<string> Ids = new HashSet<string>();
            internal string? By;
        }

        /// <summary>Settles the ops of `results` in `state` (the caller holds the player's lock and saves it); how many it settled and how many it parked.</summary>
        internal (int Settled, int Held) Settle(ProgressState state, JArray results, Parked parked, ProgressFlushResult output)
        {
            var settled = 0;
            var held = 0;
            foreach (var r in results)
            {
                var opId = (string?)r["opId"];
                var frozen = opId == null ? null : FrozenIn(state, opId);
                if (frozen == null) continue;
                var inFlight = InFlightOf(state, frozen.Type, frozen.Key)!;
                if ((string?)r["status"] == "rejected" && KrtuworksException.WaitingCodes.Contains((string?)r["code"] ?? ""))
                {
                    parked.Ids.Add(opId!);
                    parked.By ??= (string?)r["code"];
                    held++;
                    continue;
                }
                inFlight.RemoveAll(op => op.OpId == opId);
                settled++;
                if ((string?)r["status"] == "rejected") Refuse(state, frozen, (string?)r["code"] ?? "rejected");
                else Apply(frozen, r, output);
            }
            return (settled, held);
        }

        /// <summary>Matched by opId: a refusal carries no `type`, and op_id_reused no `key` either.</summary>
        static FrozenOp? FrozenIn(ProgressState state, string opId) =>
            state.Stats.Values.SelectMany(e => e.InFlight).Concat(state.Unlocks.Values.SelectMany(e => e.InFlight)).Concat(state.Scores.Values.SelectMany(e => e.InFlight)).FirstOrDefault(op => op.OpId == opId);

        internal static List<FrozenOp>? InFlightOf(ProgressState state, string type, string key)
        {
            if (type == "unlock") return state.Unlocks.TryGetValue(key, out var u) ? u.InFlight : null;
            if (type == "score") return state.Scores.TryGetValue(key, out var sc) ? sc.InFlight : null;
            return state.Stats.TryGetValue(key, out var s) ? s.InFlight : null;
        }

        void Refuse(ProgressState state, FrozenOp frozen, string code)
        {
            Refusals.Add(new ProgressRefusal { Type = frozen.Type, Key = frozen.Key, Code = code });
            if (Refusals.Count > RefusalsKept) Refusals.RemoveAt(0);
            if (!KeyGone.Contains(code)) return;
            if (frozen.Type == "unlock") state.Unlocks.Remove(frozen.Key);
            else if (frozen.Type == "score") state.Scores.Remove(frozen.Key);
            else state.Stats.Remove(frozen.Key);
        }

        static void Apply(FrozenOp frozen, JToken r, ProgressFlushResult output)
        {
            output.Applied++;
            if (frozen.Type == "stat" && (r["value"]?.Type == JTokenType.Integer || r["value"]?.Type == JTokenType.Float)) output.Values[frozen.Key] = (double)r["value"]!;
            if (frozen.Type == "score" && (r["score"]?.Type == JTokenType.Integer || r["score"]?.Type == JTokenType.Float)) output.Scores[frozen.Key] = (long)r["score"]!;
        }
    }
}
