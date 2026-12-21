#nullable enable
using System.Collections.Generic;
using System.Linq;
using Krtuworks.Internal;
using Newtonsoft.Json.Linq;

namespace Krtuworks
{
    /// <summary>How the server's economy answers are read into the public models, and the shape of the kept inventory.</summary>
    internal static class EconomyParse
    {
        internal static IEnumerable<JObject> Items(JToken? value) => value is JArray array ? array.OfType<JObject>() : Enumerable.Empty<JObject>();

        internal static string Text(JToken? value) => value == null || value.Type == JTokenType.Null ? "" : value.Type == JTokenType.String ? (string)value! : value.ToString(Newtonsoft.Json.Formatting.None);

        internal static string? TextOrNull(JToken? value) => value != null && value.Type == JTokenType.String ? (string?)value : null;

        internal static EconomySeason? SeasonOf(JToken? raw) => raw is JObject season
            ? new EconomySeason { Key = Text(season["key"]), Name = Text(season["name"]), Theme = TextOrNull(season["theme"]), StartsAt = Text(season["startsAt"]), EndsAt = Text(season["endsAt"]), SalesOpen = (bool?)season["salesOpen"] == true }
            : null;

        /// <summary>The running season of every track the server named; an answer without tracks reads as the main track alone.</summary>
        internal static Dictionary<string, EconomySeason?> SeasonsOf(JObject raw)
        {
            var seasons = new Dictionary<string, EconomySeason?>();
            if (raw["seasons"] is JObject tracks)
            {
                foreach (var track in tracks.Properties()) seasons[track.Name] = SeasonOf(track.Value);
            }
            if (!seasons.ContainsKey("main")) seasons["main"] = SeasonOf(raw["season"]);
            return seasons;
        }

        /// <summary>The group a stored fill belongs to: a record written before slot groups names none and is the default group's.</summary>
        internal static string GroupOf(JObject fill) => TextOrNull(fill["group"]) ?? Economy.DefaultSlotGroup;

        /// <summary>The key of a slot in the pending sets: a slot is its group and its number.</summary>
        internal static string SlotKey(string group, int index) => $"{group}/{index}";

        /// <summary>The slots of one group in a kept answer: the default group's are <c>slots</c>, every group's are in <c>slotGroups</c>.</summary>
        internal static IEnumerable<JObject> RawSlots(JObject inventory, string group)
        {
            var named = Items(inventory["slotGroups"]).FirstOrDefault(g => Text(g["key"]) == group);
            if (named != null) return Items(named["slots"]);
            return group == Economy.DefaultSlotGroup ? Items(inventory["slots"]) : Enumerable.Empty<JObject>();
        }

        /// <summary>Writes <paramref name="slot"/> over the slot of the same number in its group (and in <c>slots</c> when it is the default group's).</summary>
        internal static void ReplaceSlot(JObject inventory, string group, JObject slot)
        {
            foreach (var s in RawSlots(inventory, group).Where(s => (int?)s["index"] == (int?)slot["index"]).ToList()) s.Replace(slot.DeepClone());
            if (group == Economy.DefaultSlotGroup && inventory["slots"] is JArray slots)
                foreach (var s in slots.OfType<JObject>().Where(s => (int?)s["index"] == (int?)slot["index"]).ToList()) s.Replace(slot.DeepClone());
        }

        internal static EconomySlot SlotOf(JObject raw, string group = Economy.DefaultSlotGroup) => new EconomySlot
        {
            Group = group,
            Index = (int?)raw["index"] ?? 0,
            EmptyVersion = Text(raw["emptyVersion"]),
            State = Text(raw["state"]),
            Fillable = (bool?)raw["fillable"] == true,
            Item = TextOrNull(raw["item"]),
            InstanceId = TextOrNull(raw["instanceId"]),
        };

        internal static List<EconomySlotGroup> SlotGroupsOf(JObject raw, ISet<string>? pendingSlots)
        {
            EconomySlot Marked(string group, JObject s)
            {
                var slot = SlotOf(s, group);
                slot.PendingFill = pendingSlots?.Contains(SlotKey(group, slot.Index)) == true;
                return slot;
            }
            if (raw["slotGroups"] is JArray)
                return Items(raw["slotGroups"]).Select(g => new EconomySlotGroup { Key = Text(g["key"]), Name = Text(g["name"]), Capacity = (int?)g["capacity"] ?? 0, Slots = Items(g["slots"]).Select(s => Marked(Text(g["key"]), s)).ToList() }).ToList();
            // an answer without groups is the one bank of an app that never had them
            var own = Items(raw["slots"]).ToList();
            return own.Count == 0 ? new List<EconomySlotGroup>() : new List<EconomySlotGroup> { new EconomySlotGroup { Key = Economy.DefaultSlotGroup, Name = "Default", Capacity = (int?)raw["capacity"] ?? 0, Slots = own.Select(s => Marked(Economy.DefaultSlotGroup, s)).ToList() } };
        }

        internal static EconomyWallet WalletOf(JObject raw) => new EconomyWallet { Currency = Text(raw["currency"]), Balance = Text(raw["balance"]) };

