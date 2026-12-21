#nullable enable
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace Krtuworks.Internal
{
    /// <summary>
    /// The device's key for the studio's own server: a P-256 pair made on first use, kept in the secret store under its own name beside the guest key.
    /// It is no guest's and no account's: sign-out, a merge and an account's deletion leave it alone, and it is never sent to Krtuworks.
    /// </summary>
    internal sealed class ServerDeviceKey
    {
        const string SigningPrefix = "krtuworks-device-proof:";
        static readonly Regex ChallengeShape = new Regex(@"\A[A-Za-z0-9._~-]{1,200}\z");

        readonly ISecretStore secrets;
        readonly string name;
        readonly ProcessScope scope;

        internal ServerDeviceKey(Resolved opts, ISecretStore secrets)
        {
            this.secrets = secrets;
            name = $"krtu:{opts.ClientId}:serverDeviceKey";
            scope = ProcessScope.Of(secrets);
        }

        /// <summary>The key; made when there is none. Another process sharing the store may make it at the same time: the lock lets one do it, the other reads it.</summary>
        async Task<DeviceKey> KeyAsync()
        {
            var have = await Json.Get<DeviceKey>(secrets, name);
            if (have != null) return have;
            using (await Locks.Take(name, scope))
            {
                have = await Json.Get<DeviceKey>(secrets, name);
                if (have != null) return have;
                var made = DeviceKey.Create();
                try { await Json.Put(secrets, name, made); }
                catch (System.Exception) { throw new KrtuworksException("storage_unavailable", "This device could not save its key. Try again."); }
                return made;
            }
        }

        internal async Task<string> ThumbprintAsync() => (await KeyAsync()).Thumbprint;

        /// <summary>Signs `krtuworks-device-proof:` + the challenge; a challenge outside the server's alphabet and length is refused before anything is signed.</summary>
        internal async Task<DeviceProof> ProveAsync(string challenge)
        {
            if (challenge == null || !ChallengeShape.IsMatch(challenge))
                throw new KrtuworksException("invalid_request", "The challenge is 1 to 200 characters of A-Z a-z 0-9 . _ ~ -.");
            var key = await KeyAsync();
            var signature = key.Sign(Encoding.UTF8.GetBytes(SigningPrefix + challenge));
            return new DeviceProof
            {
                Challenge = challenge,
                PublicKey = new DevicePublicKey { X = key.X, Y = key.Y },
                Signature = Ids.Base64Url(signature),
            };
        }
    }
}
