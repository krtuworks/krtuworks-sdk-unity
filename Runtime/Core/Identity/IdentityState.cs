#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Krtuworks.Internal;

namespace Krtuworks
{
    /// <summary>What this device holds of who plays: the tokens, the sign-in records kept beside them, and the change the app is told of.</summary>
    internal sealed class IdentityState
    {
        readonly Resolved opts;
        readonly IKrtuStore store;
        readonly ISecretStore secrets;
        readonly ErasureNote erasureNote;
        /// <summary>Accounts the server said are deleted whose identity stays on the device because their erasure note could not be written: not signed in again in this launch, the next launch is told again.</summary>
        readonly HashSet<string> retained = new HashSet<string>();
        /// <summary>Subjects stored on the device that are not to play or refresh in this process: named by the erasure note, or the note could not be read.</summary>
        readonly HashSet<string> withheld = new HashSet<string>();
        /// <summary>Deleted accounts the app was told of in this process, by subject (or by key when no subject is known): each is told once however often its cleanup is tried.</summary>
        readonly HashSet<string> announced = new HashSet<string>();
        bool merging;

        /// <summary>Bumped whenever the signed-in player changes; an answer made for another one is dropped.</summary>
        internal int Generation;
        readonly IdentityNotices notices = new IdentityNotices();

        internal event Action<IdentityChange>? Changed
        {
            add => notices.Changed += value;
            remove => notices.Changed -= value;
        }

        /// <summary>The server said the account of a player who already left this device is deleted: what the device kept for it is erased. Told once per subject.</summary>
        internal event Action<string>? LeftDeleted
        {
            add => notices.LeftDeleted += value;
            remove => notices.LeftDeleted -= value;
        }

        int intents;

        /// <summary>The sign-ins the player started in this process; a guest made in the background while it moved is not used.</summary>
        internal int Intents => Volatile.Read(ref intents);

        internal void StartIntent() => Interlocked.Increment(ref intents);

        /// <summary>A player who already left is deleted: the app is not told (it plays another player); what the device kept for the account is erased.</summary>
        internal void TellLeftDeleted(string subject)
        {
            if (!announced.Add(subject)) return;
            notices.TellLeftDeleted(subject);
        }

        internal IdentityState(Resolved opts, IKrtuStore store, ISecretStore secrets)
        {
            this.opts = opts;
            this.store = store;
            this.secrets = secrets;
            erasureNote = new ErasureNote(store, opts.ClientId, ProcessScope.Of(secrets));
        }

        internal StoredTokens? Tokens { get; private set; }

        internal string Key(string name) => $"krtu:{opts.ClientId}:{name}";
        string LockName => $"krtu:{opts.ClientId}:identity";

        /// <summary>
        /// The identity lock: in this process, then in every process that shares the secret store. Every section that reads and then writes who plays goes through here.
        /// What the app is to be told in the section is queued and delivered after the lock is released (see <see cref="IdentityNotices"/>).
        /// </summary>
        internal async Task<IDisposable> LockAsync() => notices.Open(await Locks.Take(LockName, ProcessScope.Of(secrets)));

        internal static KrtuworksException SignedOut() => new KrtuworksException("signed_out", "No player is signed in.");

        /// <summary>
        /// Reads who played last. A subject the erasure note names is never a player: its identity stayed only because the store refused to remove it,
        /// and it is removed again here (the note keeps the erasure going whether or not that works). A note that cannot be read leaves the stored
        /// identity unjudged: it is not the player of this launch, and nothing of it is removed.
        /// </summary>
        internal async Task<Player?> LoadAsync()
        {
            // Reading the stored identity, judging it by the note and removing it is one step under the identity lock: a sign-in another flow writes
            // meanwhile is never taken for the identity read before it.
            using (await LockAsync())
            {
                var stored = await Json.Get<StoredTokens>(secrets, Key("tokens"));
                Tokens = stored;
                if (stored == null) return Player;
                IReadOnlyList<string>? named = null;
                try { named = await erasureNote.NamedAsync(); }
                catch (Exception) { }
                if (named == null)
                {
                    withheld.Add(stored.Subject);
                    Tokens = null;
                }
                else if (named.Contains(stored.Subject))
                {
                    Tokens = null;
                    try { await secrets.DeleteAsync(Key("tokens")); }
                    catch (Exception) { withheld.Add(stored.Subject); }
                }
                return Player;
            }
        }

