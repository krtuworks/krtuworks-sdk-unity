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
    /// <summary>A purchase's status, as the server names it. A value this SDK does not know is passed on as it came.</summary>
    public static class PurchaseStatuses
    {
        public const string Starting = "STARTING";
        public const string AwaitingApproval = "AWAITING_APPROVAL";
        public const string Processing = "PROCESSING";
        public const string Completed = "COMPLETED";
        public const string Canceled = "CANCELED";
        public const string Expired = "EXPIRED";
        public const string Failed = "FAILED";
        /// <summary>The order was not completed. Show the player the support link (<see cref="Purchase.SupportUrl"/>).</summary>
        public const string NotCompleted = "NOT_COMPLETED";
        public const string RefundInProgress = "REFUND_IN_PROGRESS";
        public const string Refunded = "REFUNDED";
        /// <summary>A <see cref="PurchaseResult"/> only: the result is not known yet; read it later with <see cref="Economy.GetPurchasesAsync"/>.</summary>
        public const string Pending = "PENDING";

        /// <summary>Every status the server answers.</summary>
        public static readonly IReadOnlyList<string> All = new[] { Starting, AwaitingApproval, Processing, Completed, Canceled, Expired, Failed, NotCompleted, RefundInProgress, Refunded };

        /// <summary>The statuses a purchase flow ends with (Steam's approval, if any, is behind them).</summary>
        public static readonly IReadOnlyList<string> Final = new[] { Completed, Canceled, Expired, Failed, NotCompleted, Refunded, RefundInProgress };

        /// <summary>A purchase still on its way (the server can still settle it by asking Steam).</summary>
        public static bool InProgress(string status) => status == Starting || status == AwaitingApproval || status == Processing;
    }

    public sealed class EconomySlot
    {
        /// <summary>The number the player sees (1-12).</summary>
        public int Index;
        /// <summary>Grows each time the slot is emptied; a fill names the version it read. Decimal text.</summary>
        public string EmptyVersion = "";
        /// <summary>`EMPTY`, `FILLED`, `IN_MATCH` (held by a match being settled) or `CLOSED` (past the capacity, emptied).</summary>
        public string State = "";
        /// <summary>Tokens can fill it now.</summary>
        public bool Fillable;
        public string? Item;
        public string? InstanceId;
        /// <summary>
        /// A fill of this slot was sent and its terminal answer is not known yet (the result is pending): show "result pending" instead of
        /// "failed" or an empty slot. It clears when the answer is known; a fill left pending for more than 10 minutes is dropped.
        /// </summary>
        public bool PendingFill;
    }

    public sealed class EconomyWallet
    {
        public string Currency = "";
        /// <summary>Decimal text: show it as it is and never do arithmetic on it as a number.</summary>
        public string Balance = "";
    }

    public sealed class EconomySeason
    {
        public string Key = "";
        public string StartsAt = "";
        public string EndsAt = "";
        public bool SalesOpen;
    }

    public sealed class OwnedItem
    {
        public string Item = "";
        public string? Scope;
    }

    public sealed class PendingAbility
    {
        public string InstanceId = "";
        public string Item = "";
    }

    public sealed class EconomyInventory
    {
        /// <summary>False: new spending is off; what is owned, the slots and the balances still show.</summary>
        public bool Enabled;
        public int Capacity;
        public List<EconomySlot> Slots = new List<EconomySlot>();
        /// <summary>Abilities waiting for a free slot, oldest first.</summary>
        public List<PendingAbility> Pending = new List<PendingAbility>();
        public List<EconomyWallet> Wallets = new List<EconomyWallet>();
        public List<OwnedItem> Owned = new List<OwnedItem>();
        public EconomySeason? Season;
        public bool PurchaseBan;
        public string ServerTime = "";
        /// <summary>True for the copy kept on this device: for showing only, never for deciding what the player may do.</summary>
        public bool Stale;
    }

    public sealed class CatalogPrice
    {
        public string Currency = "";
        /// <summary>Show it with <see cref="CurrencyDecimals"/> decimals, never with the engine's own currency table.</summary>
        public long AmountMinor;
        public int CurrencyDecimals;
        /// <summary>`COUNTRY` or `CURRENCY_BASE`.</summary>
        public string Source = "";
    }

    public sealed class CatalogContent
    {
        public string Item = "";
        public string Name = "";
        /// <summary>`DURABLE` or `INSTANCE`.</summary>
        public string Kind = "";
        public int Qty;
    }

    public sealed class CatalogProduct
    {
        public string Key = "";
        public string Name = "";
        public bool SeasonBound;
        public List<CatalogContent> Contents = new List<CatalogContent>();
        public string? OfferId;
        public CatalogPrice? Price;
        public bool Available;
        /// <summary>Why the product cannot be bought now (null when it can), e.g. `platform_not_supported`, `already_owned`, `purchase_in_progress`.</summary>
        public string? Unavailable;
    }

    public sealed class TokenPrice
    {
        public string Currency = "";
        public long Amount;
    }

    public sealed class CatalogItem
    {
        public string Key = "";
        public string Name = "";
        public string Kind = "";
        /// <summary>What tokens buy it for; null when tokens do not buy it.</summary>
        public TokenPrice? Price;
    }

    public sealed class EconomyCatalog
    {
        public List<CatalogProduct> Products = new List<CatalogProduct>();
        public List<CatalogItem> Items = new List<CatalogItem>();
        public string ServerTime = "";
    }

    public sealed class PurchaseGrant
    {
        public string Item = "";
        public string? Scope;
        public List<string> InstanceIds = new List<string>();
    }

    public sealed class Purchase
    {
        public string Id = "";
        public string RequestId = "";
        public string SteamOrderId = "";
        /// <summary>One of <see cref="PurchaseStatuses.All"/>, or a newer value this SDK does not know.</summary>
        public string Status = "";
        public string Product = "";
        public string Name = "";
        public string Currency = "";
        public long AmountMinor;
        public int CurrencyDecimals;
        public string CreatedAt = "";
        /// <summary>Why an ordinary failure failed; null otherwise.</summary>
        public string? Failure;
        /// <summary>`NOT_COMPLETED` only: the order was not completed, show the player this support link.</summary>
        public string? SupportUrl;
        public List<PurchaseGrant>? Granted;
    }

    public sealed class SlotFillResult
    {
        public EconomySlot Slot = new EconomySlot();
        public EconomyWallet? Wallet;
        public string InstanceId = "";
        /// <summary>True: this slot version was filled before; nothing was charged now.</summary>
        public bool Replayed;
    }

    /// <summary>How <see cref="Economy.PurchaseAsync"/> ended.</summary>
    public sealed class PurchaseResult
    {
        /// <summary>One of <see cref="PurchaseStatuses.Final"/>, or <see cref="PurchaseStatuses.Pending"/>: not known yet.</summary>
        public string Outcome = "";
        /// <summary>The purchase as last read; null when no answer named it.</summary>
        public Purchase? Purchase;
    }

    /// <summary>
    /// The player's economy in this app and environment (krtuworks-sdk-js/src/economy.ts has the reads and the fill): the inventory,
    /// the catalog, the purchases, the token fill of a slot, and on Steam the real-money purchase with the overlay's approval.
    /// </summary>
    public sealed class Economy
    {
        /// <summary>How long the Steam overlay's answer is waited for.</summary>
        internal int AuthorizationWaitMs = 600000;
        /// <summary>A processing purchase is asked again this often, for this long.</summary>
        internal int PollEveryMs = 2000;
        internal int PollForMs = 60000;
        /// <summary>The waits between the launch's searches for a purchase whose first answer never came.</summary>
        internal static readonly int[] SearchWaitsMs = { 5000, 15000, 45000, 120000 };
        /// <summary>A record is dropped only by an empty search this long after the first empty one.</summary>
        internal const long EmptyForMs = 120000;
        /// <summary>The waits before each repeat of a fill whose answer was lost; one more send follows each (the fill stays pending after the last).</summary>
        internal static readonly int[] FillRetryWaitsMs = { 250, 500, 1000, 2000, 4000 };
        /// <summary>A pending fill older than this is dropped, not sent again: the inventory is read for the server's truth.</summary>
        internal const long PendingFillMaxAgeMs = 10 * 60_000;
        /// <summary>The device keeps this many unfinished purchase records per player.</summary>
        internal const int RecordsKept = 4;
        /// <summary>The launch's recovery of unfinished purchases (the tests await it).</summary>
        internal Task Recovery = Task.CompletedTask;

        readonly Resolved options;
        readonly Api api;
        readonly IKrtuStore store;
        readonly Func<string?> subject;
        readonly Func<int> generation;
        /// <summary>The open session's id; with true, a session is opened when none is.</summary>
        readonly Func<bool, Task<string?>> sessionId;
        readonly Func<string, bool> moduleOn;
        readonly IPlatformPurchases? platform;
        readonly CancellationToken stop;
        readonly HashSet<string> flowing = new HashSet<string>();
        /// <summary>The fills of this client that have not ended, by player and slot: a second fill of the slot joins or waits for it.</summary>
        readonly Dictionary<string, (string ItemKey, Task<SlotFillResult> Task)> fills = new Dictionary<string, (string, Task<SlotFillResult>)>();
        readonly SemaphoreSlim records = new SemaphoreSlim(1, 1);

        /// <summary>Called with the inventory each time a server answer replaced the copy kept on this device.</summary>
        public event Action<EconomyInventory>? Changed;

        internal Economy(Resolved options, Api api, IKrtuStore store, Func<string?> subject, Func<int> generation, Func<bool, Task<string?>> sessionId,
            Func<string, bool> moduleOn, IPlatformPurchases? platform, CancellationToken stop)
        {
            this.options = options;
            this.api = api;
            this.store = store;
            this.subject = subject;
            this.generation = generation;
            this.sessionId = sessionId;
            this.moduleOn = moduleOn;
            this.platform = platform;
            this.stop = stop;
        }

        string InventoryKey(string owner) => $"krtu:{options.ClientId}:economy:{owner}";
        string FillsKey(string owner) => $"{InventoryKey(owner)}:fills";
        string RecordsKey(string owner) => $"krtu:{options.ClientId}:economy:pending:{owner}";

        string Player() => subject() ?? throw new KrtuworksException("signed_out", "No player is signed in.");

        /// <summary>The flow's player still plays, in the same sign-in (A, then B, then A again is a new sign-in).</summary>
        void StillOwner(string owner, int turn)
        {
            if (subject() != owner || generation() != turn) throw new KrtuworksException("context_changed", "The player changed while the purchase ran; nothing more was sent.");
        }

        Task<Answer> Call(string owner, int? turn, string path, string method = "GET", JObject? json = null, Dictionary<string, string?>? query = null) =>
            api.PlayerAsync(path, new PlayerCall { Method = method, Json = json, Query = query, Owner = owner, ExpectGeneration = turn });

        // ── Inventory, catalog, purchases ─────────────────────────────────────

        /// <summary>`GET /v1/me/economy`: the server's inventory, kept on this device for offline showing.</summary>
        /// An answer whose request started before the copy's newest answer (a read or a fill) replaces nothing: the newer copy
        /// comes back instead. So does an answer to a read during which a fill succeeded: it may predate the fill, and the copy is
        /// marked to be read again.
        public async Task<EconomyInventory> GetInventoryAsync()
        {
            var owner = Player();
            await DropExpiredAsync(owner);
            foreach (var fill in await PendingFillsAsync(owner)) ResumeFill(owner, fill);
            var seq = await BeginAsync(owner);
            Answer answer;
            try { answer = await Call(owner, null, "/v1/me/economy"); }
            catch (Exception)
            {
                await FinishAsync(owner, seq);
                throw;
            }
            return await AnsweredAsync(owner, seq, answer.Json ?? new JObject());
        }

        /// <summary>
        /// Ends read <paramref name="seq"/> with its answer: whether a write finished during the read and what is done with the
        /// answer are decided in one section of the owner's lock, so a fill that finishes in between can never mark this read too late.
        /// </summary>
        async Task<EconomyInventory> AnsweredAsync(string owner, long seq, JObject raw)
        {
            EconomyInventory? aside = null;
            (JObject? Raw, bool Taken) outcome = (null, false);
            using (await Locks.Take($"{InventoryKey(owner)}:lock"))
            {
                var (_, wrote) = await LeaveAsync(owner, seq, false);
                if (wrote || (await PendingFillsAsync(owner)).Count > 0) aside = await SetAsideLockedAsync(owner, raw);
                else outcome = await KeepLockedAsync(owner, seq, _ => raw, false);
            }
            return aside ?? (await ToldAsync(owner, outcome, false)).Inventory ?? InventoryOf(raw, false, await PendingSlotsAsync(owner));
        }

        /// <summary>
        /// A read answered while a write finished (or that the list of requests in flight cannot vouch for), or while a fill's outcome
        /// is unknown, may carry the view from before the write: it replaces nothing and clears no pending resync, which stays until a
        /// read that started after the last write, and after every unknown fill has ended, has answered. Without a copy the answer is shown but not kept.
        /// </summary>
        async Task<EconomyInventory> SetAsideLockedAsync(string owner, JObject raw)
        {
            var kept = await KeptAsync(owner);
            var pending = await PendingSlotsAsync(owner);
            if (kept == null) return InventoryOf(raw, true, pending);
            await store.SetAsync($"{InventoryKey(owner)}:resync", "1");
            return InventoryOf(kept, true, pending);
        }

        async Task MarkResyncAsync(string owner)
        {
            using (await Locks.Take($"{InventoryKey(owner)}:lock"))
            {
                if (await KeptAsync(owner) != null) await store.SetAsync($"{InventoryKey(owner)}:resync", "1");
            }
        }

        /// <summary>
        /// The next request number of <paramref name="owner"/>'s inventory reads and fills on this device: taken when the
        /// request is sent, so answers are ordered by when their requests started, not by when they came back. The request is
        /// also entered in the list of requests in flight kept in the store (shared by every client using it): two that overlap
        /// may have been committed by the server in either order (see <see cref="FinishAsync"/>).
        /// </summary>
        async Task<long> BeginAsync(string owner)
        {
            using (await Locks.Take($"{InventoryKey(owner)}:lock"))
            {
                var text = await store.GetAsync($"{InventoryKey(owner)}:seq");
                var next = (long.TryParse(text, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var n) ? n : 0) + 1;
                await store.SetAsync($"{InventoryKey(owner)}:seq", next.ToString(System.Globalization.CultureInfo.InvariantCulture));
                var now = options.WallClockMs();
                var flights = await FlightsAsync(owner);
                foreach (var other in flights.OfType<JObject>().ToList())
                {
                    if (now - (long?)other["at"] >= FlightLifetimeMs) other.Remove();
                    else other["overlapped"] = true;
                }
                flights.Add(new JObject { ["seq"] = next, ["at"] = now, ["overlapped"] = flights.Count > 0 });
                await store.SetAsync($"{InventoryKey(owner)}:flights", flights.ToString(Newtonsoft.Json.Formatting.None));
                return next;
            }
        }

        /// <summary>A request whose end was never recorded (its process ended) stops counting as in flight after this long.</summary>
        const long FlightLifetimeMs = 120_000;

        async Task<JArray> FlightsAsync(string owner)
        {
            var text = await store.GetAsync($"{InventoryKey(owner)}:flights");
            try { return text == null ? new JArray() : JArray.Parse(text); }
            catch (Newtonsoft.Json.JsonException) { return new JArray(); }
        }

        /// <summary>
        /// Takes request <paramref name="seq"/> out of the requests in flight. A successful write (<paramref name="succeeded"/>) marks
        /// every request still in flight as having had a write finish during it. A request whose entry is gone (another process
        /// without a shared lock overwrote the list, or the entry outlived <see cref="FlightLifetimeMs"/>) is treated as overlapped
        /// and written over: the list cannot vouch for it.
        /// </summary>
        async Task<(bool Overlapped, bool Wrote)> FinishAsync(string owner, long seq, bool succeeded = false)
        {
            using (await Locks.Take($"{InventoryKey(owner)}:lock")) return await LeaveAsync(owner, seq, succeeded);
        }

        /// <summary><see cref="FinishAsync"/> for a caller that holds the owner's lock already.</summary>
        async Task<(bool Overlapped, bool Wrote)> LeaveAsync(string owner, long seq, bool succeeded)
        {
            var flights = await FlightsAsync(owner);
            var mine = flights.OfType<JObject>().FirstOrDefault(f => (long?)f["seq"] == seq);
            mine?.Remove();
            if (succeeded) foreach (var other in flights.OfType<JObject>()) other["wrote"] = true;
            if (flights.Count == 0) await store.DeleteAsync($"{InventoryKey(owner)}:flights");
            else await store.SetAsync($"{InventoryKey(owner)}:flights", flights.ToString(Newtonsoft.Json.Formatting.None));
            return mine == null ? (true, true) : ((bool?)mine["overlapped"] == true, (bool?)mine["wrote"] == true);
        }

        /// <summary>
        /// Writes what <paramref name="build"/> makes of the kept copy, under the copy's lock, when the answer of request
        /// <paramref name="seq"/> is newer than the one the copy holds; gives the inventory the copy holds afterwards.
        /// </summary>
        async Task<(EconomyInventory? Inventory, bool Taken)> KeepIfNewerAsync(string owner, long seq, Func<JObject?, JObject?> build, bool carryResync = false, bool unsure = false, string? ended = null)
        {
            (JObject? Raw, bool Taken) outcome;
            using (await Locks.Take($"{InventoryKey(owner)}:lock")) outcome = await KeepLockedAsync(owner, seq, build, carryResync);
            return await ToldAsync(owner, outcome, unsure, ended);
        }

        /// <summary><see cref="KeepIfNewerAsync"/> for a caller that holds the owner's lock already.</summary>
        async Task<(JObject? Raw, bool Taken)> KeepLockedAsync(string owner, long seq, Func<JObject?, JObject?> build, bool carryResync)
        {
            var kept = await KeptAsync(owner);
            var appliedText = await store.GetAsync($"{InventoryKey(owner)}:applied");
            var keptSeq = long.TryParse(appliedText, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var applied) ? applied : 0;
            if (kept != null && keptSeq >= seq) return (kept, false);
            var raw = build(kept);
            if (raw == null) return (null, false);
            await store.SetAsync(InventoryKey(owner), raw.ToString(Newtonsoft.Json.Formatting.None));
            await store.SetAsync($"{InventoryKey(owner)}:applied", seq.ToString(System.Globalization.CultureInfo.InvariantCulture));
            if (!carryResync) await store.DeleteAsync($"{InventoryKey(owner)}:resync");
            return (raw, true);
        }

        /// <summary>The slots whose fill has no known end and may still be sent again (younger than the age limit).</summary>
        async Task<HashSet<int>> PendingSlotsAsync(string owner, string? ended = null) =>
            (await PendingFillsAsync(owner)).Where(p => Text(p["requestId"]) != ended).Select(p => (int)p["index"]!).ToHashSet();

        async Task<(EconomyInventory? Inventory, bool Taken)> ToldAsync(string owner, (JObject? Raw, bool Taken) outcome, bool unsure, string? ended = null)
        {
            // `ended`: the fill whose result this answer is, still stored for a moment, is not pending any more.
            var pending = await PendingSlotsAsync(owner, ended);
            var inventory = outcome.Raw == null ? null : InventoryOf(outcome.Raw, false, pending);
            // An answer whose balance may be the older one is told as stale until the read that follows it has answered.
            var told = outcome.Raw == null ? null : InventoryOf(outcome.Raw, unsure, pending);
            // The answer is the owner's: another player who signed in meanwhile hears nothing of it.
            if (outcome.Taken && told != null && subject() == owner)
            {
                try { Changed?.Invoke(told); }
                catch (Exception) { /* the app's listener */ }
            }
            return (inventory, outcome.Taken);
        }

        async Task<JObject?> KeptAsync(string owner)
        {
            var text = await store.GetAsync(InventoryKey(owner));
            if (text == null) return null;
            try { return JObject.Parse(text); }
            catch (Newtonsoft.Json.JsonException) { return null; }
        }

        /// <summary>The copy of the inventory kept on this device (<see cref="EconomyInventory.Stale"/>), or null when there is none for this player.</summary>
        public async Task<EconomyInventory?> GetKeptInventoryAsync()
        {
            var owner = subject();
            if (owner == null) return null;
            var kept = await KeptAsync(owner);
            return kept != null && subject() == owner ? InventoryOf(kept, true, await PendingSlotsAsync(owner)) : null;
        }

        /// <summary>
        /// `GET /v1/me/economy/catalog`: every product with its contents and, for a linked Steam session, the offer for the
        /// player's wallet (the open session is named; without one every product says why it has no offer).
        /// </summary>
        public async Task<EconomyCatalog> GetCatalogAsync()
        {
            var owner = Player();
            var session = options.Game && options.Platform == "STEAM" ? await sessionId(false) : null;
            var answer = await Call(owner, null, "/v1/me/economy/catalog", query: new Dictionary<string, string?> { ["sessionId"] = session });
            return CatalogOf(answer.Json ?? new JObject());
        }

        /// <summary>One purchase of the player (the server does not ask Steam for it).</summary>
        public async Task<Purchase> GetPurchaseAsync(string id) => PurchaseOf(await Call(Player(), null, $"/v1/me/economy/purchases/{Uri.EscapeDataString(id)}"));

        /// <summary>The player's purchases, newest first (<paramref name="limit"/> 1-50).</summary>
        public async Task<IReadOnlyList<Purchase>> GetPurchasesAsync(int limit = 20) => await ListAsync(Player(), null, limit, null);

        async Task<List<Purchase>> ListAsync(string owner, int? turn, int? limit, string? requestId)
        {
            var answer = await Call(owner, turn, "/v1/me/economy/purchases", query: new Dictionary<string, string?>
            {
                ["limit"] = limit?.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["requestId"] = requestId,
            });
            return Items(answer.Json?["purchases"]).Select(p => PurchaseFrom(p)).ToList();
        }

        /// <summary>
        /// Buys an ability with tokens into the empty slot <paramref name="index"/> (the number the player sees), for the slot
        /// version the last inventory read showed (it is read first when this player has none kept). A slot version is filled
        /// once: a repeat of a fill whose answer was lost is answered <see cref="SlotFillResult.Replayed"/> and charged nothing.
        /// `slot_version_stale` means the slot changed since it was read: the inventory is read again (and <see cref="Changed"/>
        /// raised) before the error reaches the game.
        /// </summary>
        public async Task<SlotFillResult> FillSlotAsync(int index, string itemKey)
        {
            var owner = Player();
            return await JoinOrStartAsync($"{owner}:{index}", itemKey, () => FillOnceAsync(owner, index, itemKey));
        }

        /// <summary>
        /// The fill running for <paramref name="id"/> when it is for the same item (its answer is shared); one for another item is
        /// waited for first. Otherwise <paramref name="run"/> starts and is kept as the running fill until it ends.
        /// </summary>
        async Task<SlotFillResult> JoinOrStartAsync(string id, string itemKey, Func<Task<SlotFillResult>> run)
        {
            while (true)
            {
                Task<SlotFillResult>? same = null;
                Task<SlotFillResult>? other = null;
                TaskCompletionSource<SlotFillResult>? mine = null;
                lock (fills)
                {
                    if (fills.TryGetValue(id, out var running))
                    {
                        if (running.ItemKey == itemKey) same = running.Task;
                        else other = running.Task;
                    }
                    else
                    {
                        mine = new TaskCompletionSource<SlotFillResult>(TaskCreationOptions.RunContinuationsAsynchronously);
                        fills[id] = (itemKey, mine.Task);
                    }
                }
                if (same != null) return await same;
                if (mine == null)
                {
                    try { await other!; }
                    catch (Exception) { /* the other item's fill ended; this one goes on its own */ }
                    continue;
                }
                SlotFillResult result;
                try { result = await run(); }
                catch (Exception err)
                {
                    lock (fills) fills.Remove(id);
                    mine.SetException(err);
                    throw;
                }
                lock (fills) fills.Remove(id);
                mine.SetResult(result);
                return result;
            }
        }

        /// <summary>Sends a fill that was left pending again in the background (its answer is for whoever joins it).</summary>
        void ResumeFill(string owner, JObject fill)
        {
            var id = $"{owner}:{(int)fill["index"]!}";
            lock (fills) if (fills.ContainsKey(id)) return;
            _ = JoinOrStartQuietly(id, Text(fill["itemKey"]), () => SendFillAsync(owner, fill, true));
        }

        async Task JoinOrStartQuietly(string id, string itemKey, Func<Task<SlotFillResult>> run)
        {
            try { await JoinOrStartAsync(id, itemKey, run); }
            catch (Exception) { /* the next read or fill sends it again */ }
        }

        /// <summary>
        /// One step under the store lock: the slot's live pending record (of this instance or of any sharing the store), or else, with
        /// the inventory copy read, the new fill chosen from it and written as the slot's only record. The choice and the claim are one
        /// step, so two instances never choose for the same slot from the same snapshot. <c>Read</c>: the copy must be read first (none
        /// kept, or one marked to be read again and not yet tried); <c>HadCopy</c>: a failed read may then use the copy.
        /// </summary>
        async Task<(JObject? Pending, JObject? Fill, bool Read, bool HadCopy)> ClaimFillAsync(string owner, int index, string itemKey, bool readTried)
        {
            using (await Locks.Take($"{InventoryKey(owner)}:lock"))
            {
                var all = await StoredFillsAsync(owner);
                var pending = all.FirstOrDefault(p => (int)p["index"]! == index && Young(p));
                if (pending != null) return (pending, null, false, true);
                var kept = await KeptAsync(owner);
                if (kept == null) return (null, null, true, false);
                if (!readTried && await store.GetAsync($"{InventoryKey(owner)}:resync") != null) return (null, null, true, true);
                var slot = Items(kept["slots"]).FirstOrDefault(s => (int?)s["index"] == index)
                    ?? throw new ArgumentException($"The inventory has no slot {index}.", nameof(index));
                var fill = new JObject { ["index"] = index, ["itemKey"] = itemKey, ["emptyVersion"] = Text(slot["emptyVersion"]), ["requestId"] = Ids.UuidV7(), ["createdAt"] = options.WallClockMs() };
                await WriteFillsAsync(owner, all.Where(p => (int)p["index"]! != index).Append(fill));
                return (null, fill, false, true);
            }
        }

        async Task<SlotFillResult> FillOnceAsync(string owner, int index, string itemKey)
        {
            var readTried = false;
            while (true)
            {
                await DropExpiredAsync(owner);
                var step = await ClaimFillAsync(owner, index, itemKey, readTried);
                if (step.Fill != null) return await SendFillAsync(owner, step.Fill, false);
                var pending = step.Pending;
                if (pending != null)
                {
                    // The earlier fill of this slot has no known end yet: it is sent again as it was, never as a new request.
                    Exception? failure = null;
                    try
                    {
                        var earlier = await SendFillAsync(owner, pending, true);
                        if (Text(pending["itemKey"]) == itemKey) return earlier;
                    }
                    catch (Exception err) { failure = err; }
                    if (failure != null)
                    {
                        var ended = !(await PendingFillsAsync(owner)).Any(p => Text(p["requestId"]) == Text(pending["requestId"]));
                        if (Text(pending["itemKey"]) == itemKey || !ended) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
                    }
                    continue;
                }
                // No copy, or one a fill answered late left unsure: read it first (a read that fails leaves the copy as it is: a stale
                // version is refused without a charge).
                try { await GetInventoryAsync(); }
                catch (Exception) when (step.HadCopy) { /* the kept copy is used */ }
                readTried = true;
            }
        }

        async Task<List<JObject>> StoredFillsAsync(string owner)
        {
            var text = await store.GetAsync(FillsKey(owner));
            try { return text == null ? new List<JObject>() : JArray.Parse(text).OfType<JObject>().ToList(); }
            catch (Newtonsoft.Json.JsonException) { return new List<JObject>(); }
        }

        /// <summary>A record is sendable while it is younger than the age limit; one made in the future (the device clock was set back) is expired.</summary>
        bool Young(JObject fill)
        {
            if (fill["createdAt"]?.Type != JTokenType.Integer) return false;
            var age = options.WallClockMs() - (long)fill["createdAt"]!;
            return age >= 0 && age < options.PendingFillMaxAgeMs;
        }

        /// <summary>The pending fills that may still be sent again (younger than the age limit).</summary>
        async Task<List<JObject>> PendingFillsAsync(string owner) => (await StoredFillsAsync(owner)).Where(Young).ToList();

        async Task WriteFillsAsync(string owner, IEnumerable<JObject> rest)
        {
            var array = new JArray(rest);
            if (array.Count == 0) await store.DeleteAsync(FillsKey(owner));
            else await store.SetAsync(FillsKey(owner), array.ToString(Newtonsoft.Json.Formatting.None));
        }

        /// <summary>Removes the fill <paramref name="requestId"/>; <paramref name="tellIt"/>: the copy is told again without the slot's pending mark.</summary>
        async Task DropPendingFillAsync(string owner, string requestId, bool tellIt)
        {
            using (await Locks.Take($"{InventoryKey(owner)}:lock"))
                await WriteFillsAsync(owner, (await StoredFillsAsync(owner)).Where(p => Text(p["requestId"]) != requestId));
            if (tellIt) await AnnounceAsync(owner);
        }

        /// <summary>
        /// Removes the pending fills older than the age limit: the server's truth is read instead. The copy is marked to be read again,
        /// so a fill never builds on a view from before a commit the dropped fill may have made.
        /// </summary>
        async Task DropExpiredAsync(string owner)
        {
            bool dropped;
            using (await Locks.Take($"{InventoryKey(owner)}:lock"))
            {
                var all = await StoredFillsAsync(owner);
                var live = all.Where(Young).ToList();
                dropped = live.Count != all.Count;
                if (dropped)
                {
                    await WriteFillsAsync(owner, live);
                    if (await KeptAsync(owner) != null) await store.SetAsync($"{InventoryKey(owner)}:resync", "1");
                }
            }
            if (dropped) await AnnounceAsync(owner);
        }

        /// <summary>Tells the listeners the kept copy again, with the slots whose fill is pending as they are now.</summary>
        async Task AnnounceAsync(string owner)
        {
            var kept = await KeptAsync(owner);
            if (kept == null || subject() != owner) return;
            var told = InventoryOf(kept, await store.GetAsync($"{InventoryKey(owner)}:resync") != null, await PendingSlotsAsync(owner));
            try { Changed?.Invoke(told); }
            catch (Exception) { /* the app's listener */ }
        }

        /// <summary>
        /// Sends <paramref name="fill"/> until the server's terminal answer is known: a result, or a refusal (4xx). The fill is already in
        /// the shared store (per player and slot; <see cref="ClaimFillAsync"/> wrote it) BEFORE its first send, so a process that dies before any answer leaves it for the next
        /// start, and removed on the terminal answer. A failure that may have reached the server sends the same request again after a
        /// wait (<see cref="FillRetryWaitsMs"/>, one more send each); the server answers the stored result when it processed an earlier
        /// send (nothing is charged twice) and performs the fill when none arrived. No read is taken as fresh until that answer is known.
        /// A player who signed out meanwhile ends it: the fill is dropped. A fill past the age limit is not sent, whatever the send
        /// count: the age is checked before every send. <paramref name="resumed"/>: the fill was found in the store.
        /// </summary>
        async Task<SlotFillResult> SendFillAsync(string owner, JObject fill, bool resumed)
        {
            // The answer of an earlier send may have been lost: the copy is read again once the end is known.
            var uncertain = resumed;
            var requestId = Text(fill["requestId"]);
            Exception? last = null;
            for (var sent = 1; ; sent++)
            {
                if (subject() != owner)
                {
                    await DropPendingFillAsync(owner, requestId, true);
                    throw new KrtuworksException("signed_out", "No player is signed in.");
                }
                if (!Young(fill))
                {
                    // Too old to send (a long wait, a sleeping device, a clock set back): the server's truth is read instead.
                    await DropExpiredAsync(owner);
                    await DropPendingFillAsync(owner, requestId, true);
                    // One independent read, never a new send: a game that only listens to Changed shows the server's state. A failed read keeps the copy marked stale.
                    await RefreshQuietly();
                    throw new KrtuworksException("fill_expired", "The fill is too old to be sent again; the inventory is read for the current state.", inner: last);
                }
                try
                {
                    var result = await SendFillOnceAsync(owner, fill);
                    await DropPendingFillAsync(owner, requestId, false);
                    if (uncertain || await store.GetAsync($"{InventoryKey(owner)}:resync") != null) _ = RefreshQuietly();
                    return result;
                }
                catch (Exception err) when (!MayHaveReachedServer(err))
                {
                    await DropPendingFillAsync(owner, requestId, true);
                    if (uncertain || err is KrtuworksException { Code: "slot_version_stale" }) await RefreshQuietly();
                    throw;
                }
                catch (Exception err)
                {
                    last = err;
                    if (!uncertain)
                    {
                        uncertain = true;
                        await MarkResyncAsync(owner);
                        await AnnounceAsync(owner);
                    }
                    if (sent > FillRetryWaitsMs.Length) throw;
                }
                await options.Delay(TimeSpan.FromMilliseconds(FillRetryWaitsMs[sent - 1]), stop);
            }
        }

        /// <summary>One send of <paramref name="fill"/> and what its answer does to the kept copy.</summary>
        async Task<SlotFillResult> SendFillOnceAsync(string owner, JObject fill)
        {
            var seq = await BeginAsync(owner);
            Answer answer;
            try
            {
                answer = await Call(owner, null, $"/v1/me/economy/slots/{(int)fill["index"]!}/fill", "POST",
                    new JObject { ["itemKey"] = fill["itemKey"], ["emptyVersion"] = fill["emptyVersion"], ["requestId"] = fill["requestId"] });
            }
            catch (Exception err)
            {
                // A fill that may have reached the server counts as a write: reads in flight may predate it.
                await FinishAsync(owner, seq, MayHaveReachedServer(err));
                throw;
            }
            var (overlapped, _) = await FinishAsync(owner, seq, true);
            var raw = answer.Json ?? new JObject();
            var result = new SlotFillResult
            {
                Slot = SlotOf(raw["slot"] as JObject ?? new JObject()),
                Wallet = raw["wallet"] is JObject wallet ? WalletOf(wallet) : null,
                InstanceId = Text(raw["instanceId"]),
                Replayed = (bool?)raw["replayed"] == true,
            };
            var (_, taken) = await KeepIfNewerAsync(owner, seq, current => current == null ? null : Patched(current, raw), true, overlapped, Text(fill["requestId"]));
            if (!taken)
            {
                // An answer newer than this fill is in the copy already. The slot this fill filled is written into it (only while the
                // copy still shows that slot empty at the version the fill named); the balance cannot be told (the server's commit
                // order is not the answer order), so the copy is marked for a new read, tried now and again before the next fill.
                await KeepFilledSlotAsync(owner, raw, Text(fill["emptyVersion"]));
            }
            else if (overlapped)
            {
                // Another request of this device was in flight with this one: the server may have committed them in the other order, so
                // this answer's balance can be the older one. The copy is marked and read again (the answer order cannot tell).
                await MarkResyncAsync(owner);
            }
            return result;
        }

        /// <summary>
        /// Whether a failed fill may have been committed by the server: anything but a refusal that was answered (4xx) or a failure
        /// before the request was sent. A cut or missing answer, a timeout and a 5xx leave it unknown.
        /// </summary>
        static bool MayHaveReachedServer(Exception err)
        {
            if (err is not KrtuworksException e) return true;
            if (e.AuthLayer || e.Code == "signed_out") return false;
            if (e.Code == "network_error") return true;
            return !(e.Status >= 400 && e.Status < 500);
        }

        async Task KeepFilledSlotAsync(string owner, JObject fill, string emptyVersion)
        {
            EconomyInventory? told = null;
            using (await Locks.Take($"{InventoryKey(owner)}:lock"))
            {
                var kept = await KeptAsync(owner);
                if (kept == null) return;
                if (fill["slot"] is JObject filled && kept["slots"] is JArray slots)
                {
                    var same = slots.OfType<JObject>().FirstOrDefault(s => (int?)s["index"] == (int?)filled["index"] && Text(s["state"]) == "EMPTY" && Text(s["emptyVersion"]) == emptyVersion);
                    if (same != null)
                    {
                        same.Replace(filled.DeepClone());
                        await store.SetAsync(InventoryKey(owner), kept.ToString(Newtonsoft.Json.Formatting.None));
                        told = InventoryOf(kept, true, await PendingSlotsAsync(owner));
                    }
                }
                await store.SetAsync($"{InventoryKey(owner)}:resync", "1");
            }
            if (told != null && subject() == owner)
            {
                try { Changed?.Invoke(told); }
                catch (Exception) { /* the app's listener */ }
            }
        }

        async Task RefreshQuietly()
        {
            try { await GetInventoryAsync(); }
            catch (Exception) { /* the next read shows it */ }
        }


        /// <summary>The kept inventory with a fill's answer written in (the slot, the wallet it charged), built from the copy as it is now.</summary>
        static JObject Patched(JObject current, JObject fill)
        {
            var kept = (JObject)current.DeepClone();
            if (fill["slot"] is JObject slot && kept["slots"] is JArray slots)
                foreach (var s in slots.OfType<JObject>().Where(s => (int?)s["index"] == (int?)slot["index"]).ToList()) s.Replace(slot.DeepClone());
            if (fill["wallet"] is JObject wallet)
            {
                var wallets = kept["wallets"] as JArray ?? new JArray();
                var same = wallets.OfType<JObject>().FirstOrDefault(w => Text(w["currency"]) == Text(wallet["currency"]));
                if (same != null) same.Replace(wallet.DeepClone());
                else wallets.Add(wallet.DeepClone());
                kept["wallets"] = wallets;
            }
            return kept;
        }

        // ── Real-money purchase (Steam) ───────────────────────────────────────

        void PurchaseGate()
        {
            if (!moduleOn("purchases") || !moduleOn("sessions")) throw new KrtuworksException("module_disabled", "Purchases are off in this app.", 403);
        }

        /// <summary>`POST /v1/me/economy/purchases`: opens the purchase (the same <paramref name="requestId"/> answers the same purchase).</summary>
        public Task<Purchase> StartPurchaseAsync(string productKey, string offerId, string requestId, string? language = null)
        {
            PurchaseGate();
            return StartAsync(Player(), null, productKey, offerId, requestId, language);
        }

        async Task<Purchase> StartAsync(string owner, int? turn, string productKey, string offerId, string requestId, string? language)
        {
            var session = await sessionId(true) ?? throw new KrtuworksException("session_not_open", "A purchase needs an open session; none could be opened.", 422);
            var body = new JObject { ["productKey"] = productKey, ["offerId"] = offerId, ["requestId"] = requestId, ["sessionId"] = session };
            if (language != null) body["language"] = language;
            return PurchaseOf(await Call(owner, turn, "/v1/me/economy/purchases", "POST", body));
        }

        /// <summary>`POST …/authorization`: the Steam overlay's answer (MicroTxnAuthorizationResponse_t) for this purchase.</summary>
        public async Task<Purchase> SendAuthorizationAsync(string purchaseId, string steamOrderId, bool authorized) =>
            PurchaseOf(await Call(Player(), null, $"/v1/me/economy/purchases/{Uri.EscapeDataString(purchaseId)}/authorization", "POST",
                new JObject { ["steamOrderId"] = steamOrderId, ["authorized"] = authorized }));

        /// <summary>`POST …/sync`: the server asks Steam and settles the purchase.</summary>
        public Task<Purchase> SyncPurchaseAsync(string purchaseId) => SyncAsync(Player(), null, purchaseId);

        async Task<Purchase> SyncAsync(string owner, int? turn, string purchaseId) =>
            PurchaseOf(await Call(owner, turn, $"/v1/me/economy/purchases/{Uri.EscapeDataString(purchaseId)}/sync", "POST", new JObject()));

        /// <summary>`POST …/cancel`: the server asks Steam first; a purchase the player approved completes instead.</summary>
        public Task<Purchase> CancelPurchaseAsync(string purchaseId) => CancelAsync(Player(), null, purchaseId);

        async Task<Purchase> CancelAsync(string owner, int? turn, string purchaseId) =>
            PurchaseOf(await Call(owner, turn, $"/v1/me/economy/purchases/{Uri.EscapeDataString(purchaseId)}/cancel", "POST", new JObject()));

        /// <summary>
        /// The whole real-money purchase on Steam: opens it, waits for the overlay's answer, sends it, and follows a processing
        /// purchase for a minute. Ends with the purchase's final status, or <see cref="PurchaseStatuses.Pending"/> when the result is
        /// not known yet (the next launch settles it, <see cref="GetPurchasesAsync"/> reads it). `offer_changed` comes back to the game
        /// with the new offer (<c>Details["offer"]</c>) and is not tried again. One flow per player at a time: a second call while one
        /// runs is refused on the device with `purchase_in_progress`. When the player changes during the flow it ends with
        /// `context_changed` and Steam's answer is not sent with another player's sign-in.
        /// </summary>
        public async Task<PurchaseResult> PurchaseAsync(string productKey, string offerId, string? language = null)
        {
            if (!options.Game || options.Platform != "STEAM" || platform == null || !platform.CanSell)
                throw new KrtuworksException("platform_not_supported", "Real-money purchases need Steam and its platform services.", 422);
            PurchaseGate();
            var owner = Player();
            var turn = generation();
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

        static bool NoAnswer(KrtuworksException err) => err.Status == 0 && err.Code != "context_changed";

        static string? PurchaseIdIn(KrtuworksException err) => err.Code == "steam_unavailable" ? (string?)err.Details["purchaseId"] : null;

        async Task<PurchaseResult> FlowAsync(string owner, int turn, string productKey, string offerId, string? language)
        {
            var requestId = Ids.UuidV7();
            await RecordAsync(owner, requestId, new JObject { ["productKey"] = productKey, ["offerId"] = offerId, ["startedAt"] = options.WallClockMs(), ["purchaseId"] = null, ["firstEmptyAt"] = null });
            Purchase? purchase = null;
            var askSteam = false;
            try
            {
                purchase = await StartAsync(owner, turn, productKey, offerId, requestId, language);
            }
            catch (KrtuworksException err) when (NoAnswer(err) || PurchaseIdIn(err) != null)
            {
                // The purchase may exist (Steam could not be reached, or the answer was lost): the same request id finds it.
                var named = PurchaseIdIn(err);
                if (named != null) await UpdateRecordAsync(owner, requestId, r => r["purchaseId"] = named);
                try
                {
                    purchase = await StartAsync(owner, turn, productKey, offerId, requestId, language);
                    askSteam = true;
                }
                catch (KrtuworksException again) when (NoAnswer(again) || PurchaseIdIn(again) != null)
                {
                    var id = PurchaseIdIn(again) ?? named;
                    if (id != null) await UpdateRecordAsync(owner, requestId, r => r["purchaseId"] = id);
                    return new PurchaseResult { Outcome = PurchaseStatuses.Pending };
                }
            }
            catch (KrtuworksException err) when (err.Code == "context_changed")
            {
                // The request may have reached the server: the record stays for this player's next launch.
                throw;
            }
            catch (KrtuworksException err)
            {
                await RecordAsync(owner, requestId, null);
                if (err.Code == "purchase_in_progress" && err.Details["purchaseId"] is JValue older && older.Type == JTokenType.String)
                {
                    // The player started a new purchase while an older one is open: the server cancels it unless Steam saw it approved.
                    try { await CancelAsync(owner, turn, (string)older!); }
                    catch (KrtuworksException) { /* the older purchase stays as it is; the next launch settles it */ }
                }
                throw;
            }
            await UpdateRecordAsync(owner, requestId, r => r["purchaseId"] = purchase.Id);
            if (askSteam)
            {
                try { purchase = await SyncAsync(owner, turn, purchase.Id); }
                catch (KrtuworksException err) when (err.Retryable && err.Code != "context_changed") { /* Steam is asked again below */ }
            }
            if (PurchaseStatuses.Final.Contains(purchase.Status)) return await FinishAsync(owner, requestId, purchase);
            StillOwner(owner, turn);
            var authorized = await platform!.WaitAuthorizationAsync(purchase.SteamOrderId, AuthorizationWaitMs, stop);
            StillOwner(owner, turn);
            if (authorized == null) return new PurchaseResult { Outcome = PurchaseStatuses.Pending, Purchase = purchase };
            purchase = await SendAuthorizationOnceMoreAsync(owner, turn, purchase, authorized.Value);
            if (purchase == null) return new PurchaseResult { Outcome = PurchaseStatuses.Pending };
            var until = options.WallClockMs() + PollForMs;
            while (PurchaseStatuses.InProgress(purchase.Status) && options.WallClockMs() < until)
            {
                await options.Delay(TimeSpan.FromMilliseconds(PollEveryMs), stop);
                StillOwner(owner, turn);
                try { purchase = await SyncAsync(owner, turn, purchase.Id); }
                catch (KrtuworksException err) when (err.Retryable && err.Code != "context_changed") { /* asked again on the next round */ }
            }
            return PurchaseStatuses.Final.Contains(purchase.Status)
                ? await FinishAsync(owner, requestId, purchase)
                : new PurchaseResult { Outcome = PurchaseStatuses.Pending, Purchase = purchase };
        }

        /// <summary>Sends Steam's answer; a lost answer is sent once more (the server answers the same). Null when neither came back.</summary>
        async Task<Purchase?> SendAuthorizationOnceMoreAsync(string owner, int turn, Purchase purchase, bool authorized)
        {
            var path = $"/v1/me/economy/purchases/{Uri.EscapeDataString(purchase.Id)}/authorization";
            var body = new JObject { ["steamOrderId"] = purchase.SteamOrderId, ["authorized"] = authorized };
            for (var attempt = 0; ; attempt++)
            {
                try { return PurchaseOf(await Call(owner, turn, path, "POST", body)); }
                catch (KrtuworksException err) when (NoAnswer(err))
                {
                    if (attempt == 1) return null;
                }
            }
        }

        async Task<PurchaseResult> FinishAsync(string owner, string requestId, Purchase purchase)
        {
            await RecordAsync(owner, requestId, null);
            if (purchase.Status == PurchaseStatuses.Completed && subject() == owner)
            {
                try { await GetInventoryAsync(); }
                catch (KrtuworksException) { /* the next read shows it */ }
            }
            return new PurchaseResult { Outcome = purchase.Status, Purchase = purchase };
        }

        // ── The device's records of unfinished purchases ───────────────────────

        async Task<JObject> RecordsAsync(string owner)
        {
            var text = await store.GetAsync(RecordsKey(owner));
            if (text == null) return new JObject();
            try { return JObject.Parse(text); }
            catch (Newtonsoft.Json.JsonException) { return new JObject(); }
        }

        /// <summary>Writes (or, with null, removes) only this request's record; a new one beyond <see cref="RecordsKept"/> pushes the oldest out.</summary>
        async Task RecordAsync(string owner, string requestId, JObject? record)
        {
            await records.WaitAsync();
            try
            {
                var all = await RecordsAsync(owner);
                if (record == null) all.Remove(requestId);
                else
                {
                    all[requestId] = record;
                    while (all.Count > RecordsKept)
                        all.Remove(all.Properties().OrderBy(p => (long?)p.Value["startedAt"] ?? 0).First().Name);
                }
                if (all.Count == 0) await store.DeleteAsync(RecordsKey(owner));
                else await store.SetAsync(RecordsKey(owner), all.ToString(Newtonsoft.Json.Formatting.None));
            }
            finally
            {
                records.Release();
            }
        }

        /// <summary>Changes this request's record when it is still there.</summary>
        async Task UpdateRecordAsync(string owner, string requestId, Action<JObject> change)
        {
            await records.WaitAsync();
            try
            {
                var all = await RecordsAsync(owner);
                if (!(all[requestId] is JObject record)) return;
                change(record);
                await store.SetAsync(RecordsKey(owner), all.ToString(Newtonsoft.Json.Formatting.None));
            }
            finally
            {
                records.Release();
            }
        }

        /// <summary>
        /// At a Steam player's arrival: every purchase this device started and did not finish is found and the server asked to
        /// settle it (Steam approved: it completes; still waiting: it stays). A record without the purchase's id is searched by
        /// its request id; an empty answer is no proof the request never arrived, so it is asked again after 5, 15, 45 and 120
        /// seconds and the record is dropped only by an empty answer at least 120 seconds after the first empty one. Then every
        /// unfinished purchase the server lists is settled the same way. Nothing is cancelled here.
        /// </summary>
        internal void StartRecovery()
        {
            var owner = subject();
            if (owner == null || !options.Game || options.Platform != "STEAM") return;
            var turn = generation();
            Recovery = RecoverAsync(owner, turn);
        }

        async Task RecoverAsync(string owner, int turn)
        {
            var settled = new HashSet<string>();
            try
            {
                foreach (var entry in (await RecordsAsync(owner)).Properties().ToList())
                    if (entry.Value is JObject record) await RecoverRecordAsync(owner, turn, entry.Name, record, settled);
                foreach (var purchase in await ListAsync(owner, turn, 20, null))
                    if (PurchaseStatuses.InProgress(purchase.Status) && settled.Add(purchase.Id)) await SyncAsync(owner, turn, purchase.Id);
            }
            catch (KrtuworksException) { /* the next launch tries again */ }
            catch (OperationCanceledException) { /* shut down */ }
        }

        async Task RecoverRecordAsync(string owner, int turn, string requestId, JObject record, HashSet<string> settled)
        {
            var purchaseId = (string?)record["purchaseId"];
            for (var round = 0; purchaseId == null; round++)
            {
                if (round > 0)
                {
                    if (round > SearchWaitsMs.Length) return;
                    await options.Delay(TimeSpan.FromMilliseconds(SearchWaitsMs[round - 1]), stop);
                }
                StillOwner(owner, turn);
                var found = await ListAsync(owner, turn, null, requestId);
                if (found.Count > 0)
                {
                    purchaseId = found[0].Id;
                    await UpdateRecordAsync(owner, requestId, r => r["purchaseId"] = purchaseId);
                    break;
                }
                var now = options.WallClockMs();
                var firstEmpty = (long?)record["firstEmptyAt"];
                if (firstEmpty != null && now >= firstEmpty && now - firstEmpty >= EmptyForMs)
                {
                    await RecordAsync(owner, requestId, null);
                    return;
                }
                if (firstEmpty == null || now < firstEmpty)
                {
                    // The first empty answer, or the clock was set back: the wait starts again from now.
                    record["firstEmptyAt"] = now;
                    await UpdateRecordAsync(owner, requestId, r => r["firstEmptyAt"] = now);
                }
            }
            settled.Add(purchaseId);
            var purchase = await SyncAsync(owner, turn, purchaseId);
            if (!PurchaseStatuses.InProgress(purchase.Status)) await RecordAsync(owner, requestId, null);
        }

        // ── Reading the server's answers ──────────────────────────────────────

        static IEnumerable<JObject> Items(JToken? value) => value is JArray array ? array.OfType<JObject>() : Enumerable.Empty<JObject>();

        static string Text(JToken? value) => value == null || value.Type == JTokenType.Null ? "" : value.Type == JTokenType.String ? (string)value! : value.ToString(Newtonsoft.Json.Formatting.None);

        static string? TextOrNull(JToken? value) => value != null && value.Type == JTokenType.String ? (string?)value : null;

        static EconomySlot SlotOf(JObject raw) => new EconomySlot
        {
            Index = (int?)raw["index"] ?? 0,
            EmptyVersion = Text(raw["emptyVersion"]),
            State = Text(raw["state"]),
            Fillable = (bool?)raw["fillable"] == true,
            Item = TextOrNull(raw["item"]),
            InstanceId = TextOrNull(raw["instanceId"]),
        };

        static EconomyWallet WalletOf(JObject raw) => new EconomyWallet { Currency = Text(raw["currency"]), Balance = Text(raw["balance"]) };

        internal static EconomyInventory InventoryOf(JObject raw, bool stale, ISet<int>? pendingSlots = null) => new EconomyInventory
        {
            Enabled = (bool?)raw["enabled"] == true,
            Capacity = (int?)raw["capacity"] ?? 0,
            Slots = Items(raw["slots"]).Select(SlotOf).Select(s => { s.PendingFill = pendingSlots?.Contains(s.Index) == true; return s; }).ToList(),
            Pending = Items(raw["pending"]).Select(p => new PendingAbility { InstanceId = Text(p["instanceId"]), Item = Text(p["item"]) }).ToList(),
            Wallets = Items(raw["wallets"]).Select(WalletOf).ToList(),
            Owned = Items(raw["owned"]).Select(o => new OwnedItem { Item = Text(o["item"]), Scope = TextOrNull(o["scope"]) }).ToList(),
            Season = raw["season"] is JObject season
                ? new EconomySeason { Key = Text(season["key"]), StartsAt = Text(season["startsAt"]), EndsAt = Text(season["endsAt"]), SalesOpen = (bool?)season["salesOpen"] == true }
                : null,
            PurchaseBan = (bool?)raw["purchaseBan"] == true,
            ServerTime = Text(raw["serverTime"]),
            Stale = stale,
        };

        static EconomyCatalog CatalogOf(JObject raw) => new EconomyCatalog
        {
            Products = Items(raw["products"]).Select(p => new CatalogProduct
            {
                Key = Text(p["key"]),
                Name = Text(p["name"]),
                SeasonBound = (bool?)p["seasonBound"] == true,
                Contents = Items(p["contents"]).Select(c => new CatalogContent { Item = Text(c["item"]), Name = Text(c["name"]), Kind = Text(c["kind"]), Qty = (int?)c["qty"] ?? 0 }).ToList(),
                OfferId = TextOrNull(p["offerId"]),
                Price = p["price"] is JObject price
                    ? new CatalogPrice { Currency = Text(price["currency"]), AmountMinor = (long?)price["amountMinor"] ?? 0, CurrencyDecimals = (int?)price["currencyDecimals"] ?? 0, Source = Text(price["source"]) }
                    : null,
                Available = (bool?)p["available"] == true,
                Unavailable = TextOrNull(p["unavailable"]),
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

        static Purchase PurchaseOf(Answer answer) => PurchaseFrom(answer.Json?["purchase"] as JObject ?? new JObject());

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
                }).ToList()
                : null,
        };
    }
}
