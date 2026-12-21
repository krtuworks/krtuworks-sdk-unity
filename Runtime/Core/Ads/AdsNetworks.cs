#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace Krtuworks.Internal
{
    /// <summary>The ad networks this build has a bridge for: what each can show, whether it may show now (its consent, refreshed once a launch), and its privacy options.</summary>
    internal sealed class AdsNetworks
    {
        static readonly string[] BasicFormats = { "FULLSCREEN", "REWARDED" };

        readonly IReadOnlyList<IAdsBridge> bridges;
        /// <summary>The bridges whose network's consent refresh has answered this launch: each network keeps its own consent.</summary>
        readonly HashSet<IAdsBridge> consentRefreshed = new HashSet<IAdsBridge>();

        internal AdsNetworks(IReadOnlyList<IAdsBridge> bridges)
        {
            this.bridges = bridges;
        }

        internal int Count => bridges.Count;

        static IReadOnlyList<string> FormatsOf(IAdsBridge bridge) => bridge is IAdsFormatsBridge formats ? formats.Formats : BasicFormats;

        /// <summary>What this build can show: each bridge's network with the formats it serves (a bridge that is only an <see cref="IAdsBridge"/> serves full-screen and rewarded ads); none without a bridge.</summary>
        internal IReadOnlyList<AdCapability> Capabilities() =>
            bridges.Select(b => new AdCapability { Network = b.Network, Formats = FormatsOf(b).ToList() }).ToList();

        /// <summary>The capability report the status read sends: `ADMOB:FULLSCREEN+REWARDED;OTHER:BANNER`, empty when nothing can be shown.</summary>
        internal string CapabilityReport() => string.Join(";", Capabilities().Select(c => c.Network + ":" + string.Join("+", c.Formats)));

        /// <summary>The bridge of a placement's network; null when the placement has none or no bridge serves the network.</summary>
        internal IAdsBridge? BridgeFor(string network) =>
            network.Length == 0 ? null : bridges.FirstOrDefault(b => string.Equals(b.Network, network, StringComparison.OrdinalIgnoreCase));

        bool Supports(string network, string format) => BridgeFor(network) is IAdsBridge found && FormatsOf(found).Contains(format);

        /// <summary>Whether the build can show this placement's format through its network (and the server did not flag it unsupported).</summary>
        internal bool CanShow(AdPlacementStatus placement) => !placement.Unsupported && Supports(placement.Network, placement.Type);

        /// <summary>Why a placement cannot be shown through this build, or null: not in the answer, a network or format the build has no handler for (no fill), or not available now.</summary>
        internal string? NotShowable(AdsStatus status, string placement, string format)
        {
            var found = AdsWire.Find(status, placement);
            if (found == null) return "placement_not_found";
            if (found.Type != format) return "wrong_format";
            if (!CanShow(found)) return "unsupported_network";
            return found.Available ? null : "not_available";
        }

        /// <summary>
        /// Whether the network may show ads now. The consent information is refreshed once per launch whatever the cached state says (the
        /// network's consent rules ask for it, and the player's region or choices may have changed); its form shows only when the refresh
        /// finds the player has to answer. After that, only a state that still needs the player's answer asks again.
        /// </summary>
        internal async Task<bool> ConsentedAsync(IAdsBridge bridge)
        {
            AdConsent state;
            bool refreshed;
            lock (consentRefreshed) refreshed = consentRefreshed.Contains(bridge);
            if (!refreshed)
            {
                state = await bridge.RequestConsentAsync();
                // An unknown answer is a refresh that did not happen: the next ad asks again.
                if (state != AdConsent.Unknown) lock (consentRefreshed) consentRefreshed.Add(bridge);
            }
            else
            {
                state = await bridge.ConsentAsync();
                if (state == AdConsent.Unknown || state == AdConsent.Required) state = await bridge.RequestConsentAsync();
            }
            return state == AdConsent.Obtained || state == AdConsent.NotRequired;
        }

        /// <summary>The bridges a call about the privacy options is for: the named network's, or every bridge.</summary>
        IEnumerable<IAdsBridge> ConsentBridges(string? network) =>
            network == null ? bridges : bridges.Where(b => string.Equals(b.Network, network, StringComparison.OrdinalIgnoreCase));

        /// <summary>Whether a network's consent rules ask the game to offer the player a way to change the consent answer: the named network's, or any network's.</summary>
        internal async Task<bool> PrivacyOptionsRequiredAsync(string? network)
        {
            foreach (var bridge in ConsentBridges(network))
            {
                await ConsentedAsync(bridge);
                if (await bridge.PrivacyOptionsRequiredAsync()) return true;
            }
            return false;
        }

        /// <summary>Shows a network's privacy options form (the named network's, or the first that needs one); false when no form was shown.</summary>
        internal async Task<bool> ShowPrivacyOptionsAsync(string? network)
        {
            foreach (var bridge in ConsentBridges(network))
            {
                if (!await bridge.PrivacyOptionsRequiredAsync()) continue;
                return await bridge.ShowPrivacyOptionsAsync();
            }
            return false;
        }
    }
}