        /// <summary>
        /// The identity the device keeps of the deleted account <paramref name="subject"/> (its tokens, its device key and its place among the owners waiting for a merge check) is gone, or is another player's.
        /// False when the store refuses: the erasure note then stays. Under the identity lock, so a sign-in meanwhile is never taken for the deleted one.
        /// </summary>
        internal async Task<bool> ReleaseAsync(string subject)
        {
            using (await LockAsync())
            {
                try
                {
                    if ((await Json.Get<StoredTokens>(secrets, Key("tokens")))?.Subject == subject) await secrets.DeleteAsync(Key("tokens"));
                    if ((await Json.Get<DeviceKey>(secrets, Key("deviceKey")))?.Subject == subject) await secrets.DeleteAsync(Key("deviceKey"));
                    // The account's place among the owners waiting for a merge check goes with it: its data is erased, there is nothing left to move.
                    owedOwners.Remove(subject);
                    var meta = await MetaAsync();
                    if (meta.WaitingOwners.Remove(subject)) await SaveMeta(meta);
                    if (unsaved != null && unsaved.Next == null) unsaved = null;
                    withheld.Remove(subject);
                    return true;
                }
                catch (Exception) { return false; }
            }
        }

        /// <summary>Tokens another flow wrote for a different player are taken up like a sign-in here: the app and the client are told. Under the identity lock.</summary>
        internal async Task AdoptFromAnotherFlowAsync(StoredTokens stored)
        {
            var changed = Tokens?.Subject != stored.Subject;
            await AdoptAsync(stored);
            if (!changed) return;
            var player = Player!;
            Emit(new IdentityChange { Type = player.Kind == PlayerKind.Guest ? "guest" : "signed_in", Player = player });
        }

        /// <summary>
        /// Tokens (or a sign-out) the store refused to take, written again before the next refresh reads the store. <c>Over</c> is the stored record the
        /// write was to replace and <c>Ended</c> the session a removal was for: the write is made again only while the store still holds <c>Over</c>, so
        /// what another client wrote since (another player, or a newer generation of the same one) is never overwritten or removed.
        /// </summary>
        sealed class Unsaved
        {
            internal StoredTokens? Next;
            internal StoredTokens? Over;
            internal EndedSession? Ended;
        }

        Unsaved? unsaved;

        /// <summary>The tokens as they are stored now (another flow may have written them), or, after a failed write, as still held to be written.</summary>
        internal async Task<StoredTokens?> StoredAsync()
        {
            if (unsaved != null) await ReplayUnsavedAsync();
            if (unsaved != null) return unsaved.Next;
            var stored = await Json.Get<StoredTokens>(secrets, Key("tokens"));
            return stored != null && (retained.Contains(stored.Subject) || withheld.Contains(stored.Subject)) ? null : stored;
        }

        /// <summary>Writes again what a failed write held, unless the store has changed since: then what is stored is the newer state and the held write is dropped.</summary>
        async Task ReplayUnsavedAsync()
        {
            var held = unsaved!;
            StoredTokens? seen;
            try { seen = await Json.Get<StoredTokens>(secrets, Key("tokens")); }
            catch (Exception) { return; }
            if (SameRecord(seen, held.Over) || SameRecord(seen, held.Next)) await PersistAsync(held.Next, held.Ended, held.Over);
            else unsaved = null;
        }

        /// <summary>The same stored record, down to the tokens: a newer generation of one player is another record.</summary>
        static bool SameRecord(StoredTokens? a, StoredTokens? b)
        {
            if (a == null || b == null) return a == b;
            return a.Subject == b.Subject && a.SignIn == b.SignIn && a.AccessToken == b.AccessToken && a.RefreshToken == b.RefreshToken;
        }

        /// <summary>The stored record belongs to the session that ended (same subject, and same sign-in when the ended one is named).</summary>
        static bool EndsSession(StoredTokens stored, EndedSession ended) => ended.Subject != null && stored.Subject == ended.Subject && (ended.SignIn == null || stored.SignIn == ended.SignIn);

