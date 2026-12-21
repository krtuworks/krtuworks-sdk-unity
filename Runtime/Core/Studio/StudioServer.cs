#nullable enable
using System.Threading.Tasks;
using Krtuworks.Internal;

namespace Krtuworks
{
    /// <summary>
    /// What the game's player side needs to talk to the studio's own server: the player's narrow token, calls that carry it, the device's proof
    /// for a challenge and the platform's licence proof. Krtuworks never sees the device proof.
    /// </summary>
    public sealed class StudioServer
    {
        readonly StudioCalls calls;
        readonly StudioTokens tokens;
        readonly ServerDeviceKey deviceKey;
        readonly LicenceProofs licences;

        internal StudioServer(StudioCalls calls, StudioTokens tokens, ServerDeviceKey deviceKey, LicenceProofs licences)
        {
            this.calls = calls;
            this.tokens = tokens;
            this.deviceKey = deviceKey;
            this.licences = licences;
        }

        /// <summary>The narrow token of the player playing now (kept until 30 s before it ends; one fetch at a time).</summary>
        public Task<string> GetTokenAsync() => calls.TokenAsync();

        /// <summary>A call to the studio's server with the player's narrow token; the studio's answer is returned whatever its status.</summary>
        public Task<StudioResponse> SendAsync(string url, StudioRequest request) => calls.SendAsync(url, request);

        /// <summary>The device key signs <paramref name="challenge"/> (1 to 200 characters of A-Z a-z 0-9 . _ ~ -).</summary>
        public Task<DeviceProof> DeviceProofAsync(string challenge) => deviceKey.ProveAsync(challenge);

        /// <summary>The device key's RFC 7638 thumbprint.</summary>
        public Task<string> DeviceIdAsync() => deviceKey.ThumbprintAsync();

        /// <summary>A fresh licence proof of the platform the game runs on; `licence_proof_unavailable` where the platform gives none.</summary>
        public Task<LicenceProof> LicenceProofAsync() => licences.ProveAsync();

        internal void Forget() => tokens.Clear();
    }
}
