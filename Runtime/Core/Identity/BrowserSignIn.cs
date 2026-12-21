#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Krtuworks.Internal;
using Newtonsoft.Json.Linq;

namespace Krtuworks
{
    /// <summary>Sign-in with Krtuworks ID: authorization code + PKCE in the system browser (a loopback return on a desktop, the app's own scheme on a phone).</summary>
    internal sealed class BrowserSignIn
    {
        const long PendingTtlMs = 10 * 60_000;

        readonly Resolved opts;
        readonly ISecretStore secrets;
        readonly Clock clock;
        readonly IdentityState state;
        readonly TokenEndpoint endpoint;
        readonly GuestSignIn guests;

        internal BrowserSignIn(Resolved opts, ISecretStore secrets, Clock clock, IdentityState state, TokenEndpoint endpoint, GuestSignIn guests)
        {
            this.opts = opts;
            this.secrets = secrets;
            this.clock = clock;
            this.state = state;
            this.endpoint = endpoint;
            this.guests = guests;
        }

        /// <summary>A phone's return address: the app's own scheme (RFC 8252 §7.1), registered for every app's native client.</summary>
        internal string AppScheme => $"com.krtuworks.{opts.Slug}";

        /// <summary>
        /// The address to send the player to (RFC 8252: the system browser, a loopback redirect). A guest
        /// playing here is carried along (`krtu_guest`). Starting a sign-in bumps the epoch. When the guest's
        /// proof cannot be made (offline, refused) the sign-in does not start: it throws `guest_carry_failed`,
        /// so the game can try again or sign in on purpose with `carryGuest` false.
        /// </summary>
        internal async Task<string> BeginAsync(string redirectUri, bool carryGuest)
        {
            // From here a guest being made in the background is not used: it ends with `context_changed` when it answers.
            state.StartIntent();
            await SweepPendingAsync();
            // The epoch this sign-in starts from: a sign-out or another sign-in while the guest's proof is made
            // moves it, and then this one must not start (it would come after the later decision).
            var seen = (await state.MetaAsync()).Epoch;
            var playing = state.Tokens;
            var carriedGuest = carryGuest ? await GuestProofAsync(playing) : null;
            var guestProof = carriedGuest?.Proof;
            var carried = carriedGuest?.Key.Subject;
            long epoch;
            using (await state.LockAsync())
            {
                var meta = await state.MetaAsync();
                if (meta.Epoch != seen) throw new KrtuworksException("context_changed", "The player signed out or another sign-in started meanwhile; this one was not started.");
                // A player who arrived while this one waited for the lock was not asked about carrying: the sign-in starts again from the player who plays now.
                if (state.Tokens?.Subject != playing?.Subject) throw new KrtuworksException("context_changed", "Another player arrived meanwhile; this sign-in was not started.");
                // The key that signed the proof is still the device's key, and still the carried guest's.
                if (carriedGuest != null && (await guests.DeviceKeyAsync())?.Thumbprint != carriedGuest.Key.Thumbprint) throw new KrtuworksException("context_changed", "The device key changed meanwhile; this sign-in was not started.");
                meta.Epoch++;
                await state.SaveMeta(meta);
                epoch = meta.Epoch;
            }
            var verifier = Ids.RandomToken(32);
            var stateParam = Ids.RandomToken(16);
            var nonce = Ids.RandomToken(16);
            await Json.Put(secrets, state.Key($"signin:{stateParam}"), new PendingSignIn { Verifier = verifier, Nonce = nonce, RedirectUri = redirectUri, Epoch = epoch, StartedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), Carried = carried });
            return AuthorizeUrl(redirectUri, verifier, stateParam, nonce, guestProof);
        }

        /// <summary>The proof of a guest playing here carried into the sign-in, with the key that signed it; null when this is no guest.</summary>
        sealed class CarriedGuest
        {
            internal string Proof = "";
            internal DeviceKey Key = null!;
        }

