#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Krtuworks.Internal;
using Newtonsoft.Json.Linq;

namespace Krtuworks
{
    /// <summary>The real-money purchase on Steam: opened, approved in the overlay, sent, followed until it ends; and the player's purchases as the server lists them.</summary>
    internal sealed class EconomyPurchases
    {
        readonly Resolved options;
        readonly EconomyCalls calls;
        readonly EconomyRecords records;
        readonly EconomyInventoryReads reads;
        readonly IPlatformPurchases? platform;
        readonly Func<bool, Task<string?>> sessionId;
        readonly Func<string, bool> moduleOn;
        readonly CancellationToken stop;
        readonly HashSet<string> flowing = new HashSet<string>();

        /// <summary>How long the Steam overlay's answer is waited for.</summary>
        internal int AuthorizationWaitMs = 600000;
        /// <summary>A processing purchase is asked again this often, for this long.</summary>
        internal int PollEveryMs = 2000;
        internal int PollForMs = 60000;

        internal EconomyPurchases(Resolved options, EconomyCalls calls, EconomyRecords records, EconomyInventoryReads reads, IPlatformPurchases? platform,
            Func<bool, Task<string?>> sessionId, Func<string, bool> moduleOn, CancellationToken stop)
        {
            this.options = options;
            this.calls = calls;
            this.records = records;
            this.reads = reads;
            this.platform = platform;
            this.sessionId = sessionId;
            this.moduleOn = moduleOn;
            this.stop = stop;
        }

        // ── Reads ──────────────────────────────────────────────────────────

        internal async Task<Purchase> GetAsync(string id) =>
            EconomyParse.PurchaseOf(await calls.Call(calls.Player(), null, $"/v1/me/economy/purchases/{Uri.EscapeDataString(id)}"));

        internal async Task<List<Purchase>> ListAsync(string owner, int? turn, int? limit, string? requestId)
        {
            var answer = await calls.Call(owner, turn, "/v1/me/economy/purchases", query: new Dictionary<string, string?>
            {
                ["limit"] = limit?.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["requestId"] = requestId,
            });
            return EconomyParse.Items(answer.Json?["purchases"]).Select(p => EconomyParse.PurchaseFrom(p)).ToList();
        }

        // ── The server's steps ─────────────────────────────────────────────

        internal void Gate()
        {
            if (!moduleOn("purchases") || !moduleOn("sessions")) throw new KrtuworksException("module_disabled", "Purchases are off in this app.", 403);
        }

        internal Task<Purchase> StartAsync(string productKey, string offerId, string requestId, string? language)
        {
            Gate();
            return StartAsync(calls.Player(), null, productKey, offerId, requestId, language);
        }

        async Task<Purchase> StartAsync(string owner, int? turn, string productKey, string offerId, string requestId, string? language)
        {
            var session = await sessionId(true) ?? throw new KrtuworksException("session_not_open", "A purchase needs an open session; none could be opened.", 422);
            var body = new JObject { ["productKey"] = productKey, ["offerId"] = offerId, ["requestId"] = requestId, ["sessionId"] = session };
            if (language != null) body["language"] = language;
            return EconomyParse.PurchaseOf(await calls.Call(owner, turn, "/v1/me/economy/purchases", "POST", body));
        }

        internal async Task<Purchase> SendAuthorizationAsync(string purchaseId, string steamOrderId, bool authorized) =>
            EconomyParse.PurchaseOf(await calls.Call(calls.Player(), null, $"/v1/me/economy/purchases/{Uri.EscapeDataString(purchaseId)}/authorization", "POST",
                new JObject { ["steamOrderId"] = steamOrderId, ["authorized"] = authorized }));

        internal Task<Purchase> SyncAsync(string purchaseId) => SyncAsync(calls.Player(), null, purchaseId);

        internal async Task<Purchase> SyncAsync(string owner, int? turn, string purchaseId) =>
            EconomyParse.PurchaseOf(await calls.Call(owner, turn, $"/v1/me/economy/purchases/{Uri.EscapeDataString(purchaseId)}/sync", "POST", new JObject()));

