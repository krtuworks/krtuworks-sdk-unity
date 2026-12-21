#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Krtuworks.Internal
{
    /// <summary>
    /// Stats, achievements and leaderboard scores, the rules of krtuworks-sdk-js/src/progress.ts:
    /// progress is never lost and never counted twice. Every report is written to the store at once; per
    /// stat at most one op is in flight, frozen with its opId until it has an answer (sent again unchanged
    /// after a failure), and the rest waits folded behind it. Ops have no age limit and do not depend on the
    /// statistics choice.
    /// </summary>
    internal sealed class ProgressQueue : PlayerQueue, IBackoffQueue
    {
        static readonly Regex KeyPattern = new Regex("^[a-z][a-z0-9_.]{0,63}$");
        const double MaxValue = 1e15;
        const int MaxOps = 100;
        const int MaxDetailsBytes = 64;

        readonly Resolved opts;
        readonly IKrtuStore store;
        readonly Api api;
        readonly Func<string?> subject;
        Dictionary<string, string> kinds = new Dictionary<string, string>();
        bool kindsLoaded;
        Dictionary<string, BoardRule> boards = new Dictionary<string, BoardRule>();
        bool boardsLoaded;
        long notBefore;
        long backoffMs;
        readonly ProgressSettlement settlement = new ProgressSettlement();
        readonly QueueIsolation isolation = new QueueIsolation(MaxOps, true);
        internal List<ProgressRefusal> Refusals => settlement.Refusals;

        internal ProgressQueue(Resolved opts, IKrtuStore store, Api api, Func<string?> subject)
        {
            this.opts = opts;
            this.store = store;
            this.api = api;
            this.subject = subject;
        }

        static long NowMs => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        string Key(string owner) => $"krtu:{opts.ClientId}:progress:{owner}";
        string KindsKey => $"krtu:{opts.ClientId}:statKinds";
        string BoardsKey => $"krtu:{opts.ClientId}:boardRules";

        /// <summary>
        /// Folds what waits for one stat into as few values as its kind allows: SUM adds, MAX
        /// keeps the largest, MIN the smallest, LATEST the last. A stat whose kind is not known yet only folds
        /// its runs of increases; values to keep wait one by one, in order.
        /// </summary>
        internal static List<Contribution> Fold(IEnumerable<Contribution> pending, string? kind)
        {
            var output = new List<Contribution>();
            foreach (var c in pending)
            {
                var last = output.Count > 0 ? output[output.Count - 1] : null;
                if (last == null)
                {
                    output.Add(c.Copy());
                    continue;
                }
                if (kind == "SUM" || (kind == null && c.Op == "add" && last.Op == "add"))
                {
                    var sum = last.Value + c.Value;
                    if (Math.Abs(sum) < MaxValue)
                    {
                        last.Value = sum;
                        last.Op = "add";
                        continue;
                    }
                }
                else if (kind == "MAX")
                {
                    last.Value = Math.Max(last.Value, c.Value);
                    continue;
                }
                else if (kind == "MIN")
                {
                    last.Value = Math.Min(last.Value, c.Value);
                    continue;
                }
                else if (kind == "LATEST")
                {
                    last.Value = c.Value;
                    last.Op = c.Op;
                    continue;
                }
                output.Add(c.Copy());
            }
            return output;
        }

        static bool Better(string sortOrder, long a, long b) => sortOrder == "ASC" ? a < b : a > b;

        /// <summary>
        /// Folds what waits for one leaderboard once its rules are known: KEEP_BEST keeps the better score (DESC the larger, ASC
        /// the smaller; an equal one keeps the earlier), FORCE_UPDATE keeps the last. Unknown rules fold nothing (the order
        /// is kept), and a score that is the platform's own row never folds with another.
        /// </summary>
        internal static List<ScoreContribution> FoldScores(IEnumerable<ScoreContribution> pending, BoardRule? rule)
        {
            var output = new List<ScoreContribution>();
            foreach (var c in pending)
            {
                var last = output.Count > 0 ? output[output.Count - 1] : null;
                if (last != null && rule != null && !last.FromPlatform && !c.FromPlatform)
                {
                    if (rule.UploadMethod == "FORCE_UPDATE")
                    {
                        output[output.Count - 1] = c.Copy();
                        continue;
                    }
                    if (rule.UploadMethod == "KEEP_BEST" && (rule.SortOrder == "ASC" || rule.SortOrder == "DESC"))
                    {
                        if (Better(rule.SortOrder, c.Value, last.Value)) output[output.Count - 1] = c.Copy();
                        continue;
                    }
                }
                output.Add(c.Copy());
            }
            return output;
        }

        string? KindOf(string key) => kinds.TryGetValue(key, out var k) ? k : null;

        BoardRule? RuleOf(string key) => boards.TryGetValue(key, out var r) ? r : null;

        async Task<ProgressState> Load(string owner) => await Json.Get<ProgressState>(store, Key(owner)) ?? new ProgressState();

        async Task Save(string owner, ProgressState state)
        {
            foreach (var key in state.Stats.Where(s => s.Value.InFlight.Count == 0 && s.Value.Pending.Count == 0).Select(s => s.Key).ToList()) state.Stats.Remove(key);
            foreach (var key in state.Unlocks.Where(u => u.Value.InFlight.Count == 0 && !u.Value.Pending).Select(u => u.Key).ToList()) state.Unlocks.Remove(key);
            foreach (var key in state.Scores.Where(s => s.Value.InFlight.Count == 0 && s.Value.Pending.Count == 0).Select(s => s.Key).ToList()) state.Scores.Remove(key);
            if (state.Stats.Count > 0 || state.Unlocks.Count > 0 || state.Scores.Count > 0) await Json.Put(store, Key(owner), state);
            else await store.DeleteAsync(Key(owner));
        }

        async Task LoadKinds()
        {
            if (kindsLoaded) return;
            kinds = await Json.Get<Dictionary<string, string>>(store, KindsKey) ?? new Dictionary<string, string>();
            kindsLoaded = true;
        }

        /// <summary>Learns the stats' kinds (from `GET /v1/me/progress`): what waits folds tighter from now on.</summary>
        internal async Task LearnKindsAsync(IEnumerable<(string key, string kind)> stats)
        {
            await LoadKinds();
            foreach (var (key, kind) in stats) kinds[key] = kind;
            await Json.Put(store, KindsKey, kinds);
        }

        async Task LoadBoards()
        {
            if (boardsLoaded) return;
            boards = await Json.Get<Dictionary<string, BoardRule>>(store, BoardsKey) ?? new Dictionary<string, BoardRule>();
            boardsLoaded = true;
        }

        /// <summary>Learns the leaderboards' rules (from <c>GET /v1/me/leaderboards</c>): what waits for a board folds from now on.</summary>
        internal async Task LearnBoardsAsync(IEnumerable<(string key, string sortOrder, string? uploadMethod)> learned)
        {
            await LoadBoards();
            foreach (var (key, sortOrder, uploadMethod) in learned) boards[key] = new BoardRule { SortOrder = sortOrder, UploadMethod = uploadMethod };
            await Json.Put(store, BoardsKey, boards);
        }

        /// <summary>A score for a leaderboard: kept until the server has it, like a stat; the server rules (range, order, method) decide.</summary>
        internal async Task ReportScoreAsync(string key, long value, byte[]? details, bool fromPlatform)
        {
            if (!KeyPattern.IsMatch(key)) throw new ArgumentException($"\"{key}\" is not a leaderboard key (lowercase letters, digits, _ and ., at most 64)");
            if (Math.Abs((double)value) >= MaxValue) throw new ArgumentException("a score is a whole number below 10^15");
            if (details != null && (details.Length < 1 || details.Length > MaxDetailsBytes)) throw new ArgumentException($"a score's details are 1 to {MaxDetailsBytes} bytes");
            await LoadBoards();
            var owner = subject() ?? PlayerData.Anonymous;
            using (await Locks.Take(Key(owner), store))
            {
                var state = await Load(owner);
                if (!state.Scores.TryGetValue(key, out var entry)) state.Scores[key] = entry = new ScoreEntry();
                entry.Pending.Add(new ScoreContribution { Value = value, Details = details == null ? null : Convert.ToBase64String(details), FromPlatform = fromPlatform });
                entry.Pending = FoldScores(entry.Pending, RuleOf(key));
                await Save(owner, state);
            }
        }

        /// <param name="type">`add` (SUM increase) or `set` (MAX/MIN/LATEST value).</param>
        internal async Task ReportAsync(string type, string key, double value)
        {
            if (!KeyPattern.IsMatch(key)) throw new ArgumentException($"\"{key}\" is not a stat key (lowercase letters, digits, _ and ., at most 64)");
            if (double.IsNaN(value) || double.IsInfinity(value) || Math.Abs(value) >= MaxValue) throw new ArgumentException("a stat value is a finite number below 10^15");
            await LoadKinds();
            var owner = subject() ?? PlayerData.Anonymous;
            using (await Locks.Take(Key(owner), store))
            {
                var state = await Load(owner);
                if (!state.Stats.TryGetValue(key, out var entry)) state.Stats[key] = entry = new StatEntry();
                entry.Pending.Add(new Contribution { Op = type, Value = value });
                entry.Pending = Fold(entry.Pending, KindOf(key));
                await Save(owner, state);
            }
        }

        internal async Task UnlockAsync(string key)
        {
            if (!KeyPattern.IsMatch(key)) throw new ArgumentException($"\"{key}\" is not an achievement key");
            var owner = subject() ?? PlayerData.Anonymous;
            using (await Locks.Take(Key(owner), store))
            {
                var state = await Load(owner);
                if (!state.Unlocks.TryGetValue(key, out var entry)) state.Unlocks[key] = entry = new UnlockEntry();
                if (entry.InFlight.Count == 0) entry.Pending = true;
                await Save(owner, state);
            }
        }

        /// <summary>How many ops wait for `owner` (in flight or not yet frozen).</summary>
        internal async Task<int> WaitingAsync(string owner)
        {
            var state = await Load(owner);
            return state.Stats.Values.Sum(s => s.InFlight.Count + s.Pending.Count) + state.Unlocks.Values.Sum(u => u.InFlight.Count + (u.Pending ? 1 : 0))
                + state.Scores.Values.Sum(s => s.InFlight.Count + s.Pending.Count);
        }

        /// <summary>
        /// Moves `from`'s waiting progress to `to` (the first player after anon play, or a merge target).
        /// Everything that waits for `from` is first frozen into ops with ids and written back; only then do the
        /// ops move, and an op the target already holds is not added again. The target and the source are two
        /// writes: a move cut short between them (the app closed, the delete failed) and run again brings the
        /// same ids, so nothing is added twice. One the server already applied under the old account answers
        /// `duplicate` under the new one (the merge moved its receipt).
        /// </summary>
        public override async Task MoveAsync(string from, string to)
        {
            if (from == to) return;
            await LoadKinds();
            await LoadBoards();
            var first = string.CompareOrdinal(from, to) < 0 ? from : to;
            var second = first == from ? to : from;
            using (await Locks.Take(Key(first), store))
            using (await Locks.Take(Key(second), store))
            {
                var source = await Load(from);
                if (FreezeAll(source)) await Save(from, source);
                var target = await Load(to);
                foreach (var s in source.Stats)
                {
                    if (!target.Stats.TryGetValue(s.Key, out var t)) target.Stats[s.Key] = t = new StatEntry();
                    AddOps(t.InFlight, s.Value.InFlight);
                }
                foreach (var u in source.Unlocks)
                {
                    if (!target.Unlocks.TryGetValue(u.Key, out var t)) target.Unlocks[u.Key] = t = new UnlockEntry();
                    AddOps(t.InFlight, u.Value.InFlight);
                    if (t.InFlight.Count > 0) t.Pending = false;
                }
                foreach (var s in source.Scores)
                {
                    if (!target.Scores.TryGetValue(s.Key, out var t)) target.Scores[s.Key] = t = new ScoreEntry();
                    AddOps(t.InFlight, s.Value.InFlight);
                }
                await Save(to, target);
                await store.DeleteAsync(Key(from));
            }
        }

        /// <summary>Adds the ops the target does not hold yet (by opId).</summary>
        static void AddOps(List<FrozenOp> into, List<FrozenOp> ops)
        {
            foreach (var op in ops) if (!into.Any(held => held.OpId == op.OpId)) into.Add(op);
        }

        /// <summary>Freezes everything that waits in `state` into ops with ids (a move's first step); whether anything was.</summary>
        bool FreezeAll(ProgressState state)
        {
            var frozen = false;
            foreach (var s in state.Stats)
            {
                foreach (var c in Fold(s.Value.Pending, KindOf(s.Key))) s.Value.InFlight.Add(new FrozenOp { OpId = Ids.UuidV7(), Type = "stat", Key = s.Key, Value = c.Value });
                frozen |= s.Value.Pending.Count > 0;
                s.Value.Pending = new List<Contribution>();
            }
            foreach (var u in state.Unlocks)
            {
                if (u.Value.Pending && u.Value.InFlight.Count == 0) u.Value.InFlight.Add(new FrozenOp { OpId = Ids.UuidV7(), Type = "unlock", Key = u.Key });
                frozen |= u.Value.Pending;
                u.Value.Pending = false;
            }
            foreach (var s in state.Scores)
            {
                foreach (var c in FoldScores(s.Value.Pending, RuleOf(s.Key)))
                    s.Value.InFlight.Add(new FrozenOp { OpId = Ids.UuidV7(), Type = "score", Key = s.Key, Value = c.Value, Details = c.Details, FromPlatform = c.FromPlatform ? true : (bool?)null });
                frozen |= s.Value.Pending.Count > 0;
                s.Value.Pending = new List<ScoreContribution>();
            }
            return frozen;
        }

        /// <summary>Freezes the next op of every stat, achievement and leaderboard with none in flight; returns every op to send (not the `parked` ones).</summary>
        List<FrozenOp> Freeze(ProgressState state, HashSet<string> parked)
        {
            var ops = new List<FrozenOp>();
            foreach (var s in state.Stats)
            {
                if (s.Value.InFlight.Count == 0 && s.Value.Pending.Count > 0)
                {
                    s.Value.Pending = Fold(s.Value.Pending, KindOf(s.Key));
                    var next = s.Value.Pending[0];
                    s.Value.Pending.RemoveAt(0);
                    s.Value.InFlight.Add(new FrozenOp { OpId = Ids.UuidV7(), Type = "stat", Key = s.Key, Value = next.Value });
                }
                ops.AddRange(s.Value.InFlight);
            }
            foreach (var u in state.Unlocks)
            {
                if (u.Value.InFlight.Count == 0 && u.Value.Pending)
                {
                    u.Value.InFlight.Add(new FrozenOp { OpId = Ids.UuidV7(), Type = "unlock", Key = u.Key });
                    u.Value.Pending = false;
                }
                ops.AddRange(u.Value.InFlight);
            }
            foreach (var s in state.Scores)
            {
                if (s.Value.InFlight.Count == 0 && s.Value.Pending.Count > 0)
                {
                    s.Value.Pending = FoldScores(s.Value.Pending, RuleOf(s.Key));
                    var next = s.Value.Pending[0];
                    s.Value.Pending.RemoveAt(0);
                    s.Value.InFlight.Add(new FrozenOp { OpId = Ids.UuidV7(), Type = "score", Key = s.Key, Value = next.Value, Details = next.Details, FromPlatform = next.FromPlatform ? true : (bool?)null });
                }
                ops.AddRange(s.Value.InFlight);
            }
            return Choose(ops.Where(op => !parked.Contains(op.OpId) && !isolation.Held(op.OpId)).ToList());
        }

        /// <summary>The ops to send now: what the server refused alone goes after the rest of its stat, and no more than it takes at once.</summary>
        List<FrozenOp> Choose(List<FrozenOp> ops)
        {
            var late = new HashSet<string>(ops.Where(op => isolation.Suspected(op.OpId)).Select(op => $"{op.Type}:{op.Key}"));
            return ops.Where(op => !late.Contains($"{op.Type}:{op.Key}")).Concat(ops.Where(op => late.Contains($"{op.Type}:{op.Key}"))).Take(isolation.Limit).ToList();
        }

        /// <summary>
        /// Sends the signed-in player's ops until nothing waits or a send fails. Answers per op: applied and
        /// duplicate end the op; a refusal for good ends it too (and everything waiting for a stat or
        /// achievement or leaderboard that no longer exists); anything else keeps it frozen for the next flush. An op
        /// answered with a refusal that can lift (`module_disabled`, `app_suspended` …) stays queued and is not sent again within this flush.
        /// </summary>
        internal async Task<ProgressFlushResult> FlushAsync()
        {
            var owner = subject();
            var output = new ProgressFlushResult();
            if (owner == null)
            {
                output.StoppedBy = "signed_out";
                return output;
            }
            if (NowMs < notBefore)
            {
                output.StoppedBy = "waiting";
                return output;
            }
            await LoadKinds();
            await LoadBoards();
            var parked = new ProgressSettlement.Parked();
            for (var round = 0; round < 50; round++)
            {
                var ops = await FreezeAsync(owner, parked.Ids);
                if (ops.Count == 0)
                {
                    if (parked.Ids.Count > 0) output.StoppedBy = parked.By;
                    return output;
                }
                var (answer, again) = await SendAsync(owner, ops, parked, output);
                if (again) continue;
                if (answer == null) return output;
                var (settled, held) = await SettleAsync(owner, answer, parked, output);
                if (settled == 0 && held == 0)
                {
                    // An answer that settles none of the ops sent: keep them frozen and try again later.
                    output.StoppedBy = "unanswered";
                    return output;
                }
            }
            return output;
        }

        async Task<List<FrozenOp>> FreezeAsync(string owner, HashSet<string> parked)
        {
            using (await Locks.Take(Key(owner), store))
            {
                var state = await Load(owner);
                var ops = Freeze(state, parked);
                await Save(owner, state);
                return ops;
            }
        }

        /// <summary>The frozen ops in one call. Null when it failed (the output says why): every op stays frozen, a refusal that can lift or a failure of the token only sets the wait.</summary>
        async Task<(Answer? Answer, bool Again)> SendAsync(string owner, List<FrozenOp> ops, ProgressSettlement.Parked parked, ProgressFlushResult output)
        {
            try
            {
                var answer = await api.PlayerAsync("/v1/me/progress", new PlayerCall
                {
                    Method = "POST",
                    Json = new JObject { ["platform"] = opts.Platform, ["build"] = opts.Build, ["ops"] = JArray.FromObject(ops) },
                    Owner = owner,
                });
                isolation.Served(ops.Select(op => op.OpId));
                backoffMs = 0;
                return (answer, false);
            }
            catch (KrtuworksException err)
            {
                if (err.Status == 500 && !err.AuthLayer && !err.Waiting)
                {
                    // An error of the server's own: send fewer at once, send what it refused alone last, give that up only when it keeps taking the others.
                    var verdict = isolation.Refused(ops.Select(op => op.OpId).ToList());
                    if (verdict == Refusal.Park)
                    {
                        parked.Ids.Add(ops[0].OpId);
                        parked.By ??= err.Code;
                    }
                    if (verdict != Refusal.Retry) return (null, true);
                }
                notBefore = NowMs + Retry.DelayMs(err, ref backoffMs);
                output.StoppedBy = err.Code;
                return (null, false);
            }
        }

        /// <summary>The answer's verdict on each op sent; how many it settled and how many it parked.</summary>
        async Task<(int Settled, int Held)> SettleAsync(string owner, Answer answer, ProgressSettlement.Parked parked, ProgressFlushResult output)
        {
            using (await Locks.Take(Key(owner), store))
            {
                var state = await Load(owner);
                var counts = settlement.Settle(state, answer.Json?["results"] as JArray ?? new JArray(), parked, output);
                await Save(owner, state);
                return counts;
            }
        }

        /// <summary>The player's account is gone: what waited for it is dropped.</summary>
        public override async Task DropAsync(string owner)
        {
            using (await Locks.Take(Key(owner), store)) await store.DeleteAsync(Key(owner));
        }

        public void ResetBackoff()
        {
            isolation.Release();
            notBefore = 0;
            backoffMs = 0;
        }
    }
}
