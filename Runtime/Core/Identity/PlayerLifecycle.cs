#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Krtuworks.Internal;
using Newtonsoft.Json.Linq;

namespace Krtuworks
{
    /// <summary>
    /// What follows a change of player: the session, the queues, what the last player left in memory, and the work of a player's
    /// arrival (anonymous and merged queues move to them, the session opens, saves are finished, everything waiting is sent).
    /// </summary>
    internal sealed class PlayerLifecycle
    {
        static readonly Regex Pairwise = new Regex("^pw_[A-Za-z0-9_-]{8,120}$");

        /// <summary>The parts a player's change touches; each is told what it needs through the part's own narrow call.</summary>
        internal sealed class Parts
        {
            internal Resolved Options = null!;
            internal Identity Identity = null!;
            internal SessionKeeper Sessions = null!;
            internal RemoteConfig Config = null!;
            internal Api Api = null!;
            internal CancellationToken Stopping;
            /// <summary>Everything the device keeps for a player: told when the first player starts, when an account is merged, when one is deleted.</summary>
            internal IReadOnlyList<PlayerData> PlayerOwners = null!;
            /// <summary>Erases what the device keeps for an account that is deleted, across launches.</summary>
            internal OwnerErasure Erasure = null!;
            /// <summary>Deletes what another client of this device left for an owner that was erased (<c>ErasedOwners.SweepAsync</c>).</summary>
            internal Func<Task> SweepErased = null!;
            internal IReadOnlyList<IBackoffQueue> Backoffs = null!;
            internal Announcements Announcements = null!;
            internal Files Files = null!;
            internal Economy Economy = null!;
            internal Ads Ads = null!;
            internal PresenceKeeper Presence = null!;
            internal EntitlementKeeper Licences = null!;
            internal BugReports Bugs = null!;
            internal CrashReports Crashes = null!;
            internal StatsConsent Consent = null!;
            internal PlatformMirror Mirror = null!;
            internal Flusher Flusher = null!;
            internal SignIns SignIns = null!;
            /// <summary>What a player's answers left in memory, forgotten when the player changes.</summary>
            internal IReadOnlyList<Action> ForgetPlayer = null!;
            internal bool HasPlatform;
            internal bool HasIdentityBridge;
            internal bool AutoPlatformSignIn;
            /// <summary>Tells the game the player changed.</summary>
            internal Action<IdentityChange> Told = null!;
            /// <summary>Tells the game a merged account's queues moved to the player.</summary>
            internal Action<MergeSettlement> Merged = null!;
        }

        readonly Parts p;
        string? sessionOwner;
        bool autoPlatformTried;
        Task settling = Task.CompletedTask;
        Task erasing = Task.CompletedTask;

        internal PlayerLifecycle(Parts parts) => p = parts;

        /// <summary>The player this device had when the SDK started: their session is theirs until the player changes.</summary>
        internal void StartWith(string? subject)
        {
            sessionOwner = subject;
            erasing = FinishThenSweepAsync();
            p.Identity.Changed += OnIdentityChanged;
            // A player who already left is deleted: what the device kept for the account is erased, the one who plays now is not touched.
            p.Identity.LeftDeleted += subject =>
            {
                if (!p.Stopping.IsCancellationRequested) erasing = Task.WhenAll(erasing, p.Erasure.EraseAsync(subject));
            };
        }

        async Task FinishThenSweepAsync()
        {
            // The erasure the note names writes the marks it had not (a refused store); the sweep that follows knows the owners of every mark.
            await p.Erasure.FinishLeftAsync();
            try { await p.SweepErased(); }
            catch (Exception) { /* the next launch sweeps again */ }
        }

        /// <summary>
        /// Waits for the work that follows a player's arrival, a sign-in's included whose notice the listeners had not yet heard, and what that work starts:
        /// a sign-in inside the launch's settle tells a notice whose listener chains the arrival after the settle this wait already holds. A round repeats
        /// until one ends with nothing told or chained since it began; on the thread delivering the notices it does not wait for itself.
        /// </summary>
        internal async Task ReadyAsync()
        {
            while (true)
            {
                var told = p.Identity.ToldSoFar;
                var settled = settling;
                var erased = erasing;
                await p.Identity.HeardAsync();
                await Task.WhenAll(settled, erased);
                if (told == p.Identity.ToldSoFar && settled == settling && erased == erasing) return;
            }
        }

        internal void SettleNow() => settling = SettleAsync();

        /// <summary>Sends what is queued, ends the session and forgets the player. Whom it signs out is fixed when it starts: a player who signs in while the queue is being sent stays signed in, with their session.</summary>
        internal async Task SignOutAsync()
        {
            var ticket = await p.Identity.BeginSignOutAsync();
            await Background.Quietly(p.Flusher.FlushAsync());
            await Background.Quietly(p.Ads.PlayerLeavingAsync());
            // A new sign-in of the same player keeps the session going: only the sign-in the sign-out is for ends it.
            var ended = sessionOwner == ticket.Subject && p.Identity.Holds(ticket);
            if (ended) await p.Sessions.EndAsync();
            var signedOut = await p.Identity.FinishSignOutAsync(ticket);
            // The player signed in again in another instance while this one ended the session: it plays on, with a session.
            if (ended && !signedOut && !p.Stopping.IsCancellationRequested && p.Identity.Player?.Subject == ticket.Subject && p.Sessions.Session == null && p.Sessions.Wanted())
                await Background.Quietly(p.Sessions.OpenAsync());
        }

