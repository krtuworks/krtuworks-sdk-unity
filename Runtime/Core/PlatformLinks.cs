#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Krtuworks.Internal;
using Newtonsoft.Json.Linq;

namespace Krtuworks
{
    /// <summary>
    /// The platform accounts the player mirrors with in this app (Steam, Game Center as `IOS`, Play Games as `ANDROID`) and the
    /// player's answer about them. An answer or a removal needs the open session (one is opened when sessions are on), and the account must be the one that session proved.
    /// </summary>
    public sealed class PlatformLinks
    {
        readonly Api api;
        readonly Func<bool, Task<string?>> sessionId;
        readonly Func<SessionInfo?> session;

        internal PlatformLinks(Api api, Func<bool, Task<string?>> sessionId, Func<SessionInfo?> session)
        {
            this.api = api;
            this.sessionId = sessionId;
            this.session = session;
        }

        async Task<string> OpenSessionAsync() =>
            await sessionId(true) ?? throw new KrtuworksException("session_not_open", "This call needs an open session; turn the sessions module on.", 422);

        /// <summary>`GET /v1/me/platform-links`.</summary>
        public async Task<IReadOnlyList<PlatformLink>> GetAsync()
        {
            var answer = await api.PlayerAsync("/v1/me/platform-links", new PlayerCall());
            var links = answer.Json?["links"] as JArray ?? new JArray();
            return links.Select(SessionKeeper.LinkOf).OfType<PlatformLink>().ToList();
        }

        /// <summary>The player's answer for the platform account waiting for it (<paramref name="allow"/> true or false); the link as it stands after.</summary>
        public async Task<PlatformLink> ConsentAsync(string platform, string platformAccountId, bool allow)
        {
            var id = await OpenSessionAsync();
            var answer = await api.PlayerAsync("/v1/me/platform-links/consent", new PlayerCall
            {
                Method = "POST",
                Json = new JObject { ["platform"] = platform, ["platformAccountId"] = platformAccountId, ["allow"] = allow, ["sessionId"] = id },
            });
            var after = SessionKeeper.LinkOf(answer.Json?["platformLink"]) ?? throw new KrtuworksException("unknown", "The server's answer carried no platform link.");
            var open = session();
            if (open != null && open.Id == id && open.PlatformLink?.PlatformAccountId == after.PlatformAccountId) open.PlatformLink = after;
            return after;
        }

        /// <summary>Removes the player's platform account from every app of the player (the same removal the account site makes); true when it was removed.</summary>
        public async Task<bool> RemoveAsync(string platform, string platformAccountId)
        {
            var id = await OpenSessionAsync();
            var answer = await api.PlayerAsync("/v1/me/platform-links/remove", new PlayerCall
            {
                Method = "POST",
                Json = new JObject { ["platform"] = platform, ["platformAccountId"] = platformAccountId, ["sessionId"] = id },
            });
            return (bool?)answer.Json?["removed"] == true;
        }
    }
}
