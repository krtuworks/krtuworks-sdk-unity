#nullable enable
using System;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace Krtuworks.Internal
{
    /// <summary>
    /// The full-screen ads: a moment the game reports (a result screen, a level end) and an app open. The server says whether an ad is due,
    /// the right is claimed, and only then does the network show it. The network's consent comes before the claim: a right is never spent on an ad that cannot be requested.
    /// </summary>
    internal sealed class AdsMoments
    {
        readonly AdsServer server;
        readonly AdsNetworks networks;
        readonly AdsScreen screen;
        readonly Func<Task<AdsStatus>> status;

        internal AdsMoments(AdsServer server, AdsNetworks networks, AdsScreen screen, Func<Task<AdsStatus>> status)
        {
            this.server = server;
            this.networks = networks;
            this.screen = screen;
            this.status = status;
        }

        /// <summary>A moment of a full-screen placement; the same <paramref name="momentId"/> is one moment however often it is reported.</summary>
        internal Task<AdResult> MomentAsync(string placement, string momentId) => screen.HoldAsync(() => MomentCoreAsync(placement, momentId));

        async Task<AdResult> MomentCoreAsync(string placement, string momentId)
        {
            // The age rule comes first: for a player who may see no ad nothing is reported, asked or claimed.
            var read = await status();
            if (read.Mode == AdMode.Off) return AdsWire.Unavailable("ads_not_allowed");
            // A placement this build cannot show is no fill before anything is reported: the moment is not counted for an ad that cannot open.
            var known = AdsWire.Find(read, placement);
            if (known == null) return AdsWire.Unavailable("placement_not_found");
            if (known.Type == "APP_OPEN" || known.Type == "BANNER") return AdsWire.Unavailable(known.Type == "APP_OPEN" ? "use_app_open" : "use_banner");
            if (!networks.CanShow(known)) return AdsWire.Unavailable("unsupported_network");
            var bridge = networks.BridgeFor(known.Network)!;
            var due = await ReportAndClaimAsync(bridge, placement, momentId);
            if (due.Refused != null) return due.Refused;
            var shown = await bridge.ShowInterstitialAsync(placement, due.Unit, read.Mode == AdMode.NonPersonalized);
            return AdsWire.Showed(shown);
        }

        /// <summary>The app opened and the placement is an app-open one; `Unavailable` takes no right and is the normal answer.</summary>
        internal Task<AdResult> AppOpenAsync(string placement, AppOpenTrigger trigger) => screen.HoldAsync(async () =>
        {
            screen.NoteAppOpenAsk();
            var read = await status();
            if (read.Mode == AdMode.Off) return AdsWire.Unavailable("ads_not_allowed");
            var why = networks.NotShowable(read, placement, "APP_OPEN");
            if (why != null) return AdsWire.Unavailable(why);
            var formats = (IAdsFormatsBridge)networks.BridgeFor(AdsWire.Find(read, placement)!.Network)!;
            var momentId = (trigger == AppOpenTrigger.ColdStart ? "cold-" : "fg-") + Ids.UuidV7();
            var due = await ReportAndClaimAsync(formats, placement, momentId);
            if (due.Refused != null) return due.Refused;
            return AdsWire.Showed(await formats.ShowAppOpenAsync(placement, due.Unit, read.Mode == AdMode.NonPersonalized));
        });

        /// <summary>Reports the moment, asks the network's consent and claims the right: the result that ends the flow (no ad), or the ad unit the server named.</summary>
        async Task<(AdResult? Refused, string? Unit)> ReportAndClaimAsync(IAdsBridge bridge, string placement, string momentId)
        {
            var session = await server.SessionAsync();
            var moment = await server.SendOnceMoreAsync("/v1/me/ads/moments", new JObject { ["placement"] = placement, ["sessionId"] = session, ["momentId"] = momentId });
            if (moment == null) return (AdsWire.Unavailable("no_answer"), null);
            var showId = AdsWire.TextOrNull(moment.Json?["showId"]);
            if (!AdsWire.Yes(moment.Json?["show"]) || showId == null) return (AdsWire.Unavailable("no_show"), null);
            if (!await networks.ConsentedAsync(bridge)) return (AdsWire.Unavailable("consent"), null);
            try
            {
                var claimed = await server.SendOnceMoreAsync($"/v1/me/ads/fullscreen/{Uri.EscapeDataString(showId)}/claim", new JObject { ["sessionId"] = session, ["requestId"] = Ids.UuidV7() });
                if (claimed == null) return (AdsWire.Unavailable("no_answer"), null);
                if (!AdsWire.Yes(claimed.Json?["mayShow"])) return (AdsWire.NotShowable(claimed), null);
            }
            catch (KrtuworksException err) when (AdsWire.UnavailableCode(err.Code))
            {
                return (AdsWire.Unavailable(err.Code), null);
            }
            return (null, AdsWire.TextOrNull(moment.Json?["unit"]));
        }
    }
}
