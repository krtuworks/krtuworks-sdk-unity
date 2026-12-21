#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Krtuworks.Internal
{
    /// <summary>The player's crash issues and which fixes the game has been told of; one look at a time.</summary>
    internal sealed class CrashFixedNotes
    {
        readonly Resolved opts;
        readonly Api api;
        readonly Func<string?> subject;
        /// <summary>Tells the game a fix; false when no one listens (the fix then waits for the next look).</summary>
        readonly Func<CrashIssueView, bool> fixedTold;
        readonly ToldFixes told;

        internal CrashFixedNotes(Resolved opts, IKrtuStore store, Api api, Func<string?> subject, Func<CrashIssueView, bool> fixedTold)
        {
            this.opts = opts;
            this.api = api;
            this.subject = subject;
            this.fixedTold = fixedTold;
            told = new ToldFixes(store, Key);
        }

        string Key(string who) => $"krtu:{opts.ClientId}:crashesFixed:{who}";

        /// <summary>This device keeps a record of the player's fixes once a crash of theirs is known here (a report made, a launch that ended in front of them): its fixes are then told.</summary>
        internal Task KeepRecordAsync(string who) => who == PlayerData.Anonymous ? Task.CompletedTask : told.KeepRecordAsync(who);

        internal Task ForgetAsync(string who) => told.DropAsync(who);

        /// <summary>The issues fixed since the last look; the first look of a player on this device only learns what was already fixed.</summary>
        internal static (List<CrashIssueView> Fixed, FixedState State) NewlyFixed(List<CrashIssueView> issues, FixedState? state)
        {
            var fixedIds = issues.Where(i => i.Status == "RESOLVED").Select(i => i.Id).ToList();
            if (state == null) return (new List<CrashIssueView>(), new FixedState { Told = fixedIds.Take(ToldFixes.Kept).ToList() });
            var told = new HashSet<string>(state.Told);
            var newly = issues.Where(i => i.Status == "RESOLVED" && !told.Contains(i.Id)).ToList();
            return (newly, new FixedState { Told = fixedIds.Concat(state.Told).Distinct().Take(ToldFixes.Kept).ToList() });
        }

        /// <summary>The player's crash issues in this app, newest first; fixes not told yet are told.</summary>
        internal async Task<List<CrashIssueView>> MineAsync()
        {
            var player = subject();
            var answer = await api.PlayerAsync("/v1/me/crashes", new PlayerCall());
            var issues = (answer.Json?["issues"] as JArray)?.ToObject<List<CrashIssueView>>(JsonSerializer.Create(Json.Settings)) ?? new List<CrashIssueView>();
            if (player != null)
                await told.TellAsync(player, () => subject() == player, kept => NewlyFixed(issues, kept), issue => issue.Id, fixedTold);
            if (subject() != player) throw new KrtuworksException("context_changed", "The player changed while the crashes were read; they were dropped.");
            return issues;
        }

        /// <summary>At a player's arrival: only when this device keeps a record for them (they crashed here, or the app read their crashes).</summary>
        internal async Task CheckAsync()
        {
            var player = subject();
            if (player != null && await told.HasRecordAsync(player)) await MineAsync();
        }
    }
}