        async Task<CarriedGuest?> GuestProofAsync(StoredTokens? playing)
        {
            if (playing?.Kind != "guest") return null;
            var key = await guests.DeviceKeyAsync();
            // Going on without the guest would leave its progress behind: the sign-in does not start.
            if (key == null || !key.Known) throw new KrtuworksException("guest_carry_failed", "The guest could not be carried into the sign-in (it has no key). Try again, or sign in on purpose with carryGuest false.");
            // The key's guest is the one carried: a key of another guest than the one this instance plays (another process changed the device) is not a proof for this player.
            if (key.Subject != playing.Subject) throw new KrtuworksException("context_changed", "The device keeps the key of another guest than the one playing; this sign-in was not started.");
            try { return new CarriedGuest { Proof = await guests.ProofWith(key, "promote"), Key = key }; }
            catch (Exception err)
            {
                throw new KrtuworksException("guest_carry_failed", "The guest could not be carried into the sign-in (offline or refused). Try again, or sign in on purpose with carryGuest false.", inner: err);
            }
        }

        string AuthorizeUrl(string redirectUri, string verifier, string stateParam, string nonce, string? guestProof)
        {
            var query = new List<KeyValuePair<string, string>>
            {
                new KeyValuePair<string, string>("client_id", opts.ClientId),
                new KeyValuePair<string, string>("redirect_uri", redirectUri),
                new KeyValuePair<string, string>("response_type", "code"),
                new KeyValuePair<string, string>("scope", Resolved.PlayerScope),
                // offline_access only counts with prompt=consent (OIDC Core 11); no screen for the app's own players.
                new KeyValuePair<string, string>("prompt", "consent"),
                new KeyValuePair<string, string>("resource", Resolved.DevResource),
                new KeyValuePair<string, string>("code_challenge", Ids.Base64Url(Ids.Sha256(verifier))),
                new KeyValuePair<string, string>("code_challenge_method", "S256"),
                new KeyValuePair<string, string>("state", stateParam),
                new KeyValuePair<string, string>("nonce", nonce),
            };
            if (guestProof != null) query.Add(new KeyValuePair<string, string>("krtu_guest", guestProof));
            return $"{opts.IdOrigin}/oidc/auth?{string.Join("&", query.Select(q => $"{Uri.EscapeDataString(q.Key)}={Uri.EscapeDataString(q.Value)}"))}";
        }

        /// <summary>A sign-in the player never came back to leaves its record behind: the ones past their time are removed.</summary>
        async Task SweepPendingAsync()
        {
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            foreach (var key in await secrets.KeysAsync(state.Key("signin:")))
            {
                var pending = await Json.Get<PendingSignIn>(secrets, key);
                if (pending == null || now - pending.StartedAt > PendingTtlMs) await secrets.DeleteAsync(key);
            }
        }