        internal Task<Purchase> CancelAsync(string purchaseId) => CancelAsync(calls.Player(), null, purchaseId);

        async Task<Purchase> CancelAsync(string owner, int? turn, string purchaseId) =>
            EconomyParse.PurchaseOf(await calls.Call(owner, turn, $"/v1/me/economy/purchases/{Uri.EscapeDataString(purchaseId)}/cancel", "POST", new JObject()));

        // ── The whole purchase ─────────────────────────────────────────────

        /// <summary>
        /// The whole real-money purchase on Steam: opens it, waits for the overlay's answer, sends it, and follows a processing
        /// purchase for a minute. See <see cref="Economy.PurchaseAsync"/>.
        /// </summary>
        internal async Task<PurchaseResult> PurchaseAsync(string productKey, string offerId, string? language)
        {
            if (!options.Game || options.Traits.Sale != PlatformSale.Overlay || platform == null || !platform.CanSell)
                throw new KrtuworksException("platform_not_supported", "Real-money purchases need the platform's store or its overlay and the platform services.", 422);
            Gate();
            var owner = calls.Player();
            var turn = calls.Turn;
            lock (flowing)
            {
                if (!flowing.Add(owner)) throw new KrtuworksException("purchase_in_progress", "A purchase of this player is still running on this device.", 409);
            }
            try
            {
                return await FlowAsync(owner, turn, productKey, offerId, language);
            }
            finally
            {
                lock (flowing) flowing.Remove(owner);
            }
        }

        string? PurchaseIdIn(KrtuworksException err) => options.Traits.Ticket != null && err.Code == options.Traits.Ticket.UnavailableCode ? (string?)err.Details["purchaseId"] : null;

        async Task<PurchaseResult> FlowAsync(string owner, int turn, string productKey, string offerId, string? language)
        {
            var requestId = Ids.UuidV7();
            await records.WriteAsync(owner, requestId, new JObject { ["productKey"] = productKey, ["offerId"] = offerId, ["startedAt"] = options.WallClockMs(), ["purchaseId"] = null, ["firstEmptyAt"] = null });
            var opened = await OpenAsync(owner, turn, requestId, productKey, offerId, language);
            if (opened.Pending != null) return opened.Pending;
            var purchase = opened.Purchase!;
            await records.UpdateAsync(owner, requestId, r => r["purchaseId"] = purchase.Id);
            if (opened.AskSteam)
            {
                try { purchase = await SyncAsync(owner, turn, purchase.Id); }
                catch (KrtuworksException err) when (err.Retryable && err.Code != "context_changed") { /* Steam is asked again below */ }
            }
            if (PurchaseStatuses.Final.Contains(purchase.Status)) return await FinishAsync(owner, requestId, purchase);
            calls.StillOwner(owner, turn);
            var authorized = await platform!.WaitAuthorizationAsync(purchase.SteamOrderId, AuthorizationWaitMs, stop);
            calls.StillOwner(owner, turn);
            if (authorized == null) return new PurchaseResult { Outcome = PurchaseStatuses.Pending, Purchase = purchase };
            var sentAnswer = await SendAuthorizationOnceMoreAsync(owner, turn, purchase, authorized.Value);
            if (sentAnswer == null) return new PurchaseResult { Outcome = PurchaseStatuses.Pending };
            purchase = await FollowAsync(owner, turn, sentAnswer);
            return PurchaseStatuses.Final.Contains(purchase.Status)
                ? await FinishAsync(owner, requestId, purchase)
                : new PurchaseResult { Outcome = PurchaseStatuses.Pending, Purchase = purchase };
        }

        /// <summary>How opening the purchase ended: opened (<c>AskSteam</c>: its first answer was lost, so Steam is asked), or the result to give right away.</summary>
        sealed class Opened
        {
            internal Purchase? Purchase;
            internal bool AskSteam;
            internal PurchaseResult? Pending;
        }

