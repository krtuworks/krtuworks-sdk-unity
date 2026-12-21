#nullable enable
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Krtuworks.Internal;
using Newtonsoft.Json.Linq;

namespace Krtuworks
{
    /// <summary>
    /// Ads by placement: the server decides when a full-screen ad is due (a moment the game reports) and issues the ticket
    /// of a rewarded ad; this class asks, claims, and only then has the ad network show the ad. Showing is the bridge's job; the reward
    /// itself is paid by the server when the ad network confirms the ad to it. An ad that cannot be shown is a result, never an
    /// exception, and a claimed right is never given back. The parts in <c>Ads/</c> each own their state; this class wires them.
    /// </summary>
    public sealed class Ads
    {
        readonly AdsNetworks networks;
        readonly AdsServer server;
        readonly AdsScreen screen = new AdsScreen();
        readonly AdsMoments moments;
        readonly AdsRewarded rewarded;
        readonly AdsBanners banners;

        /// <summary>The least time between two app-open requests, whatever the trigger (a return from an ad or a quick app switch is a foreground too).</summary>
        public TimeSpan AppOpenCooldown { get; set; } = TimeSpan.FromSeconds(30);

        /// <summary>No app-open ad is requested this soon after a full-screen or rewarded ad closed: the app coming back from that ad is not an app open.</summary>
        public TimeSpan AppOpenQuiet { get; set; } = TimeSpan.FromSeconds(10);

        internal Ads(Resolved options, Api api, IKrtuStore store, Func<string?> subject, Func<bool, Task<string?>> sessionId, Func<string, bool> moduleOn, IReadOnlyList<IAdsBridge> bridges, CancellationToken stop)
        {
            networks = new AdsNetworks(bridges);
            server = new AdsServer(options, api, subject, sessionId, moduleOn, networks);
            moments = new AdsMoments(server, networks, screen, GetStatusAsync);
            rewarded = new AdsRewarded(server, networks, screen, GetStatusAsync);
            banners = new AdsBanners(server, networks, new AdsBannerLedger(options, store, api, subject, stop), GetStatusAsync);
        }

        /// <summary>What this build can show: each bridge's network with the formats it serves (a bridge that is only an <see cref="IAdsBridge"/> serves full-screen and rewarded ads); none without a bridge.</summary>
        public IReadOnlyList<AdCapability> Capabilities() => networks.Capabilities();

        /// <summary>`GET /v1/me/ads` for the open session: the placements as this session may be shown them and the boost offers open to start.</summary>
        public async Task<AdsStatus> GetStatusAsync()
        {
            server.Gate();
            var query = new Dictionary<string, string?> { ["sessionId"] = await server.SessionAsync(), ["capabilities"] = networks.CapabilityReport() };
            var status = AdsWire.StatusOf((await server.CallAsync("/v1/me/ads", query: query)).Json ?? new JObject());
            await banners.TakeDownForbiddenAsync(status);
            return status;
        }

        /// <summary>`GET /v1/me/ads/rewarded/{ticketId}`: the state of one of this player's tickets, so a game learns from the ticket itself whether its reward was paid. `ticket_not_found` when the player has no such ticket.</summary>
        public async Task<AdTicket> GetTicketAsync(string ticketId)
        {
            server.Gate();
            var query = new Dictionary<string, string?> { ["sessionId"] = await server.SessionAsync() };
            return AdsWire.TicketOf((await server.CallAsync($"/v1/me/ads/rewarded/{Uri.EscapeDataString(ticketId)}", query: query)).Json ?? new JObject());
        }

        /// <summary>Whether a network's consent rules ask the game to offer the player a way to change the consent answer (a privacy settings entry): the named network's, or any network's.</summary>
        public async Task<bool> PrivacyOptionsRequiredAsync(string? network = null)
        {
            server.Gate();
            return await networks.PrivacyOptionsRequiredAsync(network);
        }

        /// <summary>Shows a network's privacy options form (the named network's, or the first that needs one), only on the player's action; false when no form was shown.</summary>
        public async Task<bool> ShowPrivacyOptionsAsync(string? network = null)
        {
            server.Gate();
            var shown = await networks.ShowPrivacyOptionsAsync(network);
            if (shown) await banners.TakeDownWithoutConsentAsync();
            return shown;
        }

        /// <summary>
        /// The game reports a moment (a result screen, a level end) to a full-screen placement. When the server says an ad is due now, the
        /// right is claimed and the ad is shown once; a moment that is not due is `Unavailable` with the reason `no_show`. The same
        /// <paramref name="momentId"/> is one moment however often or from wherever it is reported: report each moment with an id of
        /// its own (a level number, a match id). `Unavailable` takes no right.
        /// </summary>
        public async Task<AdResult> MomentAsync(string placement, string momentId)
        {
            server.Gate();
            return await moments.MomentAsync(placement, momentId);
        }

