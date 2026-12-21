#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Krtuworks.Internal;

namespace Krtuworks
{
    /// <summary>Playing as a guest: the device key and its proofs, the guest grant (with a platform ticket where the platform gives one), and a guest signing in again when its refresh token is gone.</summary>
    internal sealed class GuestSignIn
    {
        internal const string DeviceKeyGrant = "urn:krtuworks:params:oauth:grant-type:device-key";

        /// <summary>Whether a platform ticket reached the token endpoint (a ticket that never did is cancelled, not left valid).</summary>
        sealed class TicketUse
        {
            internal bool Sent;
        }

        readonly Resolved opts;
        readonly ISecretStore secrets;
        readonly IHttpTransport http;
        readonly Clock clock;
        readonly IPlatformServices? platform;
        readonly IdentityState state;
        readonly TokenEndpoint endpoint;
        readonly SessionEnds ends;

        internal GuestSignIn(Resolved opts, ISecretStore secrets, IHttpTransport http, Clock clock, IPlatformServices? platform, IdentityState state, TokenEndpoint endpoint, SessionEnds ends)
        {
            this.opts = opts;
            this.secrets = secrets;
            this.http = http;
            this.clock = clock;
            this.platform = platform;
            this.state = state;
            this.endpoint = endpoint;
            this.ends = ends;
        }

        async Task<string> Challenge(string purpose)
        {
            var answer = await Wire.Send(http, clock, Wire.Form($"{opts.IdOrigin}/oidc/device-key/challenge", new Dictionary<string, string?> { ["client_id"] = opts.ClientId, ["purpose"] = purpose }));
            if (answer.Status != 200 || answer.Json?["nonce"]?.Type != JTokenType.String) throw Wire.ErrorOf(answer);
            return (string)answer.Json!["nonce"]!;
        }

        internal async Task<string> ProofWith(DeviceKey key, string purpose)
        {
            var nonce = await Challenge(purpose);
            return key.SignProof(nonce, opts.ClientId, purpose, clock.ServerNowMs / 1000);
        }

        /// <summary>A proof by this device's guest key for one of the guest's own calls (deletion, data copy).</summary>
        internal async Task<string> GuestProofAsync(string purpose)
        {
            var key = await DeviceKeyAsync();
            if (key == null || !key.Known) throw new KrtuworksException("no_guest_key", "This device holds no guest key.");
            return await ProofWith(key, purpose);
        }

        internal Task<DeviceKey?> DeviceKeyAsync() => Json.Get<DeviceKey>(secrets, state.Key("deviceKey"));

        /// <summary>Takes back a platform ticket that was got but never sent.</summary>
        internal void CancelTicket(string? ticket)
        {
            if (ticket == null || !(platform is IPlatformTicketCancel cancel)) return;
            try { cancel.CancelWebApiTicket(ticket); }
            catch (Exception) { /* the ticket expires on its own */ }
        }

