#nullable enable
using System;
using System.Threading.Tasks;
using Krtuworks.Internal;
using Newtonsoft.Json.Linq;

namespace Krtuworks
{
    /// <summary>How a player's sign-in ends for a reason the server gave: the account was deleted or merged into another one, the player is banned, the account waits to be deleted. The app is told once.</summary>
    internal sealed class SessionEnds
    {
        readonly IdentityState state;
        readonly ISecretStore secrets;

        internal SessionEnds(IdentityState state, ISecretStore secrets)
        {
            this.state = state;
            this.secrets = secrets;
        }

        /// <summary>The account is gone: the app is told once and the player's queues are dropped (the client reads the change).</summary>
        internal KrtuworksException Deleted(string subject)
        {
            state.AnnounceDeleted(subject, subject);
            return new KrtuworksException("account_deleted", "This account was deleted.", 401);
        }

        internal KrtuworksException Sanctioned()
        {
            state.Emit(new IdentityChange { Type = "sanctioned" });
            return new KrtuworksException("sanctioned", "The player is banned from this app.", 403);
        }

        internal KrtuworksException DeletionPending()
        {
            state.Emit(new IdentityChange { Type = "deletion_pending" });
            return new KrtuworksException("account_deletion_pending", "This account is waiting to be deleted.", 403);
        }

        /// <summary>The server said the account of `subject` is gone (401 account_deleted on that player's call).</summary>
        internal async Task MarkDeletedAsync(string subject)
        {
            var mine = false;
            using (await state.LockAsync())
            {
                var stored = await state.StoredAsync();
                if (stored?.Subject == subject)
                {
                    await state.EndDeletedAsync(subject);
                    mine = true;
                }
                else if (state.Tokens?.Subject == subject)
                {
                    // Another process moved the store on while this instance still plays the deleted player: it ends here, tells the app, follows the store, and what the device kept for the account is erased.
                    state.EndInMemory();
                    state.AnnounceDeleted(subject, subject);
                    if (stored != null) await state.AdoptFromAnotherFlowAsync(stored);
                }
                else state.TellLeftDeleted(subject);
            }
            if (mine) state.AnnounceDeleted(subject, subject);
        }

        /// <summary>
        /// The merged player's queues wait for the merge check. Only when that player is still the signed-in
        /// one are its tokens dropped and the app told: a late answer for a player who already left must not
        /// sign out the one who plays now. Under the identity lock; always throws `account_merged`.
        /// </summary>
        internal async Task<StoredTokens> MarkMergedLocked(string previousSubject, string? mergedInto)
        {
            var meta = await state.MetaAsync();
            if (!meta.WaitingOwners.Contains(previousSubject)) meta.WaitingOwners.Add(previousSubject);
            // The server's word ends the player here whatever the store says; a refused record of the owner is written with the next meta save.
            try { await state.SaveMeta(meta); }
            catch (Exception) { state.OweOwner(previousSubject); }
            var stored = await state.StoredAsync();
            if (stored?.Subject == previousSubject)
            {
                await state.AdoptAsync(null);
                state.Emit(new IdentityChange { Type = "merged", PreviousSubject = previousSubject, MergedInto = mergedInto });
            }
            throw new KrtuworksException("account_merged", "This account was merged into another one; sign in with it.", 401, null, new JObject { ["mergedInto"] = mergedInto });
        }

        /// <summary>The server said a player's account went into another one (401 account_merged on that player's call).</summary>
        internal async Task MarkMergedAsync(string previousSubject, string? mergedInto)
        {
            using (await state.LockAsync()) await MarkMergedLocked(previousSubject, mergedInto);
        }
    }
}
