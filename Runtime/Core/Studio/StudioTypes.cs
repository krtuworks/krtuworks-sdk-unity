#nullable enable
using System.Collections.Generic;
using System.Text;
using Newtonsoft.Json.Linq;

namespace Krtuworks
{
    /// <summary>A call from the player's game to the studio's own server.</summary>
    public sealed class StudioRequest
    {
        public string Method = "GET";
        /// <summary>Sent as given; the `authorization` header is always the player's narrow token.</summary>
        public Dictionary<string, string>? Headers;
        /// <summary>A JSON body (sent as application/json). Not with <see cref="Body"/>.</summary>
        public JToken? Json;
        /// <summary>A raw body; its content type goes in <see cref="Headers"/>. Not with <see cref="Json"/>.</summary>
        public byte[]? Body;
        /// <summary>The player the call is made for; default the player playing when the call starts. Any other player's call is not sent (`context_changed`).</summary>
        public string? Owner;
        /// <summary>How long the studio's answer is waited for; none = the transport's own limit.</summary>
        public int? TimeoutMs;
    }

    /// <summary>The studio server's answer, whatever its status.</summary>
    public sealed class StudioResponse
    {
        public int Status;
        public Dictionary<string, string> Headers = new Dictionary<string, string>();
        public byte[] Body = new byte[0];

        public string Text => Encoding.UTF8.GetString(Body);
    }

    /// <summary>The device key's public half, as a JWK.</summary>
    public sealed class DevicePublicKey
    {
        public string Kty = "EC";
        public string Crv = "P-256";
        public string X = "";
        public string Y = "";
    }

    /// <summary>A challenge signed by the device's server key (ES256, raw r||s, base64url).</summary>
    public sealed class DeviceProof
    {
        public string Challenge = "";
        public DevicePublicKey PublicKey = new DevicePublicKey();
        public string Signature = "";
    }

    /// <summary>What the game sends its own server to prove the player owns the game on the platform it runs on.</summary>
    public sealed class LicenceProof
    {
        /// <summary>The platform's name as the server knows it (`STEAM`).</summary>
        public string Platform = "";
        /// <summary>The platform's proof members (Steam: `steamTicket`).</summary>
        public JObject Proof = new JObject();
    }
}
