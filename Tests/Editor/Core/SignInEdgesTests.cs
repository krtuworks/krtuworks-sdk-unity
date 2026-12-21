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
    /// <summary>The edges of signing in and out: the terms are never made up, two processes on one store, a spent code never loses its tokens, a sign-out never ends a newer session.</summary>
    public class SignInEdgesTests
    {
        const string Terms = "TERMS:v1 PRIVACY:v2";
        const string Guest = "pw_guest_aaaaaaaaaaaa";
        const string X = "pw_acct_xxxxxxxxxxxx";
        const string A = "pw_acct_aaaaaaaaaaaa";
        const string Back = "http://127.0.0.1:5555/callback";
        const string Prefix = "krtu:buried.test.native:";
        const string KeyName = Prefix + "deviceKey";
        const string MetaName = Prefix + "meta";
        const string TokensName = Prefix + "tokens";
        const string LockName = Prefix + "identity";

        /// <summary>A store that can refuse the next write of the meta record.</summary>
        sealed class MetaFaultStore : ISecretStore
        {
            internal readonly MemoryStore Inner = new MemoryStore();
            /// <summary>The meta write to refuse: 1 is the next one, 2 the one after it, 0 none.</summary>
            internal int RefuseMetaWrite;
            internal Func<string, bool> RefuseDelete = _ => false;

            public Task<string?> GetAsync(string key) => Inner.GetAsync(key);
            public Task<IReadOnlyList<string>> KeysAsync(string prefix) => Inner.KeysAsync(prefix);

            public Task SetAsync(string key, string value)
            {
                if (RefuseMetaWrite > 0 && key == MetaName && --RefuseMetaWrite == 0) throw new InvalidOperationException("the store refused once");
                return Inner.SetAsync(key, value);
            }

            public Task DeleteAsync(string key)
            {
                if (RefuseDelete(key)) throw new InvalidOperationException("the store refused");
                return Inner.DeleteAsync(key);
            }
        }

        /// <summary>A server where a refresh or a revocation acts on a whole grant (one per player), and the code exchange answers for the account the test names.</summary>
        sealed class Rig
        {
            internal readonly FakeServer Server = new FakeServer();
            internal readonly ISecretStore Store;
            internal readonly Dictionary<string, string> GrantOfToken = new Dictionary<string, string>();
            internal readonly HashSet<string> RevokedGrants = new HashSet<string>();
            internal string AccountSubject = A;
            internal string? Nonce;

            internal Rig(ISecretStore? store = null)
            {
                Store = store ?? new MemoryStore();
                Server.GuestRoutes(Guest);
                Server.ConfigRoute(new JObject());
                Server.On("POST", "/v1/me/merge-check", _ => FakeServer.Ok(new JObject { ["confirmed"] = false }));
                var original = Server.RouteFor("POST", "/oidc/token");
                Server.OnAsync("POST", "/oidc/token", async call =>
                {
                    var grant = call.Field("grant_type");
                    JObject Answer(string sub, JObject? id = null)
                    {
                        var answer = FakeServer.TokenAnswer(sub, id);
                        GrantOfToken[(string)answer["refresh_token"]!] = $"grant:{sub}";
                        return answer;
                    }
                    if (grant == "authorization_code") return FakeServer.Ok(Answer(AccountSubject, new JObject { ["nonce"] = Nonce, ["preferred_username"] = "x" }));
                    if (grant == "refresh_token")
                    {
                        var owner = GrantOfToken.TryGetValue(call.Field("refresh_token") ?? "", out var g) ? g : null;
                        if (owner != null && RevokedGrants.Contains(owner)) return FakeServer.OAuthError("invalid_grant", "grant request is invalid");
                        return FakeServer.Ok(Answer(owner?.Substring("grant:".Length) ?? Guest));
                    }
                    var reply = await original(call);
                    if (reply.Json is JObject json && json["refresh_token"] != null) GrantOfToken[(string)json["refresh_token"]!] = $"grant:{Guest}";
                    return reply;
                });
                Server.On("POST", "/oidc/token/revocation", call =>
                {
                    if (GrantOfToken.TryGetValue(call.Field("token") ?? "", out var owner)) RevokedGrants.Add(owner);
                    return new Reply { Status = 200 };
                });
            }

            internal Identity NewIdentity(ISecretStore? store = null)
            {
                var shared = store ?? Store;
                return new Identity(Resolved.From(Server.Options(null, null, o => { o.Store = (IKrtuStore)shared; o.Secrets = shared; })), (IKrtuStore)shared, shared, Server, new Clock(), null);
            }

            internal async Task ComeBack(Identity identity, string subject, bool carry)
            {
                var url = await identity.BeginSignInAsync(Back, carry);
                var q = new Uri(url).Query.TrimStart('?').Split('&').Select(p => p.Split('=')).ToDictionary(p => p[0], p => Uri.UnescapeDataString(p[1]));
                AccountSubject = subject;
                Nonce = q["nonce"];
                await identity.CompleteSignInAsync($"{Back}?code=c&state={q["state"]}");
            }
        }

        static async Task Throws(Func<Task> work, string code)
        {
            var e = await AsyncAssert.ThrowsAsync<KrtuworksException>(work);
            Assert.That(e.Code, Is.EqualTo(code), e.Message);
        }

        static async Task<List<string>> WaitingAsync(ISecretStore store) => (await Json.Get<IdentityMeta>(store, MetaName))?.WaitingOwners ?? new List<string>();

        [Test]
        public async Task ABirthDateWithoutTheTermsTheGameShowedIsRefusedAndMakesNoGrant_ControlWithTheTermsOneGrantCarriesBoth()
        {
            var rig = new Rig();
            var identity = rig.NewIdentity();
            await Throws(() => identity.SignInAsGuestAsync("2000-01-01", null, false), "birth_date_required");
            Assert.That(rig.Server.Count("POST", "/oidc/token"), Is.Zero, "no grant call");
            Assert.That(identity.Player, Is.Null);
            Assert.That(await rig.Store.GetAsync(MetaName), Is.Null, "nothing is kept as if the player had accepted");
            await identity.SignInAsGuestAsync("2000-01-01", Terms, false);
            var grants = rig.Server.Calls.Where(c => c.Path == "/oidc/token" && c.Field("grant_type") == Identity.DeviceKeyGrant).ToList();
            Assert.That(grants.Count, Is.EqualTo(1), "one grant");
            Assert.That(grants[0].Field("birth_date"), Is.EqualTo("2000-01-01"));
            Assert.That(grants[0].Field("accepted_terms"), Is.EqualTo(Terms));
        }

        [Test]
        public async Task ALateAccountDeletedWhileThisInstanceStillPlaysTheDeletedPlayerErasesThatPlayerEndsItHereAndFollowsTheStore_ControlThePlayerWhoPlaysNowStays()
        {
            var rig = new Rig();
            var store = (MemoryStore)rig.Store;
            var krtu = await KrtuworksClient.InitializeAsync(rig.Server.Options(store));
            await krtu.SignInAsGuestAsync("2000-01-01", Terms);
            await krtu.ReadyAsync();
            await store.SetAsync($"{Prefix}events:{Guest}", "{}");
            // Another process moved the store to X; this instance has not read it and still plays the guest.
            var stored = Newtonsoft.Json.JsonConvert.DeserializeObject<StoredTokens>((await store.GetAsync(TokensName))!)!;
            var answer = FakeServer.TokenAnswer(X);
            stored.Subject = X;
            stored.AccessToken = (string)answer["access_token"]!;
            stored.RefreshToken = (string)answer["refresh_token"]!;
            await store.SetAsync(TokensName, Newtonsoft.Json.JsonConvert.SerializeObject(stored));
            Assert.That(krtu.Player?.Subject, Is.EqualTo(Guest), "memory still holds the deleted player");
            var heard = new List<(string Type, string? Subject)>();
            krtu.IdentityChanged += c => heard.Add((c.Type, c.PreviousSubject));
            var services = typeof(KrtuworksClient).GetField("s", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(krtu)!;
            var identity = (Identity)services.GetType().GetField("Identity", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(services)!;
            await identity.MarkDeletedAsync(Guest);
            await krtu.ReadyAsync();
            Assert.That(await store.KeysAsync($"{Prefix}events:{Guest}"), Is.Empty, "the deleted player's data is erased");
            Assert.That((await Json.Get<StoredTokens>(store, TokensName))?.Subject, Is.EqualTo(X), "the other player's identity stays");
            Assert.That(heard.Where(h => h.Type == "signed_out").ToList(), Is.EqualTo(new[] { ("signed_out", (string?)Guest) }), "the game is told the player is gone");
            Assert.That(krtu.Player?.Subject, Is.EqualTo(X), "the instance follows the store");
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task AGuestCarriedByAProcessThatStillHoldsItWaitsForTheMergeCheckThoughAnotherProcessSignedInMeanwhile_ControlASignInThatDidNotCarryItLeavesTheListEmpty()
        {
            foreach (var carry in new[] { true, false })
            {
                var rig = new Rig();
                var tab1 = rig.NewIdentity();
                await tab1.SignInAsGuestAsync("2000-01-01", Terms, false);
                var tab2 = rig.NewIdentity();
                await tab2.LoadAsync();
                Assert.That(tab2.Player?.Subject, Is.EqualTo(Guest));
                await rig.ComeBack(tab2, X, false);
                Assert.That(tab1.Player?.Subject, Is.EqualTo(Guest));
                await rig.ComeBack(tab1, A, carry);
                Assert.That(await WaitingAsync(rig.Store), carry ? Is.EqualTo(new[] { Guest }) : Is.Empty, carry ? "the carried guest waits" : "nothing waits");
            }
        }

        [Test]
        public async Task ASignInWhoseProofIsByTheKeyOfAnotherGuestThanTheOneStartsNothing_ControlTheKeyOfTheGuestPlayingStarts()
        {
            var rig = new Rig();
            var identity = rig.NewIdentity();
            await identity.SignInAsGuestAsync("2000-01-01", Terms, false);
            Assert.That(await identity.BeginSignInAsync(Back, true), Does.Contain("krtu_guest="), "control: the key of the guest playing");
            var key = (await Json.Get<DeviceKey>(rig.Store, KeyName))!;
            key.Subject = "pw_guest_otherrrrrrrr";
            await Json.Put(rig.Store, KeyName, key);
            await Throws(() => identity.BeginSignInAsync(Back, true), "context_changed");
        }

        [Test]
        public async Task AGuestProofThatFailsInAnyWayStopsTheSignInWithGuestCarryFailed_ControlNotCarryingTheGuestNeedsNoProof()
        {
            var rig = new Rig();
            var identity = rig.NewIdentity();
            await identity.SignInAsGuestAsync("2000-01-01", Terms, false);
            rig.Server.On("POST", "/oidc/device-key/challenge", _ => throw new InvalidOperationException("the platform could not sign"));
            await Throws(() => identity.BeginSignInAsync(Back, true), "guest_carry_failed");
            Assert.That(await identity.BeginSignInAsync(Back, false), Does.Contain("/oidc/auth"));
        }

        [Test]
        public async Task ASignInWhoseMetaRecordTheStoreRefusesAfterTheCodeWasSpentStillKeepsTheAccountTokensAndOwesTheWaitingGuest_ControlAStoreThatWorksRecordsIt()
        {
            foreach (var refuses in new[] { true, false })
            {
                var store = new MetaFaultStore();
                var rig = new Rig(store);
                var identity = rig.NewIdentity();
                await identity.SignInAsGuestAsync("2000-01-01", Terms, false);
                var url = await identity.BeginSignInAsync(Back, true);
                var q = new Uri(url).Query.TrimStart('?').Split('&').Select(p => p.Split('=')).ToDictionary(p => p[0], p => Uri.UnescapeDataString(p[1]));
                rig.AccountSubject = A;
                rig.Nonce = q["nonce"];
                store.RefuseMetaWrite = refuses ? 1 : 0;
                var player = await identity.CompleteSignInAsync($"{Back}?code=c&state={q["state"]}");
                Assert.That(player.Subject, Is.EqualTo(A));
                Assert.That((await Json.Get<StoredTokens>(store, TokensName))?.Subject, Is.EqualTo(A), "the account tokens are stored");
                Assert.That((await identity.MetaAsync()).WaitingOwners, Is.EqualTo(new[] { Guest }), refuses ? "the guest is owed to the list" : "the guest waits");
                Assert.That((await identity.MetaAsync()).SignedOutByPlayer, Is.False);
            }
        }

        [Test]
        public async Task ADeviceLinkApprovalAndAPlatformSignInWhoseMetaRecordTheStoreRefusesKeepTheirTokens_ControlAStoreThatWorksDoes()
        {
            foreach (var kind in new[] { "device link", "platform identity" })
                foreach (var refuses in new[] { true, false })
                {
                    var store = new MetaFaultStore();
                    var rig = new Rig(store);
                    rig.Server.On("POST", "/v1/device/authorize", _ => FakeServer.Ok(new JObject { ["device_code"] = "dc", ["user_code"] = "UC", ["verification_uri"] = "https://id.krtuworks.com/link", ["expires_in"] = 600, ["interval"] = 1 }));
                    rig.Server.On("POST", "/v1/device/token", _ => FakeServer.Ok(FakeServer.TokenAnswer("pw_console_cccccccc", new JObject { ["preferred_username"] = "tuna" })));
                    var original = rig.Server.RouteFor("POST", "/oidc/token");
                    rig.Server.OnAsync("POST", "/oidc/token", call => call.Field("grant_type") == "urn:krtuworks:params:oauth:grant-type:platform-identity" ? Task.FromResult(FakeServer.Ok(FakeServer.TokenAnswer("pw_console_cccccccc", new JObject { ["preferred_username"] = "tuna" }))) : original(call));
                    var identity = rig.NewIdentity(store);
                    Player player;
                    if (kind == "device link")
                    {
                        var link = await identity.StartDeviceLinkAsync(null);
                        store.RefuseMetaWrite = refuses ? 1 : 0;
                        player = await identity.FinishDeviceLinkAsync(link, CancellationToken.None);
                    }
                    else
                    {
                        store.RefuseMetaWrite = refuses ? 2 : 0;
                        player = await identity.SignInWithPlatformAsync("GAME_CENTER", new JObject { ["id"] = "p" });
                    }
                    Assert.That(player.Subject, Is.EqualTo("pw_console_cccccccc"), $"{kind} {refuses}");
                    Assert.That((await Json.Get<StoredTokens>(store, TokensName))?.Subject, Is.EqualTo("pw_console_cccccccc"), $"{kind} {refuses}: the tokens are stored");
                }
        }

        [Test]
        public async Task ASignOutWhoseFlushOverlapsANewSignInOfTheSamePlayerDoesNotRevokeTheGrantTheNewSessionLivesOn_ControlASignInOfAnotherPlayerAndAPlainSignOutRevoke()
        {
            foreach (var order in new[] { "same", "other", "alone" })
            {
                var rig = new Rig();
                var identity = rig.NewIdentity();
                await identity.SignInAsGuestAsync("2000-01-01", Terms, false);
                var ticket = await identity.BeginSignOutAsync();
                if (order != "alone") await rig.ComeBack(identity, order == "same" ? Guest : A, false);
                await identity.FinishSignOutAsync(ticket);
                Assert.That(rig.Server.Count("POST", "/oidc/token/revocation"), Is.EqualTo(order == "same" ? 0 : 1), $"{order}: revocations");
                if (order != "alone")
                {
                    await identity.AccessTokenAsync(true);
                    Assert.That(identity.Player?.Subject, Is.EqualTo(order == "same" ? Guest : A), $"{order}: the new session lives on its next call");
                }
            }
        }

        sealed class ScriptedHost : IUiHost
        {
            readonly Queue<Func<UiAnswer>> replies;
            internal readonly List<UiScreenKind> Shown = new List<UiScreenKind>();

            internal ScriptedHost(params Func<UiAnswer>[] replies) => this.replies = new Queue<Func<UiAnswer>>(replies);

            sealed class Dialog : IUiDialog
            {
                internal readonly UiAnswerQueue Answers = new UiAnswerQueue();
                public Task<UiAnswer> NextAnswerAsync() => Answers.NextAsync();
                public void Update(UiScreen screen) { }
                public void Close() => Answers.Close();
            }

            sealed class Reminder : IUiReminder
            {
                public Task<UiReminderAnswer> Answer => new TaskCompletionSource<UiReminderAnswer>().Task;
                public void Close() { }
            }

            public IUiDialog Show(UiScreen screen)
            {
                Shown.Add(screen.Kind);
                var dialog = new Dialog();
                dialog.Answers.Post(replies.Count > 0 ? replies.Dequeue()() : UiAnswer.Continue);
                return dialog;
            }

            public IUiReminder Remind() => new Reminder();
        }

        [Test]
        public async Task TheReadyMadeGuestScreenEndsInAScreenWhenTheStoreRefusesToStartOver_ControlAStoreThatWorksStartsOver()
        {
            foreach (var refuses in new[] { true, false })
            {
                var store = new MetaFaultStore();
                var rig = new Rig(store);
                var krtu = await KrtuworksClient.InitializeAsync(rig.Server.Options(null, null, o => { o.Store = store; o.Secrets = store; }));
                await krtu.SignInAsGuestAsync("2000-01-01", Terms);
                await krtu.SignOutAsync();
                var original = rig.Server.RouteFor("POST", "/oidc/token");
                var refuse = true;
                rig.Server.OnAsync("POST", "/oidc/token", call => refuse ? Task.FromResult(FakeServer.OAuthError("invalid_grant", "device_key_revoked")) : original(call));
                var host = new ScriptedHost(
                    () =>
                    {
                        if (refuses) store.RefuseDelete = key => key == KeyName;
                        return UiAnswer.StartOver;
                    },
                    () =>
                    {
                        refuse = false;
                        return UiAnswer.Birth(2000, 1, 1, true);
                    });
                var ui = new KrtuworksUi(krtu, host, new KrtuworksUiOptions { Locale = "en", OpenUrl = _ => { }, Now = () => new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero), PlatformSaveConflicts = false });
                var result = await ui.EnsurePlayerAsync();
                Assert.That(result.Outcome, Is.EqualTo(refuses ? UiOutcome.Offline : UiOutcome.SignedIn), $"refuses {refuses}");
                Assert.That(host.Shown, Is.EqualTo(refuses ? new[] { UiScreenKind.Error, UiScreenKind.Error } : new[] { UiScreenKind.Error, UiScreenKind.Age }), $"refuses {refuses}: screens");
                await krtu.ShutdownAsync();
            }
        }

        static async Task BackgroundGuestLosesTo(Func<Rig, Identity, Task> signIn, string kind)
        {
            foreach (var played in new[] { true, false })
            {
                var rig = new Rig();
                rig.Server.On("POST", "/v1/device/authorize", _ => FakeServer.Ok(new JObject { ["device_code"] = "dc", ["user_code"] = "UC", ["verification_uri"] = "https://id.krtuworks.com/link", ["expires_in"] = 600, ["interval"] = 1 }));
                var original = rig.Server.RouteFor("POST", "/oidc/token");
                rig.Server.OnAsync("POST", "/oidc/token", call => call.Field("grant_type") == "urn:krtuworks:params:oauth:grant-type:platform-identity" ? Task.FromResult(FakeServer.Ok(FakeServer.TokenAnswer(A, new JObject { ["preferred_username"] = "tuna" }))) : original(call));
                var gate = new TaskCompletionSource<bool>();
                var first = true;
                rig.Server.OnAsync("POST", "/oidc/device-key/challenge", async _ =>
                {
                    if (first)
                    {
                        first = false;
                        await gate.Task;
                    }
                    return FakeServer.Ok(new JObject { ["nonce"] = new string('n', 43), ["expires_in"] = 60 });
                });
                var identity = rig.NewIdentity();
                var guest = identity.SignInAsGuestAsync("2000-01-01", Terms, false);
                await Task.Delay(50);
                Task? other = played ? signIn(rig, identity) : null;
                await Task.Delay(50);
                gate.SetResult(true);
                if (played)
                {
                    await Throws(() => guest, "context_changed");
                    await other!;
                    Assert.That(identity.Player?.Subject, Is.Not.EqualTo(Guest), $"{kind}: the guest is not used");
                }
                else
                {
                    Assert.That((await guest).Subject, Is.EqualTo(Guest), $"{kind} control: with no sign-in the guest plays");
                }
            }
        }

        [Test]
        public Task ADeviceLinkThePlayerStartsWhileTheBackgroundGuestGrantHoldsTheLockWins_TheGuestIsNotUsed() =>
            BackgroundGuestLosesTo(async (_, identity) => { await identity.StartDeviceLinkAsync(null); }, "device link");

        [Test]
        public Task APlatformSignInThePlayerStartsWhileTheBackgroundGuestGrantHoldsTheLockWins_TheGuestIsNotUsed() =>
            BackgroundGuestLosesTo((_, identity) => identity.SignInWithPlatformAsync("GAME_CENTER", new JObject { ["id"] = "p" }), "platform identity");

        [Test]
        public async Task TheEpochMovesWhileTheGuestCallWaitsForTheLock_TheGuestIsNotUsedAndTheTypedAnswersSurvive_ControlNoMoveMakesTheGuest()
        {
            foreach (var move in new[] { true, false })
            {
                var rig = new Rig();
                var identity = rig.NewIdentity();
                var holder = await Locks.InProcess(LockName);
                var guest = identity.SignInAsGuestAsync("2000-01-01", Terms, false);
                await Task.Delay(50);
                if (move) await rig.Store.SetAsync(MetaName, Json.Write(new IdentityMeta { Epoch = 7 }));
                holder.Dispose();
                if (move)
                {
                    await Throws(() => guest, "context_changed");
                    Assert.That(identity.Player, Is.Null, "the guest is not used");
                    var kept = (await Json.Get<IdentityMeta>(rig.Store, MetaName))?.GuestRequest;
                    Assert.That(kept?.BirthDate, Is.EqualTo("2000-01-01"), "the answers survive");
                    Assert.That(kept?.AcceptedTerms, Is.EqualTo(Terms));
                }
                else
                {
                    Assert.That((await guest).Subject, Is.EqualTo(Guest));
                }
            }
        }

        [Test]
        public async Task ADeletedGuestWhoseKeyNeverLearnedItsSubjectIsToldToTheGameOnceWithoutASubject()
        {
            var rig = new Rig();
            var identity = rig.NewIdentity();
            var heard = new List<(string? Reason, string? Subject)>();
            identity.Changed += c => { if (c.Type == "signed_out") heard.Add((c.Reason, c.PreviousSubject)); };
            rig.Server.On("POST", "/oidc/token", _ => FakeServer.OAuthError("invalid_grant", "account_deleted"));
            await AsyncAssert.ThrowsAsync<KrtuworksException>(() => identity.SignInAsGuestAsync("2000-01-01", Terms, false));
            Assert.That(heard, Is.EqualTo(new[] { ((string?)"account_deleted", (string?)null) }));
        }

        [Test]
        public async Task ADeletedAccountThatWaitsForAMergeCheckLeavesTheWaitingListWithItsData_ControlAnotherWaitingOwnerStays()
        {
            var rig = new Rig();
            var identity = rig.NewIdentity();
            await identity.SignInAsGuestAsync("2000-01-01", Terms, false);
            await rig.ComeBack(identity, A, true);
            await rig.Store.SetAsync(MetaName, Json.Write(new IdentityMeta { WaitingOwners = new List<string> { Guest, "pw_guest_second00000" } }));
            Assert.That(await identity.ReleaseAsync(Guest), Is.True);
            Assert.That(await WaitingAsync(rig.Store), Is.EqualTo(new[] { "pw_guest_second00000" }));
        }
    }
}
