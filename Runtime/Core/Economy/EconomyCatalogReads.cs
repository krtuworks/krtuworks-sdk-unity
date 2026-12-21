#nullable enable
using Krtuworks.Internal;
using System.Collections.Generic;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace Krtuworks
{
    /// <summary>The app's catalog for the player.</summary>
    internal sealed class EconomyCatalogReads
    {
        readonly Resolved options;
        readonly EconomyCalls calls;
        readonly System.Func<bool, Task<string?>> sessionId;

        internal EconomyCatalogReads(Resolved options, EconomyCalls calls, System.Func<bool, Task<string?>> sessionId)
        {
            this.options = options;
            this.calls = calls;
            this.sessionId = sessionId;
        }

        /// <summary>
        /// `GET /v1/me/economy/catalog`: every product with its contents and, for a linked Steam session, the offer for the
        /// player's wallet (the open session is named; without one every product says why it has no offer).
        /// </summary>
        internal async Task<EconomyCatalog> GetAsync()
        {
            var owner = calls.Player();
            var session = options.Game && options.Traits.Sale != PlatformSale.None ? await sessionId(false) : null;
            var answer = await calls.Call(owner, null, "/v1/me/economy/catalog", query: new Dictionary<string, string?> { ["sessionId"] = session });
            return EconomyParse.CatalogOf(answer.Json ?? new JObject());
        }
    }
}
