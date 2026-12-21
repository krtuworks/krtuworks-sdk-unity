#nullable enable
using System;
using System.Threading;
using System.Threading.Tasks;
using Krtuworks.Internal;
using Newtonsoft.Json.Linq;

namespace Krtuworks
{
    /// <summary>Buying an item with currency and using one up: each write sent until its terminal answer is known.</summary>
    internal sealed class EconomyItems
    {
        /// <summary>The waits before each repeat of a buy or a use whose answer was lost; one more send follows each.</summary>
        internal static readonly int[] TradeRetryWaitsMs = { 250, 500, 1000 };

        readonly Resolved options;
        readonly EconomyCalls calls;
        readonly EconomyCopy copy;
        readonly EconomyInventoryReads reads;
        readonly CancellationToken stop;

        internal EconomyItems(Resolved options, EconomyCalls calls, EconomyCopy copy, EconomyInventoryReads reads, CancellationToken stop)
        {
            this.options = options;
            this.calls = calls;
            this.copy = copy;
            this.reads = reads;
            this.stop = stop;
        }

        internal async Task<ItemBuyResult> BuyAsync(string itemKey, int? qty)
        {
            if (qty.HasValue && qty.Value < 1) throw new ArgumentOutOfRangeException(nameof(qty), "qty is a whole number of 1 or more");
            var json = new JObject { ["requestId"] = Ids.UuidV7() };
            if (qty.HasValue) json["qty"] = qty.Value;
            var raw = await TradeAsync($"/v1/me/economy/items/{Uri.EscapeDataString(itemKey)}/buy", json);
            return new ItemBuyResult
            {
                Item = EconomyParse.Text(raw["item"]),
                Qty = (int?)raw["qty"] ?? 0,
                Wallet = raw["wallet"] is JObject wallet ? EconomyParse.WalletOf(wallet) : null,
                Count = (long?)raw["count"] ?? 0,
                Replayed = (bool?)raw["replayed"] == true,
            };
        }

        internal async Task<ItemConsumeResult> ConsumeAsync(string itemKey, int qty)
        {
            if (qty < 1) throw new ArgumentOutOfRangeException(nameof(qty), "qty is a whole number of 1 or more");
            var raw = await TradeAsync($"/v1/me/economy/items/{Uri.EscapeDataString(itemKey)}/consume", new JObject { ["qty"] = qty, ["requestId"] = Ids.UuidV7() });
            return new ItemConsumeResult { Item = EconomyParse.Text(raw["item"]), Consumed = (int?)raw["consumed"] ?? 0, Count = (long?)raw["count"] ?? 0, Replayed = (bool?)raw["replayed"] == true };
        }

        /// <summary>
        /// Sends one write of the player's items (a buy or a use) until its terminal answer is known: a result, or a refusal (4xx). A
        /// failure that may have reached the server sends the same body, request id included, again after a wait
        /// (<see cref="TradeRetryWaitsMs"/>). The write counts for the reads in flight as a fill does, and the kept copy is read again
        /// once the end is known.
        /// </summary>
        async Task<JObject> TradeAsync(string path, JObject json)
        {
            var owner = calls.Player();
            for (var sent = 1; ; sent++)
            {
                var seq = await copy.BeginAsync(owner);
                try
                {
                    var answer = await calls.Call(owner, null, path, "POST", json);
                    await copy.FinishAsync(owner, seq, true);
                    if (await copy.KeptAsync(owner) != null)
                    {
                        await copy.MarkResyncAsync(owner);
                        if (calls.Subject == owner) await reads.RefreshQuietlyAsync();
                    }
                    return answer.Json ?? new JObject();
                }
                catch (Exception err)
                {
                    var reached = EconomyCalls.MayHaveReachedServer(err);
                    await copy.FinishAsync(owner, seq, reached);
                    if (!reached || sent > TradeRetryWaitsMs.Length)
                    {
                        if (reached) await copy.MarkResyncAsync(owner);
                        throw;
                    }
                }
                await options.Delay(TimeSpan.FromMilliseconds(TradeRetryWaitsMs[sent - 1]), stop);
            }
        }
    }
}
