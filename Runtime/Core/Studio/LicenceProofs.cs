#nullable enable
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace Krtuworks.Internal
{
    /// <summary>
    /// The proof the game's own server passes on so the platform proves the player plays where they say. A platform whose row has a ticket gives a
    /// fresh ticket from its services, in the member the row names; a platform whose row proves by device asks the server for a one-time challenge
    /// and has its device proof bridge bind the platform's attestation to it. A platform with neither, or whose services or bridge are not there,
    /// gives no proof: never another platform's.
    /// </summary>
    internal sealed class LicenceProofs
    {
        const string DeviceProofPath = "/v1/me/device-proof";

        readonly Resolved opts;
        readonly IPlatformServices? platform;
        readonly Api api;
        readonly IDeviceProofBridge? deviceProof;

        internal LicenceProofs(Resolved opts, IPlatformServices? platform, Api api, IDeviceProofBridge? deviceProof)
        {
            this.opts = opts;
            this.platform = platform;
            this.api = api;
            this.deviceProof = deviceProof;
        }

        string PlatformLabel => string.IsNullOrEmpty(opts.Platform) ? "This platform" : opts.Platform;

        internal Task<LicenceProof> ProveAsync()
        {
            if (opts.Traits.Ticket != null) return TicketProofAsync(opts.Traits.Ticket);
            if (opts.Traits.DeviceProof) return DeviceProofAsync();
            throw new KrtuworksException("licence_proof_unavailable", $"{PlatformLabel} gives no proof of the player's platform.");
        }

        async Task<LicenceProof> TicketProofAsync(PlatformTicket row)
        {
            if (!(platform is IPlatformLicenceTickets tickets)) throw new KrtuworksException("licence_proof_unavailable", $"{PlatformLabel} gives no licence ticket.");
            var ticket = await tickets.GetLicenceTicketAsync();
            if (string.IsNullOrEmpty(ticket)) throw new KrtuworksException(row.UnavailableCode, $"{row.Label} gave no licence ticket.");
            return new LicenceProof { Platform = opts.Platform, Proof = new JObject { [row.ProofField] = ticket } };
        }

        async Task<LicenceProof> DeviceProofAsync()
        {
            var bridge = deviceProof ?? throw new KrtuworksException("licence_proof_unavailable", "This build gave the SDK no device proof bridge (DeviceProofBridge).");
            var keyId = await bridge.KeyIdAsync();
            var body = new JObject { ["platform"] = opts.Platform };
            if (keyId != null) body["keyId"] = keyId;
            var answer = await api.PlayerAsync(DeviceProofPath, new PlayerCall { Method = "POST", Json = body });
            var challenge = answer.Json?["challenge"]?.Type == JTokenType.String ? (string)answer.Json["challenge"]! : null;
            if (string.IsNullOrEmpty(challenge)) throw new KrtuworksException("invalid_response", "The server gave no device proof challenge.");
            bool? keyKnown = keyId != null && answer.Json?["keyKnown"]?.Type == JTokenType.Boolean ? (bool)answer.Json["keyKnown"]! : (bool?)null;
            var proof = await bridge.ProveAsync(challenge!, keyKnown);
            proof["challenge"] = challenge;
            return new LicenceProof { Platform = opts.Platform, Proof = proof };
        }
    }
}
