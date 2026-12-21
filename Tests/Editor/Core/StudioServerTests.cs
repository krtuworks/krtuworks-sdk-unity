#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Krtuworks.Internal;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace Krtuworks.Tests
{
    /// <summary>The player's side of the studio's own server: the narrow token, the calls that carry it, the device proof and the licence proof.</summary>
    public class StudioServerTests
    {
        const string Terms = "TERMS:v1 PRIVACY:v2";
        const string A = "pw_guest_aaaaaaaaaaaa";
        const string B = "pw_other_bbbbbbbbbbbb";
        const string Studio = "https://studio.example/studio/ping";
        static readonly TimeSpan ShortWait = TimeSpan.FromMilliseconds(50);

        sealed class Rig
        {
            internal FakeServer Server = null!;
            internal KrtuworksClient Krtu = null!;
            internal MemoryStore Secrets = null!;
            internal MemoryStore Store = null!;
            /// <summary>The subject the next sign-in is for.</summary>
            internal string Sub = A;
            internal int NarrowTtl = 300;
            /// <summary>Decides the answer of the nth (from 1) call to the narrow-token route; null = a token.</summary>
            internal Func<int, Reply?>? NarrowFailure;
            internal readonly List<FakeCall> NarrowCalls = new List<FakeCall>();
            internal readonly List<FakeCall> Refreshes = new List<FakeCall>();
            internal readonly List<FakeCall> StudioCalls = new List<FakeCall>();
            internal Func<FakeCall, Task<Reply>> StudioAnswer = _ => Task.FromResult(new Reply { Status = 200, Json = new JObject { ["ok"] = true } });
            internal readonly List<IdentityChange> Changes = new List<IdentityChange>();
            internal TaskCompletionSource<bool>? HoldNarrow;
            internal StudioServer Studio => Krtu.StudioServer;

            internal async Task SignInAs(string sub)
            {
                Sub = sub;
                await Krtu.SignInAsGuestAsync("2000-01-01", Terms);
                await Krtu.ReadyAsync();
            }

            internal async Task SwitchTo(string sub)
            {
                await Krtu.SignOutAsync();
                await SignInAs(sub);
            }
        }

        static string SubjectOf(string? token) => (string)Jwt.Claims(token!)["sub"]!;

        static async Task<Rig> Start(Action<KrtuworksOptions>? extra = null, MemoryStore? secrets = null)
        {
            var rig = new Rig { Secrets = secrets ?? new MemoryStore(), Store = new MemoryStore(), Server = new FakeServer() };
            var server = rig.Server;
            server.GuestRoutes();
            server.ConfigRoute(new JObject());
            var owners = new Dictionary<string, string>();
            server.On("POST", "/oidc/token", call =>
            {
                var grant = call.Field("grant_type");
                string sub;
                if (grant == "refresh_token")
                {
                    lock (rig.Refreshes) rig.Refreshes.Add(call);
                    lock (owners) sub = owners[call.Field("refresh_token")!];
                }
                else sub = rig.Sub;
                var answer = FakeServer.TokenAnswer(sub);
                lock (owners) owners[(string)answer["refresh_token"]!] = sub;
                return FakeServer.Ok(answer);
            });
            var narrow = 0;
            server.OnAsync("POST", "/v1/server-token", async call =>
            {
                int n;
                lock (rig.NarrowCalls)
                {
                    rig.NarrowCalls.Add(call);
                    n = rig.NarrowCalls.Count;
                }
                if (rig.HoldNarrow != null) await rig.HoldNarrow.Task;
                var failure = rig.NarrowFailure?.Invoke(n);
                if (failure != null) return failure;
                var seq = System.Threading.Interlocked.Increment(ref narrow);
                return FakeServer.Ok(new JObject { ["access_token"] = $"narrow.{SubjectOf(call.Field("subject_token"))}.{seq}", ["token_type"] = "Bearer", ["expires_in"] = rig.NarrowTtl });
            });
            server.OnAsync("POST", "/studio/ping", async call =>
            {
                lock (rig.StudioCalls) rig.StudioCalls.Add(call);
                return await rig.StudioAnswer(call);
            });
            rig.Krtu = await KrtuworksClient.InitializeAsync(server.Options(rig.Store, rig.Secrets, o =>
            {
                FakeServer.NoTicks(o);
                extra?.Invoke(o);
            }));
            rig.Krtu.IdentityChanged += change => rig.Changes.Add(change);
            await rig.Krtu.RefreshConfigAsync();
            await rig.SignInAs(A);
            return rig;
        }

        static Reply Refusal(int status, string code) => new Reply { Status = status, Json = new JObject { ["error"] = new JObject { ["code"] = code, ["message"] = code } } };

        static StudioRequest Post() => new StudioRequest { Method = "POST", Json = new JObject { ["go"] = 1 } };

        static async Task<KrtuworksException> Refused(Func<Task> call, string code)
        {
            var err = await AsyncAssert.ThrowsAsync<KrtuworksException>(call);
            Assert.That(err.Code, Is.EqualTo(code), err.Message);
            return err;
        }

        // ── The narrow token ────────────────────────────────────────────────

        [Test]
        public async Task TheNarrowTokenIsMadeFromThePlayersAccessToken_AndKeptForTheNextCall()
        {
            var rig = await Start();
            var first = await rig.Studio.GetTokenAsync();
            Assert.That(first, Does.StartWith($"narrow.{A}."));
            var asked = rig.NarrowCalls.Single();
            Assert.That(asked.Field("client_id"), Is.EqualTo("buried.test.native"));
            Assert.That(SubjectOf(asked.Field("subject_token")), Is.EqualTo(A), "the player's own access token goes as the subject token");
            Assert.That(await rig.Studio.GetTokenAsync(), Is.EqualTo(first), "kept");
            Assert.That(rig.NarrowCalls, Has.Count.EqualTo(1));
        }

        [Test]
        public async Task ATokenInsideItsLast30SecondsIsNotKept_ControlOneThatLivesLongerIs()
        {
            var rig = await Start();
            rig.NarrowTtl = 20;
            var short1 = await rig.Studio.GetTokenAsync();
            var short2 = await rig.Studio.GetTokenAsync();
            Assert.That(short2, Is.Not.EqualTo(short1), "20 s is inside the 30 s margin: a new one each time");
            Assert.That(rig.NarrowCalls, Has.Count.EqualTo(2));
            rig.NarrowTtl = 300;
            var long1 = await rig.Studio.GetTokenAsync();
            Assert.That(await rig.Studio.GetTokenAsync(), Is.EqualTo(long1));
            Assert.That(rig.NarrowCalls, Has.Count.EqualTo(3), "control: kept");
        }

        [Test]
        public async Task CallsAtTheSameTimeShareOneFetch_ControlALaterOneUsesTheKeptToken()
        {
            var rig = await Start();
            rig.HoldNarrow = new TaskCompletionSource<bool>();
            var tasks = new[] { rig.Studio.GetTokenAsync(), rig.Studio.GetTokenAsync(), rig.Studio.GetTokenAsync() };
            await Task.Delay(100);
            rig.HoldNarrow.SetResult(true);
            var tokens = await Task.WhenAll(tasks);
            Assert.That(tokens.Distinct().Count(), Is.EqualTo(1));
            Assert.That(rig.NarrowCalls, Has.Count.EqualTo(1), "one fetch for the three");
            Assert.That(await rig.Studio.GetTokenAsync(), Is.EqualTo(tokens[0]));
            Assert.That(rig.NarrowCalls, Has.Count.EqualTo(1));
        }

        [Test]
        public async Task NoPlayerNoToken()
        {
            var rig = await Start();
            await rig.Krtu.SignOutAsync();
            await Refused(() => rig.Studio.GetTokenAsync(), "signed_out");
            await Refused(() => rig.Studio.SendAsync(Studio, Post()), "signed_out");
            Assert.That(rig.NarrowCalls, Is.Empty);
            Assert.That(rig.StudioCalls, Is.Empty);
        }

        [Test]
        public async Task AnotherPlayersTokenIsNeverUsed_TheNewPlayerFetchesItsOwn()
        {
            var rig = await Start();
            var a = await rig.Studio.GetTokenAsync();
            await rig.SwitchTo(B);
            var b = await rig.Studio.GetTokenAsync();
            Assert.That(a, Does.StartWith($"narrow.{A}."));
            Assert.That(b, Does.StartWith($"narrow.{B}."), "a token kept for the player before is not B's");
            Assert.That(SubjectOf(rig.NarrowCalls.Last().Field("subject_token")), Is.EqualTo(B));
            await rig.SwitchTo(A);
            Assert.That(await rig.Studio.GetTokenAsync(), Is.Not.EqualTo(a), "the same player signing in again does not get the old sign-in's token");
        }

        [Test]
        public async Task ACallForAnotherOwnerSendsNothing_ControlTheCurrentPlayerAsOwnerIsSent()
        {
            var rig = await Start();
            await Refused(() => rig.Studio.SendAsync(Studio, new StudioRequest { Method = "POST", Owner = B }), "context_changed");
            Assert.That(rig.StudioCalls, Is.Empty, "nothing reached the studio with A's token");
            Assert.That(rig.NarrowCalls, Is.Empty, "and no token was made for it");
            var answer = await rig.Studio.SendAsync(Studio, new StudioRequest { Method = "POST", Owner = A });
            Assert.That(answer.Status, Is.EqualTo(200));
            Assert.That(rig.StudioCalls.Single().Header("authorization"), Does.StartWith($"Bearer narrow.{A}."));
        }

        // ── The refresh path and the account's end ──────────────────────────

        [TestCase("token_expired")]
        [TestCase("invalid_token")]
        [TestCase("token_revoked")]
        public async Task ARefusedPlayerTokenIsRefreshedOnceAndAskedAgain(string code)
        {
            var rig = await Start();
            rig.NarrowFailure = n => n == 1 ? Refusal(401, code) : null;
            var token = await rig.Studio.GetTokenAsync();
            Assert.That(token, Does.StartWith($"narrow.{A}."));
            Assert.That(rig.Refreshes, Has.Count.EqualTo(1), "refreshed once");
            Assert.That(rig.NarrowCalls, Has.Count.EqualTo(2), "asked again once");
        }

        [Test]
        public async Task ATokenThatIsAcceptedRefreshesNothing_ControlAStillRefusedOneStopsAfterOneRetry()
        {
            var rig = await Start();
            await rig.Studio.GetTokenAsync();
            Assert.That(rig.Refreshes, Is.Empty, "control: a 200 refreshes nothing");
            rig.NarrowFailure = _ => Refusal(401, "token_expired");
            rig.Studio.Forget();
            await Refused(() => rig.Studio.GetTokenAsync(), "token_expired");
            Assert.That(rig.Refreshes, Has.Count.EqualTo(1));
            Assert.That(rig.NarrowCalls, Has.Count.EqualTo(3), "one retry, not a loop");
        }

        [Test]
        public async Task ADeletedAccountIsReportedToTheIdentity_ControlADifferentRefusalIsNot()
        {
            var rig = await Start();
            rig.NarrowFailure = _ => Refusal(403, "sanctioned");
            await Refused(() => rig.Studio.GetTokenAsync(), "sanctioned");
            Assert.That(rig.Krtu.Player?.Subject, Is.EqualTo(A), "control: a sanction ends no sign-in");
            rig.NarrowFailure = _ => Refusal(401, "account_deleted");
            await Refused(() => rig.Studio.GetTokenAsync(), "account_deleted");
            Assert.That(rig.Krtu.Player, Is.Null);
            Assert.That(rig.Changes.Last().Type, Is.EqualTo("signed_out"));
            Assert.That(rig.Changes.Last().Reason, Is.EqualTo("account_deleted"));
        }

        [Test]
        public async Task AMergedAccountIsReportedToTheIdentity()
        {
            var rig = await Start();
            rig.NarrowFailure = _ => new Reply { Status = 401, Json = new JObject { ["error"] = new JObject { ["code"] = "account_merged", ["message"] = "m", ["details"] = new JObject { ["mergedInto"] = "pw_into_cccccccccccc" } } } };
            await Refused(() => rig.Studio.GetTokenAsync(), "account_merged");
            Assert.That(rig.Changes.Select(c => c.Type), Does.Contain("merged"));
        }

        [TestCase("account_deleted")]
        [TestCase("account_merged")]
        public async Task WhatWasKeptIsGoneWhenAnotherCallLearnsTheAccountEnded(string code)
        {
            var rig = await Start();
            var before = await rig.Studio.GetTokenAsync();
            rig.Server.On("GET", "/v1/me/profile", _ => new Reply { Status = 401, Json = new JObject { ["error"] = new JObject { ["code"] = code, ["message"] = code, ["details"] = new JObject { ["mergedInto"] = B } } } });
            await Refused(() => rig.Krtu.GetProfileAsync(), code);
            await rig.SignInAs(A);
            Assert.That(await rig.Studio.GetTokenAsync(), Is.Not.EqualTo(before), "the token of the ended sign-in is not used again");
            Assert.That(rig.NarrowCalls, Has.Count.EqualTo(2));
        }

        // ── Calls to the studio ─────────────────────────────────────────────

        [Test]
        public async Task ACallCarriesTheNarrowTokenAndTheGamesOwnHeadersAndBody()
        {
            var rig = await Start();
            rig.StudioAnswer = _ => Task.FromResult(new Reply { Status = 202, Json = new JObject { ["queued"] = true }, Headers = { ["x-studio"] = "yes" } });
            var answer = await rig.Studio.SendAsync(Studio, new StudioRequest { Method = "POST", Json = new JObject { ["go"] = 1 }, Headers = new Dictionary<string, string> { ["x-game"] = "7", ["authorization"] = "Bearer forged" } });
            var sent = rig.StudioCalls.Single();
            Assert.That(sent.Header("authorization"), Is.EqualTo($"Bearer {await rig.Studio.GetTokenAsync()}"), "the narrow token, not what the game wrote");
            Assert.That(sent.Header("x-game"), Is.EqualTo("7"));
            Assert.That((int)sent.Json!["go"]!, Is.EqualTo(1));
            Assert.That(answer.Status, Is.EqualTo(202));
            Assert.That(answer.Headers["X-Studio"], Is.EqualTo("yes"));
            Assert.That(JObject.Parse(answer.Text)["queued"]!.Value<bool>(), Is.True);
            Assert.That(rig.Server.Calls.Count(c => c.Path == "/v1/me/progress"), Is.EqualTo(0));
        }

        [Test]
        public async Task ARawBodyGoesAsItIs_ControlAJsonAndARawBodyTogetherAreRefused()
        {
            var rig = await Start();
            await rig.Studio.SendAsync(Studio, new StudioRequest { Method = "POST", Body = new byte[] { 1, 2, 3 }, Headers = new Dictionary<string, string> { ["content-type"] = "application/octet-stream" } });
            Assert.That(rig.StudioCalls.Single().Raw, Is.EqualTo(new byte[] { 1, 2, 3 }));
            await Refused(() => rig.Studio.SendAsync(Studio, new StudioRequest { Method = "POST", Body = new byte[] { 1 }, Json = new JObject() }), "invalid_request");
            Assert.That(rig.StudioCalls, Has.Count.EqualTo(1));
        }

        [TestCase("http://studio.example/studio/ping")]
        [TestCase("ftp://studio.example/x")]
        [TestCase("/studio/ping")]
        public async Task OnlyAnHttpsAddressIsCalled_ControlHttpToThisMachineIs(string url)
        {
            var rig = await Start();
            await Refused(() => rig.Studio.SendAsync(url, Post()), "invalid_request");
            Assert.That(rig.NarrowCalls, Is.Empty, "refused before a token was made");
            Assert.That((await rig.Studio.SendAsync("http://localhost/studio/ping", Post())).Status, Is.EqualTo(200));
            Assert.That((await rig.Studio.SendAsync(Studio, Post())).Status, Is.EqualTo(200));
        }

        [Test]
        public async Task AnAnswerThatComesAfterThePlayerChangedIsDropped_ControlTheSamePlayerGetsIt()
        {
            var rig = await Start();
            var held = new TaskCompletionSource<Reply>();
            rig.StudioAnswer = _ => held.Task;
            var late = rig.Studio.SendAsync(Studio, Post());
            while (rig.StudioCalls.Count == 0) await Task.Delay(10);
            await rig.SwitchTo(B);
            held.SetResult(new Reply { Status = 200, Json = new JObject { ["secret"] = "for A" } });
            await Refused(() => late, "context_changed");

            var rig2 = await Start();
            var held2 = new TaskCompletionSource<Reply>();
            rig2.StudioAnswer = _ => held2.Task;
            var same = rig2.Studio.SendAsync(Studio, Post());
            while (rig2.StudioCalls.Count == 0) await Task.Delay(10);
            held2.SetResult(new Reply { Status = 200, Json = new JObject { ["secret"] = "for A" } });
            Assert.That((await same).Status, Is.EqualTo(200), "control: the player did not change");
        }

        [Test]
        public async Task ThePlayerChangingDuringTheTokenFetchSendsNothing_ControlWithoutAChangeItIsSent()
        {
            var rig = await Start();
            rig.HoldNarrow = new TaskCompletionSource<bool>();
            var call = rig.Studio.SendAsync(Studio, Post());
            while (rig.NarrowCalls.Count == 0) await Task.Delay(10);
            await rig.Krtu.SignOutAsync();
            rig.HoldNarrow.SetResult(true);
            await Refused(() => call, "context_changed");
            Assert.That(rig.StudioCalls, Is.Empty, "no call went out with a token of a player who left");

            var same = await Start();
            same.HoldNarrow = new TaskCompletionSource<bool>();
            var again = same.Studio.SendAsync(Studio, Post());
            while (same.NarrowCalls.Count == 0) await Task.Delay(10);
            same.HoldNarrow.SetResult(true);
            Assert.That((await again).Status, Is.EqualTo(200));
            Assert.That(same.StudioCalls, Has.Count.EqualTo(1));
        }

        [Test]
        public async Task AStudio401DropsTheKeptTokenAndIsNotRetried_Control200KeepsIt()
        {
            var rig = await Start();
            await rig.Studio.SendAsync(Studio, Post());
            await rig.Studio.SendAsync(Studio, Post());
            Assert.That(rig.NarrowCalls, Has.Count.EqualTo(1), "control: after 200 the token is kept");

            rig.StudioAnswer = _ => Task.FromResult(new Reply { Status = 401 });
            var refused = await rig.Studio.SendAsync(Studio, Post());
            Assert.That(refused.Status, Is.EqualTo(401), "the studio's answer is given as it is");
            Assert.That(rig.StudioCalls, Has.Count.EqualTo(3), "no automatic retry");
            Assert.That(rig.NarrowCalls, Has.Count.EqualTo(1));

            rig.StudioAnswer = _ => Task.FromResult(new Reply { Status = 200 });
            await rig.Studio.SendAsync(Studio, Post());
            Assert.That(rig.NarrowCalls, Has.Count.EqualTo(2), "the next call fetched a new token");
            Assert.That(rig.StudioCalls.Last().Header("authorization"), Is.Not.EqualTo(rig.StudioCalls.First().Header("authorization")));
        }

        [Test]
        public async Task AStudio500IsTheStudiosAnswer_TheTokenStays()
        {
            var rig = await Start();
            rig.StudioAnswer = _ => Task.FromResult(new Reply { Status = 500 });
            Assert.That((await rig.Studio.SendAsync(Studio, Post())).Status, Is.EqualTo(500));
            await rig.Studio.SendAsync(Studio, Post());
            Assert.That(rig.NarrowCalls, Has.Count.EqualTo(1));
        }

        [Test]
        public async Task ASlowStudioIsGivenUpOnAtItsTimeout_ControlAnAnswerInTimeIsDelivered()
        {
            var rig = await Start();
            rig.StudioAnswer = _ => new TaskCompletionSource<Reply>().Task;
            await Refused(() => rig.Studio.SendAsync(Studio, new StudioRequest { Method = "POST", TimeoutMs = (int)ShortWait.TotalMilliseconds }), "network_error");

            var fast = await Start();
            Assert.That((await fast.Studio.SendAsync(Studio, new StudioRequest { Method = "POST", TimeoutMs = (int)ShortWait.TotalMilliseconds })).Status, Is.EqualTo(200));
        }

        // ── The device proof ────────────────────────────────────────────────

        // The SDK's own P-256 verifier: Mono's ECDsa cannot be built from raw key parameters.
        static bool Verifies(DeviceProof proof, string challenge) =>
            P256.Verify(Ids.FromBase64Url(proof.PublicKey.X), Ids.FromBase64Url(proof.PublicKey.Y), Encoding.UTF8.GetBytes("krtuworks-device-proof:" + challenge), Ids.FromBase64Url(proof.Signature));

        [Test]
        public async Task TheDeviceProofVerifiesAgainstTheExactSigningInput_ControlAnAlteredChallengeFails()
        {
            var rig = await Start();
            var proof = await rig.Studio.DeviceProofAsync("abc.DEF_123~x-y");
            Assert.That(proof.Challenge, Is.EqualTo("abc.DEF_123~x-y"));
            Assert.That(proof.PublicKey.Kty, Is.EqualTo("EC"));
            Assert.That(proof.PublicKey.Crv, Is.EqualTo("P-256"));
            Assert.That(Ids.FromBase64Url(proof.Signature), Has.Length.EqualTo(64), "raw r||s");
            Assert.That(proof.Signature, Does.Not.Contain("=").And.Not.Contain("+").And.Not.Contain("/"));
            Assert.That(Verifies(proof, "abc.DEF_123~x-y"), Is.True);
            Assert.That(Verifies(proof, "abc.DEF_123~x-z"), Is.False, "control: another challenge");
            var other = await rig.Studio.DeviceProofAsync("abc.DEF_123~x-z");
            Assert.That(proof.Signature, Is.Not.EqualTo(other.Signature));
            Assert.That(Verifies(other, "abc.DEF_123~x-z"), Is.True);
        }

        [Test]
        public async Task TheDeviceIdIsTheKeysThumbprint()
        {
            var rig = await Start();
            var proof = await rig.Studio.DeviceProofAsync("c1");
            var expected = Ids.Base64Url(SHA256.Create().ComputeHash(Encoding.UTF8.GetBytes($"{{\"crv\":\"P-256\",\"kty\":\"EC\",\"x\":\"{proof.PublicKey.X}\",\"y\":\"{proof.PublicKey.Y}\"}}")));
            Assert.That(await rig.Studio.DeviceIdAsync(), Is.EqualTo(expected));
        }

        [Test]
        public async Task TheDeviceKeyIsNoGuestKey_AndSurvivesSignOutAndADeletion()
        {
            var rig = await Start();
            var id = await rig.Studio.DeviceIdAsync();
            var guest = Json.Read<DeviceKey>(await rig.Secrets.GetAsync("krtu:buried.test.native:deviceKey"));
            Assert.That(guest, Is.Not.Null, "control: the guest has its own key");
            Assert.That(guest!.Thumbprint, Is.Not.EqualTo(id));
            var mine = Json.Read<DeviceKey>(await rig.Secrets.GetAsync("krtu:buried.test.native:serverDeviceKey"))!;
            Assert.That(mine.Known, Is.False, "never taken by Krtuworks");
            Assert.That(mine.Subject, Is.Null, "bound to no account");

            await rig.Krtu.SignOutAsync();
            Assert.That(await rig.Studio.DeviceIdAsync(), Is.EqualTo(id), "sign-out");
            await rig.SignInAs(A);
            rig.NarrowFailure = _ => Refusal(401, "account_deleted");
            await Refused(() => rig.Studio.GetTokenAsync(), "account_deleted");
            Assert.That(await rig.Studio.DeviceIdAsync(), Is.EqualTo(id), "deletion");
            rig.NarrowFailure = _ => new Reply { Status = 401, Json = new JObject { ["error"] = new JObject { ["code"] = "account_merged", ["message"] = "m", ["details"] = new JObject { ["mergedInto"] = B } } } };
            await rig.SignInAs(A);
            await Refused(() => rig.Studio.GetTokenAsync(), "account_merged");
            Assert.That(await rig.Studio.DeviceIdAsync(), Is.EqualTo(id), "merge");
        }

        [Test]
        public async Task TheDeviceKeyIsKeptOnTheDevice_ControlAnotherDeviceHasAnother()
        {
            var secrets = new MemoryStore();
            var first = await Start(secrets: secrets);
            var id = await first.Studio.DeviceIdAsync();
            var second = await Start(secrets: secrets);
            Assert.That(await second.Studio.DeviceIdAsync(), Is.EqualTo(id), "the same store, the same key");
            var elsewhere = await Start();
            Assert.That(await elsewhere.Studio.DeviceIdAsync(), Is.Not.EqualTo(id));
        }

        [Test]
        public async Task CallsAtTheSameTimeMakeOneKey()
        {
            var rig = await Start();
            var ids = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => rig.Studio.DeviceIdAsync()));
            Assert.That(ids.Distinct().Count(), Is.EqualTo(1));
        }

        [TestCase("")]
        [TestCase("has space")]
        [TestCase("new\nline")]
        [TestCase("trailing\n")]
        [TestCase("slash/x")]
        [TestCase("türkçe")]
        [TestCase("pad=")]
        public async Task ABadChallengeIsRefusedBeforeAnythingIsSigned_ControlTheLongestGoodOneIsSigned(string challenge)
        {
            var rig = await Start();
            await Refused(() => rig.Studio.DeviceProofAsync(challenge), "invalid_request");
            Assert.That(await rig.Secrets.GetAsync("krtu:buried.test.native:serverDeviceKey"), Is.Null, "no key was even made");
            var longest = new string('a', 200);
            Assert.That(Verifies(await rig.Studio.DeviceProofAsync(longest), longest), Is.True);
            await Refused(() => rig.Studio.DeviceProofAsync(longest + "a"), "invalid_request");
        }

        [Test]
        public async Task ANullChallengeIsRefused()
        {
            var rig = await Start();
            await Refused(() => rig.Studio.DeviceProofAsync(null!), "invalid_request");
        }

        // ── The licence proof ───────────────────────────────────────────────

        sealed class BoxServices : IPlatformServices, IPlatformNamed, IPlatformLicenceTickets
        {
            internal int Made;
            internal bool Give = true;
            public string PlatformName => "LICENCEBOX";
            public Task<string?> GetWebApiTicketAsync() => Task.FromResult<string?>("sign-in-ticket");
            public Task<string?> GetLicenceTicketAsync() => Task.FromResult<string?>(Give ? $"licence-ticket-{++Made}" : null);
            public Task<IReadOnlyList<string>> UnlockedAchievementsAsync() => Task.FromResult<IReadOnlyList<string>>(new List<string>());
            public Task UnlockAchievementAsync(string platformId) => Task.CompletedTask;
            public Task ClearAchievementAsync(string platformId) => Task.CompletedTask;
        }

        sealed class TicketOnlyServices : IPlatformServices
        {
            public Task<string?> GetWebApiTicketAsync() => Task.FromResult<string?>("sign-in-ticket");
            public Task<IReadOnlyList<string>> UnlockedAchievementsAsync() => Task.FromResult<IReadOnlyList<string>>(new List<string>());
            public Task UnlockAchievementAsync(string platformId) => Task.CompletedTask;
            public Task ClearAchievementAsync(string platformId) => Task.CompletedTask;
        }

        static PlatformDescriptor Box() => new PlatformDescriptor
        {
            Name = "LICENCEBOX",
            Ticket = new PlatformTicket { GrantType = "urn:test:box-ticket", ProofField = "boxTicket", UnavailableCode = "box_unavailable", NotConfiguredCode = "box_not_configured", Label = "Box" },
            Licences = true,
            NeedsServices = true,
        };

        [Test]
        public async Task ALicenceProofIsRefusedWhereThePlatformHasNoTicket_ControlAPlatformWithOneGivesIt()
        {
            var plain = await Start(o => o.PlatformServices = new TicketOnlyServices());
            await Refused(() => plain.Studio.LicenceProofAsync(), "licence_proof_unavailable");

            using (Platforms.Register(Box()))
            {
                var services = new BoxServices();
                var rig = await Start(o =>
                {
                    o.Platform = "LICENCEBOX";
                    o.PlatformServices = services;
                });
                var proof = await rig.Studio.LicenceProofAsync();
                Assert.That(proof.Platform, Is.EqualTo("LICENCEBOX"));
                Assert.That((string?)proof.Proof["boxTicket"], Is.EqualTo("licence-ticket-1"), "the member the platform's row names, the licence ticket, not the sign-in one");
                Assert.That(proof.Proof.Properties().Count(), Is.EqualTo(1));
                Assert.That((string?)(await rig.Studio.LicenceProofAsync()).Proof["boxTicket"], Is.EqualTo("licence-ticket-2"), "a new ticket per call");
            }
        }

        [Test]
        public async Task APlatformWhoseServicesCannotMakeALicenceTicketGivesNoProof_NorAnotherPlatformsOne()
        {
            using (Platforms.Register(Box()))
            {
                var rig = await Start(o =>
                {
                    o.Platform = "LICENCEBOX";
                    o.PlatformServices = new TicketOnlyServices();
                });
                await Refused(() => rig.Studio.LicenceProofAsync(), "licence_proof_unavailable");
            }
            var unknown = await Start(o =>
            {
                o.Platform = "NOBODYREGISTEREDTHIS";
                o.PlatformServices = new BoxServices();
            });
            await Refused(() => unknown.Studio.LicenceProofAsync(), "licence_proof_unavailable");
        }

        [Test]
        public async Task APlatformThatGaveNoTicketAnswersWithItsOwnUnavailableCode()
        {
            using (Platforms.Register(Box()))
            {
                var services = new BoxServices { Give = false };
                var rig = await Start(o =>
                {
                    o.Platform = "LICENCEBOX";
                    o.PlatformServices = services;
                });
                await Refused(() => rig.Studio.LicenceProofAsync(), "box_unavailable");
                services.Give = true;
                Assert.That((await rig.Studio.LicenceProofAsync()).Platform, Is.EqualTo("LICENCEBOX"), "control: when it gives one, it is passed on");
            }
        }
            // ── The device proof of a platform without licences ───────────────────

        sealed class FakeDeviceProof : IDeviceProofBridge
        {
            internal string? Key = "key-1";
            internal readonly List<(string Challenge, bool? Known)> Asked = new List<(string, bool?)>();
            public Task<string?> KeyIdAsync(System.Threading.CancellationToken cancel = default) => Task.FromResult(Key);
            public Task<JObject> ProveAsync(string challenge, bool? keyKnown, System.Threading.CancellationToken cancel = default)
            {
                Asked.Add((challenge, keyKnown));
                return Task.FromResult(new JObject { ["keyId"] = Key, [keyKnown == false || Key == null ? "attestation" : "assertion"] = $"made-for-{challenge}" });
            }
        }

        static PlatformDescriptor ProofBox() => new PlatformDescriptor { Name = "PROOFBOX", Kind = PlatformKind.Phone, DeviceProof = true };

        static List<FakeCall> ChallengeRoute(Rig rig, Func<FakeCall, Reply> answer)
        {
            var calls = new List<FakeCall>();
            rig.Server.On("POST", "/v1/me/device-proof", call =>
            {
                lock (calls) calls.Add(call);
                return answer(call);
            });
            return calls;
        }

        [Test]
        public async Task ADeviceProofIsTheBridgesProofBoundToAChallengeTheServerGave_ItsKeyNamedAndItsAnswerPassedOn()
        {
            using (Platforms.Register(ProofBox()))
            {
                var bridge = new FakeDeviceProof();
                var rig = await Start(o =>
                {
                    o.Platform = "PROOFBOX";
                    o.DeviceProofBridge = bridge;
                });
                var known = true;
                var asked = ChallengeRoute(rig, _ => FakeServer.Ok(new JObject { ["challenge"] = "challenge-1", ["expiresAt"] = "2030-01-01T00:00:00Z", ["keyKnown"] = known }));
                var proof = await rig.Studio.LicenceProofAsync();
                Assert.That(proof.Platform, Is.EqualTo("PROOFBOX"));
                Assert.That((string?)proof.Proof["challenge"], Is.EqualTo("challenge-1"), "the challenge goes with the proof to the studio's server");
                Assert.That((string?)proof.Proof["assertion"], Is.EqualTo("made-for-challenge-1"));
                Assert.That((string?)asked[0].Json!["platform"], Is.EqualTo("PROOFBOX"));
                Assert.That((string?)asked[0].Json!["keyId"], Is.EqualTo("key-1"), "the key the device holds is named");
                Assert.That(bridge.Asked[0], Is.EqualTo(("challenge-1", (bool?)true)));
                known = false;
                var renewed = await rig.Studio.LicenceProofAsync();
                Assert.That(bridge.Asked[1].Known, Is.EqualTo(false), "a key the platform no longer knows is told to the bridge, which attests a new one");
                Assert.That(renewed.Proof["attestation"], Is.Not.Null);
                bridge.Key = null;
                await rig.Studio.LicenceProofAsync();
                Assert.That(asked[2].Json!["keyId"], Is.Null, "no key held: none is named");
                Assert.That(bridge.Asked[2].Known, Is.Null, "and nothing is said about one");
            }
        }

        [Test]
        public async Task ADevicePlatformWithoutABridgeGivesNoProof_AndTheServersRefusalIsPassedOn_ControlWithABridgeItProves()
        {
            using (Platforms.Register(ProofBox()))
            {
                var bare = await Start(o => o.Platform = "PROOFBOX");
                var bareCalls = ChallengeRoute(bare, _ => FakeServer.Ok(new JObject { ["challenge"] = "c" }));
                await Refused(() => bare.Studio.LicenceProofAsync(), "licence_proof_unavailable");
                Assert.That(bareCalls, Is.Empty, "no challenge is asked for without a bridge to prove it");

                var rig = await Start(o =>
                {
                    o.Platform = "PROOFBOX";
                    o.DeviceProofBridge = new FakeDeviceProof();
                });
                var refuse = true;
                ChallengeRoute(rig, _ => refuse ? Refusal(400, "platform_not_provable") : FakeServer.Ok(new JObject { ["challenge"] = "c-2" }));
                await Refused(() => rig.Studio.LicenceProofAsync(), "platform_not_provable");
                refuse = false;
                Assert.That((string?)(await rig.Studio.LicenceProofAsync()).Proof["challenge"], Is.EqualTo("c-2"), "control: the server gives a challenge, the bridge proves");
            }
        }

        [Test]
        public async Task AnAnswerWithoutAChallengeIsNoProof()
        {
            using (Platforms.Register(ProofBox()))
            {
                var bridge = new FakeDeviceProof();
                var rig = await Start(o =>
                {
                    o.Platform = "PROOFBOX";
                    o.DeviceProofBridge = bridge;
                });
                ChallengeRoute(rig, _ => FakeServer.Ok(new JObject { ["expiresAt"] = "2030-01-01T00:00:00Z" }));
                await Refused(() => rig.Studio.LicenceProofAsync(), "invalid_response");
                Assert.That(bridge.Asked, Is.Empty, "the bridge proves nothing unbound");
            }
        }
    }
}
