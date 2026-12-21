#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Krtuworks.Internal;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace Krtuworks.Tests
{
    /// <summary>How a sign-in ends when the server refuses its refresh or its key: every reason, for a guest and for an account.</summary>
    public class IdentityEndsTests
    {
        const string Terms = "TERMS:v1 PRIVACY:v2";
        const string Guest = "pw_guest_aaaaaaaaaaaa";
        const string TokensKey = "krtu:buried.test.native:tokens";

        sealed class Rig
        {
            internal FakeServer Server = new FakeServer();
            internal MemoryStore Store = new MemoryStore();
            internal Identity Identity = null!;
            internal readonly List<IdentityChange> Changes = new List<IdentityChange>();
            internal string RefreshRefusal = "";
            internal string KeyRefusal = "";

            internal int Challenges => Server.Count("POST", "/oidc/device-key/challenge");
        }

        /// <summary>A signed-in guest (or an account kept in the store) whose refresh is refused with `refusal`; the device key grant is refused with `keyRefusal` once the guest tries again.</summary>
        static async Task<Rig> Start(string kind, string refusal, string keyRefusal = "")
        {
            var rig = new Rig { RefreshRefusal = refusal, KeyRefusal = keyRefusal };
            rig.Server.GuestRoutes(Guest);
            var opts = Resolved.From(rig.Server.Options(rig.Store));
            rig.Identity = new Identity(opts, rig.Store, rig.Store, rig.Server, new Clock(), null);
            if (kind == "guest") await rig.Identity.SignInAsGuestAsync("2000-01-01", Terms, false);
            else
            {
                await Json.Put(rig.Store, TokensKey, new StoredTokens { Kind = "account", Subject = Guest, Username = "tuna", AccessToken = "old", AccessExpiresAt = 0, RefreshToken = "rt-old" });
                await rig.Identity.LoadAsync();
            }
            var routes = rig.Server.RouteFor("POST", "/oidc/token");
            rig.Server.OnAsync("POST", "/oidc/token", async call =>
            {
                if (call.Field("grant_type") == "refresh_token") return FakeServer.OAuthError("invalid_grant", rig.RefreshRefusal);
                if (call.Field("grant_type") == Identity.DeviceKeyGrant && rig.KeyRefusal != "") return FakeServer.OAuthError("invalid_grant", rig.KeyRefusal);
                return await routes(call);
            });
            rig.Identity.Changed += rig.Changes.Add;
            return rig;
        }

        static async Task<KrtuworksException> Refused(Rig rig, string code)
        {
            var e = await AsyncAssert.ThrowsAsync<KrtuworksException>(() => rig.Identity.AccessTokenAsync(true));
            Assert.That(e.Code, Is.EqualTo(code), e.Message);
            return e;
        }

        // ── A refresh the server refused ──────────────────────────────────────

        [TestCase("account", "account_deleted", "account_deleted", 401, "signed_out")]
        [TestCase("guest", "sanctioned", "sanctioned", 403, "sanctioned")]
        [TestCase("account", "sanctioned", "sanctioned", 403, "sanctioned")]
        [TestCase("guest", "account_deletion_pending", "account_deletion_pending", 403, "deletion_pending")]
        [TestCase("account", "account_deletion_pending", "account_deletion_pending", 403, "deletion_pending")]
        public async Task ARefusedRefreshForAnEndedAccountSignsThePlayerOutAndTellsWhy_NoKeySignInFollows(string kind, string refusal, string code, int status, string change)
        {
            var rig = await Start(kind, refusal);
            var before = rig.Challenges;
            var e = await Refused(rig, code);
            Assert.That(e.Status, Is.EqualTo(status));
            Assert.That(rig.Identity.Player, Is.Null);
            Assert.That(await rig.Store.GetAsync(TokensKey), Is.Null, "the tokens are gone");
            Assert.That(rig.Changes.Select(c => c.Type), Is.EqualTo(new[] { change }));
            if (code == "account_deleted")
            {
                Assert.That(rig.Changes[0].Reason, Is.EqualTo("account_deleted"));
                Assert.That(rig.Changes[0].PreviousSubject, Is.EqualTo(Guest));
            }
            Assert.That(rig.Challenges, Is.EqualTo(before), "the guest did not try its key again: the account is over");
        }

        /// <summary>A store whose writes can be made to fail, as a full disk or a revoked storage permission does.</summary>
        sealed class FlakyStore : ISecretStore
        {
            readonly MemoryStore inner = new MemoryStore();
            internal bool Fail;
            public Task<string?> GetAsync(string key) => inner.GetAsync(key);
            public Task<IReadOnlyList<string>> KeysAsync(string prefix) => inner.KeysAsync(prefix);
            public Task SetAsync(string key, string value) => Fail ? throw new System.IO.IOException("disk full") : inner.SetAsync(key, value);
            public Task DeleteAsync(string key) => Fail ? throw new System.IO.IOException("disk full") : inner.DeleteAsync(key);
        }

        [Test]
        public async Task TokensTheStoreRefusedToTakeAreStillTheOnesUsed_AsARefreshTokenIsSingleUse_ControlAWorkingStoreHasTheLatest()
        {
            var server = new FakeServer();
            server.GuestRoutes(Guest);
            var spent = new HashSet<string>();
            var routes = server.RouteFor("POST", "/oidc/token");
            server.OnAsync("POST", "/oidc/token", async call =>
            {
                if (call.Field("grant_type") == "refresh_token")
                {
                    var used = call.Field("refresh_token") ?? "";
                    if (!spent.Add(used)) return FakeServer.OAuthError("invalid_grant", "refresh token already used");
                }
                return await routes(call);
            });
            var secrets = new FlakyStore();
            var opts = Resolved.From(server.Options());
            var identity = new Identity(opts, secrets, secrets, server, new Clock(), null);
            await identity.SignInAsGuestAsync("2000-01-01", Terms, false);
            var first = await identity.AccessTokenAsync(true);
            secrets.Fail = true;
            var second = await identity.AccessTokenAsync(true);
            Assert.That(second, Is.Not.EqualTo(first), "the refresh went through although the store refused the new tokens");
            var third = await identity.AccessTokenAsync(true);
            Assert.That(third, Is.Not.EqualTo(second), "the next refresh uses the new refresh token, not the spent one");
            Assert.That(identity.Player?.Kind, Is.EqualTo(PlayerKind.Guest), "the player stays signed in");
            secrets.Fail = false;
            var fourth = await identity.AccessTokenAsync(true);
            Assert.That(fourth, Is.Not.EqualTo(third));
            var another = new Identity(opts, secrets, secrets, server, new Clock(), null);
            await another.LoadAsync();
            Assert.That(another.Player?.Subject, Is.EqualTo(Guest), "once the store works again the latest tokens are in it");
            Assert.That(await another.AccessTokenAsync(), Is.EqualTo(fourth));
        }

        [Test]
        public async Task ADeletedGuestsKeyIsDroppedTheAppIsToldAndTheNextGuestStartsAtTheAgeScreen_ControlAnAccountsRefreshEndsWithoutAKeyGrant()
        {
            var rig = await Start("guest", "account_deleted", "account_deleted");
            var before = rig.Challenges;
            var e = await Refused(rig, "account_deleted");
            Assert.That(e.Status, Is.EqualTo(401));
            Assert.That(rig.Challenges, Is.EqualTo(before + 1), "the key grant confirmed it: a refresh alone does not end a guest");
            Assert.That(rig.Identity.Player, Is.Null);
            Assert.That(await rig.Store.GetAsync("krtu:buried.test.native:deviceKey"), Is.Null, "the key is dropped");
            Assert.That(rig.Changes.Select(c => (c.Type, c.Reason, c.PreviousSubject)), Is.EqualTo(new[] { ("signed_out", (string?)"account_deleted", (string?)Guest) }));
            var again = await AsyncAssert.ThrowsAsync<KrtuworksException>(() => rig.Identity.SignInAsGuestAsync(null, null, false));
            Assert.That(again.Code, Is.EqualTo("birth_date_required"), "the age screen comes again");
            rig.KeyRefusal = "";
            Assert.That((await rig.Identity.SignInAsGuestAsync("2000-01-01", Terms, false)).Subject, Is.EqualTo(Guest));

            var account = await Start("account", "account_deleted");
            var accountBefore = account.Challenges;
            await Refused(account, "account_deleted");
            Assert.That(account.Challenges, Is.EqualTo(accountBefore), "an account has no key to ask");
        }

        [Test]
        public async Task ADeletedGuestFoundWhenTheGameStartsAgainStartsFromTheAgeScreenWithTheKeyMadeNew()
        {
            var rig = await Start("guest", "grant request is invalid", "account_deleted");
            await rig.Identity.SignOutAsync();
            rig.Changes.Clear();
            var e = await AsyncAssert.ThrowsAsync<KrtuworksException>(() => rig.Identity.SignInAsGuestAsync(null, null, false));
            Assert.That(e.Code, Is.EqualTo("birth_date_required"));
            Assert.That(rig.Changes.Select(c => (c.Type, c.Reason, c.PreviousSubject)), Is.EqualTo(new[] { ("signed_out", (string?)"account_deleted", (string?)Guest) }));
            var key = await Json.Get<DeviceKey>(rig.Store, "krtu:buried.test.native:deviceKey");
            Assert.That(key!.Known, Is.False, "a new key waits for the age answers");
        }

        [Test]
        public async Task AKeyRefusedForAnyOtherReasonIsNeverDroppedAndLeavesAWayOut_ControlTheSameGuestSignsInOnceTheServerOpensIt()
        {
            foreach (var why in new[] { "device_key_revoked", "device_key_not_for_app", "This account cannot sign in.", "something odd", "account_merged" })
            {
                var rig = await Start("guest", "grant request is invalid", why);
                await rig.Identity.SignOutAsync();
                var e = await AsyncAssert.ThrowsAsync<KrtuworksException>(() => rig.Identity.SignInAsGuestAsync(null, null, false));
                Assert.That(e.Code, Is.EqualTo("device_key_refused"), why);
                Assert.That(await rig.Store.GetAsync("krtu:buried.test.native:deviceKey"), Is.Not.Null, $"{why}: the key stays");
            }
            var open = await Start("guest", "grant request is invalid", "device_key_revoked");
            await open.Identity.SignOutAsync();
            await AsyncAssert.ThrowsAsync<KrtuworksException>(() => open.Identity.SignInAsGuestAsync(null, null, false));
            open.KeyRefusal = "";
            Assert.That((await open.Identity.SignInAsGuestAsync(null, null, false)).Subject, Is.EqualTo(Guest));

            var chosen = await Start("guest", "grant request is invalid", "device_key_revoked");
            await chosen.Identity.SignOutAsync();
            await AsyncAssert.ThrowsAsync<KrtuworksException>(() => chosen.Identity.SignInAsGuestAsync(null, null, false));
            await chosen.Identity.StartNewGuestAsync();
            Assert.That(await chosen.Store.GetAsync("krtu:buried.test.native:deviceKey"), Is.Null, "the player chose to start over: the key goes");
            chosen.KeyRefusal = "";
            var needsAge = await AsyncAssert.ThrowsAsync<KrtuworksException>(() => chosen.Identity.SignInAsGuestAsync(null, null, false));
            Assert.That(needsAge.Code, Is.EqualTo("birth_date_required"));
        }

        [Test]
        public async Task ARefreshRefusedForAnythingElseSignsAnAccountOutWithTheReason_ControlAGuestSignsInAgain()
        {
            var account = await Start("account", "grant request is invalid");
            await Refused(account, "signed_out");
            Assert.That(account.Identity.Player, Is.Null);
            Assert.That(account.Changes.Single().Type, Is.EqualTo("signed_out"));
            Assert.That(account.Changes.Single().Reason, Is.EqualTo("grant request is invalid"), "the server's words are the reason");

            var guest = await Start("guest", "grant request is invalid");
            var before = guest.Challenges;
            await guest.Identity.AccessTokenAsync(true);
            Assert.That(guest.Challenges, Is.EqualTo(before + 1), "the guest signed in again with its key");
            Assert.That(guest.Identity.Player!.Subject, Is.EqualTo(Guest));
            Assert.That(guest.Changes, Is.Empty);
        }

        [Test]
        public async Task ARefreshAnswerThatIsNotInvalidGrantIsHandedOnAndTheTokensStay()
        {
            var rig = await Start("guest", "");
            rig.Server.On("POST", "/oidc/token", _ => FakeServer.OAuthError("server_error", "try later"));
            var e = await Refused(rig, "server_error");
            Assert.That(e.Code, Is.EqualTo("server_error"));
            Assert.That(rig.Identity.Player, Is.Not.Null, "an answer that says nothing of the grant keeps the sign-in");
            Assert.That(rig.Changes, Is.Empty);
        }

        [Test]
        public async Task AFrozenAppKeepsAnAccountsTokensToo()
        {
            var rig = await Start("account", "app_suspended");
            var e = await Refused(rig, "invalid_grant");
            Assert.That((string?)e.Details["description"], Is.EqualTo("app_suspended"), "the refusal is handed on as it came");
            Assert.That(rig.Identity.Player, Is.Not.Null);
            Assert.That(await rig.Store.GetAsync(TokensKey), Is.Not.Null);
            Assert.That(rig.Changes, Is.Empty);
        }

        [Test]
        public async Task ARefreshRefusedAsMergedKeepsAnAccountWaitingToo_AndALateAnswerForAnotherPlayerDoesNotSignOutTheOneWhoPlays()
        {
            var rig = await Start("account", "account_merged");
            await Refused(rig, "account_merged");
            Assert.That(rig.Changes.Select(c => c.Type), Is.EqualTo(new[] { "merged" }));
            Assert.That(await rig.Identity.WaitingOwnersAsync(), Is.EqualTo(new[] { Guest }));

            var other = await Start("guest", "");
            var late = await AsyncAssert.ThrowsAsync<KrtuworksException>(() => other.Identity.MarkMergedAsync("pw_left_bbbbbbbbbbbb", "pw_into_cccccccccccc"));
            Assert.That(late.Code, Is.EqualTo("account_merged"));
            Assert.That(late.Details["mergedInto"]!.ToString(), Is.EqualTo("pw_into_cccccccccccc"));
            Assert.That(other.Identity.Player!.Subject, Is.EqualTo(Guest), "control: the player who plays now stays signed in");
            Assert.That(other.Changes, Is.Empty);
            Assert.That(await other.Identity.WaitingOwnersAsync(), Is.EqualTo(new[] { "pw_left_bbbbbbbbbbbb" }));
        }

        // ── A guest signing in again with its key ─────────────────────────────

        [TestCase("account_deleted", "account_deleted", "signed_out")]
        [TestCase("account_deletion_pending", "account_deletion_pending", "deletion_pending")]
        [TestCase("sanctioned", "sanctioned", "sanctioned")]
        public async Task AGuestWhoseKeyIsRefusedForAnEndedAccountEndsLikeTheRefreshDoes(string keyRefusal, string code, string change)
        {
            var rig = await Start("guest", "grant request is invalid", keyRefusal);
            await Refused(rig, code);
            Assert.That(rig.Identity.Player, Is.Null);
            Assert.That(rig.Changes.Select(c => c.Type), Is.EqualTo(new[] { change }));
        }

        [Test]
        public async Task AGuestWhoseKeyIsRefusedAsMergedTellsTheGameMergedAndWaitsForTheMergeCheck()
        {
            var rig = await Start("guest", "grant request is invalid", "account_merged");
            await Refused(rig, "account_merged");
            Assert.That(rig.Identity.Player, Is.Null);
            Assert.That(rig.Changes.Select(c => c.Type), Is.EqualTo(new[] { "merged" }));
            Assert.That(await rig.Identity.WaitingOwnersAsync(), Is.EqualTo(new[] { Guest }));
        }

        [Test]
        public async Task AGuestWhoseKeyIsRefusedForAnythingElseIsSignedOutWithTheReason_ControlAFrozenAppKeepsTheTokens()
        {
            var rig = await Start("guest", "grant request is invalid", "the key is not known");
            await Refused(rig, "signed_out");
            Assert.That(rig.Changes.Single().Reason, Is.EqualTo("the key is not known"));

            var frozen = await Start("guest", "grant request is invalid", "app_suspended");
            var e = await Refused(frozen, "invalid_grant");
            Assert.That((string?)e.Details["description"], Is.EqualTo("app_suspended"));
            Assert.That(frozen.Identity.Player, Is.Not.Null);
            Assert.That(await frozen.Store.GetAsync(TokensKey), Is.Not.Null);
            Assert.That(frozen.Changes, Is.Empty);
        }

        [TestCase("network")]
        [TestCase("503")]
        [TestCase("429")]
        public async Task AGuestWhoseKeyGrantHasNoAnswerKeepsTheSignInAndTheErrorIsThrown(string kind)
        {
            var rig = await Start("guest", "grant request is invalid");
            if (kind == "network") rig.Server.Offline.Add("/oidc/device-key/challenge");
            else
            {
                var routes = rig.Server.RouteFor("POST", "/oidc/token");
                var status = int.Parse(kind);
                rig.Server.OnAsync("POST", "/oidc/token", async call => call.Field("grant_type") == Identity.DeviceKeyGrant
                    ? new Reply { Status = status, Json = new JObject { ["error"] = new JObject { ["code"] = "server_error", ["message"] = "x" } } }
                    : await routes(call));
            }
            var e = await AsyncAssert.ThrowsAsync<KrtuworksException>(() => rig.Identity.AccessTokenAsync(true));
            Assert.That(e.Code, Is.Not.EqualTo("signed_out"), kind);
            Assert.That(rig.Identity.Player, Is.Not.Null, kind);
            Assert.That(await rig.Store.GetAsync(TokensKey), Is.Not.Null, kind);
            Assert.That(rig.Changes, Is.Empty, kind);
        }

        [Test]
        public async Task AGuestThatLostItsKeyIsSignedOut()
        {
            var rig = await Start("guest", "grant request is invalid");
            await rig.Store.DeleteAsync("krtu:buried.test.native:deviceKey");
            await Refused(rig, "signed_out");
            Assert.That(rig.Changes.Single().Type, Is.EqualTo("signed_out"));
            Assert.That(rig.Changes.Single().Reason, Is.EqualTo("signed_out"), "the grant's own sentence is not shown to the player");
        }

        [Test]
        public async Task ANewKeyTheServerFindsNoAgeFor_AsksForTheAgeScreen_ControlADateItAcceptsMakesTheGuest()
        {
            var server = new FakeServer();
            server.On("POST", "/oidc/device-key/challenge", _ => FakeServer.Ok(new JObject { ["nonce"] = new string('n', 43), ["expires_in"] = 60 }));
            server.On("POST", "/oidc/token", _ => FakeServer.OAuthError("invalid_birth_date", "Enter a valid date of birth."));
            var shared = new MemoryStore();
            var identity = new Identity(Resolved.From(server.Options(shared)), shared, shared, server, new Clock(), null);
            var e = await AsyncAssert.ThrowsAsync<KrtuworksException>(() => identity.SignInAsGuestAsync(null, null, false));
            Assert.That(e.Code, Is.EqualTo("birth_date_required"));

            var bad = await AsyncAssert.ThrowsAsync<KrtuworksException>(() => identity.SignInAsGuestAsync("not-a-date", Terms, false));
            Assert.That(bad.Code, Is.EqualTo("invalid_birth_date"), "an answer that was given is the one that was wrong");
            Assert.That((await identity.MetaAsync()).GuestRequest, Is.Null, "an answer the server will give again is not kept");
        }

        // ── The guest's own proof ─────────────────────────────────────────────

        [Test]
        public async Task AGuestProofNeedsTheDevicesKey_ControlWithItTheProofVerifies()
        {
            var rig = await Start("account", "");
            var none = await AsyncAssert.ThrowsAsync<KrtuworksException>(() => rig.Identity.GuestProofAsync("delete"));
            Assert.That(none.Code, Is.EqualTo("no_guest_key"));
            Assert.That(rig.Challenges, Is.Zero, "nothing was asked of the server");

            var guest = await Start("guest", "");
            var proof = await guest.Identity.GuestProofAsync("delete");
            var (_, payload, ok) = FakeServer.VerifyProof(proof);
            Assert.That(ok);
            Assert.That((string?)payload["purpose"], Is.EqualTo("delete"));
        }

        // ── A platform ticket ─────────────────────────────────────────────────

        sealed class Steam : IPlatformServices, IPlatformTicketCancel
        {
            internal string? Ticket = "0a0b0c";
            internal bool CancelThrows;
            internal readonly List<string> Cancelled = new List<string>();
            public Task<string?> GetWebApiTicketAsync() => Task.FromResult(Ticket);
            public Task<IReadOnlyList<string>> UnlockedAchievementsAsync() => Task.FromResult<IReadOnlyList<string>>(new List<string>());
            public Task UnlockAchievementAsync(string platformId) => Task.CompletedTask;
            public Task ClearAchievementAsync(string platformId) => Task.CompletedTask;
            public void CancelWebApiTicket(string ticket)
            {
                Cancelled.Add(ticket);
                if (CancelThrows) throw new InvalidOperationException("the platform is gone");
            }
        }

        static (Identity, Steam, FakeServer) OnSteam(Func<FakeCall, Reply> token)
        {
            var server = new FakeServer();
            server.On("POST", "/oidc/device-key/challenge", _ => FakeServer.Ok(new JObject { ["nonce"] = new string('n', 43), ["expires_in"] = 60 }));
            server.On("POST", "/oidc/token", token);
            var shared = new MemoryStore();
            var steam = new Steam();
            var opts = Resolved.From(server.Options(shared, extra: o => o.Platform = "STEAM"));
            return (new Identity(opts, shared, shared, server, new Clock(), steam), steam, server);
        }

        [Test]
        public async Task ATicketTheServerWillNotTakeFallsBackToTheKeyGrant_ControlOtherRefusalsAreNot()
        {
            var ticketGrant = Platforms.Find("STEAM")!.Ticket!.GrantType;
            var (identity, steam, server) = OnSteam(call => call.Field("grant_type") == ticketGrant
                ? FakeServer.OAuthError("steam_not_configured", "no publisher key")
                : FakeServer.Ok(FakeServer.TokenAnswer(Guest)));
            var player = await identity.SignInAsGuestAsync("2000-01-01", Terms, true);
            Assert.That(player.Subject, Is.EqualTo(Guest));
            Assert.That(server.Calls.Count(c => c.Field("grant_type") == ticketGrant), Is.EqualTo(1));
            Assert.That(server.Calls.Count(c => c.Field("grant_type") == Identity.DeviceKeyGrant), Is.EqualTo(1), "the key grant went on without the ticket");
            Assert.That(steam.Cancelled, Is.Empty, "the first grant reached the server");

            var (other, otherSteam, otherServer) = OnSteam(call => FakeServer.OAuthError("server_error", "down"));
            var e = await AsyncAssert.ThrowsAsync<KrtuworksException>(() => other.SignInAsGuestAsync("2000-01-01", Terms, true));
            Assert.That(e.Code, Is.EqualTo("server_error"));
            Assert.That(otherServer.Calls.Count(c => c.Field("grant_type") == Identity.DeviceKeyGrant), Is.Zero, "no fall back for another refusal");
            Assert.That(otherSteam.Cancelled, Is.Empty);
        }

        [Test]
        public async Task APlatformThatGivesNoTicketIsNamed_AndATicketItCannotCancelIsLeftToExpire()
        {
            var (identity, steam, server) = OnSteam(_ => FakeServer.Ok(FakeServer.TokenAnswer(Guest)));
            steam.Ticket = null;
            var e = await AsyncAssert.ThrowsAsync<KrtuworksException>(() => identity.SignInAsGuestAsync("2000-01-01", Terms, true));
            Assert.That(e.Code, Is.EqualTo("steam_unavailable"));
            Assert.That(server.Calls, Is.Empty);

            steam.CancelThrows = true;
            Assert.DoesNotThrow(() => identity.CancelTicket("0d0e0f"));
            Assert.That(steam.Cancelled, Is.EqualTo(new[] { "0d0e0f" }));
            Assert.DoesNotThrow(() => identity.CancelTicket(null), "no ticket, nothing to cancel");
        }
    }
}
