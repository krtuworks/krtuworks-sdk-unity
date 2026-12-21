#nullable enable
using Krtuworks.Internal;
using System;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace Krtuworks
{
    /// <summary>The ways a player comes in: as a guest, with the game service's identity, with Krtuworks ID in the browser or an app. What waits for an anonymous player is written down first.</summary>
    internal sealed class SignIns
    {
        readonly Identity identity;
        readonly EventQueue events;
        readonly IPlatformIdentityBridge? identityBridge;
        readonly bool platformGivesTickets;
        readonly CancellationToken stop;

        /// <param name="platformGivesTickets">The platform gives a ticket that proves who is playing and its module is here to give it.</param>
        internal SignIns(Identity identity, EventQueue events, IPlatformIdentityBridge? identityBridge, bool platformGivesTickets, CancellationToken stop)
        {
            this.identity = identity;
            this.events = events;
            this.identityBridge = identityBridge;
            this.platformGivesTickets = platformGivesTickets;
            this.stop = stop;
        }

        internal Task<Player> AsGuestAsync(string? birthDate, string? acceptedTerms) => identity.SignInAsGuestAsync(birthDate, acceptedTerms, platformGivesTickets);

        internal async Task<Player> WithPlatformAsync()
        {
            var bridge = identityBridge ?? throw new KrtuworksException("platform_identity_unavailable", "This build has no game identity bridge.");
            var proof = await bridge.GetProofAsync(stop)
                ?? throw new KrtuworksException("platform_identity_unavailable", "The player is not signed in to the game service on this device.");
            await events.PersistAsync();
            return await identity.SignInWithPlatformAsync(proof.Provider, proof.Proof);
        }

        internal async Task<Player> WithBrowserAsync(Action<string> openBrowser, CancellationToken cancel, bool carryGuest)
        {
            await events.PersistAsync();
            return await identity.SignInWithBrowserAsync(openBrowser, cancel, carryGuest);
        }

        internal async Task<Player> WithAppAsync(Func<string, string, CancellationToken, Task<string>> authenticate, CancellationToken cancel, bool carryGuest)
        {
            await events.PersistAsync();
            return await identity.SignInWithAppAsync(authenticate, cancel, carryGuest);
        }

        /// <summary>The game identity bridge's proof as the server takes it (the proof says which service it is from); null when the player is not signed in to the game service.</summary>
        internal async Task<JObject?> SessionProofAsync() => (await identityBridge!.GetProofAsync(stop))?.ForSession();
    }
}
