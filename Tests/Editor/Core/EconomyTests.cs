#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Krtuworks.Internal;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace Krtuworks.Tests
{
    /// <summary>The economy: inventory and fills, and the Steam purchase flow with its recovery at the next launch.</summary>
    public partial class EconomyTests
    {
        const string Terms = "TERMS:v1 PRIVACY:v2";
        const string Big = "123456789012345678901234567890123456";

        /// <summary>A Steam client: a ticket for the session, and the overlay's answer per order.</summary>
        sealed class FakeSteam : IPlatformServices, IPlatformPurchases
        {
            internal Func<string, Task<bool?>> Answer = _ => Task.FromResult<bool?>(true);
            internal readonly List<string> Waited = new List<string>();
            internal bool Sells = true;
            public bool CanSell => Sells;
            public Task<string?> GetWebApiTicketAsync() => Task.FromResult<string?>("0a0b0c0d0e0f1011");
            public Task<IReadOnlyList<string>> UnlockedAchievementsAsync() => Task.FromResult<IReadOnlyList<string>>(new List<string>());
            public Task UnlockAchievementAsync(string platformId) => Task.CompletedTask;
            public Task ClearAchievementAsync(string platformId) => Task.CompletedTask;

            public Task<bool?> WaitAuthorizationAsync(string orderId, int waitMs, CancellationToken stop)
            {
                Waited.Add(orderId);
                return Answer(orderId);
            }
        }

        /// <summary>The server's purchases, by request id, and how they move.</summary>
        sealed class Rig
        {
            internal readonly FakeServer Server = new FakeServer();
            internal readonly FakeSteam Steam = new FakeSteam();
            internal readonly MemoryStore Store = new MemoryStore();
            internal readonly Dictionary<string, JObject> Orders = new Dictionary<string, JObject>();
            /// <summary>Runs before the server opens a purchase; a reply answers instead (the purchase is still opened when <see cref="OpenAnyway"/>).</summary>
            internal Func<FakeCall, Reply?>? BeforeStart;
            internal bool OpenAnyway;
            /// <summary>Makes the inventory read fail with a 503 where a test's server honours it.</summary>
            internal bool ReadsFail;
            /// <summary>Throws (a lost answer) after the server opened the purchase, this many times.</summary>
            internal int LoseStartAnswers;
            /// <summary>The status an approval leads to, and the status a sync then reads.</summary>
            internal string Approved = "PROCESSING";
            internal string SyncedTo = "COMPLETED";
            /// <summary>Whether Steam saw the purchase approved (a cancel then completes it).</summary>
            internal bool SteamApproved;
            /// <summary>Hides an opened purchase from searches by request id until this many searches were answered.</summary>
            internal int HiddenForSearches;
            internal int Searches;
            internal Func<int, Task>? OnSearch;
            internal string Subject = "pw_steam_aaaaaaaaaaaa";
            /// <summary>A lost fill's waits to be sent again end at once.</summary>
            internal bool FastFillWaits;
            /// <summary>Runs where a lost fill waits to be sent again (the wait itself then ends at once).</summary>
            internal Func<Task>? OnFillWait;
            /// <summary>The fake wall clock (Unix ms), moved by the economy's own waits.</summary>
            internal long Now = 1_800_000_000_000;
            /// <summary>The age limit of a pending fill; null: the default.</summary>
            internal long? PendingFillMaxAgeMs;
            internal JObject Config = new JObject();
            internal readonly Action BumpConfig;
            int orderSeq;

            internal Rig()
            {
                Server.GuestRoutes();
                BumpConfig = Server.ConfigRoute(Config);
                Server.On("POST", "/oidc/token", _ => FakeServer.Ok(FakeServer.TokenAnswer(Subject)));
                Server.On("POST", "/v1/sessions", _ => new Reply
                {
                    Status = 201,
                    Json = new JObject { ["session"] = new JObject { ["id"] = "ses_aaaaaaaaaaaaaaaaaaaa", ["startedAt"] = Clock.IsoNow() }, ["heartbeatSeconds"] = 60 },
                });
                Server.On("GET", "/v1/me/economy", _ => FakeServer.Ok(Inventory(Big)));
                Server.On("POST", "/v1/me/economy/purchases", Start);
                Server.OnAsync("GET", "/v1/me/economy/purchases", async call =>
                {
                    if (!call.Query.TryGetValue("requestId", out var requestId))
                        return FakeServer.Ok(new JObject { ["purchases"] = new JArray(Orders.Values.Select(o => o.DeepClone())), ["serverTime"] = Clock.IsoNow() });
                    Searches++;
                    if (OnSearch != null) await OnSearch(Searches);
                    var found = Searches > HiddenForSearches && Orders.TryGetValue(requestId, out var order) ? new JArray(order.DeepClone()) : new JArray();
                    return FakeServer.Ok(new JObject { ["purchases"] = found, ["serverTime"] = Clock.IsoNow() });
                });
                Server.OnPrefix("POST", "/v1/me/economy/purchases/", Act);
            }

            Reply Start(FakeCall call)
            {
                var requestId = (string)call.Json!["requestId"]!;
                if (Orders.TryGetValue(requestId, out var known)) return Lost() ?? FakeServer.Ok(new JObject { ["purchase"] = known.DeepClone() });
                var early = BeforeStart?.Invoke(call);
                if (early != null && !OpenAnyway) return early;
                var order = Purchase($"ord_{(++orderSeq).ToString().PadLeft(20, 'a')}", early != null ? "STARTING" : "AWAITING_APPROVAL");
                order["requestId"] = requestId;
                order["steamOrderId"] = (1000 + orderSeq).ToString();
                order["product"] = (string?)call.Json!["productKey"];
                Orders[requestId] = order;
                if (early != null) return early;
                return Lost() ?? new Reply { Status = 201, Json = new JObject { ["purchase"] = order.DeepClone() } };
            }

            internal int LoseAuthorizationAnswers;
            /// <summary>The next syncs answer 503, this many times.</summary>
            internal int SyncFailures;
            internal int SyncFailureStatus = 503;

            /// <summary>The start was handled but its answer never arrives, <see cref="LoseStartAnswers"/> times.</summary>
            Reply? Lost()
            {
                if (LoseStartAnswers <= 0) return null;
                LoseStartAnswers--;
                throw new KrtuworksException("network_error", "No answer: the connection dropped");
            }

            Reply Act(FakeCall call)
            {
                var parts = call.Path.Split('/');
                var order = Orders.Values.FirstOrDefault(o => (string?)o["id"] == parts[5]);
                if (order == null) return new Reply { Status = 404, Json = new JObject { ["error"] = new JObject { ["code"] = "purchase_not_found", ["message"] = parts[5] } } };
                switch (parts[6])
                {
                    case "authorization":
                        order["status"] = (bool)call.Json!["authorized"]! ? Approved : "CANCELED";
                        SteamApproved = (bool)call.Json!["authorized"]!;
                        if (LoseAuthorizationAnswers-- > 0) throw new KrtuworksException("network_error", "No answer: the connection dropped");
                        break;
                    case "sync":
                        if (SyncFailures > 0)
                        {
                            SyncFailures--;
                            return new Reply { Status = SyncFailureStatus, Json = new JObject { ["error"] = new JObject { ["code"] = "upstream_down", ["message"] = "Steam could not be reached" } } };
                        }
                        if (PurchaseStatuses.InProgress((string)order["status"]!) && (SteamApproved || order["status"]!.ToString() == "PROCESSING")) order["status"] = SyncedTo;
                        else if (SyncedTo == "REFUNDED") order["status"] = "REFUNDED";
                        break;
                    case "cancel":
                        order["status"] = SteamApproved ? "COMPLETED" : "CANCELED";
                        break;
                }
                if ((string?)order["status"] == "NOT_COMPLETED") order["supportUrl"] = "mailto:support@krtuworks.com";
                return FakeServer.Ok(new JObject { ["purchase"] = order.DeepClone() });
            }

            internal static JObject Purchase(string id, string status) => new JObject
            {
                ["id"] = id, ["requestId"] = "", ["steamOrderId"] = "1", ["status"] = status, ["product"] = "season-pass", ["name"] = "Season pass",
                ["currency"] = "USD", ["amountMinor"] = 499, ["currencyDecimals"] = 2, ["createdAt"] = Clock.IsoNow(), ["failure"] = null, ["supportUrl"] = null, ["granted"] = null,
            };

            internal static JObject Inventory(string balance) => new JObject
            {
                ["enabled"] = true, ["capacity"] = 3,
                ["slots"] = new JArray(
                    new JObject { ["index"] = 1, ["emptyVersion"] = "0", ["state"] = "EMPTY", ["fillable"] = true, ["item"] = null, ["instanceId"] = null },
                    new JObject { ["index"] = 2, ["emptyVersion"] = "3", ["state"] = "EMPTY", ["fillable"] = true, ["item"] = null, ["instanceId"] = null }),
                ["pending"] = new JArray(), ["wallets"] = new JArray(new JObject { ["currency"] = "token", ["balance"] = balance }),
                ["owned"] = new JArray(), ["season"] = null, ["purchaseBan"] = false, ["serverTime"] = Clock.IsoNow(),
            };

            /// <summary>The economy's waits move the fake clock and return at once; every other wait is real.</summary>
            async Task Delay(TimeSpan wait, CancellationToken stop)
            {
                var ms = (long)wait.TotalMilliseconds;
                if (FastFillWaits && (EconomySlots.FillRetryWaitsMs.Contains((int)ms) || EconomyItems.TradeRetryWaitsMs.Contains((int)ms)))
                {
                    if (OnFillWait != null) await OnFillWait();
                    await Task.Yield();
                    return;
                }
                if (ms != 2000 && !EconomyRecovery.SearchWaitsMs.Contains((int)ms))
                {
                    await Task.Delay(wait, stop);
                    return;
                }
                Interlocked.Add(ref Now, ms);
                await Task.Yield();
            }

            internal async Task<KrtuworksClient> Launch(string platform = "STEAM", string? locale = null)
            {
                var krtu = await KrtuworksClient.InitializeAsync(Server.Options(Store, null, o =>
                {
                    o.Platform = platform;
                    o.Locale = locale;
                    o.Sessions = true;
                    o.PlatformServices = Steam;
                    o.Delay = Delay;
                    o.WallClockMs = () => Interlocked.Read(ref Now);
                    o.PendingFillMaxAgeMs = PendingFillMaxAgeMs;
                }));
                await krtu.RefreshConfigAsync();
                if (krtu.Player == null) await krtu.SignInAsGuestAsync("2000-01-01", Terms);
                await krtu.ReadyAsync();
                await krtu.Economy.Recovery;
                return krtu;
            }

            internal async Task<JObject> Records() => JObject.Parse(await Store.GetAsync($"krtu:buried.test.native:economy:pending:{Subject}") ?? "{}");
        }

        static Task<KrtuworksException> Refused(Func<Task> code) => AsyncAssert.ThrowsAsync<KrtuworksException>(code);

        [Test]
        public void ASeasonCarriesItsNameAndTheme_ControlAnAnswerWithoutThemReadsAsAnEmptyNameAndNoTheme()
        {
            var named = EconomyParse.InventoryOf(new JObject { ["season"] = new JObject { ["key"] = "s1", ["name"] = "Winter", ["theme"] = "snow", ["startsAt"] = "2026-12-01T00:00:00Z", ["endsAt"] = "2027-03-01T00:00:00Z", ["salesOpen"] = true } }, false);
            Assert.That(named.Season!.Name, Is.EqualTo("Winter"));
            Assert.That(named.Season.Theme, Is.EqualTo("snow"));
            var old = EconomyParse.InventoryOf(new JObject { ["season"] = new JObject { ["key"] = "s1", ["startsAt"] = "a", ["endsAt"] = "b", ["salesOpen"] = true } }, false);
            Assert.That(old.Season!.Name, Is.EqualTo(""));
            Assert.That(old.Season.Theme, Is.Null);
        }

        [Test]
        public void ACatalogLineNamesWhatItGivesInsteadAndAPurchaseNamesTheItemItReplaced_ControlLinesWithoutThem()
        {
            var catalog = EconomyParse.CatalogOf(new JObject
            {
                ["products"] = new JArray(new JObject
                {
                    ["key"] = "pass", ["name"] = "Pass",
                    ["contents"] = new JArray(
                        new JObject { ["item"] = "skin", ["name"] = "Skin", ["kind"] = "DURABLE", ["qty"] = 1, ["ifOwned"] = new JObject { ["currency"] = "token", ["amount"] = 50, ["name"] = "Tokens" } },
                        new JObject { ["item"] = "hat", ["name"] = "Hat", ["kind"] = "DURABLE", ["qty"] = 1 }),
                }),
            });
            Assert.That(catalog.Products[0].Contents[0].IfOwned!.Currency, Is.EqualTo("token"));
            Assert.That(catalog.Products[0].Contents[0].IfOwned!.Amount, Is.EqualTo(50));
            Assert.That(catalog.Products[0].Contents[0].IfOwned!.Name, Is.EqualTo("Tokens"));
            Assert.That(catalog.Products[0].Contents[1].IfOwned, Is.Null);
            var raw = new JObject
            {
                ["id"] = "ord_dddddddddddddddddddd", ["status"] = "SUCCEEDED",
                ["granted"] = new JArray(new JObject { ["currency"] = "token", ["amount"] = 50, ["insteadOf"] = "skin" }, new JObject { ["currency"] = "token", ["amount"] = 100 }),
            };
            var bought = EconomyParse.PurchaseFrom(raw);
            Assert.That(bought.Granted![0].InsteadOf, Is.EqualTo("skin"));
            Assert.That(bought.Granted[1].InsteadOf, Is.Null);
        }

        [Test]
        public async Task TheInventoryReadCarriesTheSdkLanguage_ControlNoneWithoutOne()
        {
            foreach (var locale in new string?[] { "tr", null })
            {
                var rig = new Rig();
                var krtu = await rig.Launch("STEAM", locale);
                await krtu.Economy.GetInventoryAsync();
                var read = rig.Server.Calls.Last(c => c.Method == "GET" && c.Path == "/v1/me/economy");
                if (locale == null) Assert.That(read.Query.ContainsKey("locale"), Is.False);
                else Assert.That(read.Query["locale"], Is.EqualTo(locale));
                await krtu.ShutdownAsync();
            }
        }

        [Test]
        public void TheInventoryAnswersTheSeasonOfEveryTrack_ControlAnAnswerWithoutTracksReadsAsMainAlone()
        {
            JObject Season(string key) => new JObject { ["key"] = key, ["startsAt"] = "2026-12-01T00:00:00Z", ["endsAt"] = "2027-03-01T00:00:00Z", ["salesOpen"] = true };
            var raw = new JObject { ["season"] = Season("s1"), ["seasons"] = new JObject { ["main"] = Season("s1"), ["arena"] = Season("a1"), ["night"] = JValue.CreateNull() } };
            var two = EconomyParse.InventoryOf(raw, false);
            Assert.That(two.Season!.Key, Is.EqualTo("s1"));
            Assert.That(two.Seasons["arena"]!.Key, Is.EqualTo("a1"));
            Assert.That(two.Seasons["night"], Is.Null);
            Assert.That(two.CurrentSeasons["main"], Is.EqualTo("s1"));
            Assert.That(two.CurrentSeasons["arena"], Is.EqualTo("a1"));
            Assert.That(two.CurrentSeasons["night"], Is.Null);
            var one = EconomyParse.InventoryOf(new JObject { ["season"] = Season("s1") }, false);
            Assert.That(one.CurrentSeasons.Keys, Is.EquivalentTo(new[] { "main" }));
            Assert.That(one.Seasons["main"]!.SalesOpen, Is.True);
        }

        [Test]
        public async Task APurchaseCompletes_TheOverlaysAnswerIsSentAndTheRecordGoes()
        {
            var rig = new Rig();
            var krtu = await rig.Launch();
            var result = await krtu.Economy.PurchaseAsync("season-pass", new string('a', 64), "en");
            Assert.That(result.Outcome, Is.EqualTo("COMPLETED"));
            var start = rig.Server.Calls.Single(c => c.Path == "/v1/me/economy/purchases" && c.Method == "POST").Json!;
            Assert.That((string?)start["sessionId"], Is.EqualTo("ses_aaaaaaaaaaaaaaaaaaaa"));
            Assert.That((string?)start["language"], Is.EqualTo("en"));
            Assert.That((string?)start["requestId"], Does.Match("^[0-9a-f]{8}-[0-9a-f]{4}-7"));
            var authorization = rig.Server.Calls.Single(c => c.Path.EndsWith("/authorization")).Json!;
            Assert.That((string?)authorization["steamOrderId"], Is.EqualTo("1001"));
            Assert.That((bool?)authorization["authorized"], Is.True);
            Assert.That(rig.Steam.Waited, Is.EqualTo(new[] { "1001" }));
            Assert.That((await rig.Records()).Count, Is.EqualTo(0), "a finished purchase leaves no record");
            Assert.That(rig.Server.Count("GET", "/v1/me/economy"), Is.EqualTo(1), "a completed purchase reads the inventory again");
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task ThePlayerDeclines_ThePurchaseIsCanceled()
        {
            var rig = new Rig();
            rig.Steam.Answer = _ => Task.FromResult<bool?>(false);
            var krtu = await rig.Launch();
            var result = await krtu.Economy.PurchaseAsync("season-pass", new string('a', 64));
            Assert.That(result.Outcome, Is.EqualTo("CANCELED"));
            Assert.That((bool?)rig.Server.Calls.Single(c => c.Path.EndsWith("/authorization")).Json!["authorized"], Is.False);
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task SteamNeverAnswers_PendingNothingIsSentAndTheRecordStaysForTheNextLaunch()
        {
            var rig = new Rig();
            rig.Steam.Answer = _ => Task.FromResult<bool?>(null);
            var krtu = await rig.Launch();
            var result = await krtu.Economy.PurchaseAsync("season-pass", new string('a', 64));
            Assert.That(result.Outcome, Is.EqualTo("PENDING"));
            Assert.That(rig.Server.Calls.Count(c => c.Path.EndsWith("/authorization")), Is.EqualTo(0));
            var record = (await rig.Records()).Properties().Single().Value;
            Assert.That((string?)record["purchaseId"], Is.EqualTo(result.Purchase!.Id));
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task TheAuthorizationsAnswerIsLost_ItIsSentOnceMoreWithTheSameValues()
        {
            var rig = new Rig { LoseAuthorizationAnswers = 1 };
            var krtu = await rig.Launch();
            var result = await krtu.Economy.PurchaseAsync("season-pass", new string('a', 64));
            Assert.That(result.Outcome, Is.EqualTo("COMPLETED"));
            var sent = rig.Server.Calls.Where(c => c.Path.EndsWith("/authorization")).Select(c => c.Json!.ToString()).ToList();
            Assert.That(sent.Count, Is.EqualTo(2));
            Assert.That(sent[1], Is.EqualTo(sent[0]));
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task SigningOutWhileSteamAsks_NothingIsSentWithoutThePlayer()
        {
            var rig = new Rig();
            KrtuworksClient? krtu = null;
            rig.Steam.Answer = async _ =>
            {
                await krtu!.SignOutAsync();
                return true;
            };
            krtu = await rig.Launch();
            var err = await Refused(() => krtu.Economy.PurchaseAsync("season-pass", new string('a', 64)));
            Assert.That(err.Code, Is.EqualTo("context_changed"));
            Assert.That(rig.Server.Calls.Count(c => c.Path.EndsWith("/authorization")), Is.EqualTo(0));
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task AnotherPlayerAndBackWhileSteamAsks_TheSamePlayerInALaterSignInDoesNotSendIt()
        {
            var rig = new Rig();
            KrtuworksClient? krtu = null;
            rig.Steam.Answer = async _ =>
            {
                await krtu!.SignOutAsync();
                rig.Subject = "pw_steam_bbbbbbbbbbbb";
                await krtu.SignInAsGuestAsync("2000-01-01", Terms);
                await krtu.SignOutAsync();
                rig.Subject = "pw_steam_aaaaaaaaaaaa";
                await krtu.SignInAsGuestAsync("2000-01-01", Terms);
                Assert.That(krtu.Player?.Subject, Is.EqualTo("pw_steam_aaaaaaaaaaaa"), "the same player plays again");
                return true;
            };
            krtu = await rig.Launch();
            var err = await Refused(() => krtu.Economy.PurchaseAsync("season-pass", new string('a', 64)));
            Assert.That(err.Code, Is.EqualTo("context_changed"));
            Assert.That(rig.Server.Calls.Count(c => c.Path.EndsWith("/authorization")), Is.EqualTo(0), "Steam's answer is not sent with a later sign-in");
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task SteamAnswersBeforeTheGameAsks_TheAnswerIsKeptForItsOrderOnly()
        {
            var steam = new AppSteam();
            var sync = new SteamAchievementSync(steam);
            long now = 0;
            sync.NowMs = () => now;
            sync.OnMicroTxnAuthorization(480, 77, true);
            sync.OnMicroTxnAuthorization(999, 78, true);
            Assert.That(await sync.WaitAuthorizationAsync("77", 1, CancellationToken.None), Is.True, "an answer that came first is not lost");
            Assert.That(await sync.WaitAuthorizationAsync("78", 1, CancellationToken.None), Is.Null, "another app's answer is dropped");
            Assert.That(await sync.WaitAuthorizationAsync("79", 1, CancellationToken.None), Is.Null, "another order's answer is not this one's");
            now = Rigless.KeptMs + 1;
            Assert.That(await sync.WaitAuthorizationAsync("77", 1, CancellationToken.None), Is.Null, "kept for 15 minutes");
            for (ulong order = 1; order <= 17; order++) sync.OnMicroTxnAuthorization(480, order, order % 2 == 0);
            Assert.That(await sync.WaitAuthorizationAsync("1", 1, CancellationToken.None), Is.Null, "16 are kept, the oldest goes");
            Assert.That(await sync.WaitAuthorizationAsync("2", 1, CancellationToken.None), Is.True);
            var waiting = sync.WaitAuthorizationAsync("100", 60000, CancellationToken.None);
            sync.OnMicroTxnAuthorization(480, 100, false);
            Assert.That(await waiting, Is.False, "a waiter hears the answer when it comes");
        }

        static class Rigless
        {
            internal const long KeptMs = SteamAchievementSync.AuthorizationKeptMs;
        }

        /// <summary>A running Steam that answers nothing else and does not tell the game's AppID.</summary>
        class SteamTestsBackend : ISteamBackend
        {
            public bool IsSteamRunning() => true;
            public uint RequestWebApiTicket(string identity) => 0;
            public void CancelAuthTicket(uint handle) { }
            public uint GetNumAchievements() => 0;
            public string GetAchievementName(uint index) => "";
            public bool TryGetAchievement(string name, out bool achieved) { achieved = false; return false; }
            public bool SetAchievement(string name) => false;
            public bool ClearAchievement(string name) => false;
            public bool TryGetStatInt(string name, out int value) { value = 0; return false; }
            public bool TryGetStatFloat(string name, out float value) { value = 0; return false; }
            public bool SetStatInt(string name, int value) => false;
            public bool SetStatFloat(string name, float value) => false;
            public void StoreStats() { }
            public bool IsCloudEnabled() => false;
            public bool FileExists(string name) => false;
            public byte[]? FileRead(string name) => null;
            public long FileTimestamp(string name) => 0;
            public bool FileWrite(string name, byte[] data) => false;
            public bool TryGetQuota(out ulong total, out ulong available) { total = available = 0; return false; }
            public Task<ulong?> FindLeaderboardAsync(string name) => Task.FromResult<ulong?>(null);
            public Task<PlatformLeaderboardScore?> DownloadOwnEntryAsync(ulong leaderboard) => Task.FromResult<PlatformLeaderboardScore?>(null);
            public bool IsSubscribedApp(uint appId) => false;
            public bool SetRichPresence(string key, string value) => false;
            public void ClearRichPresence() { }
        }

        /// <summary>The same Steam, telling the game's AppID.</summary>
        sealed class AppSteam : SteamTestsBackend, ISteamAppId
        {
            internal uint Id = 480;
            public uint GetAppId() => Id;
        }

        [Test]
        public async Task TheGamesAppIdIsUnknown_NoPurchaseIsOfferedAndNoAnswerIsKept_ControlAKnownAppIdSells()
        {
            foreach (var unknown in new SteamAchievementSync[] { new SteamAchievementSync(new SteamTestsBackend()), new SteamAchievementSync(new AppSteam { Id = 0 }) })
            {
                Assert.That(unknown.CanSell, Is.False);
                unknown.OnMicroTxnAuthorization(480, 5, true);
                unknown.OnMicroTxnAuthorization(0, 6, true);
                Assert.That(await unknown.WaitAuthorizationAsync("5", 1, CancellationToken.None), Is.Null, "an answer that cannot be told from another app's is not kept");
                Assert.That(await unknown.WaitAuthorizationAsync("6", 1, CancellationToken.None), Is.Null);
            }
            var known = new SteamAchievementSync(new AppSteam());
            Assert.That(known.CanSell, Is.True);
            known.OnMicroTxnAuthorization(480, 5, true);
            Assert.That(await known.WaitAuthorizationAsync("5", 1, CancellationToken.None), Is.True);

            var rig = new Rig();
            rig.Steam.Sells = false;
            var krtu = await rig.Launch();
            Assert.That((await Refused(() => krtu.Economy.PurchaseAsync("season-pass", new string('a', 64)))).Code, Is.EqualTo("platform_not_supported"));
            Assert.That(rig.Server.Count("POST", "/v1/me/economy/purchases"), Is.EqualTo(0), "refused on the device");
            rig.Steam.Sells = true;
            Assert.That((await krtu.Economy.PurchaseAsync("season-pass", new string('a', 64))).Outcome, Is.EqualTo("COMPLETED"), "control: a known AppID sells");
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task TheStartsAnswerIsLostAndSteamApproved_TheNextLaunchCompletesItAndCancelsNothing()
        {
            var rig = new Rig { LoseStartAnswers = 2 };
            var krtu = await rig.Launch();
            var result = await krtu.Economy.PurchaseAsync("season-pass", new string('a', 64));
            Assert.That(result.Outcome, Is.EqualTo("PENDING"));
            Assert.That(rig.Steam.Waited, Is.Empty, "no purchase in hand, no Steam wait");
            var record = (await rig.Records()).Properties().Single();
            Assert.That((string?)record.Value["purchaseId"], Is.Null);
            await krtu.ShutdownAsync();

            rig.SteamApproved = true;
            var again = await rig.Launch();
            Assert.That(rig.Orders[record.Name]["status"]!.ToString(), Is.EqualTo("COMPLETED"));
            Assert.That(rig.Server.Calls.Count(c => c.Path.EndsWith("/cancel")), Is.EqualTo(0), "a launch never cancels");
            Assert.That((await rig.Records()).Count, Is.EqualTo(0));
            await again.ShutdownAsync();
        }

        [Test]
        public async Task TheSearchCameBeforeTheServerWroteThePurchase_TheRecordWaitsAndTheLaterSearchFindsIt()
        {
            var rig = new Rig { HiddenForSearches = 2 };
            var held = new TaskCompletionSource<Reply>();
            rig.Server.OnAsync("POST", "/v1/me/economy/purchases", call => held.Task);
            var first = await rig.Launch();
            // The process dies while its start is held on the server.
            _ = first.Economy.PurchaseAsync("season-pass", new string('a', 64));
            while ((await rig.Records()).Count == 0) await Task.Delay(5);
            var requestId = (await rig.Records()).Properties().Single().Name;
            var order = Rig.Purchase("ord_heldheldheldheldheld", "AWAITING_APPROVAL");
            order["requestId"] = requestId;
            rig.Orders[requestId] = order;
            rig.SteamApproved = true;
            var keptOnEmpty = new List<bool>();
            rig.OnSearch = async n => keptOnEmpty.Add((await rig.Records()).Count == 1);
            var second = await rig.Launch();
            Assert.That(rig.Searches, Is.EqualTo(3), "empty at once and after 5 s, found after 15 s more");
            Assert.That(keptOnEmpty, Is.EqualTo(new[] { true, true, true }), "an empty answer is no proof: the record stays");
            Assert.That(rig.Server.Calls.Count(c => c.Path == "/v1/me/economy/purchases/ord_heldheldheldheldheld/sync"), Is.EqualTo(1));
            Assert.That((await rig.Records()).Count, Is.EqualTo(0), "settled: the record goes");
            await second.ShutdownAsync();
        }

        [Test]
        public async Task ARequestThatNeverArrived_TheRecordGoesOnlyWithAnEmptyAnswer120SecondsAfterTheFirst()
        {
            var rig = new Rig();
            var held = new TaskCompletionSource<Reply>();
            rig.Server.OnAsync("POST", "/v1/me/economy/purchases", call => held.Task);
            var first = await rig.Launch();
            _ = first.Economy.PurchaseAsync("season-pass", new string('a', 64));
            while ((await rig.Records()).Count == 0) await Task.Delay(5);
            var at = new List<long>();
            var kept = new List<bool>();
            rig.OnSearch = async n =>
            {
                at.Add(Interlocked.Read(ref rig.Now));
                kept.Add((await rig.Records()).Count == 1);
            };
            var second = await rig.Launch();
            Assert.That(at.Select(t => t - at[0]), Is.EqualTo(new long[] { 0, 5000, 20000, 65000, 185000 }));
            Assert.That(kept, Is.EqualTo(new[] { true, true, true, true, true }), "the record is there at every search, the one at 65 s included");
            Assert.That((await rig.Records()).Count, Is.EqualTo(0), "the empty answer at 185 s, past 120 s after the first, drops it");
            await second.ShutdownAsync();
        }

        [Test]
        public async Task TheClockIsSetBackBetweenSearches_TheWaitStartsAgainAndTheRecordStays()
        {
            var rig = new Rig();
            var held = new TaskCompletionSource<Reply>();
            rig.Server.OnAsync("POST", "/v1/me/economy/purchases", call => held.Task);
            var first = await rig.Launch();
            _ = first.Economy.PurchaseAsync("season-pass", new string('a', 64));
            while ((await rig.Records()).Count == 0) await Task.Delay(5);
            rig.OnSearch = n =>
            {
                if (n == 5) Interlocked.Add(ref rig.Now, -3_600_000);
                return Task.CompletedTask;
            };
            var second = await rig.Launch();
            Assert.That(rig.Searches, Is.EqualTo(5));
            Assert.That((await rig.Records()).Count, Is.EqualTo(1), "the clock went back an hour before the last search: the wait starts again there and the record stays (control: the test before drops it at that search)");
            await second.ShutdownAsync();
        }

        [Test]
        public async Task SteamCouldNotBeReachedWithAPurchaseOpened_TheSameRequestIdFindsItAndTheServerAsksSteam()
        {
            var rig = new Rig { OpenAnyway = true, SteamApproved = false };
            var once = true;
            rig.BeforeStart = call =>
            {
                if (!once) return null;
                once = false;
                return new Reply { Status = 503, Json = new JObject { ["error"] = new JObject { ["code"] = "steam_unavailable", ["message"] = "x" }, ["purchaseId"] = "ord_aaaaaaaaaaaaaaaaaaa1" } };
            };
            var krtu = await rig.Launch();
            var result = await krtu.Economy.PurchaseAsync("season-pass", new string('a', 64));
            var starts = rig.Server.Calls.Where(c => c.Path == "/v1/me/economy/purchases" && c.Method == "POST").Select(c => (string?)c.Json!["requestId"]).ToList();
            Assert.That(starts.Count, Is.EqualTo(2));
            Assert.That(starts[1], Is.EqualTo(starts[0]), "the same request id");
            Assert.That(rig.Server.Calls.Count(c => c.Path.EndsWith("/sync")), Is.GreaterThanOrEqualTo(1));
            Assert.That(result.Outcome, Is.EqualTo("COMPLETED"));
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task TheStartsAnswerIsLostAndThePurchaseWasRefunded_TheFlowEndsRefundedWithoutWaitingForSteam()
        {
            var rig = new Rig { LoseStartAnswers = 1, SyncedTo = "REFUNDED" };
            var krtu = await rig.Launch();
            var result = await krtu.Economy.PurchaseAsync("season-pass", new string('a', 64));
            Assert.That(result.Outcome, Is.EqualTo("REFUNDED"));
            Assert.That(rig.Steam.Waited, Is.Empty);
            Assert.That((await rig.Records()).Count, Is.EqualTo(0));
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task OfferChanged_ComesBackToTheGameWithTheNewOfferAndIsNotTriedAgain()
        {
            var rig = new Rig();
            rig.BeforeStart = _ => new Reply
            {
                Status = 409,
                Json = new JObject { ["error"] = new JObject { ["code"] = "offer_changed", ["message"] = "x" }, ["offer"] = new JObject { ["offerId"] = new string('b', 64) } },
            };
            var krtu = await rig.Launch();
            var err = await Refused(() => krtu.Economy.PurchaseAsync("season-pass", new string('a', 64)));
            Assert.That(err.Code, Is.EqualTo("offer_changed"));
            Assert.That((string?)err.Details["offer"]!["offerId"], Is.EqualTo(new string('b', 64)));
            Assert.That(rig.Server.Calls.Count(c => c.Path == "/v1/me/economy/purchases" && c.Method == "POST"), Is.EqualTo(1));
            Assert.That((await rig.Records()).Count, Is.EqualTo(0));
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task ADoubleTap_OneStartOneRecord_AndAfterARestartANewPurchaseCleansOnlyItsOwnRecord()
        {
            var rig = new Rig();
            var never = new TaskCompletionSource<bool?>();
            rig.Steam.Answer = _ => never.Task;
            var first = await rig.Launch();
            _ = first.Economy.PurchaseAsync("season-pass", new string('a', 64));
            while (rig.Steam.Waited.Count == 0) await Task.Delay(5);
            var err = await Refused(() => first.Economy.PurchaseAsync("season-pass", new string('a', 64)));
            Assert.That(err.Code, Is.EqualTo("purchase_in_progress"));
            Assert.That(rig.Server.Calls.Count(c => c.Path == "/v1/me/economy/purchases" && c.Method == "POST"), Is.EqualTo(1));
            Assert.That((await rig.Records()).Count, Is.EqualTo(1));
            var older = (await rig.Records()).Properties().Single().Name;

            // The process dies; the next launch finds the record and asks the server (Steam has no answer yet: it stays).
            rig.Steam.Answer = _ => Task.FromResult<bool?>(true);
            var second = await rig.Launch();
            Assert.That(rig.Server.Calls.Count(c => c.Path == $"/v1/me/economy/purchases/{(string?)rig.Orders[older]["id"]}/sync"), Is.EqualTo(1));
            Assert.That((await rig.Records()).Properties().Select(p => p.Name), Is.EqualTo(new[] { older }));
            var result = await second.Economy.PurchaseAsync("cosmetic", new string('c', 64));
            Assert.That(result.Outcome, Is.EqualTo("COMPLETED"));
            Assert.That((await rig.Records()).Properties().Select(p => p.Name), Is.EqualTo(new[] { older }), "the new purchase's cleanup leaves the older record alone");
            await second.ShutdownAsync();
        }

        [Test]
        public async Task TheServerHasAnOlderPurchaseOpen_ItsCancelIsAskedAndAnApprovedOneCompletesInstead()
        {
            var rig = new Rig { SteamApproved = true };
            var older = Rig.Purchase("ord_olderolderolderolde", "AWAITING_APPROVAL");
            rig.Orders["older"] = older;
            rig.BeforeStart = _ => new Reply
            {
                Status = 409,
                Json = new JObject { ["error"] = new JObject { ["code"] = "purchase_in_progress", ["message"] = "x" }, ["purchaseId"] = "ord_olderolderolderolde" },
            };
            var krtu = await rig.Launch();
            var err = await Refused(() => krtu.Economy.PurchaseAsync("season-pass", new string('a', 64)));
            Assert.That(err.Code, Is.EqualTo("purchase_in_progress"));
            Assert.That(rig.Server.Count("POST", "/v1/me/economy/purchases/ord_olderolderolderolde/cancel"), Is.EqualTo(1));
            Assert.That((string?)older["status"], Is.EqualTo("COMPLETED"), "the server asked Steam: an approved purchase completes, it is not canceled");
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task PurchasesOrSessionsOff_RefusedOnTheDevice_ControlAWebPlatformIsNotASteamOne()
        {
            var rig = new Rig();
            rig.Config["modules"] = new JObject { ["purchases"] = false };
            var krtu = await rig.Launch();
            Assert.That((await Refused(() => krtu.Economy.PurchaseAsync("season-pass", new string('a', 64)))).Code, Is.EqualTo("module_disabled"));
            Assert.That((await Refused(() => krtu.Economy.StartPurchaseAsync("season-pass", new string('a', 64), Ids.UuidV7()))).Code, Is.EqualTo("module_disabled"));
            rig.Config["modules"] = new JObject { ["sessions"] = false };
            rig.BumpConfig();
            await krtu.RefreshConfigAsync();
            Assert.That((await Refused(() => krtu.Economy.PurchaseAsync("season-pass", new string('a', 64)))).Code, Is.EqualTo("module_disabled"));
            Assert.That(rig.Server.Count("POST", "/v1/me/economy/purchases"), Is.EqualTo(0));
            rig.Config["modules"] = new JObject();
            rig.BumpConfig();
            await krtu.RefreshConfigAsync();
            Assert.That((await krtu.Economy.PurchaseAsync("season-pass", new string('a', 64))).Outcome, Is.EqualTo("COMPLETED"), "control: switched on, it runs");
            await krtu.ShutdownAsync();

            var web = new Rig();
            var windows = await web.Launch("WINDOWS");
            Assert.That((await Refused(() => windows.Economy.PurchaseAsync("season-pass", new string('a', 64)))).Code, Is.EqualTo("platform_not_supported"));
            await windows.ShutdownAsync();
        }

        [Test]
        public async Task NotCompletedIsItsOwnOutcomeWithTheSupportLink_FailedHasNone_AnUnknownStatusIsPending()
        {
            foreach (var (status, outcome, link) in new[] { ("NOT_COMPLETED", "NOT_COMPLETED", true), ("FAILED", "FAILED", false), ("ON_HOLD", "PENDING", false) })
            {
                var rig = new Rig { SyncedTo = status };
                var krtu = await rig.Launch();
                krtu.Economy.PollForMs = 4000;
                var result = await krtu.Economy.PurchaseAsync("season-pass", new string('a', 64));
                Assert.That(result.Outcome, Is.EqualTo(outcome), status);
                Assert.That(result.Purchase!.Status, Is.EqualTo(status), "the status comes as the server named it");
                Assert.That(result.Purchase.SupportUrl != null, Is.EqualTo(link), status);
                Assert.That((await rig.Records()).Count, Is.EqualTo(outcome == "PENDING" ? 1 : 0), status);
                await krtu.ShutdownAsync();
            }
            Assert.That(PurchaseStatuses.All, Does.Contain("NOT_COMPLETED"));
            Assert.That(PurchaseStatuses.Final, Does.Contain("NOT_COMPLETED").And.Contain("FAILED"));
        }

        [Test]
        public async Task TheInventoryKeepsTheBalanceAsTextAndAStaleCopy_AFillReadsItAgainOnAStaleVersion_ControlAnotherRefusalDoesNot()
        {
            var rig = new Rig();
            var refusal = "slot_version_stale";
            rig.Server.OnPrefix("POST", "/v1/me/economy/slots/", call => new Reply
            {
                Status = 409,
                Json = new JObject { ["error"] = new JObject { ["code"] = refusal, ["message"] = "x" } },
            });
            var krtu = await rig.Launch();
            Assert.That(await krtu.Economy.GetKeptInventoryAsync(), Is.Null);
            var told = new List<string>();
            krtu.Economy.Changed += inventory => told.Add(inventory.Wallets[0].Balance);
            var fresh = await krtu.Economy.GetInventoryAsync();
            Assert.That(fresh.Stale, Is.False);
            Assert.That(fresh.Wallets[0].Balance, Is.EqualTo(Big));
            var kept = await krtu.Economy.GetKeptInventoryAsync();
            Assert.That(kept!.Stale, Is.True);
            Assert.That(kept.Wallets[0].Balance, Is.EqualTo(Big));
            Assert.That(told, Is.EqualTo(new[] { Big }));

            Assert.That((await Refused(() => krtu.Economy.FillSlotAsync(2, "sprint"))).Code, Is.EqualTo("slot_version_stale"));
            var fill = rig.Server.Calls.Last(c => c.Path == "/v1/me/economy/slots/2/fill").Json!;
            Assert.That((string?)fill["emptyVersion"], Is.EqualTo("3"));
            Assert.That(rig.Server.Count("GET", "/v1/me/economy"), Is.EqualTo(2), "the inventory is read again");
            refusal = "insufficient_funds";
            Assert.That((await Refused(() => krtu.Economy.FillSlotAsync(2, "sprint"))).Code, Is.EqualTo("insufficient_funds"));
            Assert.That(rig.Server.Count("GET", "/v1/me/economy"), Is.EqualTo(2));
            await AsyncAssert.ThrowsAsync<ArgumentException>(() => krtu.Economy.FillSlotAsync(13, "sprint"));
            await krtu.ShutdownAsync();
        }

        static JObject FilledSlot(int index, string item) =>
            new JObject { ["index"] = index, ["emptyVersion"] = "0", ["state"] = "FILLED", ["fillable"] = false, ["item"] = item, ["instanceId"] = $"0193a000-0000-7000-8000-00000000000{index}" };

        [Test]
        public async Task AReadSentBeforeAFillAndAnsweredAfterItNeverTakesTheFillBack_ControlAReadSentAfterIsTaken()
        {
            var rig = new Rig();
            var balance = "100";
            var filled = false;
            TaskCompletionSource<bool>? hold = null;
            rig.Server.OnAsync("GET", "/v1/me/economy", async _ =>
            {
                var inventory = Rig.Inventory(balance);
                if (filled) inventory["slots"]![0] = FilledSlot(1, "sprint");
                var reply = FakeServer.Ok(inventory);
                var gate = hold;
                if (gate != null) await gate.Task;
                return reply;
            });
            rig.Server.On("POST", "/v1/me/economy/slots/1/fill", _ =>
            {
                balance = "80";
                filled = true;
                return FakeServer.Ok(new JObject { ["slot"] = FilledSlot(1, "sprint"), ["wallet"] = new JObject { ["currency"] = "token", ["balance"] = "80" }, ["instanceId"] = "0193a000-0000-7000-8000-000000000001", ["replayed"] = false });
            });
            var krtu = await rig.Launch();
            await krtu.Economy.GetInventoryAsync();
            hold = new TaskCompletionSource<bool>();
            var late = krtu.Economy.GetInventoryAsync();
            await Task.Delay(30);
            var held = hold;
            hold = null;
            await krtu.Economy.FillSlotAsync(1, "sprint");
            Assert.That((await krtu.Economy.GetKeptInventoryAsync())!.Wallets[0].Balance, Is.EqualTo("80"));
            held.TrySetResult(true);
            Assert.That((await late).Wallets[0].Balance, Is.EqualTo("80"));
            var kept = await krtu.Economy.GetKeptInventoryAsync();
            Assert.That(kept!.Wallets[0].Balance, Is.EqualTo("80"));
            Assert.That(kept.Slots[0].Item, Is.EqualTo("sprint"));
            balance = "75";
            await krtu.Economy.GetInventoryAsync();
            Assert.That((await krtu.Economy.GetKeptInventoryAsync())!.Wallets[0].Balance, Is.EqualTo("75"));
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task TwoFillsAnsweredInReverseNeverPatchFromAnOldCopy_TheOlderReadsTheInventoryAgain_ControlFillsInOrderBothPatch()
        {
            var rig = new Rig();
            var balance = 100;
            var slots = new JArray(Rig.Inventory("0")["slots"]!.Select(t => t.DeepClone()));
            rig.Server.On("GET", "/v1/me/economy", _ =>
            {
                var inventory = Rig.Inventory(balance.ToString(System.Globalization.CultureInfo.InvariantCulture));
                inventory["slots"] = slots.DeepClone();
                return FakeServer.Ok(inventory);
            });
            TaskCompletionSource<bool>? firstGate = null;
            var firstReached = new TaskCompletionSource<bool>();
            Func<FakeCall, Task<Reply>> fill(int index) => async _ =>
            {
                balance -= 10;
                var answer = new JObject
                {
                    ["slot"] = FilledSlot(index, index == 1 ? "sprint" : "dash"),
                    ["wallet"] = new JObject { ["currency"] = "token", ["balance"] = balance.ToString(System.Globalization.CultureInfo.InvariantCulture) },
                    ["instanceId"] = $"0193a000-0000-7000-8000-00000000000{index}", ["replayed"] = false,
                };
                slots[index - 1] = answer["slot"]!.DeepClone();
                var gate = index == 1 ? firstGate : null;
                if (gate != null)
                {
                    firstReached.TrySetResult(true);
                    await gate.Task;
                }
                return FakeServer.Ok(answer);
            };
            rig.Server.OnAsync("POST", "/v1/me/economy/slots/1/fill", fill(1));
            rig.Server.OnAsync("POST", "/v1/me/economy/slots/2/fill", fill(2));
            var krtu = await rig.Launch();
            await krtu.Economy.GetInventoryAsync();
            firstGate = new TaskCompletionSource<bool>();
            var first = krtu.Economy.FillSlotAsync(1, "sprint");
            await firstReached.Task;
            await krtu.Economy.FillSlotAsync(2, "dash");
            Assert.That((await krtu.Economy.GetKeptInventoryAsync())!.Wallets[0].Balance, Is.EqualTo("80"));
            var reads = rig.Server.Count("GET", "/v1/me/economy");
            firstGate.TrySetResult(true);
            await first;
            for (var i = 0; i < 1000 && rig.Server.Count("GET", "/v1/me/economy") < reads + 1; i++) await Task.Delay(10);
            Assert.That(rig.Server.Count("GET", "/v1/me/economy"), Is.GreaterThanOrEqualTo(reads + 1), "the older fill read the inventory again");
            var kept = await krtu.Economy.GetKeptInventoryAsync();
            Assert.That(kept!.Wallets[0].Balance, Is.EqualTo("80"));
            Assert.That(kept.Slots.Select(sl => sl.Item), Is.EqualTo(new[] { "sprint", "dash" }));
            // Control: fills in order both patch, without a read.
            firstGate = null;
            await krtu.Economy.GetInventoryAsync();
            reads = rig.Server.Count("GET", "/v1/me/economy");
            await krtu.Economy.FillSlotAsync(1, "sprint");
            await krtu.Economy.FillSlotAsync(2, "dash");
            Assert.That(rig.Server.Count("GET", "/v1/me/economy"), Is.EqualTo(reads));
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task TheInventoryListsEverySlotGroup_AFillOfAnotherGroupUsesItsPathAndItsVersion_ControlTheDefaultGroupKeepsItsPath()
        {
            var rig = new Rig();
            rig.Server.On("GET", "/v1/me/economy", _ =>
            {
                var inventory = Rig.Inventory("100");
                inventory["slotGroups"] = new JArray(
                    new JObject { ["key"] = "default", ["name"] = "Default", ["capacity"] = 3, ["slots"] = new JArray(EmptySlot(1), EmptySlot(2, "3")) },
                    new JObject { ["key"] = "emotes", ["name"] = "Emotes", ["capacity"] = 2, ["slots"] = new JArray(EmptySlot(1, "7"), EmptySlot(2)) });
                return FakeServer.Ok(inventory);
            });
            Reply Answer(FakeCall call, string group)
            {
                var sent = call.Json!;
                return FakeServer.Ok(new JObject
                {
                    ["slot"] = new JObject { ["index"] = 1, ["emptyVersion"] = sent["emptyVersion"]!.ToString(), ["state"] = "FILLED", ["fillable"] = false, ["item"] = sent["itemKey"]!.ToString(), ["instanceId"] = "0193a000-0000-7000-8000-000000000001" },
                    ["group"] = group, ["wallet"] = new JObject { ["currency"] = "token", ["balance"] = "50" }, ["instanceId"] = "0193a000-0000-7000-8000-000000000001", ["replayed"] = false,
                });
            }
            rig.Server.On("POST", "/v1/me/economy/slot-groups/emotes/slots/1/fill", call => Answer(call, "emotes"));
            rig.Server.On("POST", "/v1/me/economy/slots/1/fill", call => Answer(call, "default"));
            var krtu = await rig.Launch();
            var inventory = await krtu.Economy.GetInventoryAsync();
            Assert.That(inventory.Slots.Select(sl => sl.Group + "/" + sl.Index), Is.EqualTo(new[] { "default/1", "default/2" }));
            Assert.That(inventory.SlotGroups.Select(g => g.Key + ":" + g.Capacity + ":" + g.Slots.Count), Is.EqualTo(new[] { "default:3:2", "emotes:2:2" }));
            var emote = await krtu.Economy.FillSlotAsync(1, "wave", "emotes");
            Assert.That(emote.Slot.Group, Is.EqualTo("emotes"));
            var group = rig.Server.Calls.Last(c => c.Path == "/v1/me/economy/slot-groups/emotes/slots/1/fill").Json!;
            Assert.That((string?)group["emptyVersion"], Is.EqualTo("7"), "the version of the emotes slot, not of the default slot 1");
            Assert.That(group.Properties().Select(pr => pr.Name).OrderBy(n => n), Is.EqualTo(new[] { "emptyVersion", "itemKey", "requestId" }));
            await krtu.Economy.FillSlotAsync(1, "sprint");
            var plain = rig.Server.Calls.Last(c => c.Path == "/v1/me/economy/slots/1/fill").Json!;
            Assert.That((string?)plain["emptyVersion"], Is.EqualTo("0"));
            var kept = await krtu.Economy.GetKeptInventoryAsync();
            Assert.That(kept!.SlotGroups.Single(g => g.Key == "emotes").Slots[0].State, Is.EqualTo("FILLED"));
            Assert.That(kept.Slots[0].State, Is.EqualTo("FILLED"));
            await krtu.ShutdownAsync();
        }

        static JObject EmptySlot(int index, string version = "0") =>
            new JObject { ["index"] = index, ["emptyVersion"] = version, ["state"] = "EMPTY", ["fillable"] = true, ["item"] = null, ["instanceId"] = null };

        static JObject FilledAt(int index, string item, string version) =>
            new JObject { ["index"] = index, ["emptyVersion"] = version, ["state"] = "FILLED", ["fillable"] = false, ["item"] = item, ["instanceId"] = $"0193a000-0000-7000-8000-00000000000{index}" };

        /// <summary>
        /// A fill handler the way the server treats a fill: one commit per request id, whoever sends it and however often. A send that finds
        /// the request id taken answers the same result as a replay (the SDK sends a pending fill again from any client that shares the
        /// store, so the same request can arrive while the first is still being answered).
        /// </summary>
        static Func<FakeCall, Task<Reply>> OncePerRequest(Func<FakeCall, Task<Reply>> run)
        {
            var answers = new System.Collections.Concurrent.ConcurrentDictionary<string, Lazy<Task<Reply>>>();
            return async call =>
            {
                var id = (string)call.Json!["requestId"]!;
                var first = false;
                var entry = answers.GetOrAdd(id, _ =>
                {
                    first = true;
                    return new Lazy<Task<Reply>>(() => run(call));
                });
                var reply = await entry.Value;
                if (first) return reply;
                var again = reply.Json!.DeepClone();
                again["replayed"] = true;
                return new Reply { Status = reply.Status, Json = (JObject)again };
            };
        }

        /// <summary>A server of four slots whose fills commit in call order and whose answers can be held on the way.</summary>
        sealed class FillServer
        {
            internal int Balance = 100;
            internal readonly JArray Slots = new JArray(EmptySlot(1), EmptySlot(2), EmptySlot(3), EmptySlot(4));
            internal TaskCompletionSource<bool>? FirstGate;
            internal readonly TaskCompletionSource<bool> FirstReached = new TaskCompletionSource<bool>();

            internal FillServer(Rig rig)
            {
                rig.Server.On("GET", "/v1/me/economy", _ =>
                {
                    var inventory = Rig.Inventory(Balance.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    inventory["slots"] = Slots.DeepClone();
                    return FakeServer.Ok(inventory);
                });
                rig.Server.OnAsync("POST", "/v1/me/economy/slots/1/fill", Fill(1));
                rig.Server.OnAsync("POST", "/v1/me/economy/slots/2/fill", Fill(2));
                rig.Server.OnAsync("POST", "/v1/me/economy/slots/3/fill", Fill(3));
                rig.Server.OnAsync("POST", "/v1/me/economy/slots/4/fill", Fill(4));
            }

            Func<FakeCall, Task<Reply>> Fill(int index) => async call =>
            {
                Balance -= 20;
                var answer = new JObject
                {
                    ["slot"] = FilledAt(index, (string)call.Json!["itemKey"]!, (string)call.Json!["emptyVersion"]!),
                    ["wallet"] = new JObject { ["currency"] = "token", ["balance"] = Balance.ToString(System.Globalization.CultureInfo.InvariantCulture) },
                    ["instanceId"] = $"0193a000-0000-7000-8000-00000000000{index}", ["replayed"] = false,
                };
                Slots[index - 1] = answer["slot"]!.DeepClone();
                var gate = index == 1 ? FirstGate : null;
                if (gate != null)
                {
                    FirstReached.TrySetResult(true);
                    await gate.Task;
                }
                return FakeServer.Ok(answer);
            };
        }

        [Test]
        public async Task TwoFillsAnsweredInReverseAndTheRecoveryReadFails_TheCopyKeepsBothSlotsAndIsMarked_TheNextFillReadsFirst_ASuccessfulReadClearsTheMark()
        {
            var rig = new Rig();
            var server = new FillServer(rig);
            var krtu = await rig.Launch();
            await krtu.Economy.GetInventoryAsync();
            server.FirstGate = new TaskCompletionSource<bool>();
            var first = krtu.Economy.FillSlotAsync(1, "sprint");
            await server.FirstReached.Task;
            await krtu.Economy.FillSlotAsync(2, "dash");
            rig.Server.Offline.Add("/v1/me/economy");
            var readsBefore = rig.Server.Calls.Count(c => c.Method == "GET" && c.Path == "/v1/me/economy");
            server.FirstGate.TrySetResult(true);
            await first;
            for (var i = 0; i < 1000 && rig.Server.Calls.Count(c => c.Method == "GET" && c.Path == "/v1/me/economy") <= readsBefore; i++) await Task.Delay(10);
            Assert.That(rig.Server.Calls.Count(c => c.Method == "GET" && c.Path == "/v1/me/economy"), Is.GreaterThan(readsBefore), "the older fill tried the recovery read");
            // The recovery read failed: the copy still has the first fill's slot, and the balance is the newer answer's.
            var kept = await krtu.Economy.GetKeptInventoryAsync();
            Assert.That(kept!.Slots.Select(sl => sl.Item), Is.EqualTo(new string?[] { "sprint", "dash", null, null }));
            Assert.That(kept.Wallets[0].Balance, Is.EqualTo("60"));
            // The next fill reads the inventory first (it fails, the copy is used).
            var reads = rig.Server.Calls.Count(c => c.Method == "GET" && c.Path == "/v1/me/economy");
            await krtu.Economy.FillSlotAsync(3, "jump");
            Assert.That(rig.Server.Calls.Count(c => c.Method == "GET" && c.Path == "/v1/me/economy"), Is.GreaterThan(reads), "the marked copy is read before the next fill");
            // A fill taken while the read keeps failing leaves the mark: the one after reads first again.
            reads = rig.Server.Calls.Count(c => c.Method == "GET" && c.Path == "/v1/me/economy");
            await krtu.Economy.FillSlotAsync(4, "spin");
            Assert.That(rig.Server.Calls.Count(c => c.Method == "GET" && c.Path == "/v1/me/economy"), Is.GreaterThan(reads), "the mark stays until a read is taken");
            // A read taken clears the mark: a fill after it does not read first.
            rig.Server.Offline.Remove("/v1/me/economy");
            server.Slots[0] = EmptySlot(1, "1");
            await krtu.Economy.GetInventoryAsync();
            reads = rig.Server.Calls.Count(c => c.Method == "GET" && c.Path == "/v1/me/economy");
            await krtu.Economy.FillSlotAsync(1, "kick");
            Assert.That(rig.Server.Calls.Count(c => c.Method == "GET" && c.Path == "/v1/me/economy"), Is.EqualTo(reads));
            await krtu.ShutdownAsync();
        }

        /// <summary>
        /// Client A fills slot 1 while client B (the same store) reads: the server answers B's read from before the fill is committed,
        /// B's answer comes back after the fill finished and the recovery read failed. Returns what the copy holds then.
        /// </summary>
        async Task<(EconomyInventory Late, EconomyInventory Kept, Rig Rig)> LateReadAfterFill(bool dropFlights)
        {
            var rig = new Rig();
            var server = new FillServer(rig);
            var a = await rig.Launch();
            var b = await rig.Launch();
            await a.Economy.GetInventoryAsync();
            var readInner = rig.Server.RouteFor("GET", "/v1/me/economy");
            var fillInner = rig.Server.RouteFor("POST", "/v1/me/economy/slots/1/fill");
            var reads = 0;
            var readGate = new TaskCompletionSource<bool>();
            var commitGate = new TaskCompletionSource<bool>();
            rig.Server.OnAsync("GET", "/v1/me/economy", async call =>
            {
                var before = await readInner(call);
                if (Interlocked.Increment(ref reads) == 1) await readGate.Task;
                return before;
            });
            rig.Server.OnAsync("POST", "/v1/me/economy/slots/1/fill", OncePerRequest(async call =>
            {
                await commitGate.Task;
                return await fillInner(call);
            }));
            var fill = a.Economy.FillSlotAsync(1, "sprint");
            await Task.Delay(30);
            var read = b.Economy.GetInventoryAsync();
            await Task.Delay(30);
            // Another process without Web Locks overwrote the shared list of requests in flight.
            if (dropFlights)
                foreach (var key in await rig.Store.KeysAsync("krtu:")) if (key.EndsWith(":flights", StringComparison.Ordinal)) await rig.Store.DeleteAsync(key);
            rig.Server.Offline.Add("/v1/me/economy");
            commitGate.TrySetResult(true);
            await fill;
            await Task.Delay(100);
            readGate.TrySetResult(true);
            var late = await read;
            await Task.Delay(100);
            var kept = (await a.Economy.GetKeptInventoryAsync())!;
            await a.ShutdownAsync();
            await b.ShutdownAsync();
            return (late, kept, rig);
        }

        [Test]
        public async Task AReadThatStartedBeforeASuccessfulFillAndAnsweredAfterIt_ReplacesNothingAndLeavesTheResyncPending()
        {
            var (late, kept, rig) = await LateReadAfterFill(false);
            Assert.That(kept.Wallets[0].Balance, Is.EqualTo("80"), "the fill's balance, not the older read's 100");
            Assert.That(kept.Slots[0].Item, Is.EqualTo("sprint"));
            Assert.That(late.Wallets[0].Balance, Is.EqualTo("80"), "the late read hands back the kept copy");
            Assert.That(late.Stale, Is.True, "told as maybe out of date: the resync is still pending");
            Assert.That(await rig.Store.GetAsync($"krtu:buried.test.native:economy:{rig.Subject}:resync"), Is.Not.Null);
        }

        [Test]
        public async Task AReadWhoseEntryInTheSharedListWasLost_IsNotTrustedAsNewer_ControlAReadWithItsEntryIntactIsTaken()
        {
            var (late, kept, _) = await LateReadAfterFill(true);
            Assert.That(kept.Wallets[0].Balance, Is.EqualTo("80"));
            Assert.That(late.Stale, Is.True);
            var rig = new Rig();
            var server = new FillServer(rig);
            var krtu = await rig.Launch();
            await krtu.Economy.GetInventoryAsync();
            await krtu.Economy.FillSlotAsync(1, "sprint");
            await Task.Delay(100);
            var after = await krtu.Economy.GetInventoryAsync();
            Assert.That(after.Stale, Is.False, "a read that started after the fill is taken");
            Assert.That(after.Wallets[0].Balance, Is.EqualTo("80"));
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task AFillAnsweredLateDoesNotWriteItsSlotOverASlotThatChangedSince_ControlTheTestBeforeWritesTheUnchangedSlot()
        {
            var rig = new Rig { PendingFillMaxAgeMs = 10 };
            var server = new FillServer(rig);
            var krtu = await rig.Launch();
            await krtu.Economy.GetInventoryAsync();
            server.FirstGate = new TaskCompletionSource<bool>();
            var late = krtu.Economy.FillSlotAsync(1, "sprint");
            await Task.Delay(30);
            await krtu.Economy.FillSlotAsync(2, "dash");
            // Slot 1 was emptied again meanwhile (a new version) and a newer read holds that. The first fill has been unanswered longer
            // than the age limit by then: it is dropped, so the read is taken as it is.
            Interlocked.Add(ref rig.Now, 20);
            server.Slots[0] = EmptySlot(1, "5");
            await krtu.Economy.GetInventoryAsync();
            rig.Server.Offline.Add("/v1/me/economy");
            server.FirstGate.TrySetResult(true);
            await late;
            await Task.Delay(100);
            var kept = await krtu.Economy.GetKeptInventoryAsync();
            Assert.That(kept!.Slots.Select(sl => sl.Item).Take(2), Is.EqualTo(new string?[] { null, "dash" }));
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task TwoFillsTheServerCommitsInTheOtherOrderThanSent_AnsweredInTheOrderSent_TheCopyIsReadAgainAndEndsAtTheTrueBalance()
        {
            foreach (var reversed in new[] { true, false })
            {
                var rig = new Rig();
                var balance = 100;
                var slots = new JArray(EmptySlot(1), EmptySlot(2));
                rig.Server.On("GET", "/v1/me/economy", _ =>
                {
                    var inventory = Rig.Inventory(balance.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    inventory["slots"] = slots.DeepClone();
                    return FakeServer.Ok(inventory);
                });
                var commitFirst = new TaskCompletionSource<bool>();
                var answerSecond = new TaskCompletionSource<bool>();
                Func<FakeCall, Task<Reply>> fill(int index) => async call =>
                {
                    if (index == 1 && reversed) await commitFirst.Task;
                    balance -= 20;
                    var answer = new JObject
                    {
                        ["slot"] = FilledAt(index, (string)call.Json!["itemKey"]!, (string)call.Json!["emptyVersion"]!),
                        ["wallet"] = new JObject { ["currency"] = "token", ["balance"] = balance.ToString(System.Globalization.CultureInfo.InvariantCulture) },
                        ["instanceId"] = $"0193a000-0000-7000-8000-00000000000{index}", ["replayed"] = false,
                    };
                    slots[index - 1] = answer["slot"]!.DeepClone();
                    if (index == 2 && reversed) await answerSecond.Task;
                    return FakeServer.Ok(answer);
                };
                rig.Server.OnAsync("POST", "/v1/me/economy/slots/1/fill", fill(1));
                rig.Server.OnAsync("POST", "/v1/me/economy/slots/2/fill", fill(2));
                var krtu = await rig.Launch();
                await krtu.Economy.GetInventoryAsync();
                var first = krtu.Economy.FillSlotAsync(1, "sprint");
                await Task.Delay(30);
                var second = krtu.Economy.FillSlotAsync(2, "dash");
                await Task.Delay(30);
                if (reversed)
                {
                    commitFirst.TrySetResult(true);
                    await first;
                    answerSecond.TrySetResult(true);
                }
                await first;
                await second;
                await Task.Delay(100);
                var kept = await krtu.Economy.GetKeptInventoryAsync();
                Assert.That(kept!.Wallets[0].Balance, Is.EqualTo("60"), reversed ? "the true balance, not the older answer that came last" : "in order");
                Assert.That(kept.Slots.Select(sl => sl.Item), Is.EqualTo(new string?[] { "sprint", "dash" }));
                await krtu.ShutdownAsync();
            }
        }

        [Test]
        public async Task TwoClientsSharingOneStoreCommittedBThenAAnsweredAThenB_TheFinalBalanceWins_AFailedReadLeavesTheFirstToldCopyStale()
        {
            foreach (var readFails in new[] { false, true })
            {
                var rig = new Rig();
                var balance = 100;
                var gets = 0;
                var slots = new JArray(EmptySlot(1), EmptySlot(2));
                rig.Server.On("GET", "/v1/me/economy", _ =>
                {
                    gets++;
                    if (readFails && gets > 1) return new Reply { Status = 503, Json = new JObject { ["error"] = "unavailable" } };
                    var inventory = Rig.Inventory(balance.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    inventory["slots"] = slots.DeepClone();
                    return FakeServer.Ok(inventory);
                });
                var commitFirst = new TaskCompletionSource<bool>();
                var answerSecond = new TaskCompletionSource<bool>();
                Func<FakeCall, Task<Reply>> fill(int index) => async call =>
                {
                    if (index == 1) await commitFirst.Task;
                    balance -= 20;
                    var answer = new JObject
                    {
                        ["slot"] = FilledAt(index, (string)call.Json!["itemKey"]!, (string)call.Json!["emptyVersion"]!),
                        ["wallet"] = new JObject { ["currency"] = "token", ["balance"] = balance.ToString(System.Globalization.CultureInfo.InvariantCulture) },
                        ["instanceId"] = $"0193a000-0000-7000-8000-00000000000{index}", ["replayed"] = false,
                    };
                    slots[index - 1] = answer["slot"]!.DeepClone();
                    if (index == 2) await answerSecond.Task;
                    return FakeServer.Ok(answer);
                };
                rig.Server.OnAsync("POST", "/v1/me/economy/slots/1/fill", OncePerRequest(fill(1)));
                rig.Server.OnAsync("POST", "/v1/me/economy/slots/2/fill", OncePerRequest(fill(2)));
                var a = await rig.Launch();
                var b = await rig.Launch();
                await a.Economy.GetInventoryAsync();
                var told = new List<bool>();
                a.Economy.Changed += inventory => told.Add(inventory.Stale);
                var first = a.Economy.FillSlotAsync(1, "sprint");
                await Task.Delay(30);
                var second = b.Economy.FillSlotAsync(2, "dash");
                await Task.Delay(30);
                commitFirst.TrySetResult(true);
                await first;
                answerSecond.TrySetResult(true);
                await first;
                await second;
                await Task.Delay(150);
                Assert.That(gets, Is.GreaterThan(1), "the copy was read again");
                if (readFails) Assert.That(told[0], Is.True, "the answer whose balance may be the older one is not told as fresh");
                else Assert.That((await a.Economy.GetKeptInventoryAsync())!.Wallets[0].Balance, Is.EqualTo("60"), "the true balance, not the older answer that came last");
                await a.ShutdownAsync();
                await b.ShutdownAsync();
            }
        }

        [Test]
        public async Task AFillUpdatesTheKeptCopy()
        {
            var rig = new Rig();
            rig.Server.OnPrefix("POST", "/v1/me/economy/slots/", call => FakeServer.Ok(new JObject
            {
                ["slot"] = new JObject { ["index"] = 1, ["emptyVersion"] = "0", ["state"] = "FILLED", ["fillable"] = false, ["item"] = "sprint", ["instanceId"] = "0193a000-0000-7000-8000-0000000000aa" },
                ["wallet"] = new JObject { ["currency"] = "token", ["balance"] = "950" },
                ["instanceId"] = "0193a000-0000-7000-8000-0000000000aa",
                ["replayed"] = false,
            }));
            var krtu = await rig.Launch();
            var result = await krtu.Economy.FillSlotAsync(1, "sprint");
            Assert.That(rig.Server.Count("GET", "/v1/me/economy"), Is.EqualTo(1), "no kept copy: the inventory was read first");
            Assert.That(result.Slot.Item, Is.EqualTo("sprint"));
            var kept = await krtu.Economy.GetKeptInventoryAsync();
            Assert.That(kept!.Slots[0].Item, Is.EqualTo("sprint"));
            Assert.That(kept.Wallets[0].Balance, Is.EqualTo("950"));
            await krtu.ShutdownAsync();
        }

        /// <summary>Runs what is posted to it only when the test pumps it, each time under a fresh context, so no continuation runs inline.</summary>
        sealed class QueueContext : SynchronizationContext
        {
            readonly System.Collections.Concurrent.BlockingCollection<(SendOrPostCallback Run, object? State)> queue;
            internal QueueContext() => queue = new System.Collections.Concurrent.BlockingCollection<(SendOrPostCallback, object?)>();
            QueueContext(QueueContext shared) => queue = shared.queue;
            public override void Post(SendOrPostCallback d, object? state) => queue.Add((d, state));

            internal T Start<T>(Func<T> start)
            {
                var before = Current;
                SetSynchronizationContext(new QueueContext(this));
                try { return start(); }
                finally { SetSynchronizationContext(before); }
            }

            internal bool TryPump(int waitMs)
            {
                if (!queue.TryTake(out var item, waitMs)) return false;
                var before = Current;
                SetSynchronizationContext(new QueueContext(this));
                try { item.Run(item.State); }
                finally { SetSynchronizationContext(before); }
                return true;
            }
        }

        /// <summary>
        /// Client A fills slot 1 while client B (the same store) reads; the server answers B's read from before the fill commits. With
        /// <paramref name="pause"/>, B's read is held right after it left the list of requests in flight, until the fill has finished.
        /// Returns what the kept copy holds at the end (the reads that follow the fill fail).
        /// </summary>
        async Task<EconomyInventory> ReadPausedAfterLeavingTheFlightList(bool pause)
        {
            var rig = new Rig();
            var server = new FillServer(rig);
            var a = await rig.Launch();
            var b = await rig.Launch();
            await a.Economy.GetInventoryAsync();
            var readInner = rig.Server.RouteFor("GET", "/v1/me/economy");
            var fillInner = rig.Server.RouteFor("POST", "/v1/me/economy/slots/1/fill");
            var reads = 0;
            var readGate = new TaskCompletionSource<bool>();
            var commitGate = new TaskCompletionSource<bool>();
            rig.Server.OnAsync("GET", "/v1/me/economy", async call =>
            {
                var before = await readInner(call);
                if (Interlocked.Increment(ref reads) == 1) await readGate.Task;
                return before;
            });
            rig.Server.OnAsync("POST", "/v1/me/economy/slots/1/fill", async call =>
            {
                await commitGate.Task;
                return await fillInner(call);
            });
            var lockName = $"krtu:buried.test.native:economy:{rig.Subject}:lock";
            var flightsKey = $"krtu:buried.test.native:economy:{rig.Subject}:flights";
            async Task<List<long>> Flights() => JArray.Parse(await rig.Store.GetAsync(flightsKey) ?? "[]").Select(f => (long)f["seq"]!).ToList();
            var fill = a.Economy.FillSlotAsync(1, "sprint");
            await Task.Delay(30);
            var queue = new QueueContext();
            var read = pause ? queue.Start(() => b.Economy.GetInventoryAsync()) : b.Economy.GetInventoryAsync();
            for (var waited = 0; Volatile.Read(ref reads) == 0 && waited < 2000; waited += 5)
            {
                if (pause) queue.TryPump(5);
                else await Task.Delay(5);
            }
            Assert.That(reads, Is.EqualTo(1), "the read was sent");
            rig.Server.Offline.Add("/v1/me/economy");
            if (pause)
            {
                var readSeq = (await Flights()).Max();
                // B's answer comes back while its next lock request has to wait; once it is let in, it is held again before its next one.
                var holder = await Locks.InProcess(lockName);
                readGate.TrySetResult(true);
                await Task.Delay(100);
                while (queue.TryPump(100)) { }
                holder.Dispose();
                while ((await Flights()).Contains(readSeq)) Assert.That(queue.TryPump(2000), Is.True, "the read ends or leaves the list");
                commitGate.TrySetResult(true);
                await fill;
                while (!read.IsCompleted) Assert.That(queue.TryPump(2000), Is.True, "the read ends");
            }
            else
            {
                commitGate.TrySetResult(true);
                await fill;
                readGate.TrySetResult(true);
            }
            await read;
            await Task.Delay(100);
            var kept = (await a.Economy.GetKeptInventoryAsync())!;
            await a.ShutdownAsync();
            await b.ShutdownAsync();
            return kept;
        }

        [Test]
        public async Task AFillThatFinishesBetweenAReadLeavingTheFlightListAndBeingKept_DoesNotLetTheOlderReadWin_ControlWithoutThePause()
        {
            var control = await ReadPausedAfterLeavingTheFlightList(false);
            Assert.That(control.Slots[0].Item, Is.EqualTo("sprint"));
            var paused = await ReadPausedAfterLeavingTheFlightList(true);
            Assert.That(paused.Slots[0].Item, Is.EqualTo("sprint"), "the older read's view (slot empty) did not replace the fill's answer");
        }

        /// <summary>A fill the server commits (20 tokens, slot 1) answered with <paramref name="refusal"/> or, without one, never answered, while a read that started with it is in flight.</summary>
        async Task<(Rig Rig, KrtuworksClient Krtu, KrtuworksException? Error, EconomyInventory Late)> LostFillAnswer(Reply? refusal)
        {
            var rig = new Rig();
            var balance = 100;
            var filled = false;
            var held = false;
            var commitGate = new TaskCompletionSource<bool>();
            var readGate = new TaskCompletionSource<bool>();
            rig.Server.OnAsync("GET", "/v1/me/economy", async _ =>
            {
                var inventory = Rig.Inventory(balance.ToString(System.Globalization.CultureInfo.InvariantCulture));
                if (filled) inventory["slots"]![0] = FilledSlot(1, "sprint");
                if (rig.ReadsFail) return new Reply { Status = 503, Json = new JObject { ["error"] = new JObject { ["code"] = "unavailable", ["message"] = "x" } } };
                if (held)
                {
                    held = false;
                    await readGate.Task;
                }
                return FakeServer.Ok(inventory);
            });
            rig.Server.OnAsync("POST", "/v1/me/economy/slots/1/fill", async _ =>
            {
                await commitGate.Task;
                if (refusal != null) return refusal;
                if (!filled) balance -= 20;
                filled = true;
                throw new KrtuworksException("network_error", "No answer: the connection dropped before the body");
            });
            rig.Server.OnAsync("POST", "/v1/me/economy/slots/2/fill", _ => throw new KrtuworksException("network_error", "No answer"));
            var krtu = await rig.Launch();
            await krtu.Economy.GetInventoryAsync();
            var fill = krtu.Economy.FillSlotAsync(1, "sprint");
            await Task.Delay(30);
            held = true;
            var read = krtu.Economy.GetInventoryAsync();
            await Task.Delay(30);
            rig.ReadsFail = true;
            commitGate.TrySetResult(true);
            var error = await AsyncAssert.ThrowsAsync<KrtuworksException>(() => fill);
            readGate.TrySetResult(true);
            var late = await read;
            await Task.Delay(100);
            return (rig, krtu, error, late);
        }

        [Test]
        public async Task AFillTheServerRefusedWithA4xx_MarksNoResyncAndLeavesAReadInFlightAlone()
        {
            var (rig, krtu, error, late) = await LostFillAnswer(new Reply { Status = 422, Json = new JObject { ["error"] = new JObject { ["code"] = "insufficient_funds", ["message"] = "x" } } });
            Assert.That(error!.Code, Is.EqualTo("insufficient_funds"));
            Assert.That(late.Stale, Is.False, "a refusal wrote nothing: the read in flight is taken as it is");
            Assert.That(rig.Server.Count("GET", "/v1/me/economy"), Is.EqualTo(2), "no read was started for it");
            Assert.That(await rig.Store.GetAsync($"krtu:buried.test.native:economy:{rig.Subject}:resync"), Is.Null);
            await krtu.ShutdownAsync();
        }

        /// <summary>A server whose fill answer is lost: what the n-th send does is decided by the test; a send answers the stored result of the commit (replayed) or commits now.</summary>
        sealed class LostFillServer
        {
            internal int Balance = 100;
            internal JObject? Stored;
            internal int Commits;
            internal int Sends;
            /// <summary>"lose" (a cut connection, nothing committed), "commit-lose" (committed, answer cut), "send" (answer), "refuse" (a 422).</summary>
            internal Func<int, string> Lose = _ => "send";
            /// <summary>Later sends wait for this before they are handled.</summary>
            internal TaskCompletionSource<bool>? Gate;

            internal void Commit(JObject body)
            {
                if (Stored != null) return;
                Commits++;
                Balance -= 20;
                Stored = new JObject { ["slot"] = FilledSlot(1, Text(body["itemKey"])), ["wallet"] = new JObject { ["currency"] = "token", ["balance"] = Balance.ToString(System.Globalization.CultureInfo.InvariantCulture) }, ["instanceId"] = "0193a000-0000-7000-8000-0000000000a1" };
            }

            static string Text(JToken? t) => (string?)t ?? "";
        }

        async Task<(Rig Rig, KrtuworksClient Krtu, LostFillServer Fill)> LostFill(Func<int, string> lose, long? maxAgeMs = null)
        {
            var rig = new Rig { PendingFillMaxAgeMs = maxAgeMs };
            rig.FastFillWaits = true;
            var fill = new LostFillServer { Lose = lose };
            rig.Server.On("GET", "/v1/me/economy", _ =>
            {
                var inventory = Rig.Inventory(fill.Balance.ToString(System.Globalization.CultureInfo.InvariantCulture));
                if (fill.Stored != null) inventory["slots"]![0] = fill.Stored["slot"]!.DeepClone();
                return FakeServer.Ok(inventory);
            });
            rig.Server.OnAsync("POST", "/v1/me/economy/slots/1/fill", async call =>
            {
                var n = Interlocked.Increment(ref fill.Sends);
                var what = fill.Lose(n);
                if (what == "refuse") return new Reply { Status = 422, Json = new JObject { ["error"] = new JObject { ["code"] = "insufficient_funds", ["message"] = "x" } } };
                if (what == "lose") throw new KrtuworksException("network_error", "No answer: the connection dropped");
                if (what == "commit-lose")
                {
                    fill.Commit(call.Json!);
                    throw new KrtuworksException("network_error", "No answer: the connection dropped");
                }
                if (n > 1 && fill.Gate != null) await fill.Gate.Task;
                var replayed = fill.Stored != null;
                fill.Commit(call.Json!);
                return FakeServer.Ok(new JObject(fill.Stored!) { ["replayed"] = replayed });
            });
            var krtu = await rig.Launch();
            await krtu.Economy.GetInventoryAsync();
            return (rig, krtu, fill);
        }

        static List<FakeCall> FillPosts(Rig rig) => rig.Server.Calls.Where(c => c.Method == "POST" && c.Path == "/v1/me/economy/slots/1/fill").ToList();
        static string FillsKey(Rig rig) => $"krtu:buried.test.native:economy:{rig.Subject}:fills";

        [Test]
        public async Task AFillWhoseAnswerWasLost_IsSentAgainUnchanged_AReadBeforeTheLateCommitIsNotFreshAndTheStoredResultEndsIt()
        {
            var (rig, krtu, server) = await LostFill(n => n == 1 ? "lose" : "send");
            server.Gate = new TaskCompletionSource<bool>();
            var fill = krtu.Economy.FillSlotAsync(1, "sprint");
            while (FillPosts(rig).Count < 2) await Task.Delay(5);
            var early = await krtu.Economy.GetInventoryAsync();
            Assert.That(early.Wallets[0].Balance, Is.EqualTo("100"), "read before the late commit");
            Assert.That(early.Stale, Is.True, "not fresh: the fill has no known end");
            server.Commit(FillPosts(rig)[0].Json!);
            var after = await krtu.Economy.GetInventoryAsync();
            Assert.That(after.Stale, Is.True, "a read after the commit is still not taken until the repeat has answered");
            server.Gate.SetResult(true);
            var result = await fill;
            Assert.That(result.Replayed, Is.True, "the stored result of the first send");
            Assert.That(server.Commits, Is.EqualTo(1), "charged once");
            var posts = FillPosts(rig);
            Assert.That(posts.Count, Is.EqualTo(2));
            Assert.That(posts[1].Json!.ToString(), Is.EqualTo(posts[0].Json!.ToString()), "same requestId, same emptyVersion, same item");
            await Task.Delay(100);
            var fresh = await krtu.Economy.GetInventoryAsync();
            Assert.That(fresh.Stale, Is.False, "fresh once the terminal result is known");
            Assert.That(fresh.Wallets[0].Balance, Is.EqualTo("80"));
            Assert.That(await rig.Store.GetAsync(FillsKey(rig)), Is.Null);
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task AFillThatNeverReachedTheServer_IsPerformedOnceByTheRepeat()
        {
            var (rig, krtu, server) = await LostFill(n => n == 1 ? "lose" : "send");
            var result = await krtu.Economy.FillSlotAsync(1, "sprint");
            Assert.That(result.Replayed, Is.False);
            Assert.That(result.Slot.Item, Is.EqualTo("sprint"));
            Assert.That(server.Commits, Is.EqualTo(1));
            var posts = FillPosts(rig);
            Assert.That(posts.Count, Is.EqualTo(2));
            Assert.That((string?)posts[1].Json!["requestId"], Is.EqualTo((string?)posts[0].Json!["requestId"]));
            await Task.Delay(100);
            var fresh = await krtu.Economy.GetInventoryAsync();
            Assert.That(fresh.Stale, Is.False);
            Assert.That(fresh.Wallets[0].Balance, Is.EqualTo("80"));
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task AFillRefusedWithA4xx_IsTerminal_NoRepeatNothingPending()
        {
            var (rig, krtu, _) = await LostFill(_ => "refuse");
            var err = await AsyncAssert.ThrowsAsync<KrtuworksException>(() => krtu.Economy.FillSlotAsync(1, "sprint"));
            Assert.That(err.Code, Is.EqualTo("insufficient_funds"));
            Assert.That(FillPosts(rig).Count, Is.EqualTo(1));
            Assert.That(await rig.Store.GetAsync(FillsKey(rig)), Is.Null);
            Assert.That((await krtu.Economy.GetInventoryAsync()).Stale, Is.False);
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task ARepeatTheServerRefusesWithA4xx_EndsTheFillAndTheCopyIsReadAgain()
        {
            var (rig, krtu, _) = await LostFill(n => n == 1 ? "lose" : "refuse");
            var reads = rig.Server.Count("GET", "/v1/me/economy");
            var err = await AsyncAssert.ThrowsAsync<KrtuworksException>(() => krtu.Economy.FillSlotAsync(1, "sprint"));
            Assert.That(err.Code, Is.EqualTo("insufficient_funds"));
            Assert.That(FillPosts(rig).Count, Is.EqualTo(2));
            Assert.That(await rig.Store.GetAsync(FillsKey(rig)), Is.Null);
            await Task.Delay(100);
            Assert.That(rig.Server.Count("GET", "/v1/me/economy"), Is.GreaterThan(reads), "the inventory was read after the end");
            Assert.That((await krtu.Economy.GetInventoryAsync()).Stale, Is.False);
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task ASecondFillOfThePendingSlot_JoinsIt_AnotherItemWaitsForItAndIsThenSentOnItsOwn()
        {
            var (rig, krtu, server) = await LostFill(n => n == 1 ? "lose" : "send");
            server.Gate = new TaskCompletionSource<bool>();
            var one = krtu.Economy.FillSlotAsync(1, "sprint");
            while (FillPosts(rig).Count < 2) await Task.Delay(5);
            var two = krtu.Economy.FillSlotAsync(1, "sprint");
            var other = krtu.Economy.FillSlotAsync(1, "dash");
            server.Gate.SetResult(true);
            var (x, y) = (await one, await two);
            Assert.That(y.InstanceId, Is.EqualTo(x.InstanceId));
            Assert.That(server.Commits, Is.EqualTo(1));
            var posts = FillPosts(rig);
            Assert.That(posts[1].Json!["requestId"]!.ToString(), Is.EqualTo(posts[0].Json!["requestId"]!.ToString()));
            await other;
            var dash = FillPosts(rig).First(c => (string?)c.Json!["itemKey"] == "dash");
            Assert.That(dash.Json!["requestId"]!.ToString(), Is.Not.EqualTo(posts[0].Json!["requestId"]!.ToString()), "control: the other item went out as its own request");
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task SigningOutDropsThePendingFill_ItIsNotSentAgain()
        {
            var (rig, krtu, _) = await LostFill(n => n == 1 ? "lose" : "send");
            var waiting = new TaskCompletionSource<bool>();
            var go = new TaskCompletionSource<bool>();
            rig.OnFillWait = async () =>
            {
                waiting.TrySetResult(true);
                await go.Task;
            };
            var fill = krtu.Economy.FillSlotAsync(1, "sprint");
            await waiting.Task;
            await krtu.SignOutAsync();
            go.SetResult(true);
            var err = await AsyncAssert.ThrowsAsync<KrtuworksException>(() => fill);
            Assert.That(err.Code, Is.EqualTo("signed_out"));
            Assert.That(FillPosts(rig).Count, Is.EqualTo(1));
            Assert.That(await rig.Store.GetAsync(FillsKey(rig)), Is.Null);
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task WhenTheRepeatsRunOut_TheFillStaysPending_ReadsStayStaleAndTheNextReadSendsItAgain()
        {
            var down = true;
            var (rig, krtu, server) = await LostFill(_ => down ? "lose" : "send");
            var err = await AsyncAssert.ThrowsAsync<KrtuworksException>(() => krtu.Economy.FillSlotAsync(1, "sprint"));
            Assert.That(err.Code, Is.EqualTo("network_error"));
            var posts = FillPosts(rig);
            Assert.That(posts.Count, Is.EqualTo(6));
            Assert.That(posts.Select(c => c.Json!["requestId"]!.ToString()).Distinct().Count(), Is.EqualTo(1));
            Assert.That(await rig.Store.GetAsync(FillsKey(rig)), Is.Not.Null);
            Assert.That((await krtu.Economy.GetKeptInventoryAsync())!.Stale, Is.True);
            down = false;
            Assert.That((await krtu.Economy.GetInventoryAsync()).Stale, Is.True, "a read while the fill has no known end is not fresh");
            for (var waited = 0; FillPosts(rig).Count < 7 && waited < 2000; waited += 5) await Task.Delay(5);
            Assert.That(FillPosts(rig).Count, Is.EqualTo(7), "the read sent it again");
            Assert.That(FillPosts(rig)[6].Json!["requestId"]!.ToString(), Is.EqualTo(posts[0].Json!["requestId"]!.ToString()));
            Assert.That(server.Commits, Is.EqualTo(1));
            await Task.Delay(100);
            Assert.That((await krtu.Economy.GetInventoryAsync()).Stale, Is.False);
            await krtu.ShutdownAsync();
        }

        /// <summary>
        /// Two clients over one store, the first with a fill whose POST has reached the server and hangs (a process killed before any
        /// answer looks the same to the second one). The server commits once per request id.
        /// </summary>
        sealed class HungFill
        {
            internal readonly Rig Rig;
            internal int Balance = 100;
            internal int Commits;
            internal readonly TaskCompletionSource<bool> Hold = new TaskCompletionSource<bool>();
            /// <summary>What the shared store held under the fills key when the first POST arrived.</summary>
            internal string? StoredAtFirstPost;
            internal bool Seen;

            internal HungFill(Rig rig)
            {
                Rig = rig;
                var slots = new JArray(EmptySlot(1), EmptySlot(2));
                rig.Server.On("GET", "/v1/me/economy", _ =>
                {
                    var inventory = Rig.Inventory(Balance.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    inventory["slots"] = slots.DeepClone();
                    return FakeServer.Ok(inventory);
                });
                rig.Server.OnAsync("POST", "/v1/me/economy/slots/1/fill", OncePerRequest(async call =>
                {
                    if (!Seen)
                    {
                        Seen = true;
                        StoredAtFirstPost = await rig.Store.GetAsync(FillsKey(rig));
                    }
                    var number = Interlocked.Increment(ref Commits);
                    Balance -= 20;
                    var filled = FilledAt(1, (string)call.Json!["itemKey"]!, (string)call.Json!["emptyVersion"]!);
                    slots[0] = filled;
                    // The commit happened; the answer waits for the first send only.
                    if (number == 1) await Hold.Task;
                    return FakeServer.Ok(new JObject
                    {
                        ["slot"] = filled.DeepClone(),
                        ["wallet"] = new JObject { ["currency"] = "token", ["balance"] = Balance.ToString(System.Globalization.CultureInfo.InvariantCulture) },
                        ["instanceId"] = "0193a000-0000-7000-8000-0000000000a1", ["replayed"] = false,
                    });
                }));
            }

            internal async Task<(KrtuworksClient A, KrtuworksClient B)> Launch()
            {
                var a = await Rig.Launch();
                var b = await Rig.Launch();
                await a.Economy.GetInventoryAsync();
                return (a, b);
            }
        }

        [Test]
        public async Task AFillIsWrittenToTheSharedStoreBeforeItsFirstPost_AndRemovedOnTheTerminalAnswer()
        {
            var rig = new Rig();
            var server = new HungFill(rig);
            var (a, b) = await server.Launch();
            var fill = a.Economy.FillSlotAsync(1, "sprint");
            await Task.Delay(60);
            Assert.That(server.StoredAtFirstPost, Is.Not.Null, "the record was in the store when the POST arrived");
            var record = (JObject)JArray.Parse(server.StoredAtFirstPost!)[0];
            Assert.That(record.Properties().Select(pr => pr.Name).OrderBy(n => n, StringComparer.Ordinal), Is.EqualTo(new[] { "createdAt", "emptyVersion", "index", "itemKey", "requestId" }));
            Assert.That((int)record["index"]!, Is.EqualTo(1));
            Assert.That((string?)record["itemKey"], Is.EqualTo("sprint"));
            Assert.That((string?)record["emptyVersion"], Is.EqualTo("0"));
            Assert.That((long)record["createdAt"]!, Is.EqualTo(Interlocked.Read(ref rig.Now)));
            server.Hold.TrySetResult(true);
            await fill;
            Assert.That(await rig.Store.GetAsync(FillsKey(rig)), Is.Null, "removed on the terminal answer");
            await a.ShutdownAsync();
            await b.ShutdownAsync();
        }

        [Test]
        public async Task TheFirstClientsPostReachedTheProviderAndHangs_TheSecondClientSharingTheStoreDoesNotReadFreshAndSendsTheSameRequestId_ChargedOnce()
        {
            var rig = new Rig();
            var server = new HungFill(rig);
            var (a, b) = await server.Launch();
            var fill = a.Economy.FillSlotAsync(1, "sprint");
            await Task.Delay(60);
            Assert.That(FillPosts(rig).Count, Is.EqualTo(1));
            var first = await b.Economy.GetInventoryAsync();
            Assert.That(first.Stale, Is.True, "not fresh: the fill has no known end");
            for (var waited = 0; FillPosts(rig).Count < 2 && waited < 2000; waited += 5) await Task.Delay(5);
            var posts = FillPosts(rig);
            Assert.That(posts.Count, Is.EqualTo(2), "the second client completed it with the same request");
            Assert.That(posts[1].Json!.ToString(), Is.EqualTo(posts[0].Json!.ToString()));
            Assert.That(server.Commits, Is.EqualTo(1), "charged once");
            server.Hold.TrySetResult(true);
            await fill;
            await Task.Delay(150);
            var fresh = await b.Economy.GetInventoryAsync();
            Assert.That(fresh.Stale, Is.False);
            Assert.That(fresh.Wallets[0].Balance, Is.EqualTo("80"));
            Assert.That(fresh.Slots[0].PendingFill, Is.False);
            await a.ShutdownAsync();
            await b.ShutdownAsync();
        }

        [Test]
        public async Task WhileAFillIsPending_ItsSlotSaysSo_NoOtherSlotDoes_ItClearsWithTheTerminalAnswer()
        {
            var rig = new Rig();
            var server = new HungFill(rig);
            var (a, b) = await server.Launch();
            var told = new List<bool[]>();
            a.Economy.Changed += inventory => told.Add(inventory.Slots.Select(sl => sl.PendingFill).ToArray());
            Assert.That((await a.Economy.GetKeptInventoryAsync())!.Slots.Select(sl => sl.PendingFill), Is.EqualTo(new[] { false, false }), "control: nothing pending before the fill");
            var fill = a.Economy.FillSlotAsync(1, "sprint");
            await Task.Delay(60);
            Assert.That((await a.Economy.GetKeptInventoryAsync())!.Slots.Select(sl => sl.PendingFill), Is.EqualTo(new[] { true, false }));
            Assert.That((await b.Economy.GetInventoryAsync()).Slots.Select(sl => sl.PendingFill), Is.EqualTo(new[] { true, false }));
            server.Hold.TrySetResult(true);
            await fill;
            await Task.Delay(150);
            Assert.That((await a.Economy.GetKeptInventoryAsync())!.Slots.Select(sl => sl.PendingFill), Is.EqualTo(new[] { false, false }));
            Assert.That((await a.Economy.GetInventoryAsync()).Slots.Select(sl => sl.PendingFill), Is.EqualTo(new[] { false, false }));
            Assert.That(told.Count > 0 && told.All(t => !t[0]), Is.True, "a listener is never told a finished fill as pending");
            await a.ShutdownAsync();
            await b.ShutdownAsync();
        }

        [Test]
        public async Task ARecordOlderThanTenMinutesIsDroppedNotSent_NoReplayTheInventoryIsReadFresh_ControlOneOfNineMinutesIsReplayed()
        {
            foreach (var ageMinutes in new[] { 11, 9 })
            {
                var rig = new Rig();
                var server = new HungFill(rig);
                var (a, b) = await server.Launch();
                var fill = a.Economy.FillSlotAsync(1, "sprint");
                await Task.Delay(60);
                Interlocked.Add(ref rig.Now, ageMinutes * 60_000L);
                var read = await b.Economy.GetInventoryAsync();
                await Task.Delay(100);
                if (ageMinutes > 10)
                {
                    Assert.That(FillPosts(rig).Count, Is.EqualTo(1), "not sent again");
                    Assert.That(read.Stale, Is.False, "the read is the server truth");
                    Assert.That(read.Slots[0].PendingFill, Is.False);
                    Assert.That(await rig.Store.GetAsync(FillsKey(rig)), Is.Null, "the record is gone");
                }
                else
                {
                    Assert.That(FillPosts(rig).Count, Is.EqualTo(2), "control: a younger record is sent again");
                    Assert.That(read.Stale, Is.True);
                }
                Assert.That(server.Commits, Is.EqualTo(1));
                server.Hold.TrySetResult(true);
                try { await fill; } catch (KrtuworksException) { /* the first send's own end is not the question here */ }
                await a.ShutdownAsync();
                await b.ShutdownAsync();
            }
        }

        [Test]
        public async Task TheAgeLimitIsAnOption_ARecordOlderThanItIsDropped_ControlTheDefaultKeepsAMinuteOldOne()
        {
            foreach (long? limit in new long?[] { 30, null })
            {
                var rig = new Rig { PendingFillMaxAgeMs = limit };
                var server = new HungFill(rig);
                var (a, b) = await server.Launch();
                var fill = a.Economy.FillSlotAsync(1, "sprint");
                await Task.Delay(60);
                Interlocked.Add(ref rig.Now, 60_000);
                var read = await b.Economy.GetInventoryAsync();
                await Task.Delay(100);
                Assert.That(FillPosts(rig).Count, Is.EqualTo(limit.HasValue ? 1 : 2));
                Assert.That(read.Stale, Is.EqualTo(!limit.HasValue));
                server.Hold.TrySetResult(true);
                try { await fill; } catch (KrtuworksException) { /* the first send's own end is not the question here */ }
                await a.ShutdownAsync();
                await b.ShutdownAsync();
            }
        }

        [Test]
        public async Task ARefusalOfTheFirstSendRemovesTheRecordToo_AndThePendingMarkWithIt()
        {
            var (rig, krtu, _) = await LostFill(_ => "refuse");
            await AsyncAssert.ThrowsAsync<KrtuworksException>(() => krtu.Economy.FillSlotAsync(1, "sprint"));
            Assert.That(await rig.Store.GetAsync(FillsKey(rig)), Is.Null);
            Assert.That((await krtu.Economy.GetKeptInventoryAsync())!.Slots.Select(sl => sl.PendingFill), Is.EqualTo(new[] { false, false }));
            Assert.That(FillPosts(rig).Count, Is.EqualTo(1));
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task TheAgeLimitIsCheckedBeforeEverySendOfTheRepeatLoop_AFailedFirstSendIsNotRepeatedOnceTheRecordIsTooOld_ControlWithinTheLimitItIsRepeatedAndEnds()
        {
            foreach (long limit in new long[] { 100, 600_000 })
            {
                var (rig, krtu, _) = await LostFill(n => n == 1 ? "lose" : "send", limit);
                rig.OnFillWait = () =>
                {
                    if (FillPosts(rig).Count > 0) Interlocked.Add(ref rig.Now, 200);
                    return Task.CompletedTask;
                };
                var fill = krtu.Economy.FillSlotAsync(1, "sprint");
                if (limit == 100)
                {
                    var error = await AsyncAssert.ThrowsAsync<KrtuworksException>(() => fill);
                    Assert.That(error.Code, Is.EqualTo("fill_expired"));
                    await Task.Delay(100);
                    Assert.That(FillPosts(rig).Count, Is.EqualTo(1), "no send after the limit");
                    Assert.That(await rig.Store.GetAsync(FillsKey(rig)), Is.Null, "the record is gone");
                    Assert.That((await krtu.Economy.GetKeptInventoryAsync())!.Slots[0].PendingFill, Is.False);
                }
                else
                {
                    Assert.That((await fill).Slot.Item, Is.EqualTo("sprint"));
                    Assert.That(FillPosts(rig).Count, Is.EqualTo(2), "control: repeated within the limit");
                }
                await krtu.ShutdownAsync();
            }
        }

        [Test]
        public async Task AnExpiredFillReadsTheInventoryOnceWithoutANewSend_TheListenerGetsTheServerTruth_ControlAFailedReadKeepsTheCopyStale()
        {
            foreach (var readFails in new[] { false, true })
            {
                var (rig, krtu, _) = await LostFill(n => n == 1 ? "commit-lose" : "send", 100);
                rig.OnFillWait = () =>
                {
                    if (FillPosts(rig).Count > 0) Interlocked.Add(ref rig.Now, 200);
                    return Task.CompletedTask;
                };
                var told = new List<(string Balance, bool Stale)>();
                krtu.Economy.Changed += inventory => told.Add((inventory.Wallets[0].Balance, inventory.Stale));
                if (readFails) rig.Server.On("GET", "/v1/me/economy", _ => new Reply { Status = 500, Json = new JObject { ["error"] = new JObject { ["code"] = "internal", ["message"] = "x" } } });
                var reads = rig.Server.Calls.Count(c => c.Method == "GET" && c.Path == "/v1/me/economy");
                var error = await AsyncAssert.ThrowsAsync<KrtuworksException>(() => krtu.Economy.FillSlotAsync(1, "sprint"));
                Assert.That(error.Code, Is.EqualTo("fill_expired"));
                await Task.Delay(100);
                Assert.That(FillPosts(rig).Count, Is.EqualTo(1), "no second send");
                Assert.That(rig.Server.Calls.Count(c => c.Method == "GET" && c.Path == "/v1/me/economy") - reads, Is.EqualTo(1), "one independent read");
                var kept = (await krtu.Economy.GetKeptInventoryAsync())!;
                if (readFails)
                {
                    Assert.That(kept.Stale, Is.True);
                    Assert.That(kept.Wallets[0].Balance, Is.EqualTo("100"));
                    Assert.That(told.Last().Stale, Is.True);
                }
                else
                {
                    Assert.That(told.Last(), Is.EqualTo(("80", false)));
                    Assert.That(kept.Wallets[0].Balance, Is.EqualTo("80"));
                    Assert.That(kept.Slots[0].Item, Is.EqualTo("sprint"));
                }
                await krtu.ShutdownAsync();
            }
        }

        [Test]
        public async Task ARecordMadeInTheFutureTheClockWasSetBackIsExpired_NoReplayTheInventoryIsRead_ControlARecordOfNowIsReplayed()
        {
            foreach (var setBackMs in new[] { 60_000L, 0L })
            {
                var rig = new Rig();
                var server = new HungFill(rig);
                var (a, b) = await server.Launch();
                var fill = a.Economy.FillSlotAsync(1, "sprint");
                await Task.Delay(60);
                Interlocked.Add(ref rig.Now, -setBackMs);
                var read = await b.Economy.GetInventoryAsync();
                await Task.Delay(100);
                if (setBackMs > 0)
                {
                    Assert.That(FillPosts(rig).Count, Is.EqualTo(1), "not sent again");
                    Assert.That(read.Stale, Is.False);
                    Assert.That(await rig.Store.GetAsync(FillsKey(rig)), Is.Null);
                }
                else
                {
                    Assert.That(FillPosts(rig).Count, Is.EqualTo(2), "control: replayed");
                    Assert.That(read.Stale, Is.True);
                }
                server.Hold.TrySetResult(true);
                try { await fill; } catch (KrtuworksException) { /* the first send's own end is not the question here */ }
                await a.ShutdownAsync();
                await b.ShutdownAsync();
            }
        }

        [Test]
        public async Task TwoClientsSharingAStoreFillTheSameSlotFromOneSnapshotWithDifferentItems_OneRequestIdReachesTheServerUntilTheFirstEnds_ControlSameItemJoinsAndAnotherSlotIsIndependent()
        {
            foreach (var mode in new[] { "different", "same", "other-slot" })
            {
                var rig = new Rig();
                var server = new HungFill(rig);
                rig.Server.On("POST", "/v1/me/economy/slots/2/fill", call => FakeServer.Ok(new JObject
                {
                    ["slot"] = FilledAt(2, (string)call.Json!["itemKey"]!, (string)call.Json!["emptyVersion"]!),
                    ["wallet"] = new JObject { ["currency"] = "token", ["balance"] = "60" },
                    ["instanceId"] = "0193a000-0000-7000-8000-0000000000a2", ["replayed"] = false,
                }));
                var (a, b) = await server.Launch();
                var first = a.Economy.FillSlotAsync(1, "speed");
                var second = b.Economy.FillSlotAsync(mode == "other-slot" ? 2 : 1, mode == "same" ? "speed" : "shield");
                await Task.Delay(150);
                var ids = FillPosts(rig).Select(c => (string)c.Json!["requestId"]!).Distinct().ToList();
                var record = JArray.Parse(await rig.Store.GetAsync(FillsKey(rig)) ?? "[]");
                Assert.That(ids.Count, Is.EqualTo(1), "one request id for slot 1 while the first is not terminal");
                if (mode == "other-slot")
                {
                    Assert.That(rig.Server.Calls.Count(c => c.Method == "POST" && c.Path == "/v1/me/economy/slots/2/fill"), Is.EqualTo(1), "control: the other slot is not blocked");
                    Assert.That(record.Count, Is.EqualTo(1));
                }
                else
                {
                    Assert.That(record.Count, Is.EqualTo(1));
                    Assert.That((string?)record[0]["requestId"], Is.EqualTo(ids[0]), "the first record is kept");
                }
                server.Hold.TrySetResult(true);
                try { await first; } catch (KrtuworksException) { /* only the stored record matters here */ }
                try { await second; } catch (KrtuworksException) { /* only the stored record matters here */ }
                var all = FillPosts(rig).Select(c => (string)c.Json!["requestId"]!).Distinct().Count();
                Assert.That(all, Is.EqualTo(mode == "different" ? 2 : 1), mode == "different" ? "the second item goes only after the first ended" : "joined");
                Assert.That(await rig.Store.GetAsync(FillsKey(rig)), Is.Null);
                await a.ShutdownAsync();
                await b.ShutdownAsync();
            }
        }

        // ── Buying and using items ────────────────────────────────────────────

        /// <summary>The server's side of the item writes: one commit per request id, whoever sends it and however often; the n-th answers can be lost after the commit.</summary>
        sealed class ItemShop
        {
            internal string Balance = "100";
            internal long Count;
            internal int LoseBuyAnswers;
            internal readonly Dictionary<string, JObject> Bought = new Dictionary<string, JObject>();
            internal readonly Dictionary<string, JObject> Used = new Dictionary<string, JObject>();

            internal ItemShop(Rig rig)
            {
                rig.Server.On("GET", "/v1/me/economy", _ =>
                {
                    var inventory = Rig.Inventory(Balance);
                    inventory["stacks"] = Count > 0 ? new JArray(new JObject { ["item"] = "potion", ["count"] = Count }) : new JArray();
                    return FakeServer.Ok(inventory);
                });
                rig.Server.On("POST", "/v1/me/economy/items/potion/buy", call =>
                {
                    var id = (string)call.Json!["requestId"]!;
                    JObject answer;
                    if (Bought.TryGetValue(id, out var earlier)) answer = new JObject(earlier) { ["replayed"] = true };
                    else
                    {
                        var qty = (int?)call.Json["qty"] ?? 1;
                        Count += qty;
                        Balance = (decimal.Parse(Balance, System.Globalization.CultureInfo.InvariantCulture) - 10 * qty).ToString(System.Globalization.CultureInfo.InvariantCulture);
                        answer = new JObject { ["item"] = "potion", ["qty"] = qty, ["wallet"] = new JObject { ["currency"] = "coin", ["balance"] = Balance }, ["count"] = Count, ["replayed"] = false };
                        Bought[id] = answer;
                    }
                    if (LoseBuyAnswers-- > 0) throw new KrtuworksException("network_error", "No answer: the connection dropped");
                    return FakeServer.Ok(answer);
                });
                rig.Server.On("POST", "/v1/me/economy/items/potion/consume", call =>
                {
                    var id = (string)call.Json!["requestId"]!;
                    if (Used.TryGetValue(id, out var earlier)) return FakeServer.Ok(new JObject(earlier) { ["replayed"] = true });
                    Count -= (int)call.Json["qty"]!;
                    var answer = new JObject { ["item"] = "potion", ["consumed"] = (int)call.Json["qty"]!, ["count"] = Count, ["replayed"] = false };
                    Used[id] = answer;
                    return FakeServer.Ok(answer);
                });
                rig.Server.On("POST", "/v1/me/economy/items/gem/buy", _ => new Reply { Status = 422, Json = new JObject { ["error"] = new JObject { ["code"] = "item_not_for_sale", ["message"] = "x" } } });
            }
        }

        [Test]
        public async Task BuyingAnItemSendsTheQuantityAndARequestIdOfItsOwn_AndAnswersTheWalletAndTheCount()
        {
            var rig = new Rig();
            var shop = new ItemShop(rig);
            var krtu = await rig.Launch();
            var one = await krtu.Economy.BuyItemAsync("potion");
            Assert.That(one.Item, Is.EqualTo("potion"));
            Assert.That(one.Qty, Is.EqualTo(1));
            Assert.That(one.Wallet!.Currency, Is.EqualTo("coin"));
            Assert.That(one.Wallet.Balance, Is.EqualTo("90"));
            Assert.That(one.Count, Is.EqualTo(1));
            Assert.That(one.Replayed, Is.False);
            var three = await krtu.Economy.BuyItemAsync("potion", 3);
            Assert.That(three.Qty, Is.EqualTo(3));
            Assert.That(three.Count, Is.EqualTo(4));
            var posts = rig.Server.Calls.Where(c => c.Method == "POST" && c.Path == "/v1/me/economy/items/potion/buy").ToList();
            Assert.That(posts[0].Json!.Properties().Select(p => p.Name), Is.EqualTo(new[] { "requestId" }), "no quantity is left out of the body");
            Assert.That((int?)posts[1].Json!["qty"], Is.EqualTo(3));
            Assert.That(Guid.TryParse((string?)posts[0].Json!["requestId"], out _), Is.True);
            Assert.That((string?)posts[0].Json!["requestId"], Is.Not.EqualTo((string?)posts[1].Json!["requestId"]), "every call has a request id of its own");
            Assert.That(shop.Bought.Count, Is.EqualTo(2));
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task ABuyWhoseAnswerWasLostIsSentAgainWithTheSameRequestId_AndChargedOnce()
        {
            var rig = new Rig { FastFillWaits = true };
            var shop = new ItemShop(rig) { LoseBuyAnswers = 1 };
            var krtu = await rig.Launch();
            var result = await krtu.Economy.BuyItemAsync("potion", 2);
            var posts = rig.Server.Calls.Where(c => c.Method == "POST" && c.Path == "/v1/me/economy/items/potion/buy").ToList();
            Assert.That(posts.Count, Is.EqualTo(2));
            Assert.That((string?)posts[0].Json!["requestId"], Is.EqualTo((string?)posts[1].Json!["requestId"]));
            Assert.That(result.Replayed, Is.True);
            Assert.That(result.Wallet!.Balance, Is.EqualTo("80"), "charged once for two potions");
            Assert.That(result.Count, Is.EqualTo(2));
            Assert.That(shop.Bought.Count, Is.EqualTo(1));
            await krtu.ShutdownAsync();

            // control: a call whose answer came is one send
            var clean = new Rig();
            new ItemShop(clean);
            var other = await clean.Launch();
            await other.Economy.BuyItemAsync("potion");
            Assert.That(clean.Server.Calls.Count(c => c.Method == "POST" && c.Path == "/v1/me/economy/items/potion/buy"), Is.EqualTo(1));
            await other.ShutdownAsync();
        }

        [Test]
        public async Task ABuyThatNeverGetsAnAnswerEndsWithTheErrorAfterTheRepeats_AllWithOneRequestId()
        {
            var rig = new Rig { FastFillWaits = true };
            new ItemShop(rig) { LoseBuyAnswers = 100 };
            var krtu = await rig.Launch();
            var err = await Refused(() => krtu.Economy.BuyItemAsync("potion"));
            Assert.That(err.Code, Is.EqualTo("network_error"));
            var ids = rig.Server.Calls.Where(c => c.Path == "/v1/me/economy/items/potion/buy").Select(c => (string?)c.Json!["requestId"]).ToList();
            Assert.That(ids.Count, Is.EqualTo(1 + EconomyItems.TradeRetryWaitsMs.Length));
            Assert.That(ids.Distinct().Count(), Is.EqualTo(1));
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task ARefusedBuyIsFinal_NoSecondSendAndTheServersCodeReachesTheGame()
        {
            var rig = new Rig { FastFillWaits = true };
            new ItemShop(rig);
            var krtu = await rig.Launch();
            var err = await Refused(() => krtu.Economy.BuyItemAsync("gem"));
            Assert.That(err.Code, Is.EqualTo("item_not_for_sale"));
            Assert.That(rig.Server.Count("POST", "/v1/me/economy/items/gem/buy"), Is.EqualTo(1));
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task ConsumingSendsTheQuantityAndARequestId_AndAnswersTheCountLeft()
        {
            var rig = new Rig();
            new ItemShop(rig);
            var krtu = await rig.Launch();
            await krtu.Economy.BuyItemAsync("potion", 5);
            var used = await krtu.Economy.ConsumeAsync("potion", 2);
            Assert.That(used.Item, Is.EqualTo("potion"));
            Assert.That(used.Consumed, Is.EqualTo(2));
            Assert.That(used.Count, Is.EqualTo(3));
            Assert.That(used.Replayed, Is.False);
            var post = rig.Server.Calls.Single(c => c.Path == "/v1/me/economy/items/potion/consume");
            Assert.That(post.Json!.Properties().Select(p => p.Name).OrderBy(n => n), Is.EqualTo(new[] { "qty", "requestId" }));
            Assert.That((int?)post.Json["qty"], Is.EqualTo(2));
            Assert.That(Guid.TryParse((string?)post.Json["requestId"], out _), Is.True);
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task AQuantityBelowOneIsRefusedOnTheDeviceAndNothingIsSent_Control1IsSent()
        {
            var rig = new Rig();
            new ItemShop(rig);
            var krtu = await rig.Launch();
            await AsyncAssert.ThrowsAsync<ArgumentOutOfRangeException>(() => krtu.Economy.BuyItemAsync("potion", 0));
            await AsyncAssert.ThrowsAsync<ArgumentOutOfRangeException>(() => krtu.Economy.ConsumeAsync("potion", 0));
            await AsyncAssert.ThrowsAsync<ArgumentOutOfRangeException>(() => krtu.Economy.ConsumeAsync("potion", -1));
            Assert.That(rig.Server.Calls.Count(c => c.Path.StartsWith("/v1/me/economy/items/")), Is.EqualTo(0));
            await krtu.Economy.ConsumeAsync("potion", 1);
            Assert.That(rig.Server.Calls.Count(c => c.Path.StartsWith("/v1/me/economy/items/")), Is.EqualTo(1));
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task TheInventoryParsesStacks_AndANegativeBalanceStaysTheTextTheServerSent()
        {
            var rig = new Rig();
            var shop = new ItemShop(rig) { Balance = "-12.50", Count = 3 };
            var krtu = await rig.Launch();
            var inventory = await krtu.Economy.GetInventoryAsync();
            Assert.That(inventory.Stacks.Count, Is.EqualTo(1));
            Assert.That(inventory.Stacks[0].Item, Is.EqualTo("potion"));
            Assert.That(inventory.Stacks[0].Count, Is.EqualTo(3));
            Assert.That(inventory.Wallets[0].Balance, Is.EqualTo("-12.50"));
            Assert.That((await krtu.Economy.GetKeptInventoryAsync())!.Wallets[0].Balance, Is.EqualTo("-12.50"));
            shop.Balance = "-0.000000000000000001";
            shop.Count = 0;
            var small = await krtu.Economy.GetInventoryAsync();
            Assert.That(small.Wallets[0].Balance, Is.EqualTo("-0.000000000000000001"));
            Assert.That(small.Stacks, Is.Empty, "control: no count, no stack");
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task ABuyThatOverdrawsAnswersTheNegativeBalanceAsText()
        {
            var rig = new Rig();
            new ItemShop(rig) { Balance = "5" };
            var krtu = await rig.Launch();
            Assert.That((await krtu.Economy.BuyItemAsync("potion")).Wallet!.Balance, Is.EqualTo("-5"));
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task AfterABuyTheKeptInventoryIsReadAgain_NoCopyKeptNoRead()
        {
            var rig = new Rig();
            new ItemShop(rig);
            var krtu = await rig.Launch();
            var heard = new List<(string Balance, int Stacks)>();
            krtu.Economy.Changed += inventory => heard.Add((inventory.Wallets[0].Balance, inventory.Stacks.Count));
            await krtu.Economy.BuyItemAsync("potion");
            Assert.That(rig.Server.Count("GET", "/v1/me/economy"), Is.EqualTo(0), "without a kept copy there is nothing to refresh");
            await krtu.Economy.GetInventoryAsync();
            Assert.That(rig.Server.Count("GET", "/v1/me/economy"), Is.EqualTo(1));
            await krtu.Economy.BuyItemAsync("potion");
            Assert.That(rig.Server.Count("GET", "/v1/me/economy"), Is.EqualTo(2));
            Assert.That(heard.Last(), Is.EqualTo(("80", 1)));
            await krtu.ShutdownAsync();
        }

        [Test]
        public void PurchasesIsAModuleSwitchAsOnTheServer() => Assert.That(RemoteConfig.Modules, Does.Contain("purchases"));
    }
}
