#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace Krtuworks.Internal
{
    /// <summary>
    /// Erases what the device keeps for an account that is deleted, and keeps going until it is all gone. A durable note "owner X is to be erased"
    /// is written first (the identity of the deleted account leaves the device only after it, see <c>IdentityState.NoteDeletedAsync</c>); each part is
    /// erased on its own (a part that fails does not stop the others); the stored identity of the account is the last part and goes only once the note is
    /// durable; the note goes only when every part is done, that identity included, and the permanent mark for the other clients is in the store, and the next launch finishes what
    /// the note still names. A note the store refuses is written again once the parts have been tried. The note names a subject, so a new sign-in of
    /// the same person (a new subject) is another player and is never touched.
    /// </summary>
    internal sealed class OwnerErasure
    {
        readonly ErasureNote note;
        readonly IReadOnlyList<PlayerData> owners;
        readonly Func<string?> playing;
        readonly Func<string, Task<bool>> releaseIdentity;
        readonly Func<string, Task<bool>> fence;
        readonly Dictionary<string, Task> running = new Dictionary<string, Task>();

        /// <param name="scope">Who shares the store: the note is changed under the lock of every such process.</param>
        /// <param name="fence">Waits for what is being written for the subject and drops what is written afterwards (<c>ErasedOwners.FenceAsync</c>); true when the permanent mark for the other clients is in the store.</param>
        /// <param name="playing">The subject who plays now: the data of a player who plays is never erased.</param>
        /// <param name="releaseIdentity">Removes what the device keeps of the deleted account's own identity (tokens, device key); false when the store refuses.</param>
        internal OwnerErasure(IKrtuStore store, string clientId, ProcessScope scope, Func<string, Task<bool>> fence, IReadOnlyList<PlayerData> owners, Func<string?> playing, Func<string, Task<bool>> releaseIdentity)
        {
            this.releaseIdentity = releaseIdentity;
            this.fence = fence;
            note = new ErasureNote(store, clientId, scope);
            this.owners = owners;
            this.playing = playing;
        }

        /// <summary>The account of <paramref name="subject"/> is gone: nothing of it stays on this device. Never throws; what cannot be erased now stays on the note.</summary>
        internal Task EraseAsync(string subject)
        {
            lock (running)
            {
                if (running.TryGetValue(subject, out var already) && !already.IsCompleted) return already;
                // The work may finish before it is entered here (a store that answers at once): a finished one is never entered.
                var work = WorkAsync(subject);
                if (work.IsCompleted) return work;
                running[subject] = work;
                work.ContinueWith(_ =>
                {
                    lock (running)
                    {
                        if (running.TryGetValue(subject, out var entered) && entered == work) running.Remove(subject);
                    }
                }, TaskContinuationOptions.ExecuteSynchronously);
                return work;
            }
        }

        /// <summary>A launch finishes what an earlier one left: every subject the note names, except the one who plays now (its data stays, and so does the note: it goes only when the data is gone).</summary>
        internal async Task FinishLeftAsync()
        {
            IReadOnlyList<string> named;
            try { named = await note.NamedAsync(); }
            catch (Exception) { return; }
            foreach (var subject in named)
            {
                if (subject != playing()) await EraseAsync(subject);
            }
        }

        /// <summary>Erases every part for <paramref name="subject"/>, each on its own; true when some part could not be erased.</summary>
        async Task<bool> ErasePartsAsync(string subject)
        {
            var left = false;
            foreach (var owner in owners)
            {
                try { await owner.DeleteAsync(subject); }
                catch (Exception) { left = true; }
            }
            return left;
        }

        async Task WorkAsync(string subject)
        {
            var marked = await fence(subject);
            var noted = await note.SettleAsync(subject, true);
            var left = await ErasePartsAsync(subject);
            // The permanent mark is what lets another client's late write be recognised: until it is in the store the erasure is not done, and the note stays so the next launch writes it.
            if (!marked)
            {
                marked = await fence(subject);
                // Another client may have completed a write for the subject while the mark was missing; it recognises itself only once the mark exists, so the parts are cleaned again.
                if (marked && await ErasePartsAsync(subject)) left = true;
            }
            if (!marked) left = true;
            if (noted && !left && !await releaseIdentity(subject)) left = true;
            if (!left)
            {
                if (noted) await note.SettleAsync(subject, false);
            }
            // The store refused the note and parts are left: it may have recovered while the parts were tried.
            else if (!noted) await note.SettleAsync(subject, true);
        }
    }
}