        /// <summary>The device-key (or platform ticket) grant; the caller holds the identity lock.</summary>
        async Task<(StoredTokens tokens, bool created)> GuestGrant(GuestRequest? request, string? platformTicket, TicketUse use)
        {
            var key = await DeviceKeyAsync();
            if (key == null)
            {
                // Stored before the server hears of it: a lost answer must not leave a guest no key can reach. Another process sharing the store may write its own
                // key at the same time: this one is written, read back, and whatever the store holds now is the key used, before the server is asked for anything.
                var made = DeviceKey.Create();
                await Json.Put(secrets, state.Key("deviceKey"), made);
                key = await DeviceKeyAsync() ?? made;
            }
            // A new device key needs the age screen, unless a platform ticket can reach the guest this platform account already has: then the server decides.
            attempt = new Attempt { Thumbprint = key.Thumbprint, Subject = key.Subject, Request = (await state.MetaAsync()).GuestRequest };
            var needsAge = !key.Known && request == null;
            if (needsAge && platformTicket == null) throw new KrtuworksException("birth_date_required", "A new guest needs the age screen: pass the birth date and the accepted terms.", 400);
            // The attempt is counted in the key's own record before the server is asked: no guest can open with the key without the count having moved past
            // every refusal shown before it, and a store that cannot take the count stops the attempt here.
            key.Attempts += 1;
            try { await Json.Put(secrets, state.Key("deviceKey"), key); }
            catch (Exception) { throw new KrtuworksException("storage_unavailable", "This device could not save the change. Try again."); }
            attempt.Number = key.Attempts;
            var assertion = await ProofWith(key, "login");
            var fields = new Dictionary<string, string?>
            {
                ["grant_type"] = platformTicket != null ? opts.Traits.Ticket!.GrantType : DeviceKeyGrant,
                ["assertion"] = assertion,
                ["scope"] = Resolved.GuestScope,
                ["resource"] = Resolved.DevResource,
                ["ticket"] = platformTicket,
                ["birth_date"] = key.Known ? null : request?.BirthDate,
                ["accepted_terms"] = key.Known ? null : request?.AcceptedTerms,
            };
            use.Sent = true;
            var answer = await endpoint.Token(fields);
            if (answer.Status != 200)
            {
                var err = Wire.ErrorOf(answer);
                if (err.Code == "terms_required") err.Details["terms"] = TermsIn(err.Message);
                if (needsAge && err.Code == "invalid_birth_date") throw new KrtuworksException("birth_date_required", "A new guest needs the age screen: pass the birth date and the accepted terms.", 400);
                throw err;
            }
            // A platform ticket of a platform-linked Krtuworks ID signs in as that account (it has a username).
            var id = answer.Json?["id_token"]?.Type == JTokenType.String ? Jwt.Claims((string)answer.Json["id_token"]!) : null;
            var kind = platformTicket != null && id?["preferred_username"]?.Type == JTokenType.String ? "account" : "guest";
            // The server says whether this call made the account (a ticket may reach an existing one, a lost answer may be replayed); an answer without the field says no.
            var created = answer.Json?["created"]?.Type == JTokenType.Boolean && (bool)answer.Json["created"]!;
            var signedIn = endpoint.TokensFrom(answer.Json, kind, null);
            if (!key.Known || (kind == "guest" && key.Subject != signedIn.Subject))
            {
                key.Known = true;
                if (kind == "guest") key.Subject = signedIn.Subject;
                await Json.Put(secrets, state.Key("deviceKey"), key);
            }
            return (signedIn, created);
        }

        /// <summary>`terms_required` names the documents in its text: `Accept the current terms: TERMS:v2 PRIVACY:v1.`</summary>
        internal static string? TermsIn(string text)
        {
            var named = Regex.Matches(text, @"\b[A-Z][A-Z_]*:v\d+\b").Cast<Match>().Select(m => m.Value).Distinct().ToList();
            return named.Count > 0 ? string.Join(" ", named) : null;
        }

        /// <summary>A guest whose refresh token is gone signs in again with its key; under the identity lock.</summary>
        internal async Task<StoredTokens> AgainAsync(StoredTokens stored)
        {
            await SettleOwedAsync();
            try
            {
                var (signedIn, _) = await GuestGrant(null, null, new TicketUse());
                // The guest signing in again with its key in place of a refresh: the same sign-in goes on.
                if (signedIn.Subject == stored.Subject) signedIn.SignIn = stored.SignIn;
                await state.AdoptAsync(signedIn);
                return signedIn;
            }
            catch (KrtuworksException e) when (e.Code == "invalid_grant" || e.Code == "birth_date_required")
            {
                var why = (string?)e.Details["description"] ?? e.Message;
                if (why.Contains("account_merged")) return await ends.MarkMergedLocked(stored.Subject, null);
                // A frozen app keeps its grants, as for a refresh refused for the same reason.
                if (why.Contains("app_suspended")) throw;
                if (why.Contains("account_deleted"))
                {
                    await ForgetDeletedGuestAsync(stored.Subject, stored.SignIn);
                    throw ends.Deleted(stored.Subject);
                }
                await state.AdoptAsync(null);
                if (why.Contains("account_deletion_pending")) throw ends.DeletionPending();
                if (why.Contains("sanctioned")) throw ends.Sanctioned();
                // A guest without its key has no way back in: the player is told they are signed out, not the grant's own words.
                state.Emit(new IdentityChange { Type = "signed_out", Reason = e.Code == "birth_date_required" ? "signed_out" : why });
                throw IdentityState.SignedOut();
            }
        }