        /// <summary>
        /// The account of <paramref name="subject"/> is deleted: the note that its data is to be erased is written before anything of its identity leaves the
        /// device. True when the note is durable and the identity may go; false when the store refused it: the identity then stays stored, so a later launch is
        /// told <c>account_deleted</c> again and erases again.
        /// </summary>
        internal async Task<bool> NoteDeletedAsync(string? subject)
        {
            if (subject == null) return true;
            var noted = await erasureNote.SettleAsync(subject, true);
            if (noted) retained.Remove(subject);
            else retained.Add(subject);
            return noted;
        }

        /// <summary><see cref="NoteDeletedAsync"/> for a subject whose identity was kept for want of the note; true at once for any other.</summary>
        internal async Task<bool> NoteIfRetainedAsync(string? subject) => subject == null || !retained.Contains(subject) || await NoteDeletedAsync(subject);

        /// <summary>
        /// The account of <paramref name="subject"/> is deleted: its note is written, then the signed-in player goes (the stored identity with it); when the store
        /// refused the note the session ends in memory only and the stored identity stays. The caller tells the app.
        /// </summary>
        internal async Task EndDeletedAsync(string subject)
        {
            if (await NoteDeletedAsync(subject)) await AdoptAsync(null, new EndedSession(subject, null));
            else EndInMemory();
        }

        /// <summary>Tells the app once that the account behind <paramref name="id"/> (the subject, or the key when no subject is known) is deleted.</summary>
        internal void AnnounceDeleted(string id, string? subject)
        {
            if (!announced.Add(id)) return;
            Emit(new IdentityChange { Type = "signed_out", Reason = "account_deleted", PreviousSubject = subject });
        }

        /// <summary>Ends the session of the signed-in player in memory only: what the store holds of it stays.</summary>
        internal void EndInMemory()
        {
            if (Tokens != null) Generation++;
            Tokens = null;
            unsaved = null;
        }

        internal Player? Player => Tokens == null
            ? null
            : new Player { Kind = Tokens.Kind == "account" ? PlayerKind.Account : PlayerKind.Guest, Subject = Tokens.Subject, Username = Tokens.Username, Picture = Tokens.Picture };

        /// <summary>Tells the app of a change, in the order the state changed: after the identity lock when it is called under it.</summary>
        internal void Emit(IdentityChange change) => notices.Tell(change);

        /// <summary>Completes once the listeners heard every change told before the call.</summary>
        internal Task HeardAsync() => notices.HeardAsync();

        /// <summary>How many changes were told so far.</summary>
        internal long ToldSoFar => notices.ToldSoFar;

        /// <summary>Owners whose merge check the store refused to record: read back with the stored ones and written with the next meta save.</summary>
        readonly HashSet<string> owedOwners = new HashSet<string>();

        internal void OweOwner(string subject) => owedOwners.Add(subject);

        /// <summary>A sign-in finished and the store refused its meta record: read back as written (no kept age answers, not signed out by the player) and written with the next meta save.</summary>
        bool owedSignedIn;

        internal async Task<IdentityMeta> MetaAsync()
        {
            var meta = await Json.Get<IdentityMeta>(store, Key("meta")) ?? new IdentityMeta();
            foreach (var owner in owedOwners) if (!meta.WaitingOwners.Contains(owner)) meta.WaitingOwners.Add(owner);
            if (owedSignedIn)
            {
                meta.GuestRequest = null;
                meta.SignedOutByPlayer = false;
            }
            return meta;
        }

        internal async Task SaveMeta(IdentityMeta meta)
        {
            await Json.Put(store, Key("meta"), meta);
            owedOwners.Clear();
            owedSignedIn = false;
        }

        /// <summary>
        /// The meta record of a finished sign-in, written after its tokens were taken up (the code or the ticket is spent, the tokens exist nowhere else): the kept
        /// age answers go and the player no longer counts as signed out. A store that refuses leaves the record owed, with the guest <paramref name="waiting"/>
        /// for the merge check, written with the next meta save. Under the identity lock.
        /// </summary>
        internal async Task SaveSignInRecordAsync(IdentityMeta meta, string? waiting = null)
        {
            meta.GuestRequest = null;
            meta.SignedOutByPlayer = false;
            try { await SaveMeta(meta); }
            catch (Exception)
            {
                owedSignedIn = true;
                if (waiting != null) owedOwners.Add(waiting);
            }
        }

