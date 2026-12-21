#nullable enable
using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace Krtuworks.Mobile
{
    /// <summary>
    /// Game Center over its native helper: GameKit's identity verification signature. A player who is not signed in to Game Center, or a
    /// helper that fails, is no proof (null): the session then opens without one. GameKit signs the player in a moment after the app starts:
    /// while the helper says it has no answer yet (`pending`), the bridge asks again until <see cref="WaitMs"/> has passed or the client shuts down.
    /// </summary>
    public sealed class GameCenterBridge : IPlatformIdentityBridge
    {
        public const string Provider = "GAME_CENTER";

        /// <summary>How long a proof waits for GameKit's first answer.</summary>
        public int WaitMs = 10_000;
        /// <summary>How long between two questions while GameKit has not answered.</summary>
        public int PollMs = 250;

        readonly INativeCall native;

        public GameCenterBridge(INativeCall native) => this.native = native;

        public async Task<PlatformIdentityProof?> GetProofAsync(CancellationToken cancel = default)
        {
            try
            {
                var waited = Stopwatch.StartNew();
                JObject reply;
                while (IsPending(reply = NativeReply.Parse(await native.InvokeAsync("identityProof"))))
                {
                    if (waited.ElapsedMilliseconds >= WaitMs) return null;
                    await Task.Delay(PollMs, cancel);
                }
                var json = reply["gameCenter"] as JObject;
                var signature = NativeReply.Text(json, "signature");
                var publicKeyUrl = NativeReply.Text(json, "publicKeyUrl");
                var salt = NativeReply.Text(json, "salt");
                var playerId = NativeReply.Text(json, "playerId");
                if (json == null || string.IsNullOrEmpty(signature) || string.IsNullOrEmpty(publicKeyUrl) || string.IsNullOrEmpty(salt) || string.IsNullOrEmpty(playerId)
                    || json["timestamp"]?.Type != JTokenType.Integer) return null;
                var proof = new JObject
                {
                    ["playerIdKind"] = NativeReply.Text(json, "playerIdKind") ?? "TEAM", ["playerId"] = playerId, ["bundleId"] = NativeReply.Text(json, "bundleId") ?? "",
                    ["publicKeyUrl"] = publicKeyUrl, ["signature"] = signature, ["salt"] = salt, ["timestamp"] = (long)json["timestamp"]!,
                };
                var team = NativeReply.Text(json, "teamPlayerId");
                var game = NativeReply.Text(json, "gamePlayerId");
                if (team != null) proof["teamPlayerId"] = team;
                if (game != null) proof["gamePlayerId"] = game;
                return new PlatformIdentityProof { Provider = Provider, Key = "gameCenter", Proof = proof };
            }
            catch (Exception)
            {
                return null;
            }
        }

        static bool IsPending(JObject reply) => reply["pending"] is JValue flag && flag.Type == JTokenType.Boolean && (bool)flag;
    }
}
