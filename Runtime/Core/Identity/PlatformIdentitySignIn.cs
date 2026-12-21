#nullable enable
using System.Collections.Generic;
using System.Threading.Tasks;
using Krtuworks.Internal;
using Newtonsoft.Json.Linq;

namespace Krtuworks
{
    /// <summary>Signs in as the Krtuworks ID a phone's game identity (Game Center, Play Games) is linked to.</summary>
    internal sealed class PlatformIdentitySignIn
    {
        internal const string PlatformIdentityGrant = "urn:krtuworks:params:oauth:grant-type:platform-identity";

        readonly IdentityState state;
        readonly TokenEndpoint endpoint;

        internal PlatformIdentitySignIn(IdentityState state, TokenEndpoint endpoint)
        {
            this.state = state;
            this.endpoint = endpoint;
        }

        /// <summary>
        /// Signs in as the Krtuworks ID the phone's game identity (<paramref name="provider"/> `GAME_CENTER` or `PLAY_GAMES`) is linked to:
        /// the grant carries the bridge's fresh proof. The guest playing here is not carried (the server never hears of it), so it does not wait for a merge;
        /// an account that is not linked (`invalid_grant`) leaves the player as they were.
        /// </summary>
        internal async Task<Player> SignInAsync(string provider, JObject proof)
        {
            // A sign-in the player starts: from here a guest being made is not used (before any wait, as in the browser sign-in).
            state.StartIntent();
            long epoch;
            using (await state.LockAsync())
            {
                var meta = await state.MetaAsync();
                meta.Epoch++;
                await state.SaveMeta(meta);
                epoch = meta.Epoch;
            }
            var answer = await endpoint.Token(new Dictionary<string, string?>
            {
                ["grant_type"] = PlatformIdentityGrant,
                ["provider"] = provider,
                ["proof"] = proof.ToString(Newtonsoft.Json.Formatting.None),
                ["scope"] = Resolved.PlayerScope,
                ["resource"] = Resolved.DevResource,
            });
            if (answer.Status != 200) throw Wire.ErrorOf(answer);
            Player player;
            using (await state.LockAsync())
            {
                var meta = await state.MetaAsync();
                if (meta.Epoch != epoch) throw new KrtuworksException("context_changed", "Another sign-in started after this one; this one was not used.");
                var before = await state.StoredAsync();
                var next = endpoint.TokensFrom(answer.Json, "account", before);
                // The tokens come first (the proof is spent): a record the store refuses is owed.
                await state.AdoptAsync(next);
                await state.SaveSignInRecordAsync(meta);
                player = state.Player!;
            }
            state.Emit(new IdentityChange { Type = "signed_in", Player = player });
            return player;
        }
    }
}