        /// <summary>Writes who is signed in (or nobody). <paramref name="ended"/>: the session a removal is for; a stored record of another session (written by another client meanwhile) stays.</summary>
        internal async Task AdoptAsync(StoredTokens? next, EndedSession? ended = null)
        {
            var prior = Tokens;
            // Memory first: a refresh token is single use, so tokens the server just handed out exist nowhere else. A store that
            // fails to write them must not leave this session holding the spent ones.
            if (Tokens?.Subject != next?.Subject)
            {
                Generation++;
                merging = false;
            }
            Tokens = next;
            if (next != null) withheld.Remove(next.Subject);
            await PersistAsync(next, ended, prior);
        }

        /// <summary>
        /// Writes the tokens to the store; a failed write is kept to be written again, and read from here meanwhile. The one token slot holds the identity of a
        /// deleted account whose note the store refused: nothing overwrites or removes it before that note is written (tried again here), so the device
        /// always holds the note or that identity. A removal for <paramref name="ended"/> leaves a stored record of another session.
        /// </summary>
        async Task PersistAsync(StoredTokens? next, EndedSession? ended, StoredTokens? prior)
        {
            var seen = prior;
            try
            {
                seen = await Json.Get<StoredTokens>(secrets, Key("tokens"));
                var kept = seen != null && retained.Contains(seen.Subject) ? seen.Subject : null;
                var safe = kept == null || await NoteDeletedAsync(kept);
                if (next != null)
                {
                    if (!safe) throw new KrtuworksException("storage_unavailable", "The stored identity of a deleted account is still needed.");
                    await Json.Put(secrets, Key("tokens"), next);
                }
                else if (safe && seen != null && (ended == null || EndsSession(seen, ended))) await secrets.DeleteAsync(Key("tokens"));
                unsaved = null;
            }
            catch (Exception)
            {
                unsaved = new Unsaved { Next = next, Over = seen, Ended = ended };
            }
        }

        /// <summary>True while the server answers this player's calls with `account_merging`.</summary>
        internal bool Merging => merging;

        /// <summary>
        /// The server's `account_merging` for `owner`'s call starts an episode, the next answered call ends it: each is told once
        /// as an identity change, and only for the player who plays now.
        /// </summary>
        internal void NoteMerging(string owner, bool nowMerging)
        {
            if (Tokens?.Subject != owner || merging == nowMerging) return;
            merging = nowMerging;
            Emit(new IdentityChange { Type = nowMerging ? "merging" : "merging_ended", Player = Player });
        }

        /// <summary>The sign-in a sign-out was started for is still the one this instance plays with.</summary>
        internal bool Holds(SignOutTicket ticket) => Tokens?.Subject == ticket.Subject && Tokens?.SignIn == ticket.SignIn;

        internal async Task<List<string>> WaitingOwnersAsync() => (await MetaAsync()).WaitingOwners;

        /// <summary>
        /// `subject` no longer waits. With <paramref name="retiredKey"/> the merge is settled and the key of that guest (retired by the server) goes too; without
        /// it the guest plays on this device again, or the entry named nobody, and its key is its own.
        /// </summary>
        internal async Task ForgetWaitingOwnerAsync(string subject, bool retiredKey = false)
        {
            using (await LockAsync())
            {
                var meta = await MetaAsync();
                meta.WaitingOwners.Remove(subject);
                owedOwners.Remove(subject);
                await SaveMeta(meta);
                var key = await Json.Get<DeviceKey>(secrets, Key("deviceKey"));
                if (retiredKey && key?.Subject == subject) await secrets.DeleteAsync(Key("deviceKey"));
            }
        }

        /// <summary>
        /// After a sign-in: the guest whose proof the sign-in carried (<paramref name="carried"/>, the subject of the key that signed it) waits for the merge check of
        /// the player who signed in when that is another player. A guest left behind without being carried is never merged, so it never waits. Only what the sign-in
        /// carried and who it made decide: not the player the store held at that moment, which another process may have changed. Returns the owner that now waits.
        /// </summary>
        internal static string? NoteLeftGuest(IdentityMeta meta, StoredTokens next, string? carried)
        {
            if (carried == null || carried == next.Subject) return null;
            if (!meta.WaitingOwners.Contains(carried)) meta.WaitingOwners.Add(carried);
            return carried;
        }
    }
}