        /// <summary>
        /// The deleted guest whose key or age answers the store refused to drop: tried again before the next guest operation, never forgotten. It names the
        /// key (by thumbprint) and the age answers the cleanup is for: whatever the store holds of another guest by then is not touched.
        /// </summary>
        sealed class Owed
        {
            internal string Thumbprint = "";
            internal GuestRequest? Request;
        }

        Owed? owed;

        /// <summary>The key the last device-key grant went out with and the age answers kept at that moment: what a refusal of that grant is about.</summary>
        sealed class Attempt
        {
            internal string Thumbprint = "";
            internal string? Subject;
            internal GuestRequest? Request;
            internal long Number;
        }

        Attempt? attempt;

        /// <summary>The key and the attempt number of the last <c>device_key_refused</c> this client threw: what a <c>StartNewGuestAsync()</c> without a key is about. Under the identity lock.</summary>
        (string Thumbprint, long Attempt)? refused;

        /// <summary>
        /// The server says this device's guest account is deleted: the note that its data is to be erased is written first, then the player ends in this process
        /// (and its stored identity goes; kept when the note could not be written, so the next launch is told again), the app is told once and the key and the
        /// kept age answers are dropped. A store that refuses any of those steps never keeps the player: what is left is owed and tried again at the next guest
        /// operation. Only what belongs to the deleted guest goes: a record another client wrote meanwhile for another guest stays. Under the identity lock.
        /// </summary>
        async Task ForgetDeletedGuestAsync(string? subject, string? signIn = null)
        {
            var tried = attempt;
            if (!await state.NoteDeletedAsync(subject))
            {
                state.EndInMemory();
            }
            else
            {
                await state.AdoptAsync(null, new EndedSession(subject, signIn));
                if (tried != null) owed = new Owed { Thumbprint = tried.Thumbprint, Request = tried.Request };
                await SettleOwedAsync();
            }
            state.AnnounceDeleted(subject ?? $"key:{tried?.Thumbprint}", subject);
        }

        /// <summary>The guest became a Krtuworks ID: its key is retired. A store that refuses leaves the removal owed, tried again before the next guest operation.</summary>
        internal async Task RetireKeyAsync(string thumbprint)
        {
            await SettleOwedAsync();
            owed = new Owed { Thumbprint = thumbprint };
            await SettleOwedAsync();
        }

        /// <summary>
        /// Drops the key and the kept age answers of a deleted guest; what the store refuses stays owed. The key goes only while the store still holds the
        /// deleted guest's key, the answers only while they are the ones kept then and no other guest's key stands. Under the identity lock.
        /// </summary>
        async Task SettleOwedAsync()
        {
            var pending = owed;
            if (pending == null) return;
            var done = true;
            var another = false;
            try
            {
                var key = await DeviceKeyAsync();
                if (key?.Thumbprint == pending.Thumbprint) await secrets.DeleteAsync(state.Key("deviceKey"));
                else another = key != null;
            }
            catch (Exception) { done = false; }
            try
            {
                var meta = await state.MetaAsync();
                var kept = meta.GuestRequest;
                if (!another && pending.Request != null && kept != null && kept.BirthDate == pending.Request.BirthDate && kept.AcceptedTerms == pending.Request.AcceptedTerms)
                {
                    meta.GuestRequest = null;
                    await state.SaveMeta(meta);
                }
            }
            catch (Exception) { done = false; }
            if (done) owed = null;
        }

        /// <summary>
        /// Keeps the age answers the new guest is made with (the ones given with the call, else the ones kept for it) before the next network step: a transient
        /// failure there, with or without a store that refuses the key's removal, leaves them for the retry. They belong to the new guest, so the cleanup still
        /// owed for the deleted one no longer names them. Under the identity lock.
        /// </summary>
        async Task KeepForNewGuestAsync(GuestRequest? request)
        {
            var next = await state.MetaAsync();
            next.GuestRequest = request;
            await state.SaveMeta(next);
            if (owed != null) owed.Request = null;
        }

