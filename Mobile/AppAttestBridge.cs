#nullable enable
using System;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace Krtuworks.Mobile
{
    /// <summary>
    /// iOS device proof over Apple's App Attest (DCAppAttestService), through its native helper: a key the device keeps is attested once
    /// (<c>{keyId, attestation}</c>), then each proof is an assertion of it (<c>{keyId, assertion}</c>). The server says before each proof
    /// whether it still knows the key; when it does not, the helper makes and attests a new one. The challenge is hashed here
    /// (SHA-256 of its text, App Attest's clientDataHash).
    /// </summary>
    public sealed class AppAttestBridge : IDeviceProofBridge
    {
        readonly INativeCall native;

        public AppAttestBridge(INativeCall native) => this.native = native;

        public async Task<string?> KeyIdAsync(CancellationToken cancel = default) =>
            NativeReply.Text(NativeReply.Parse(await native.InvokeAsync("keyId")), "keyId");

        public async Task<JObject> ProveAsync(string challenge, bool? keyKnown, CancellationToken cancel = default)
        {
            var hash = Convert.ToBase64String(SHA256.Create().ComputeHash(Encoding.UTF8.GetBytes(challenge)));
            var keyId = keyKnown == true ? await KeyIdAsync(cancel) : null;
            if (keyId != null)
            {
                var assertion = NativeReply.Text(NativeReply.Parse(await native.InvokeAsync("assert", keyId, hash)), "assertion");
                return new JObject { ["keyId"] = keyId, ["assertion"] = assertion ?? throw Unavailable() };
            }
            var attested = NativeReply.Parse(await native.InvokeAsync("attest", hash));
            var newKey = NativeReply.Text(attested, "keyId");
            var attestation = NativeReply.Text(attested, "attestation");
            if (newKey == null || attestation == null) throw Unavailable();
            return new JObject { ["keyId"] = newKey, ["attestation"] = attestation };
        }

        static KrtuworksException Unavailable() => new KrtuworksException("licence_proof_unavailable", "App Attest gave no proof.");
    }
}
