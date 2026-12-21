#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace Krtuworks.Internal
{
    /// <summary>
    /// The banners on screen by placement, each with the account and session it was shown under (its impressions are counted for that pair, whoever plays later),
    /// and the rules that take them down: a status that forbids the placement, withdrawn consent, a player who left. A banner is outside every frequency cap:
    /// nothing is reported or claimed for it, and it may stay up while a full-screen ad opens.
    /// </summary>
    internal sealed class AdsBanners
    {
        sealed class Scope
        {
            internal string Owner = "";
            internal string Session = "";
            /// <summary>The network's bridge that shows the banner.</summary>
            internal IAdsFormatsBridge Bridge = null!;
        }

        readonly AdsServer server;
        readonly AdsNetworks networks;
        readonly AdsBannerLedger ledger;
        readonly Func<Task<AdsStatus>> status;
        readonly Dictionary<string, Scope> shown = new Dictionary<string, Scope>();

        internal AdsBanners(AdsServer server, AdsNetworks networks, AdsBannerLedger ledger, Func<Task<AdsStatus>> status)
        {
            this.server = server;
            this.networks = networks;
            this.ledger = ledger;
            this.status = status;
        }

        /// <summary>Whether a banner is up.</summary>
        internal bool AnyUp()
        {
            lock (shown) return shown.Count > 0;
        }

        List<IAdsFormatsBridge> Bridges()
        {
            lock (shown) return shown.Values.Select(b => b.Bridge).Distinct().ToList();
        }

        /// <summary>The bridge that shows the placement's banner; null when none is up.</summary>
        IAdsFormatsBridge? BridgeOf(string placement)
        {
            lock (shown) return shown.TryGetValue(placement, out var scope) ? scope.Bridge : null;
        }

        /// <summary>Shows the banner of a banner placement; showing one again replaces it.</summary>
        internal async Task<AdResult> ShowAsync(string placement, BannerPosition position)
        {
            var read = await status();
            if (read.Mode == AdMode.Off) return AdsWire.Unavailable("ads_not_allowed");
            var why = networks.NotShowable(read, placement, "BANNER");
            if (why != null) return AdsWire.Unavailable(why);
            var found = AdsWire.Find(read, placement)!;
            var formats = (IAdsFormatsBridge)networks.BridgeFor(found.Network)!;
            if (!await networks.ConsentedAsync(formats)) return AdsWire.Unavailable("consent");
            var owner = server.Player();
            var session = await server.SessionAsync();
            var result = await formats.ShowBannerAsync(placement, found.Unit, position, read.Mode == AdMode.NonPersonalized);
            if (result.Kind != AdShowKind.Shown) return new AdResult { Outcome = AdOutcome.Failed, Reason = result.Reason };
            lock (shown) shown[placement] = new Scope { Owner = owner, Session = session, Bridge = formats };
            // The player changed while the network was loading the banner: it is not theirs to see.
            if (server.PlayerOrNull() != owner)
            {
                await HideAllAsync();
                return AdsWire.Unavailable("context_changed");
            }
            return new AdResult { Outcome = AdOutcome.Shown };
        }

        /// <summary>Hides the placement's banner (it can be shown again) and reports the impressions the network counted. False when it had none.</summary>
        internal async Task<bool> HideAsync(string placement)
        {
            var formats = BridgeOf(placement);
            if (formats == null) return false;
            var hidden = await formats.HideBannerAsync(placement);
            await CountAsync(formats, placement);
            await ledger.ReportAsync();
            return hidden;
        }

        /// <summary>Removes the placement's banner and reports the impressions the network counted. False when it had none.</summary>
        internal async Task<bool> DestroyAsync(string placement)
        {
            var formats = BridgeOf(placement);
            if (formats == null) return false;
            var destroyed = await formats.DestroyBannerAsync(placement);
            await CountAsync(formats, placement);
            lock (shown) shown.Remove(placement);
            await ledger.ReportAsync();
            return destroyed;
        }

        /// <summary>The screen size changed: every banner shown is laid out again.</summary>
        internal async Task RelayoutAsync()
        {
            foreach (var formats in Bridges()) await formats.RelayoutBannersAsync();
        }

        /// <summary>Checks the banners on screen against the server's ad state and the network's consent.</summary>
        internal async Task RefreshAsync()
        {
            await status();
            await TakeDownWithoutConsentAsync();
        }

        /// <summary>The player is about to leave (a sign-out, a merge): the banners come down and their impressions go to the server under this player's own session while it is still open.</summary>
        internal async Task PlayerLeavingAsync()
        {
            try
            {
                await HideAllAsync();
                await ledger.ReportAsync();
            }
            catch (KrtuworksException) { /* a report for the studio's eyes only */ }
        }

        /// <summary>The player already changed: the banners come down, and what they counted stays under the player and session that counted it until that player can send it.</summary>
        internal async Task PlayerChangedAsync()
        {
            try { await HideAllAsync(); }
            catch (Exception) { /* the network's own failure: the player already changed and nothing is waiting on it */ }
        }

        internal Task PlayerSignedInAsync() => ledger.ReportAsync();

        /// <summary>Takes down the banners the status forbids (ads off, the placement gone, unavailable or unsupported).</summary>
        internal async Task TakeDownForbiddenAsync(AdsStatus read)
        {
            List<string> forbidden;
            lock (shown)
                forbidden = shown.Keys.Where(p => read.Mode == AdMode.Off || AdsWire.Find(read, p) is null || !AdsWire.Find(read, p)!.Available || AdsWire.Find(read, p)!.Unsupported).ToList();
            if (forbidden.Count == 0) return;
            foreach (var placement in forbidden) await TakeDownAsync(placement);
            await ReportQuietlyAsync();
        }

        /// <summary>Takes down the banners of every network whose consent the player no longer gives.</summary>
        internal async Task TakeDownWithoutConsentAsync()
        {
            var withdrawn = false;
            foreach (var formats in Bridges())
            {
                var state = await formats.ConsentAsync();
                if (state == AdConsent.Obtained || state == AdConsent.NotRequired) continue;
                List<string> theirs;
                lock (shown) theirs = shown.Where(b => b.Value.Bridge == formats).Select(b => b.Key).ToList();
                foreach (var placement in theirs) await TakeDownAsync(placement);
                withdrawn = true;
            }
            if (withdrawn) await ReportQuietlyAsync();
        }

        async Task HideAllAsync()
        {
            List<string> all;
            lock (shown) all = shown.Keys.ToList();
            foreach (var placement in all) await TakeDownAsync(placement);
        }

        /// <summary>A report for the studio's eyes only: its failure changes nothing for the player.</summary>
        async Task ReportQuietlyAsync()
        {
            try { await ledger.ReportAsync(); }
            catch (KrtuworksException) { /* a report for the studio's eyes only */ }
        }

        /// <summary>Removes a banner and puts what it counted on the ledger under the account and session it was shown to.</summary>
        async Task TakeDownAsync(string placement)
        {
            var formats = BridgeOf(placement);
            if (formats == null) return;
            try { await formats.DestroyBannerAsync(placement); }
            catch (Exception) { /* the network's own failure: the count below is still taken */ }
            await CountAsync(formats, placement);
            lock (shown) shown.Remove(placement);
        }

        /// <summary>The impressions the network counted since the last take go on the ledger.</summary>
        async Task CountAsync(IAdsFormatsBridge formats, string placement)
        {
            Scope? scope;
            lock (shown) shown.TryGetValue(placement, out scope);
            if (scope == null) return;
            var count = await formats.TakeBannerImpressionsAsync(placement);
            if (count < 1) return;
            await ledger.AddAsync(scope.Owner, scope.Session, placement, count);
        }
    }
}
