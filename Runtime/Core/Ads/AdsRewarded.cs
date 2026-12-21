#nullable enable
using System;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace Krtuworks.Internal
{
    /// <summary>
    /// The rewarded ads: a fixed reward the player asks for by placement, or a boost the server announced by its ticket. The ticket is issued or
    /// claimed first (it is used up whether or not the ad opens), the ad is shown with the ticket's own unit and verification data, and the outcome is
    /// reported. The reward itself is paid by the server when the ad network confirms the ad to it.
    /// </summary>
    internal sealed class AdsRewarded
    {
        readonly AdsServer server;
        readonly AdsNetworks networks;
        readonly AdsScreen screen;
        readonly Func<Task<AdsStatus>> status;

        internal AdsRewarded(AdsServer server, AdsNetworks networks, AdsScreen screen, Func<Task<AdsStatus>> status)
        {
            this.server = server;
            this.networks = networks;
            this.screen = screen;
            this.status = status;
        }

        /// <summary>The one flow of both rewarded calls: a boost names its ticket, a fixed reward its placement.</summary>
        internal Task<AdResult> ShowAsync(string? boostTicketId, string? fixedPlacement) => screen.HoldAsync(() => CoreAsync(boostTicketId, fixedPlacement));

        async Task<AdResult> CoreAsync(string? boostTicketId, string? fixedPlacement)
        {
            var read = await status();
            if (read.Mode == AdMode.Off) return AdsWire.Unavailable("ads_not_allowed");
            var named = fixedPlacement != null ? AdsWire.Find(read, fixedPlacement) : read.Offers.Where(o => o.TicketId == boostTicketId).Select(o => AdsWire.Find(read, o.Placement)).FirstOrDefault();
            if (named == null) return AdsWire.Unavailable("placement_not_found");
            if (!networks.CanShow(named)) return AdsWire.Unavailable("unsupported_network");
            var bridge = networks.BridgeFor(named.Network)!;
            // The network's consent comes before the ticket: a ticket is never spent on an ad that cannot be requested.
            if (!await networks.ConsentedAsync(bridge)) return AdsWire.Unavailable("consent");
            var session = await server.SessionAsync();
            // One request id for the call: a repeat after a lost answer is the same ticket, not a second one.
            var body = new JObject { ["sessionId"] = session, ["requestId"] = Ids.UuidV7() };
            try
            {
                return boostTicketId != null
                    ? await ClaimBoostAsync(bridge, boostTicketId, body, session, read.Mode)
                    : await AskFixedAsync(bridge, fixedPlacement!, body, session, read.Mode);
            }
            catch (KrtuworksException err) when (AdsWire.UnavailableCode(err.Code))
            {
                return AdsWire.Unavailable(err.Code);
            }
        }

        async Task<AdResult> ClaimBoostAsync(IAdsBridge bridge, string ticketId, JObject body, string session, AdMode mode)
        {
            var path = $"/v1/me/ads/rewarded/{Uri.EscapeDataString(ticketId)}";
            var claimed = await server.SendOnceMoreAsync($"{path}/claim", body);
            if (claimed == null) return AdsWire.Unavailable("no_answer");
            if (!AdsWire.Yes(claimed.Json?["mayShow"])) return AdsWire.NotShowable(claimed);
            return await ShowTicketAsync(bridge, path, session, claimed.Json?["ticket"], null, mode);
        }

        async Task<AdResult> AskFixedAsync(IAdsBridge bridge, string placement, JObject body, string session, AdMode mode)
        {
            body["placement"] = placement;
            var issued = await server.SendOnceMoreAsync("/v1/me/ads/rewarded", body);
            if (issued == null) return AdsWire.Unavailable("no_answer");
            if (!AdsWire.Yes(issued.Json?["mayShow"])) return AdsWire.NotShowable(issued);
            var ticket = issued.Json?["ticket"];
            return await ShowTicketAsync(bridge, $"/v1/me/ads/rewarded/{Uri.EscapeDataString(AdsWire.TextOrNull(ticket?["ticketId"]) ?? "")}", session, ticket, placement, mode);
        }

        /// <summary>Shows the ad of a claimed ticket with the ticket's own ad unit and verification data, then reports how it went.</summary>
        async Task<AdResult> ShowTicketAsync(IAdsBridge bridge, string ticketPath, string session, JToken? ticket, string? placement, AdMode mode)
        {
            var ticketId = AdsWire.TextOrNull(ticket?["ticketId"]);
            var shown = await bridge.ShowRewardedAsync(placement ?? AdsWire.TextOrNull(ticket?["placement"]) ?? "", AdsWire.TextOrNull(ticket?["adUnit"]), AdsWire.TextOrNull(ticket?["customData"]) ?? "",
                AdsWire.TextOrNull(ticket?["userId"]) ?? "", mode == AdMode.NonPersonalized);
            var ok = shown.Kind == AdShowKind.Shown;
            // The outcome is for the server's records only: it neither pays the reward nor reopens the ticket.
            try
            {
                var report = new JObject { ["sessionId"] = session, ["outcome"] = ok ? "SHOWN" : "FAILED" };
                if (!ok && shown.Reason.Length > 0) report["reason"] = shown.Reason;
                await server.CallAsync($"{ticketPath}/outcome", "POST", report);
            }
            catch (KrtuworksException) { /* the server's records can miss it; the ad was shown or not either way */ }
            return new AdResult
            {
                Outcome = ok ? AdOutcome.Shown : AdOutcome.Failed,
                Reason = ok ? "" : shown.Reason,
                TicketId = ticketId,
                Ref = AdsWire.TextOrNull(ticket?["ref"]),
                Reward = ticket?["reward"] is JObject reward ? AdsWire.RewardOf(reward) : null,
            };
        }
    }
}