        async Task<Opened> OpenAsync(string owner, int turn, string requestId, string productKey, string offerId, string? language)
        {
            try
            {
                return new Opened { Purchase = await StartAsync(owner, turn, productKey, offerId, requestId, language) };
            }
            catch (KrtuworksException err) when (EconomyCalls.NoAnswer(err) || PurchaseIdIn(err) != null)
            {
                // The purchase may exist (Steam could not be reached, or the answer was lost): the same request id finds it.
                var named = PurchaseIdIn(err);
                if (named != null) await records.UpdateAsync(owner, requestId, r => r["purchaseId"] = named);
                try
                {
                    return new Opened { Purchase = await StartAsync(owner, turn, productKey, offerId, requestId, language), AskSteam = true };
                }
                catch (KrtuworksException again) when (EconomyCalls.NoAnswer(again) || PurchaseIdIn(again) != null)
                {
                    var id = PurchaseIdIn(again) ?? named;
                    if (id != null) await records.UpdateAsync(owner, requestId, r => r["purchaseId"] = id);
                    return new Opened { Pending = new PurchaseResult { Outcome = PurchaseStatuses.Pending } };
                }
            }
            catch (KrtuworksException err) when (err.Code == "context_changed")
            {
                // The request may have reached the server: the record stays for this player's next launch.
                throw;
            }
            catch (KrtuworksException err)
            {
                await records.WriteAsync(owner, requestId, null);
                if (err.Code == "purchase_in_progress" && err.Details["purchaseId"] is JValue older && older.Type == JTokenType.String)
                {
                    // The player started a new purchase while an older one is open: the server cancels it unless Steam saw it approved.
                    try { await CancelAsync(owner, turn, (string)older!); }
                    catch (KrtuworksException) { /* the older purchase stays as it is; the next launch settles it */ }
                }
                throw;
            }
        }

        /// <summary>A processing purchase is asked again every <see cref="PollEveryMs"/> until it is final or <see cref="PollForMs"/> has passed.</summary>
        async Task<Purchase> FollowAsync(string owner, int turn, Purchase purchase)
        {
            var until = options.WallClockMs() + PollForMs;
            while (PurchaseStatuses.InProgress(purchase.Status) && options.WallClockMs() < until)
            {
                await options.Delay(TimeSpan.FromMilliseconds(PollEveryMs), stop);
                calls.StillOwner(owner, turn);
                try { purchase = await SyncAsync(owner, turn, purchase.Id); }
                catch (KrtuworksException err) when (err.Retryable && err.Code != "context_changed") { /* asked again on the next round */ }
            }
            return purchase;
        }

        /// <summary>Sends Steam's answer; a lost answer is sent once more (the server answers the same). Null when neither came back.</summary>
        async Task<Purchase?> SendAuthorizationOnceMoreAsync(string owner, int turn, Purchase purchase, bool authorized)
        {
            var path = $"/v1/me/economy/purchases/{Uri.EscapeDataString(purchase.Id)}/authorization";
            var body = new JObject { ["steamOrderId"] = purchase.SteamOrderId, ["authorized"] = authorized };
            for (var attempt = 0; ; attempt++)
            {
                try { return EconomyParse.PurchaseOf(await calls.Call(owner, turn, path, "POST", body)); }
                catch (KrtuworksException err) when (EconomyCalls.NoAnswer(err))
                {
                    if (attempt == 1) return null;
                }
            }
        }

        async Task<PurchaseResult> FinishAsync(string owner, string requestId, Purchase purchase)
        {
            await records.WriteAsync(owner, requestId, null);
            if (purchase.Status == PurchaseStatuses.Completed && calls.Subject == owner)
            {
                try { await reads.GetAsync(); }
                catch (KrtuworksException) { /* the next read shows it */ }
            }
            return new PurchaseResult { Outcome = purchase.Status, Purchase = purchase };
        }
    }
}
