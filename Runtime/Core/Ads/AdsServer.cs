#nullable enable
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace Krtuworks.Internal
{
    /// <summary>The ads module's one way to the server: its gate, the session, the player's calls, and a call repeated once after a lost answer.</summary>
    internal sealed class AdsServer
    {
        readonly Resolved options;
        readonly Api api;
        readonly Func<string?> subject;
        readonly Func<bool, Task<string?>> sessionId;
        readonly Func<string, bool> moduleOn;
        readonly AdsNetworks networks;

        internal AdsServer(Resolved options, Api api, Func<string?> subject, Func<bool, Task<string?>> sessionId, Func<string, bool> moduleOn, AdsNetworks networks)
        {
            this.options = options;
            this.api = api;
            this.subject = subject;
            this.sessionId = sessionId;
            this.moduleOn = moduleOn;
            this.networks = networks;
        }

        /// <summary>Ads are for games with an ad bridge, and off while the owner turned the module off (the emergency stop: nothing is asked of the server).</summary>
        internal void Gate()
        {
            if (!options.Game || networks.Count == 0) throw new KrtuworksException("platform_not_supported", "Ads need a game with an ad network's bridge.", 422);
            if (!moduleOn("ads")) throw new KrtuworksException("module_disabled", "Ads are off in this app.", 403);
        }

        internal async Task<string> SessionAsync() =>
            await sessionId(true) ?? throw new KrtuworksException("session_not_open", "Ads need an open session; none could be opened.", 422);

        /// <summary>The player who plays now.</summary>
        internal string? PlayerOrNull() => subject();

        internal string Player() => subject() ?? throw new KrtuworksException("signed_out", "No player is signed in.");

        internal Task<Answer> CallAsync(string path, string method = "GET", JObject? json = null, Dictionary<string, string?>? query = null) =>
            api.PlayerAsync(path, new PlayerCall { Method = method, Json = json, Query = query, Owner = Player() });

        /// <summary>A request sent again once after a lost answer, with the same body (and so the same request id: the server answers the same call); null when no answer came.</summary>
        internal async Task<Answer?> SendOnceMoreAsync(string path, JObject body)
        {
            for (var attempt = 0; attempt < 2; attempt++)
            {
                try { return await CallAsync(path, "POST", body); }
                catch (KrtuworksException err)
                {
                    if (err.Status != 0 || err.Code == "context_changed") throw;
                }
            }
            return null;
        }
    }
}