        void OnIdentityChanged(IdentityChange change)
        {
            if (p.Stopping.IsCancellationRequested) return;
            if (change.Type == "merging" || change.Type == "merging_ended")
            {
                if (change.Type == "merging") _ = Background.Quietly(p.Ads.PlayerLeavingAsync());
                // Only the game is told: the player and the queues are as they were.
                p.Told(change);
                return;
            }
            if (change.Type == "signed_out" && change.Reason == "account_deleted" && change.PreviousSubject != null) erasing = Task.WhenAll(erasing, p.Erasure.EraseAsync(change.PreviousSubject));
            if (change.Type == "merged" || change.Type == "signed_out" || change.Type == "deletion_pending" || change.Type == "sanctioned") Left();
            else Arrived(change);
            p.Told(change);
        }

        /// <summary>The player is gone: nobody plays until the next sign-in.</summary>
        void Left()
        {
            p.Sessions.Close();
            sessionOwner = null;
            p.Ads.PlayerChanged();
            p.Presence.PlayerChanged(null);
            Forget();
            p.Announcements.PlayerChanged();
        }

        /// <summary>A player plays: another one, or a guest that became a Krtuworks ID.</summary>
        void Arrived(IdentityChange change)
        {
            // A guest that became a Krtuworks ID is the same player: its session goes on.
            if (sessionOwner != change.Player?.Subject)
            {
                p.Ads.PlayerChanged();
                p.Sessions.Close();
                Forget();
                p.Announcements.PlayerChanged();
            }
            sessionOwner = change.Player?.Subject;
            _ = Background.Quietly(p.Ads.PlayerSignedInAsync());
            p.Presence.PlayerChanged(sessionOwner);
            ResetBackoffs();
            settling = After(settling);
        }

        /// <summary>The network came back or the player changed: the queues try at once.</summary>
        internal void ResetBackoffs()
        {
            foreach (var queue in p.Backoffs) queue.ResetBackoff();
        }

        /// <summary>What the last player's answers left in memory: the next player starts from the app's own values.</summary>
        void Forget()
        {
            foreach (var forget in p.ForgetPlayer) forget();
        }

        async Task After(Task previous)
        {
            await Background.Quietly(previous);
            await Background.Quietly(SettleAsync());
        }

        /// <summary>
        /// What follows a player's arrival: the anonymous queues go to the first player; a merged account's
        /// waiting queues move here once the server confirms the merge; the
        /// session opens; unfinished saves are finished; the queues are sent. Without a player, a guest the
        /// server could not make on an earlier launch is tried again.
        /// </summary>
        async Task SettleAsync()
        {
            if (p.Stopping.IsCancellationRequested) return;
            var player = p.Identity.Player;
            if (player == null)
            {
                await SettleWithoutPlayerAsync();
                return;
            }
            // The launch's announcement read goes beside the rest of the start: nothing waits for it.
            _ = Background.Quietly(p.Announcements.ArriveAsync(player.Subject));
            foreach (var data in p.PlayerOwners) await data.AnonymousStartAsync(player.Subject);
            await Background.Quietly(SettleMergesAsync(player.Subject));
            await Background.Quietly(p.Consent.ReadAsync());
            await Background.Quietly(p.Licences.EnsureLoadedAsync());
            if (p.Stopping.IsCancellationRequested) return;
            if (p.Options.Sessions && p.Config.ModuleOn("sessions")) await Background.Quietly(p.Sessions.OpenAsync());
            if (p.Options.Game && p.Options.Traits.Licences) await Background.Quietly(p.Licences.RefreshAsync());
            p.Economy.StartRecovery();
            await Background.Quietly(p.Files.ResumeAsync());
            await Background.Quietly(p.Flusher.FlushAsync());
            if (p.Config.ModuleOn("bugReports")) await Background.Quietly(p.Bugs.CheckFixedAsync());
            if (p.Config.ModuleOn("crashReports")) await Background.Quietly(p.Crashes.CheckFixedAsync());
            if (p.HasPlatform) await Background.Quietly(p.Mirror.SettleLinkAsync());
            await Background.Quietly(p.Presence.RefreshAsync());
        }

        /// <summary>No player: the game service's account, once per launch; else a guest the server could not make on an earlier launch.</summary>
        async Task SettleWithoutPlayerAsync()
        {
            if (p.AutoPlatformSignIn && p.HasIdentityBridge && !autoPlatformTried && !await p.Identity.SignedOutByPlayerAsync())
            {
                // Once per launch: a player whose game service account is linked to a Krtuworks ID is that account; any other answer leaves the launch as it was.
                autoPlatformTried = true;
                await Background.Quietly(p.SignIns.WithPlatformAsync());
                if (p.Identity.Player != null) return;
            }
            if ((await p.Identity.MetaAsync()).GuestRequest != null) await Background.Quietly(p.SignIns.AsGuestAsync(null, null));
        }

        async Task SettleMergesAsync(string subject)
        {
            foreach (var previous in (await p.Identity.WaitingOwnersAsync()).ToList())
            {
                if (previous == subject || !Pairwise.IsMatch(previous))
                {
                    // The same player again (a guest who plays once more) keeps its key: nothing was merged.
                    await p.Identity.ForgetWaitingOwnerAsync(previous);
                    continue;
                }
                var answer = await p.Api.PlayerAsync("/v1/me/merge-check", new PlayerCall { Method = "POST", Json = new JObject { ["previousSubject"] = previous } });
                if (answer.Json?["confirmed"]?.Type != JTokenType.Boolean || !(bool)answer.Json["confirmed"]!) continue;
                foreach (var data in p.PlayerOwners) await data.MergeAsync(previous, subject);
                await p.Identity.ForgetWaitingOwnerAsync(previous, true);
                p.Merged(new MergeSettlement { PreviousSubject = previous, WaitingSaves = await p.Files.WaitingForAsync(previous) });
            }
        }
    }
}