        /// <summary>The query of a return address, read from the text (a phone's return has the app's own scheme, which <see cref="Uri"/> parses differently per runtime).</summary>
        static Dictionary<string, string> QueryOf(string url)
        {
            var q = new Dictionary<string, string>();
            var start = url.IndexOf('?');
            var end = url.IndexOf('#');
            var query = start < 0 ? "" : end > start ? url.Substring(start + 1, end - start - 1) : url.Substring(start + 1);
            foreach (var part in query.Split(new[] { '&' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var eq = part.IndexOf('=');
                var k = Uri.UnescapeDataString((eq < 0 ? part : part.Substring(0, eq)).Replace('+', ' '));
                var v = eq < 0 ? "" : Uri.UnescapeDataString(part.Substring(eq + 1).Replace('+', ' '));
                q[k] = v;
            }
            return q;
        }

        /// <summary>Finishes a sign-in from the address the browser came back to.</summary>
        internal async Task<Player> CompleteAsync(string callbackUrl)
        {
            var q = QueryOf(callbackUrl);
            if (!q.TryGetValue("state", out var stateParam)) throw new KrtuworksException("invalid_callback", "The address carries no sign-in.");
            var pending = await Json.Get<PendingSignIn>(secrets, state.Key($"signin:{stateParam}"));
            await secrets.DeleteAsync(state.Key($"signin:{stateParam}"));
            if (pending == null || DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - pending.StartedAt > PendingTtlMs)
                throw new KrtuworksException("invalid_callback", "This sign-in is unknown or too old: start it again.");
            if (q.TryGetValue("error", out var error)) throw new KrtuworksException(error, q.TryGetValue("error_description", out var d) ? d : "The sign-in did not finish.", 400);
            if (q.TryGetValue("iss", out var iss) && iss != opts.Issuer) throw new KrtuworksException("invalid_callback", "The answer came from another issuer.");
            if (!q.TryGetValue("code", out var code)) throw new KrtuworksException("invalid_callback", "The address carries no code.");
            Player player;
            bool promoted = false;
            using (await state.LockAsync())
            {
                var meta = await state.MetaAsync();
                if (meta.Epoch != pending.Epoch) throw new KrtuworksException("context_changed", "Another sign-in started after this one; this one was not used.");
                // The code is exchanged under the lock: a sign-out's revocation of the same player's grant is answered before or after it, never in the middle.
                var answer = await endpoint.Token(new Dictionary<string, string?>
                {
                    ["grant_type"] = "authorization_code",
                    ["code"] = code,
                    ["redirect_uri"] = pending.RedirectUri,
                    ["code_verifier"] = pending.Verifier,
                    ["resource"] = Resolved.DevResource,
                });
                if (answer.Status != 200) throw Wire.ErrorOf(answer);
                CheckIdToken(answer.Json?["id_token"], pending.Nonce);
                var before = await state.StoredAsync();
                var next = endpoint.TokensFrom(answer.Json, "account", before);
                // The guest became this Krtuworks ID: same player, its key retired by the server.
                promoted = before?.Kind == "guest" && before.Subject == next.Subject;
                string? retired = null;
                if (promoted)
                {
                    try { retired = (await guests.DeviceKeyAsync())?.Thumbprint; }
                    catch (Exception) { /* the key cannot be named: nothing to retire later */ }
                }
                // Signed in to an existing account: the guest that was carried folds into it once the server confirms.
                var waiting = IdentityState.NoteLeftGuest(meta, next, pending.Carried);
                // The account's tokens come first (the code is spent, they exist nowhere else): a record the store refuses is owed and written with the next meta save, a key that cannot be removed now is removed later.
                await state.AdoptAsync(next);
                await state.SaveSignInRecordAsync(meta, waiting);
                if (retired != null) await guests.RetireKeyAsync(retired);
                player = state.Player!;
            }
            state.Emit(new IdentityChange { Type = "signed_in", Player = player, Promoted = promoted });
            return player;
        }

        /// <summary>OIDC Core 3.1.3.7 for a token straight from the token endpoint over TLS: issuer, audience, nonce, time.</summary>
        void CheckIdToken(JToken? idToken, string nonce)
        {
            if (idToken?.Type != JTokenType.String) throw new KrtuworksException("invalid_response", "The sign-in answer carries no ID token.");
            var claims = Jwt.Claims((string)idToken!);
            var aud = claims["aud"] is JArray a ? a.Select(x => (string?)x).ToList() : new List<string?> { (string?)claims["aud"] };
            var fresh = claims["exp"]?.Type == JTokenType.Integer && (long)claims["exp"]! * 1000 > clock.ServerNowMs - 60_000;
            if ((string?)claims["iss"] != opts.Issuer || !aud.Contains(opts.ClientId) || (string?)claims["nonce"] != nonce || !fresh)
                throw new KrtuworksException("invalid_response", "The ID token is not for this sign-in.");
        }

        /// <summary>
        /// The whole desktop sign-in: a loopback listener on 127.0.0.1 (any port, RFC 8252 §7.3), the system
        /// browser opened on the sign-in page, the code exchanged when the browser comes back.
        /// </summary>
        internal async Task<Player> WithBrowserAsync(Action<string> openBrowser, CancellationToken cancel, bool carryGuest)
        {
            using var receiver = new LoopbackReceiver();
            var url = await BeginAsync($"http://127.0.0.1:{receiver.Port}/callback", carryGuest);
            openBrowser(url);
            var callback = await receiver.WaitAsync(cancel);
            return await CompleteAsync(callback);
        }

        /// <summary>
        /// The phone sign-in: the platform's authentication session (iOS ASWebAuthenticationSession, Android
        /// Custom Tabs + the app's scheme) opens the sign-in page and hands back the address it returned to.
        /// </summary>
        internal async Task<Player> WithAppAsync(Func<string, string, CancellationToken, Task<string>> authenticate, CancellationToken cancel, bool carryGuest)
        {
            var url = await BeginAsync($"{AppScheme}:/callback", carryGuest);
            var callback = await authenticate(url, AppScheme, cancel);
            return await CompleteAsync(callback);
        }
    }
}
