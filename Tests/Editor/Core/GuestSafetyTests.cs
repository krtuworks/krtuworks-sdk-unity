#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Krtuworks.Internal;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace Krtuworks.Tests
{
    /// <summary>
    /// A guest keeps the key that is the only way back to it: sign-ins that did not carry it never make it wait for a merge, a start-over about a key
    /// someone opened since is refused, and the grant, the sign-in and the terms screen decide in the order the player acted.
    /// </summary>
    public class GuestSafetyTests
    {
        const string Terms = "TERMS:v1 PRIVACY:v2";
        const string Guest = "pw_guest_aaaaaaaaaaaa";
        const string Other = "pw_other_bbbbbbbbbbbb";
        const string Account = "pw_acct_bbbbbbbbbbbb";
        const string Back = "http://127.0.0.1:5555/callback";
        const string Prefix = "krtu:buried.test.native:";
        const string KeyName = Prefix + "deviceKey";
        const string TokensName = Prefix + "tokens";

        sealed class Rig
        {
            internal readonly FakeServer Server = new FakeServer();
            internal readonly MemoryStore Store = new MemoryStore();
            internal bool RefuseKeyOnce;
            internal bool LoseKeyAnswer;
            internal bool OmitCreated;
            internal bool MergeConfirmed;
            internal string? Nonce;
            internal string AccountSubject = Account;

            internal Rig(string guest = Guest)
            {
                Server.GuestRoutes(guest);
                Server.ConfigRoute(new JObject());
                var original = Server.RouteFor("POST", "/oidc/token");
                Server.OnAsync("POST", "/oidc/token", async call =>
                {
                    var grant = call.Field("grant_type");
                    if (grant == "authorization_code") return FakeServer.Ok(FakeServer.TokenAnswer(AccountSubject, new JObject { ["nonce"] = Nonce, ["preferred_username"] = "x" }));
                    if (grant == Identity.DeviceKeyGrant && RefuseKeyOnce)
                    {
                        RefuseKeyOnce = false;
                        return FakeServer.OAuthError("invalid_grant", "The device key proof was refused: the challenge is unknown, used or expired.");
                    }
                    var reply = await original(call);
                    if (OmitCreated && reply.Json is JObject answer) answer.Remove("created");
                    if (grant == Identity.DeviceKeyGrant && LoseKeyAnswer && reply.Status == 200)
                    {
                        LoseKeyAnswer = false;
                        return new Reply { Status = 503, Json = new JObject { ["error"] = "temporarily_unavailable" } };
                    }
                    return reply;
                });
                Server.On("POST", "/v1/me/merge-check", _ => FakeServer.Ok(new JObject { ["confirmed"] = MergeConfirmed }));
            }

            internal Identity NewIdentity(ISecretStore? store = null)
            {
                var shared = store ?? Store;
                return new Identity(Resolved.From(Server.Options(Store, null, o => { o.Store = shared; o.Secrets = shared; })), shared, shared, Server, new Clock(), null);
            }

            internal Task<KrtuworksClient> Client() => KrtuworksClient.InitializeAsync(Server.Options(Store));
        }

        static Identity IdentityOf(KrtuworksClient krtu)
        {
            var services = typeof(KrtuworksClient).GetField("s", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(krtu)!;
            return (Identity)services.GetType().GetField("Identity", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(services)!;
        }

        static async Task<Dictionary<string, string>> Begin(Rig rig, Identity identity, bool carry)
        {
            var url = await identity.BeginSignInAsync(Back, carry);
            var q = new Uri(url).Query.TrimStart('?').Split('&').Select(p => p.Split('=')).ToDictionary(p => p[0], p => Uri.UnescapeDataString(p[1]));
            rig.Nonce = q["nonce"];
            return q;
        }

        static async Task<KrtuworksException> Throws(Func<Task> work, string code)
        {
            var e = await AsyncAssert.ThrowsAsync<KrtuworksException>(work);
            Assert.That(e.Code, Is.EqualTo(code), e.Message);
            return e;
        }

        [Test]
        public async Task ASignInThatDidNotCarryTheGuestDoesNotMakeItWait_PlayingAsThatGuestAgainKeepsItsKey_ControlACarriedSignInTheServerConfirmsDropsTheKey()
        {
            foreach (var carry in new[] { false, true })
            {
                var rig = new Rig { MergeConfirmed = true };
                var krtu = await rig.Client();
                var identity = IdentityOf(krtu);
                var guest = await krtu.SignInAsGuestAsync("2000-01-01", Terms);
                await krtu.ReadyAsync();
                rig.MergeConfirmed = carry;
                var q = await Begin(rig, identity, carry);
                Assert.That(q.ContainsKey("krtu_guest"), Is.EqualTo(carry));
                await identity.CompleteSignInAsync($"{Back}?code=c&state={q["state"]}");
                await krtu.ReadyAsync();
                Assert.That(await identity.WaitingOwnersAsync(), Is.Empty, carry ? "the confirmed merge no longer waits" : "nobody waits");
                if (carry)
                {
                    Assert.That(await rig.Store.GetAsync(KeyName), Is.Null, "the merge is confirmed: the retired key goes");
                    await krtu.ShutdownAsync();
                    continue;
                }
                await krtu.SignOutAsync();
                Assert.That((await krtu.SignInAsGuestAsync()).Subject, Is.EqualTo(guest.Subject));
                await krtu.ReadyAsync();
                Assert.That(await rig.Store.GetAsync(KeyName), Is.Not.Null, "the key of the guest who plays stays");
                await krtu.ShutdownAsync();
            }
        }

        [Test]
        public async Task ACarriedGuestWaitsForTheMergeCheckUntilTheServerConfirms()
        {
            var rig = new Rig();
            var identity = rig.NewIdentity();
            var guest = await identity.SignInAsGuestAsync("2000-01-01", Terms, false);
            var q = await Begin(rig, identity, true);
            await identity.CompleteSignInAsync($"{Back}?code=c&state={q["state"]}");
            Assert.That(await identity.WaitingOwnersAsync(), Is.EqualTo(new[] { guest.Subject }));
        }

        [Test]
        public async Task AnEntryThatNamesThePlayerWhoPlaysNowIsDroppedWithoutTouchingTheKey()
        {
            var rig = new Rig();
            await rig.Store.SetAsync(Prefix + "meta", new JObject { ["epoch"] = 0, ["waitingOwners"] = new JArray(Guest) }.ToString());
            var krtu = await rig.Client();
            await krtu.SignInAsGuestAsync("2000-01-01", Terms);
            await krtu.ReadyAsync();
            Assert.That(await IdentityOf(krtu).WaitingOwnersAsync(), Is.Empty);
            Assert.That(await rig.Store.GetAsync(KeyName), Is.Not.Null);
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task AStartOverAboutAKeyAnotherClientOpenedSinceTheRefusalDropsNothing_ControlAKeyNobodyOpenedIsDropped()
        {
            foreach (var otherSignsIn in new[] { true, false })
            {
                var rig = new Rig();
                var a = rig.NewIdentity();
                var b = rig.NewIdentity();
                var g = await b.SignInAsGuestAsync("2000-01-01", Terms, false);
                await b.SignOutAsync();
                rig.RefuseKeyOnce = true;
                var refusal = await Throws(() => a.SignInAsGuestAsync(null, null, false), "device_key_refused");
                var thumbprint = (string)refusal.Details["keyThumbprint"]!;
                if (otherSignsIn) Assert.That((await b.SignInAsGuestAsync(null, null, false)).Subject, Is.EqualTo(g.Subject));
                await a.StartNewGuestAsync(thumbprint);
                if (otherSignsIn) Assert.That(await rig.Store.GetAsync(KeyName), Is.Not.Null, "the key of the guest who plays in the other client stays");
                else Assert.That(await rig.Store.GetAsync(KeyName), Is.Null, "nobody opened it: it goes");
            }
        }

        [Test]
        public async Task AStartOverWhileAGuestIsSignedInKeepsTheKey_SoDoesARetryThatOpenedTheGuestAfterTheRefusal_ControlARefusedKeyNobodyOpenedSinceGoes()
        {
            var rig = new Rig();
            var identity = rig.NewIdentity();
            await identity.SignInAsGuestAsync("2000-01-01", Terms, false);
            await identity.StartNewGuestAsync();
            Assert.That(await rig.Store.GetAsync(KeyName), Is.Not.Null, "a signed-in guest keeps its key");
            await identity.SignOutAsync();
            rig.RefuseKeyOnce = true;
            var refusal = await Throws(() => identity.SignInAsGuestAsync(null, null, false), "device_key_refused");
            var thumbprint = (string)refusal.Details["keyThumbprint"]!;
            Assert.That((await identity.SignInAsGuestAsync(null, null, false)).Kind, Is.EqualTo(PlayerKind.Guest), "the retry opens the guest");
            await identity.SignOutAsync();
            await identity.StartNewGuestAsync();
            await identity.StartNewGuestAsync(thumbprint);
            Assert.That(await rig.Store.GetAsync(KeyName), Is.Not.Null, "a retry that succeeded since the refusal ends the question");
            rig.RefuseKeyOnce = true;
            await Throws(() => identity.SignInAsGuestAsync(null, null, false), "device_key_refused");
            await identity.StartNewGuestAsync();
            Assert.That(await rig.Store.GetAsync(KeyName), Is.Null, "control: a refused key nobody opened since goes");
        }

        [Test]
        public async Task ASignInCannotCarryAGuestWhoseKeyIsGone_ControlCarryGuestFalseStarts()
        {
            var rig = new Rig();
            var identity = rig.NewIdentity();
            await identity.SignInAsGuestAsync("2000-01-01", Terms, false);
            await rig.Store.DeleteAsync(KeyName);
            await Throws(() => identity.BeginSignInAsync(Back, true), "guest_carry_failed");
            Assert.That(await identity.BeginSignInAsync(Back, false), Does.Contain("/oidc/auth"));
        }

        [Test]
        public async Task ASignInThePlayerStartsWhileTheBackgroundGuestGrantHoldsTheLockWins_TheGuestIsNotUsed()
        {
            var rig = new Rig();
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
            var url = identity.BeginSignInAsync(Back, true);
            await Task.Delay(50);
            gate.SetResult(true);
            await Throws(() => guest, "context_changed");
            Assert.That(identity.Player, Is.Null, "no guest plays");
            Assert.That(await url, Does.Contain("/oidc/auth"), "the sign-in goes on");
        }

        [Test]
        public async Task CreatedIsTrueOnlyForTheGrantThatMadeTheGuest_NotAKeyWhoseFirstAnswerWasLost_NorARefusedFirstTry()
        {
            var rig = new Rig();
            var identity = rig.NewIdentity();
            var heard = new List<bool>();
            identity.Changed += c => { if (c.Type == "guest") heard.Add(c.Created); };
            rig.LoseKeyAnswer = true;
            await AsyncAssert.ThrowsAsync<KrtuworksException>(() => identity.SignInAsGuestAsync("2000-01-01", Terms, false));
            await identity.SignInAsGuestAsync(null, null, false);
            Assert.That(heard, Is.EqualTo(new[] { false }), "the first answer may have made the guest: not new");

            var fresh = new Rig();
            var next = fresh.NewIdentity();
            var made = new List<bool>();
            next.Changed += c => { if (c.Type == "guest") made.Add(c.Created); };
            await Throws(() => next.SignInAsGuestAsync("2000-01-01", "TERMS:v0 PRIVACY:v0", false), "terms_required");
            await next.SignInAsGuestAsync("2000-01-01", Terms, false);
            Assert.That(made, Is.EqualTo(new[] { true }), "a refusal made no guest: the next grant creates it");

            var older = new Rig { OmitCreated = true };
            var old = older.NewIdentity();
            var told = new List<bool>();
            old.Changed += c => { if (c.Type == "guest") told.Add(c.Created); };
            await old.SignInAsGuestAsync("2000-01-01", Terms, false);
            Assert.That(told, Is.EqualTo(new[] { false }), "an answer without the field says no");
        }

        [Test]
        public async Task TwoProcessesOnOneStoreMakeOneKey_TheKeyTheStoreHoldsAfterTheWriteIsTheOneUsedBeforeTheServerHearsOfAny()
        {
            var rig = new Rig();
            var hooked = new RaceStore();
            var identity = rig.NewIdentity(hooked);
            var other = DeviceKey.Create();
            // The other process writes its own key right after this one wrote its own.
            hooked.AfterKeyWrite = async () => await hooked.Inner.SetAsync(KeyName, Newtonsoft.Json.JsonConvert.SerializeObject(other));
            await identity.SignInAsGuestAsync("2000-01-01", Terms, false);
            var kept = Newtonsoft.Json.JsonConvert.DeserializeObject<DeviceKey>((await hooked.GetAsync(KeyName))!)!;
            Assert.That(kept.Thumbprint, Is.EqualTo(other.Thumbprint), "the key the store holds after the write is the one used");
            var proven = FakeServer.VerifyProof(rig.Server.Calls.Last(c => c.Field("grant_type") == Identity.DeviceKeyGrant).Field("assertion")!);
            Assert.That((string)proven.Item2["key_thumbprint"]!, Is.EqualTo(other.Thumbprint), "and the server only ever heard of that one");
        }

        [Test]
        public async Task ARefreshRefusedForATokenAnotherProcessAlreadySpentKeepsTheTokensItWrote_ControlTheSameRefusalOfTheStoredTokensSignsOut()
        {
            foreach (var another in new[] { true, false })
            {
                var rig = new Rig();
                var store = new RaceStore();
                var identity = rig.NewIdentity(store);
                await identity.SignInAsGuestAsync("2000-01-01", Terms, false);
                var fresh = FakeServer.TokenAnswer(Guest);
                rig.Server.On("POST", "/oidc/token", call => call.Field("grant_type") == "refresh_token" && call.Field("refresh_token") != "refresh-written-by-the-other-process"
                    ? FakeServer.OAuthError("invalid_grant", "grant request is invalid")
                    : FakeServer.Ok(FakeServer.TokenAnswer(Guest)));
                if (another)
                {
                    // Another process refreshes right after this one read the tokens: its answer is in the store when the server refuses the spent token.
                    store.AfterTokensRead = async () =>
                    {
                        var stored = Newtonsoft.Json.JsonConvert.DeserializeObject<StoredTokens>((await store.Inner.GetAsync(TokensName))!)!;
                        stored.RefreshToken = "refresh-written-by-the-other-process";
                        stored.AccessToken = (string)fresh["access_token"]!;
                        await store.Inner.SetAsync(TokensName, Newtonsoft.Json.JsonConvert.SerializeObject(stored));
                    };
                    Assert.That(await identity.AccessTokenAsync(true), Is.EqualTo((string)fresh["access_token"]!), "the tokens the other process wrote are taken up");
                    Assert.That(await store.GetAsync(TokensName), Is.Not.Null);
                    Assert.That(identity.Player, Is.Not.Null);
                }
                else
                {
                    rig.Server.On("POST", "/oidc/token", _ => FakeServer.OAuthError("invalid_grant", "device_key_revoked"));
                    rig.Server.On("POST", "/oidc/device-key/challenge", _ => FakeServer.OAuthError("invalid_grant", "sanctioned"));
                    await AsyncAssert.ThrowsAsync<KrtuworksException>(() => identity.AccessTokenAsync(true));
                    Assert.That(identity.Player, Is.Null);
                }
            }
        }

        [Test]
        public async Task ALateDeviceLinkApprovalAfterASignOutOrAnotherSignInIsRefused_ControlAnApprovalWithNothingBetweenSignsIn()
        {
            foreach (var between in new[] { "none", "sign-out", "sign-in" })
            {
                var rig = new Rig();
                rig.Server.On("POST", "/v1/device/authorize", _ => FakeServer.Ok(new JObject { ["device_code"] = "dc", ["user_code"] = "UC", ["verification_uri"] = "https://id.krtuworks.com/link", ["expires_in"] = 600, ["interval"] = 1 }));
                rig.Server.On("POST", "/v1/device/token", _ => FakeServer.Ok(FakeServer.TokenAnswer("pw_console_cccccccc", new JObject { ["preferred_username"] = "tuna" })));
                var identity = rig.NewIdentity();
                await identity.SignInAsGuestAsync("2000-01-01", Terms, false);
                var link = await identity.StartDeviceLinkAsync(null);
                if (between == "sign-out") await identity.SignOutAsync();
                if (between == "sign-in") { var q = await Begin(rig, identity, false); await identity.CompleteSignInAsync($"{Back}?code=c&state={q["state"]}"); }
                if (between == "none")
                {
                    Assert.That((await identity.FinishDeviceLinkAsync(link, CancellationToken.None)).Subject, Is.EqualTo("pw_console_cccccccc"));
                    Assert.That(await identity.WaitingOwnersAsync(), Is.Empty, "the guest was not carried");
                    continue;
                }
                await Throws(() => identity.FinishDeviceLinkAsync(link, CancellationToken.None), "context_changed");
                Assert.That(identity.Player?.Subject, Is.Not.EqualTo("pw_console_cccccccc"), "the late approval did not replace the player");
            }
        }

        [Test]
        public async Task AFinishedSignInThatPromotesTheGuestKeepsTheAccountTokensWhenTheKeyCannotBeRemoved_AndRemovesItLater()
        {
            foreach (var refuses in new[] { true, false })
            {
                var rig = new Rig();
                rig.AccountSubject = Guest;
                var store = new RaceStore();
                var identity = rig.NewIdentity(store);
                await identity.SignInAsGuestAsync("2000-01-01", Terms, false);
                var q = await Begin(rig, identity, true);
                store.RefuseDeleteOf = refuses ? KeyName : null;
                var player = await identity.CompleteSignInAsync($"{Back}?code=c&state={q["state"]}");
                Assert.That(player.Kind, Is.EqualTo(PlayerKind.Account));
                Assert.That((await store.GetAsync(TokensName))!, Does.Contain("account"), "the account tokens are stored");
                var oldKey = Newtonsoft.Json.JsonConvert.DeserializeObject<DeviceKey>((await store.GetAsync(KeyName)) ?? "null");
                if (refuses)
                {
                    Assert.That(oldKey, Is.Not.Null, "the key stays for now");
                    store.RefuseDeleteOf = null;
                    await identity.SignOutAsync();
                    await Throws(() => identity.SignInAsGuestAsync(null, null, false), "birth_date_required");
                    var now = Newtonsoft.Json.JsonConvert.DeserializeObject<DeviceKey>((await store.GetAsync(KeyName)) ?? "null");
                    Assert.That(now?.Thumbprint, Is.Not.EqualTo(oldKey!.Thumbprint), "the retired key was removed before the next guest");
                }
                else Assert.That(oldKey, Is.Null, "the retired key is gone when the store works");
            }
        }

        [Test]
        public async Task TheMergingFlagBelongsToOnePlayer_AnotherPlayerDoesNotInheritIt()
        {
            var rig = new Rig();
            var identity = rig.NewIdentity();
            await identity.SignInAsGuestAsync("2000-01-01", Terms, false);
            var heard = new List<string>();
            identity.Changed += c => { if (c.Type.StartsWith("merging")) heard.Add(c.Type); };
            identity.NoteMerging(Other, true);
            Assert.That(heard, Is.Empty, "a call of another player says nothing about this one");
            identity.NoteMerging(Guest, true);
            Assert.That(heard, Is.EqualTo(new[] { "merging" }));
            await identity.SignOutAsync();
            await identity.SignInAsGuestAsync(null, null, false);
            identity.NoteMerging(Guest, true);
            Assert.That(heard, Is.EqualTo(new[] { "merging", "merging" }), "the player who comes next starts without the flag");
        }

        [Test]
        public async Task ALateAccountDeletedForAPlayerWhoAlreadyLeftErasesThatPlayerAndNothingOfTheOneWhoPlaysNow_ControlTheCurrentPlayerEnds()
        {
            var rig = new Rig();
            var krtu = await rig.Client();
            var identity = IdentityOf(krtu);
            await krtu.SignInAsGuestAsync("2000-01-01", Terms);
            await krtu.ReadyAsync();
            var told = new List<string>();
            identity.LeftDeleted += s => told.Add(s);
            await rig.Store.SetAsync($"{Prefix}events:{Guest}", "{}");
            // Another process signs OTHER in; this one takes it up.
            var stored = Newtonsoft.Json.JsonConvert.DeserializeObject<StoredTokens>((await rig.Store.GetAsync(TokensName))!)!;
            var answer = FakeServer.TokenAnswer(Other);
            stored.Subject = Other;
            stored.AccessToken = (string)answer["access_token"]!;
            stored.RefreshToken = (string)answer["refresh_token"]!;
            await rig.Store.SetAsync(TokensName, Newtonsoft.Json.JsonConvert.SerializeObject(stored));
            await identity.CredentialsAsync(true);
            Assert.That(krtu.Player?.Subject, Is.EqualTo(Other));
            await krtu.ReadyAsync();
            await rig.Store.SetAsync($"{Prefix}events:{Other}", "{}");
            var heard = new List<string>();
            krtu.IdentityChanged += c => heard.Add(c.Type);
            await identity.MarkDeletedAsync(Guest);
            await krtu.ReadyAsync();
            Assert.That(told, Is.EqualTo(new[] { Guest }));
            Assert.That(await rig.Store.KeysAsync($"{Prefix}events:{Guest}"), Is.Empty, "the left player's data is erased");
            Assert.That(await rig.Store.KeysAsync($"{Prefix}events:{Other}"), Is.Not.Empty, "the current player's data stays");
            Assert.That(krtu.Player?.Subject, Is.EqualTo(Other));
            Assert.That(heard, Is.Empty, "the game is not told of a sign-out");
            await identity.MarkDeletedAsync(Other);
            await krtu.ReadyAsync();
            Assert.That(krtu.Player, Is.Null, "control: a 401 for the current player ends the session");
            await krtu.ShutdownAsync();
        }

        /// <summary>A store that can act when a read of the device key finds nothing and refuse the delete of one key.</summary>
        sealed class RaceStore : ISecretStore
        {
            internal readonly MemoryStore Inner = new MemoryStore();
            internal Func<Task>? AfterTokensRead;
            internal Func<Task>? AfterKeyWrite;
            internal string? RefuseDeleteOf;

            public async Task<string?> GetAsync(string key)
            {
                var value = await Inner.GetAsync(key);
                if (key == TokensName && AfterTokensRead != null)
                {
                    var act = AfterTokensRead;
                    AfterTokensRead = null;
                    await act();
                }
                return value;
            }

            public async Task SetAsync(string key, string value)
            {
                await Inner.SetAsync(key, value);
                if (key == KeyName && AfterKeyWrite != null)
                {
                    var act = AfterKeyWrite;
                    AfterKeyWrite = null;
                    await act();
                }
            }

            public Task DeleteAsync(string key) => key == RefuseDeleteOf ? throw new InvalidOperationException("the store refused") : Inner.DeleteAsync(key);

            public Task<IReadOnlyList<string>> KeysAsync(string prefix) => Inner.KeysAsync(prefix);
        }
    }
}
