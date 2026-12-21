#nullable enable
using System;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace Krtuworks.Mobile
{
    /// <summary>
    /// Play Games over its native helper: the one-time server auth code the server exchanges with the OAuth web client. A player who
    /// is not signed in to Play Games, or a helper that fails, is no proof (null): the session then opens without one.
    /// </summary>
    public sealed class PlayGamesBridge : IPlatformIdentityBridge
    {
        public const string Provider = "PLAY_GAMES";

        readonly INativeCall native;
        readonly string serverClientId;

        /// <param name="serverClientId">The OAuth web client id the server exchanges the auth code with.</param>
        public PlayGamesBridge(INativeCall native, string serverClientId)
        {
            this.native = native;
            this.serverClientId = serverClientId;
        }

        public async Task<PlatformIdentityProof?> GetProofAsync(CancellationToken cancel = default)
        {
            if (serverClientId.Length == 0) return null;
            try
            {
                var code = NativeReply.Text(NativeReply.Parse(await native.InvokeAsync("serverAuthCode", serverClientId)), "serverAuthCode");
                return string.IsNullOrEmpty(code) ? null : new PlatformIdentityProof { Provider = Provider, Key = "playGames", Proof = new JObject { ["serverAuthCode"] = code } };
            }
            catch (Exception)
            {
                return null;
            }
        }
    }
}