        /// <summary>
        /// The player chose to start again as a new guest after the server refused this device's key: the key is dropped (the old guest stays on the server,
        /// and what the device kept for it stays on the device) and the next guest starts at the age screen. The choice is about one refusal: the key the player was
        /// shown it for (<paramref name="refusedKey"/>, <c>Details["keyThumbprint"]</c> of the error) and the attempt number it carried (<paramref name="refusedAttempt"/>,
        /// <c>Details["keyAttempt"]</c>; for the key this client remembers, else its own). The key goes only while the device still holds that key and no attempt with it
        /// was made after that refusal: a guest opened since (here or in another client), a later refusal, a choice from a screen that is out of date, another key, an attempt
        /// number the call cannot name, or a store that does not answer all keep it. Only a client that never threw a refusal drops whatever key the device holds.
        /// Nothing is dropped while a guest is signed in: sign out first.
        /// </summary>
        internal async Task StartNewGuestAsync(string? refusedKey = null, long? refusedAttempt = null)
        {
            using (await state.LockAsync())
            {
                await SettleOwedAsync();
                var about = refusedKey ?? refused?.Thumbprint;
                var number = refusedAttempt ?? (refused != null && refused.Value.Thumbprint == about ? refused.Value.Attempt : (long?)null);
                var kept = await DeviceKeyAsync();
                var standing = about == null || (kept != null && kept.Thumbprint == about && number != null && kept.Attempts == number);
                // The key is not the one refused, or an attempt was made with it since that refusal (a guest opened, here or in another client), or a guest is signed in with it now: it is that guest's way back and stays.
                if (!standing || (kept != null && (await state.StoredAsync())?.Kind == "guest")) return;
                // A key kept because its deleted guest's erasure note could not be written goes only once the note is.
                if (!await state.NoteIfRetainedAsync(kept?.Subject)) throw new KrtuworksException("storage_unavailable", "This device could not save the change. Try again.");
                await secrets.DeleteAsync(state.Key("deviceKey"));
                var meta = await state.MetaAsync();
                meta.GuestRequest = null;
                await state.SaveMeta(meta);
                refused = null;
            }
        }

        /// <summary>The error the game sees for a key the server refused for a reason that does not end the guest: the player can try again, sign in with a Krtuworks ID or start a new guest.</summary>
        static KrtuworksException KeyRefused(KrtuworksException err, (string Thumbprint, long Attempt)? refusal)
        {
            var why = (string?)err.Details["description"] ?? err.Message;
            if (why.Contains("app_suspended")) return new KrtuworksException("app_suspended", "The app is frozen for now.", 403, err.RetryAfter, err.Details);
            if (why.Contains("account_deletion_pending")) return new KrtuworksException("account_deletion_pending", "This account is waiting to be deleted.", 403);
            if (why.Contains("sanctioned")) return new KrtuworksException("sanctioned", "The player is banned from this app.", 403);
            return new KrtuworksException("device_key_refused", "This device's guest could not be opened.", 400, null, new JObject { ["description"] = why, ["keyThumbprint"] = refusal?.Thumbprint, ["keyAttempt"] = refusal?.Attempt });
        }

