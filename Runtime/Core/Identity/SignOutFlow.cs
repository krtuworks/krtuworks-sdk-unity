#nullable enable
using System.Collections.Generic;
using System.Threading.Tasks;
using Krtuworks.Internal;

namespace Krtuworks
{
    /// <summary>Signing out in two halves, so what the caller does between them (sending the queue, ending the session) is for the player who signed out.</summary>
    internal sealed class SignOutFlow
    {
        readonly IdentityState state;
        readonly TokenEndpoint endpoint;

        internal SignOutFlow(IdentityState state, TokenEndpoint endpoint)
        {
            this.state = state;
            this.endpoint = endpoint;
        }

        /// <summary>Whether the player signed out on purpose and has not signed in since.</summary>
        internal async Task<bool> ByPlayerAsync() => (await state.MetaAsync()).SignedOutByPlayer;

        /// <summary>
        /// The first half of a sign-out, before the caller's own work (sending the queue, ending the session):
        /// sign-ins and guests started before it are stopped now, and it names the player it is for.
        /// </summary>
        internal async Task<SignOutTicket> BeginAsync()
        {
            using (await state.LockAsync())
            {
                var meta = await state.MetaAsync();
                meta.Epoch++;
                meta.GuestRequest = null;
                await state.SaveMeta(meta);
                var stored = await state.StoredAsync();
                return new SignOutTicket { Subject = stored?.Subject, SignIn = stored?.SignIn, RefreshToken = stored?.RefreshToken, Via = stored?.Via };
            }
        }

        /// <summary>
        /// The second half: forgets the player the sign-out was started for. A player who signed in while the
        /// caller was busy stays signed in; the old player's token is revoked unless the newer sign-in is of the same player (its grant is the same). Says whether it signed out.
        /// </summary>
        internal async Task<bool> FinishAsync(SignOutTicket ticket)
        {
            // The revocation is sent under the identity lock: it ends the grant of the token, and a sign-in of the same player reuses that grant, so a
            // sign-in must not be able to complete between the check and the answer (the revocation would then end the session it just made).
            using (await state.LockAsync())
            {
                var stored = await state.StoredAsync();
                var cleared = stored?.Subject == ticket.Subject && stored?.SignIn == ticket.SignIn;
                string? refreshToken;
                if (cleared)
                {
                    var meta = await state.MetaAsync();
                    meta.SignedOutByPlayer = true;
                    await state.SaveMeta(meta);
                    await state.AdoptAsync(null);
                    // Queued under the lock and delivered after it, in order: a sign-in waiting for the lock is told after this notice, so a late notice never follows a newer sign-in.
                    state.Emit(new IdentityChange { Type = "signed_out", Reason = "signed_out" });
                    // The same player may have refreshed meanwhile: the token to revoke is the one held now.
                    refreshToken = stored?.Via == "oidc" ? stored.RefreshToken : null;
                }
                // A newer sign-in of the same player lives on the grant this token belongs to: revoking the token would end the new session too.
                else refreshToken = stored != null && stored.Subject == ticket.Subject ? null : ticket.Via == "oidc" ? ticket.RefreshToken : null;
                if (refreshToken != null) await RevokeAsync(refreshToken);
                return cleared;
            }
        }

        async Task RevokeAsync(string refreshToken)
        {
            try
            {
                await endpoint.Token(new Dictionary<string, string?> { ["token"] = refreshToken, ["token_type_hint"] = "refresh_token" }, "/oidc/token/revocation");
            }
            catch (KrtuworksException) { /* offline: the token expires on its own */ }
        }
    }
}
