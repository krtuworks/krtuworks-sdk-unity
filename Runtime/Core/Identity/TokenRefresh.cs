#nullable enable
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Krtuworks.Internal;

namespace Krtuworks
{
    /// <summary>The player's access token: handed out while it is good, refreshed (one refresh at a time) when it is about to expire, and what the refresh's answer means for the sign-in.</summary>
    internal sealed class TokenRefresh
    {
        const long RefreshEarlyMs = 60_000;

        readonly Resolved opts;
        readonly ISecretStore secrets;
        readonly Clock clock;
        readonly IdentityState state;
        readonly TokenEndpoint endpoint;
        readonly SessionEnds ends;
        readonly Func<StoredTokens, Task<StoredTokens>> guestAgain;
        readonly SingleFlight<StoredTokens> refreshing = new SingleFlight<StoredTokens>();

        /// <param name="guestAgain">A guest whose refresh token is gone signs in again with its key; under the identity lock.</param>
        internal TokenRefresh(Resolved opts, ISecretStore secrets, Clock clock, IdentityState state, TokenEndpoint endpoint, SessionEnds ends, Func<StoredTokens, Task<StoredTokens>> guestAgain)
        {
            this.opts = opts;
            this.secrets = secrets;
            this.clock = clock;
            this.state = state;
            this.endpoint = endpoint;
            this.ends = ends;
            this.guestAgain = guestAgain;
        }

        /// <summary>A valid access token, refreshed first when it is about to expire (or `force`). One refresh at a time.</summary>
        internal async Task<string> AccessTokenAsync(bool force) => (await CredentialsAsync(force)).AccessToken;

        /// <summary>
        /// The access token together with the player it belongs to, read from the same stored tokens object: a
        /// refresh may hand back another player's tokens (another flow signed in meanwhile), and only the pair says whose.
        /// </summary>
        internal async Task<(string AccessToken, string Subject)> CredentialsAsync(bool force)
        {
            var t = state.Tokens ?? throw IdentityState.SignedOut();
            if (!force && t.AccessExpiresAt - RefreshEarlyMs > clock.ServerNowMs) return (t.AccessToken, t.Subject);
            var next = await refreshing.Run(() => RefreshAsync(t.AccessToken));
            return (next.AccessToken, next.Subject);
        }

        async Task<StoredTokens> RefreshAsync(string usedAccess)
        {
            using (await state.LockAsync())
            {
                var stored = await state.StoredAsync();
                if (stored == null)
                {
                    var had = state.Tokens != null;
                    await state.AdoptAsync(null);
                    // Another process signed the player out: this one tells the app too.
                    if (had) state.Emit(new IdentityChange { Type = "signed_out", Reason = "signed_out" });
                    throw IdentityState.SignedOut();
                }
                if (stored.AccessToken != usedAccess && stored.AccessExpiresAt - RefreshEarlyMs > clock.ServerNowMs)
                {
                    await state.AdoptFromAnotherFlowAsync(stored);
                    return stored;
                }
                if (stored.Subject != state.Tokens?.Subject) await state.AdoptFromAnotherFlowAsync(stored);
                if (stored.RefreshToken == null)
                {
                    if (stored.Kind == "guest") return await guestAgain(stored);
                    await state.AdoptAsync(null);
                    state.Emit(new IdentityChange { Type = "signed_out", Reason = "expired" });
                    throw IdentityState.SignedOut();
                }
                var answer = await SendRefreshAsync(stored);
                if (answer.Status == 200)
                {
                    var next = endpoint.TokensFrom(answer.Json, stored.Kind, stored, stored.Via, true);
                    await state.AdoptAsync(next);
                    return next;
                }
                return await Refused(stored, Wire.ErrorOf(answer));
            }
        }

        Task<Answer> SendRefreshAsync(StoredTokens stored)
        {
            var fields = new Dictionary<string, string?> { ["grant_type"] = "refresh_token", ["refresh_token"] = stored.RefreshToken };
            if (stored.Via == "device") return endpoint.Token(fields, "/v1/device/token", opts.DeviceClientId);
            fields["resource"] = Resolved.DevResource;
            return endpoint.Token(fields);
        }

        /// <summary>A refresh the server refused, read by what it says; under the identity lock.</summary>
        async Task<StoredTokens> Refused(StoredTokens stored, KrtuworksException err)
        {
            if (err.Code != "invalid_grant") throw err;
            // Another process sharing the store may have refreshed since this one read the tokens: the refresh token spent here says nothing about
            // the newer ones, which are the player's now and stay.
            var current = await state.StoredAsync();
            if (current != null && current.Subject == stored.Subject && current.RefreshToken != stored.RefreshToken)
            {
                await state.AdoptFromAnotherFlowAsync(current);
                return current;
            }
            var why = (string?)err.Details["description"] ?? err.Message;
            if (why.Contains("account_merged")) return await ends.MarkMergedLocked(stored.Subject, null);
            // A frozen app keeps its grants: the same refresh token works again once it is resumed.
            if (why.Contains("app_suspended")) throw err;
            // A guest's deleted account is confirmed by its key (the grant that follows says so and drops the key); an account's ends here.
            var ended = (stored.Kind != "guest" && why.Contains("account_deleted")) || why.Contains("sanctioned") || why.Contains("account_deletion_pending");
            // Revoked or expired: a guest signs in again with its key, and keeps its tokens until that grant has answered.
            if (stored.Kind == "guest" && !ended) return await guestAgain(stored);
            if (why.Contains("account_deleted"))
            {
                await state.EndDeletedAsync(stored.Subject);
                throw ends.Deleted(stored.Subject);
            }
            await state.AdoptAsync(null);
            if (why.Contains("sanctioned")) throw ends.Sanctioned();
            if (why.Contains("account_deletion_pending")) throw ends.DeletionPending();
            state.Emit(new IdentityChange { Type = "signed_out", Reason = why });
            throw IdentityState.SignedOut();
        }
    }
}