        /// <summary>
        /// The player asks for the fixed reward of a rewarded placement: the server issues a ticket (it counts against the placement's
        /// daily limit from here on, whether or not the ad shows), the ad is shown with the ad unit and the verification data of the
        /// ticket, and the outcome is reported. The reward is paid by the server after the ad network confirms the ad to it: read the
        /// inventory afterwards to show it. `Unavailable` takes no ticket.
        /// </summary>
        public async Task<AdResult> ShowRewardedAsync(string placement)
        {
            server.Gate();
            return await rewarded.ShowAsync(null, placement);
        }

        /// <summary>
        /// Starts the ad of a boost the app's server announced (<see cref="AdOffer.TicketId"/> of <see cref="GetStatusAsync"/>): the
        /// ticket is claimed (it is used up whether or not the ad opens), the ad is shown as for <see cref="ShowRewardedAsync"/> and
        /// the outcome is reported. Start it before <see cref="AdOffer.StartBy"/>.
        /// </summary>
        public async Task<AdResult> ShowBoostAsync(string ticketId)
        {
            server.Gate();
            return await rewarded.ShowAsync(ticketId, null);
        }

        /// <summary>
        /// The app opened (<see cref="AppOpenTrigger.ColdStart"/>: call it once when the game starts; <see cref="AppOpenTrigger.Foreground"/>: when the app comes
        /// back to the foreground) and the placement is an app-open one. Nothing is asked of the server while another ad is on screen, within
        /// <see cref="AppOpenQuiet"/> of the close of one, or within <see cref="AppOpenCooldown"/> of the last app-open request; after that the server
        /// decides (its own interval in hours, never the first app open of an account, none while the account is in the full-screen ad-free first period, never together with a full-screen ad). `Unavailable` takes
        /// no right and is the normal answer.
        /// </summary>
        public async Task<AdResult> AppOpenAsync(string placement, AppOpenTrigger trigger)
        {
            server.Gate();
            if (!screen.AppOpenDue(AppOpenQuiet, AppOpenCooldown)) return AdsWire.Unavailable("cooldown");
            return await moments.AppOpenAsync(placement, trigger);
        }

        /// <summary>
        /// Shows the banner of a banner placement at the top or bottom of the screen. A banner is outside every frequency cap: it is shown whenever the
        /// status says the placement is available (the age rule, the player's consent, an ad-free item and the app's own switch apply), nothing is
        /// reported or claimed, and it may stay up while a full-screen ad opens. Showing one again replaces it.
        /// </summary>
        public async Task<AdResult> ShowBannerAsync(string placement, BannerPosition position = BannerPosition.Bottom)
        {
            server.Gate();
            return await banners.ShowAsync(placement, position);
        }

        /// <summary>Hides the placement's banner (it can be shown again with <see cref="ShowBannerAsync"/>) and reports the impressions the network counted. False when it had none.</summary>
        public Task<bool> HideBannerAsync(string placement) => banners.HideAsync(placement);

        /// <summary>Removes the placement's banner and reports the impressions the network counted. False when it had none.</summary>
        public Task<bool> DestroyBannerAsync(string placement) => banners.DestroyAsync(placement);

        /// <summary>The screen size changed (a rotation, a window resize): every banner shown is laid out again. Call it from the game's resize handler; it asks nothing of the server.</summary>
        public Task OnScreenSizeChangedAsync() => banners.RelayoutAsync();

        /// <summary>
        /// Checks the banners on screen against the server's ad state and the network's consent, and takes down the ones that may no longer show (the age rule or
        /// the app's switch turned ads off, an ad-free right began, the player withdrew consent). The SDK calls it when the inventory changes and after the privacy
        /// options form; a game calls it when it returns to the foreground. Does nothing while no banner is up.
        /// </summary>
        public async Task RefreshBannersAsync()
        {
            if (!banners.AnyUp() || networks.Count == 0) return;
            server.Gate();
            await banners.RefreshAsync();
        }

        /// <summary>The player is about to leave (a sign-out, a merge): the banners come down and their impressions go to the server under this player's own session while it is still open.</summary>
        internal Task PlayerLeavingAsync() => banners.PlayerLeavingAsync();

        /// <summary>The player already changed: the banners come down, and what they counted stays under the player and session that counted it until that player can send it.</summary>
        internal void PlayerChanged() => _ = banners.PlayerChangedAsync();

        /// <summary>A player is signed in: what an earlier visit of this player left unsent goes to the server.</summary>
        internal Task PlayerSignedInAsync() => banners.PlayerSignedInAsync();
    }
}
