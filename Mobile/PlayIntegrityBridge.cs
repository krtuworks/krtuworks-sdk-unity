#nullable enable
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace Krtuworks.Mobile
{
    /// <summary>
    /// Android device proof over Google's Play Integrity API, through its native helper: a standard request whose request hash is the
    /// server's challenge, for the Google Cloud project linked to the app in the Play Console. The proof is <c>{integrityToken}</c>; no key is kept.
    /// </summary>
    public sealed class PlayIntegrityBridge : IDeviceProofBridge
    {
        readonly INativeCall native;
        readonly string cloudProjectNumber;

        /// <param name="cloudProjectNumber">The number of the Google Cloud project linked to the app in the Play Console.</param>
        public PlayIntegrityBridge(INativeCall native, string cloudProjectNumber)
        {
            this.native = native;
            this.cloudProjectNumber = cloudProjectNumber;
        }

        public Task<string?> KeyIdAsync(CancellationToken cancel = default) => Task.FromResult<string?>(null);

        public async Task<JObject> ProveAsync(string challenge, bool? keyKnown, CancellationToken cancel = default)
        {
            if (cloudProjectNumber.Length == 0) throw new KrtuworksException("licence_proof_unavailable", "Play Integrity needs the Cloud project number (deviceProof.android.cloudProjectNumber).");
            var token = NativeReply.Text(NativeReply.Parse(await native.InvokeAsync("token", cloudProjectNumber, challenge)), "token");
            return new JObject { ["integrityToken"] = token ?? throw new KrtuworksException("licence_proof_unavailable", "Play Integrity gave no token.") };
        }
    }
}