        /// <summary>
        /// Plays as a guest (or, on a platform that gives a ticket, as the platform account's player). A new guest needs the age screen's
        /// answers (13 or older, the current terms); they are kept and tried again on later launches when the
        /// server could not make the guest now. A sign-in the player starts meanwhile wins.
        /// </summary>
        internal async Task<Player> SignInAsync(string? birthDate, string? acceptedTerms, bool viaTicket)
        {
            // The terms are the ones the player accepted on the screen the game showed: they are never made up here.
            if (birthDate != null && string.IsNullOrEmpty(acceptedTerms)) throw new KrtuworksException("birth_date_required", "A birth date comes with the terms the player accepted: pass the accepted terms.", 400);
            Player player;
            bool created;
            // The epoch and the intent as they were before waiting for the lock: a sign-in or a sign-out that moves either while this waits or while the grant is out ends this guest.
            var intent = state.Intents;
            var epoch = (await state.MetaAsync()).Epoch;
            using (await state.LockAsync())
            {
                await SettleOwedAsync();
                var current = await state.StoredAsync();
                if (current != null)
                {
                    await state.AdoptFromAnotherFlowAsync(current);
                    return state.Player!;
                }
                var meta = await state.MetaAsync();
                await KeepRequestAsync(meta, birthDate, acceptedTerms);
                var request = meta.GuestRequest;
                (StoredTokens, bool) result;
                for (var deleted = false; ; )
                {
                    try
                    {
                        result = await GrantAsync(request, viaTicket);
                        break;
                    }
                    catch (KrtuworksException e) when (e.Code == "invalid_grant")
                    {
                        if (!deleted && ((string?)e.Details["description"] ?? e.Message).Contains("account_deleted"))
                        {
                            // The guest this device's key belongs to is gone: it starts again from the age screen (or from the answers given with this call).
                            deleted = true;
                            await ForgetDeletedGuestAsync(attempt?.Subject);
                            // Kept before the next network step: a transient failure there leaves these answers (and only these) for the retry.
                            if (birthDate != null) request = new GuestRequest { BirthDate = birthDate, AcceptedTerms = acceptedTerms! };
                            await KeepForNewGuestAsync(request);
                            continue;
                        }
                        (string, long)? named = attempt == null ? ((string, long)?)null : (attempt.Thumbprint, attempt.Number);
                        var refusal = KeyRefused(e, named);
                        if (refusal.Code == "device_key_refused") refused = named;
                        throw refusal;
                    }
                }
                var now = await state.MetaAsync();
                if (now.Epoch != epoch || state.Intents != intent) throw new KrtuworksException("context_changed", "A sign-in started while the guest was being made; the guest was not used.");
                now.GuestRequest = null;
                await state.SaveMeta(now);
                // The tokens are the commit point: what follows is memory only, so the call cannot fail after the session exists and the event is never lost.
                await state.AdoptAsync(result.Item1);
                player = state.Player!;
                created = result.Item2;
            }
            state.Emit(new IdentityChange { Type = player.Kind == PlayerKind.Guest ? "guest" : "signed_in", Player = player, Created = created });
            return player;
        }

        /// <summary>The age screen's answers are kept to be tried again on later launches; terms that moved on while the request waited become the ones the player accepted now.</summary>
        async Task KeepRequestAsync(IdentityMeta meta, string? birthDate, string? acceptedTerms)
        {
            if (birthDate != null)
            {
                meta.GuestRequest = new GuestRequest { BirthDate = birthDate, AcceptedTerms = acceptedTerms! };
                await state.SaveMeta(meta);
            }
            else if (acceptedTerms != null && meta.GuestRequest != null && meta.GuestRequest.AcceptedTerms != acceptedTerms)
            {
                meta.GuestRequest.AcceptedTerms = acceptedTerms;
                await state.SaveMeta(meta);
            }
        }

        /// <summary>The guest grant, with the platform's ticket first where it gives one; a ticket that never reached the server is cancelled.</summary>
        async Task<(StoredTokens, bool)> GrantAsync(GuestRequest? request, bool viaTicket)
        {
            string? ticket = null;
            if (viaTicket)
            {
                ticket = platform == null ? null : await platform.GetWebApiTicketAsync();
                if (ticket == null) throw new KrtuworksException(opts.Traits.Ticket!.UnavailableCode, $"{opts.Traits.Ticket.Label} gave no ticket.");
            }
            var use = new TicketUse();
            try
            {
                try { return await GuestGrant(request, ticket, use); }
                catch (KrtuworksException e) when (ticket != null && e.Code == opts.Traits.Ticket!.NotConfiguredCode) { return await GuestGrant(request, null, use); }
            }
            catch (Exception e)
            {
                if (!use.Sent) CancelTicket(ticket);
                // An answer the server will give again (a date that is not a date, a player under 13) is not kept to be sent at every launch.
                if (e is KrtuworksException refused && (refused.Code == "too_young" || refused.Code == "invalid_birth_date"))
                {
                    var kept = await state.MetaAsync();
                    kept.GuestRequest = null;
                    await state.SaveMeta(kept);
                }
                throw;
            }
        }
    }
}