        internal static EconomyInventory InventoryOf(JObject raw, bool stale, ISet<string>? pendingSlots = null) => new EconomyInventory
        {
            Enabled = (bool?)raw["enabled"] == true,
            Capacity = (int?)raw["capacity"] ?? 0,
            Slots = Items(raw["slots"]).Select(s => SlotOf(s)).Select(s => { s.PendingFill = pendingSlots?.Contains(SlotKey(s.Group, s.Index)) == true; return s; }).ToList(),
            SlotGroups = SlotGroupsOf(raw, pendingSlots),
            Pending = Items(raw["pending"]).Select(p => new PendingAbility { InstanceId = Text(p["instanceId"]), Item = Text(p["item"]) }).ToList(),
            Wallets = Items(raw["wallets"]).Select(WalletOf).ToList(),
            Stacks = Items(raw["stacks"]).Select(k => new ItemStack { Item = Text(k["item"]), Count = k["count"]?.Type == JTokenType.Integer ? (long)k["count"]! : 0 }).ToList(),
            Owned = Items(raw["owned"]).Select(o => new OwnedItem { Item = Text(o["item"]), Scope = TextOrNull(o["scope"]) }).ToList(),
            Season = SeasonOf(raw["season"]),
            Seasons = SeasonsOf(raw),
            CurrentSeasons = SeasonsOf(raw).ToDictionary(kv => kv.Key, kv => kv.Value?.Key),
            PurchaseBan = (bool?)raw["purchaseBan"] == true,
            ServerTime = Text(raw["serverTime"]),
            Stale = stale,
        };

        internal static EconomyCatalog CatalogOf(JObject raw) => new EconomyCatalog
        {
            Products = Items(raw["products"]).Select(p => new CatalogProduct
            {
                Key = Text(p["key"]),
                Name = Text(p["name"]),
                Type = TextOrNull(p["type"]) ?? "NON_CONSUMABLE",
                Period = TextOrNull(p["period"]),
                SubscriptionState = p["subscription"] is JObject subscription ? TextOrNull(subscription["state"]) : null,
                SubscriptionAccessUntil = p["subscription"] is JObject access ? TextOrNull(access["accessUntil"]) : null,
                SubscriptionAutoRenew = p["subscription"] is JObject renewal ? (bool?)(renewal["autoRenew"]?.Type == JTokenType.Boolean && (bool)renewal["autoRenew"]!) : null,
                SeasonBound = (bool?)p["seasonBound"] == true,
                SeasonTrack = (bool?)p["seasonBound"] == true ? (TextOrNull(p["seasonTrack"]) ?? "main") : null,
                Contents = Items(p["contents"]).Select(c => new CatalogContent { Item = Text(c["item"]), Name = Text(c["name"]), Kind = Text(c["kind"]), Qty = (int?)c["qty"] ?? 0, Currency = TextOrNull(c["currency"]), Amount = c["amount"]?.Type == JTokenType.Integer ? (long?)c["amount"] : null, IfOwned = c["ifOwned"] is JObject owned ? new CatalogInstead { Currency = Text(owned["currency"]), Amount = (long?)owned["amount"] ?? 0, Name = Text(owned["name"]) } : null }).ToList(),
                OfferId = TextOrNull(p["offerId"]),
                Price = p["price"] is JObject price
                    ? new CatalogPrice { Currency = Text(price["currency"]), AmountMinor = (long?)price["amountMinor"] ?? 0, CurrencyDecimals = (int?)price["currencyDecimals"] ?? 0, Source = Text(price["source"]) }
                    : null,
                Available = (bool?)p["available"] == true,
                Unavailable = TextOrNull(p["unavailable"]),
                StoreProductId = TextOrNull(p["store"]?["productId"]),
                StoreExtras = p["storeExtras"] is JObject extras ? (JObject)extras.DeepClone() : null,
            }).ToList(),
            Items = Items(raw["items"]).Select(i => new CatalogItem
            {
                Key = Text(i["key"]),
                Name = Text(i["name"]),
                Kind = Text(i["kind"]),
                Price = i["price"] is JObject price ? new TokenPrice { Currency = Text(price["currency"]), Amount = (long?)price["amount"] ?? 0 } : null,
            }).ToList(),
            ServerTime = Text(raw["serverTime"]),
        };

        internal static Purchase PurchaseOf(Answer answer) => PurchaseFrom(answer.Json?["purchase"] as JObject ?? new JObject());

        internal static Purchase PurchaseFrom(JObject raw) => new Purchase
        {
            Id = Text(raw["id"]),
            RequestId = Text(raw["requestId"]),
            SteamOrderId = Text(raw["steamOrderId"]),
            Status = Text(raw["status"]),
            Product = Text(raw["product"]),
            Name = Text(raw["name"]),
            Currency = Text(raw["currency"]),
            AmountMinor = (long?)raw["amountMinor"] ?? 0,
            CurrencyDecimals = (int?)raw["currencyDecimals"] ?? 0,
            CreatedAt = Text(raw["createdAt"]),
            Failure = TextOrNull(raw["failure"]),
            SupportUrl = TextOrNull(raw["supportUrl"]),
            Granted = raw["granted"] is JArray granted
                ? granted.OfType<JObject>().Select(g => new PurchaseGrant
                {
                    Item = Text(g["item"]),
                    Scope = TextOrNull(g["scope"]),
                    InstanceIds = (g["instanceIds"] as JArray)?.Select(Text).ToList() ?? new List<string>(),
                    Qty = g["qty"]?.Type == JTokenType.Integer ? (int?)g["qty"] : null,
                    Currency = TextOrNull(g["currency"]),
                    Amount = g["amount"]?.Type == JTokenType.Integer ? (long?)g["amount"] : null,
                    InsteadOf = TextOrNull(g["insteadOf"]),
                }).ToList()
                : null,
            Store = raw["store"] is JObject store
                ? new PurchaseStore { Store = Text(store["store"]), ProductId = Text(store["productId"]), AccountToken = Text(store["accountToken"]), Extras = store["extras"] is JObject extras ? (JObject)extras.DeepClone() : null }
                : null,
            Duplicate = raw["duplicate"] is JObject duplicate
                ? new PurchaseDuplicate { Action = Text(duplicate["action"]), TransactionId = TextOrNull(duplicate["transactionId"]) }
                : null,
        };
    }
}
