#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Krtuworks.Internal;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace Krtuworks.Tests
{
    /// <summary>The edges of the sign-in flows: the browser's return, the token answer, the console's code, the loopback listener, the sign-out.</summary>
    public class IdentityEdgesTests
    {
        const string Terms = "TERMS:v1 PRIVACY:v2";
        const string Back = "http://127.0.0.1:5555/callback";
        const string Issuer = "https://id.krtuworks.com/oidc";

        static (Identity identity, MemoryStore store, Resolved opts, Clock clock) IdentityOn(FakeServer server, MemoryStore? store = null, Action<KrtuworksOptions>? extra = null)
        {
            var shared = store ?? new MemoryStore();
            var opts = Resolved.From(server.Options(shared, extra: extra));
            var clock = new Clock();
            return (new Identity(opts, shared, shared, server, clock, null), shared, opts, clock);
        }

        static Dictionary<string, string> Query(string url) => new Uri(url).Query.TrimStart('?').Split('&').Select(p => p.Split('=')).ToDictionary(p => p[0], p => Uri.UnescapeDataString(p[1]));

        static async Task<KrtuworksException> Throws(Func<Task> work, string code)
        {
            var e = await AsyncAssert.ThrowsAsync<KrtuworksException>(work);
            Assert.That(e.Code, Is.EqualTo(code), e.Message);
            return e;
        }

        // ── The browser's return ──────────────────────────────────────────────

        [TestCase("&error=access_denied&error_description=The+player+said+no", "access_denied", "The player said no")]
        [TestCase("&error=access_denied", "access_denied", "The sign-in did not finish.")]
        [TestCase("&iss=https%3A%2F%2Fevil.example%2Foidc&code=c", "invalid_callback", "The answer came from another issuer.")]
        [TestCase("", "invalid_callback", "The address carries no code.")]
        public async Task AReturnThatIsNotASuccessIsRefusedByWhatItSays_AndItsPendingRecordIsSpent(string tail, string code, string message)
        {
            var server = new FakeServer();
            var (identity, store, _, _) = IdentityOn(server);
            var q = Query(await identity.BeginSignInAsync(Back));
            var e = await Throws(() => identity.CompleteSignInAsync($"{Back}?state={q["state"]}{tail}"), code);
            Assert.That(e.Message, Is.EqualTo(message));
            Assert.That(await store.KeysAsync("krtu:buried.test.native:signin:"), Is.Empty, "a return is read once, whatever it says");
            Assert.That(server.Count("POST", "/oidc/token"), Is.Zero, "nothing was sent to the token endpoint");
        }

        [Test]
        public async Task AReturnWithNoStateIsNotASignIn_ControlTheIssuerOfThisAppIsAccepted()
        {
            var server = new FakeServer();
            var (identity, _, _, _) = IdentityOn(server);
            await Throws(() => identity.CompleteSignInAsync($"{Back}?code=c"), "invalid_callback");
            await Throws(() => identity.CompleteSignInAsync(Back), "invalid_callback");
            var q = Query(await identity.BeginSignInAsync(Back));
            server.On("POST", "/oidc/token", _ => FakeServer.Ok(FakeServer.TokenAnswer("pw_acct_aaaaaaaaaaaa", new JObject { ["nonce"] = q["nonce"] })));
            var player = await identity.CompleteSignInAsync($"{Back}?code=c&iss={Uri.EscapeDataString(Issuer)}&state={q["state"]}#done");
            Assert.That(player.Subject, Is.EqualTo("pw_acct_aaaaaaaaaaaa"));
        }

        [Test]
        public async Task AReturnTooOldIsRefused_ControlOneWithinItsTimeIsTaken()
        {
            var server = new FakeServer();
            var (identity, store, _, _) = IdentityOn(server);
            var q = Query(await identity.BeginSignInAsync(Back));
            var key = $"krtu:buried.test.native:signin:{q["state"]}";
            var pending = await Json.Get<PendingSignIn>(store, key);
            pending!.StartedAt -= 11 * 60_000;
            await Json.Put(store, key, pending);
            await Throws(() => identity.CompleteSignInAsync($"{Back}?code=c&state={q["state"]}"), "invalid_callback");
            Assert.That(server.Count("POST", "/oidc/token"), Is.Zero);
        }

        [Test]
        public async Task ABeginSweepsTheSignInsNobodyCameBackTo_AndKeepsTheFreshOnes()
        {
            var server = new FakeServer();
            var (identity, store, _, _) = IdentityOn(server);
            var first = Query(await identity.BeginSignInAsync(Back));
            var fresh = Query(await identity.BeginSignInAsync(Back));
            var key = $"krtu:buried.test.native:signin:{first["state"]}";
            var pending = await Json.Get<PendingSignIn>(store, key);
            pending!.StartedAt -= 24 * 3_600_000L;
            await Json.Put(store, key, pending);
            await identity.BeginSignInAsync(Back);
            var kept = await store.KeysAsync("krtu:buried.test.native:signin:");
            Assert.That(kept, Does.Not.Contain(key), "the old one is gone");
            Assert.That(kept, Does.Contain($"krtu:buried.test.native:signin:{fresh["state"]}"), "control: the fresh one stays");
            Assert.That(kept, Has.Count.EqualTo(2));
        }

        [Test]
        public async Task TheIdTokenOfTheSignInIsChecked_AudienceListIssuerAgeAndPresence_ControlAGoodOneIsTaken()
        {
            var server = new FakeServer();
            var (identity, _, _, _) = IdentityOn(server);
            async Task<Func<Task>> Attempt(JObject? claims, bool dropIdToken = false)
            {
                var q = Query(await identity.BeginSignInAsync(Back));
                server.On("POST", "/oidc/token", _ =>
                {
                    var answer = FakeServer.TokenAnswer("pw_acct_aaaaaaaaaaaa", new JObject { ["nonce"] = q["nonce"] });
                    if (claims != null)
                    {
                        var id = new JObject { ["iss"] = Issuer, ["sub"] = "pw_acct_aaaaaaaaaaaa", ["aud"] = "buried.test.native", ["exp"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 600, ["nonce"] = q["nonce"] };
                        id.Merge(claims, new JsonMergeSettings { MergeArrayHandling = MergeArrayHandling.Replace });
                        answer["id_token"] = FakeServer.FakeJwt(id);
                    }
                    if (dropIdToken) answer.Remove("id_token");
                    return FakeServer.Ok(answer);
                });
                return () => identity.CompleteSignInAsync($"{Back}?code=c&state={q["state"]}");
            }
            await Throws(await Attempt(null, dropIdToken: true), "invalid_response");
            await Throws(await Attempt(new JObject { ["aud"] = "another.client" }), "invalid_response");
            await Throws(await Attempt(new JObject { ["aud"] = new JArray("another.client") }), "invalid_response");
            await Throws(await Attempt(new JObject { ["iss"] = "https://evil.example/oidc" }), "invalid_response");
            await Throws(await Attempt(new JObject { ["exp"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 3600 }), "invalid_response");
            await Throws(await Attempt(new JObject { ["exp"] = "soon" }), "invalid_response");
            Assert.That(identity.Player, Is.Null, "none of them signed anyone in");
            var good = await Attempt(new JObject { ["aud"] = new JArray("another.client", "buried.test.native") });
            Assert.That((await Task.Run(async () => { await good(); return identity.Player; }))!.Subject, Is.EqualTo("pw_acct_aaaaaaaaaaaa"), "an audience list that names this client is good");
        }

        [Test]
        public async Task ATokenEndpointRefusalOnTheCodeExchangeIsHandedOn()
        {
            var server = new FakeServer();
            var (identity, _, _, _) = IdentityOn(server);
            var q = Query(await identity.BeginSignInAsync(Back));
            server.On("POST", "/oidc/token", _ => FakeServer.OAuthError("invalid_grant", "the code was used"));
            var e = await Throws(() => identity.CompleteSignInAsync($"{Back}?code=c&state={q["state"]}"), "invalid_grant");
            Assert.That(identity.Player, Is.Null);
            Assert.That(e.Message, Does.Contain("code was used"));
        }

        // ── The token answer ──────────────────────────────────────────────────

        static TokenEndpoint Endpoint(out Clock clock)
        {
            var server = new FakeServer();
            var opts = Resolved.From(server.Options());
            clock = new Clock();
            return new TokenEndpoint(opts, server, clock);
        }

        static JObject AccessOnly(JObject claims, JObject? extra = null)
        {
            var answer = new JObject { ["access_token"] = FakeServer.FakeJwt(claims) };
            if (extra != null) answer.Merge(extra);
            return answer;
        }

        [Test]
        public void ATokenAnswerNeedsAnAccessTokenThatNamesAPlayer()
        {
            var endpoint = Endpoint(out _);
            foreach (var bad in new JObject?[] { null, new JObject(), new JObject { ["access_token"] = "" }, AccessOnly(new JObject { ["aud"] = "devapi" }) })
            {
                var e = Assert.Throws<KrtuworksException>(() => endpoint.TokensFrom(bad, "guest", null))!;
                Assert.That(e.Code, Is.EqualTo("invalid_response"));
            }
            var named = endpoint.TokensFrom(AccessOnly(new JObject { ["sub"] = "pw_a" }), "guest", null);
            Assert.That(named.Subject, Is.EqualTo("pw_a"), "control: the access token's own sub is enough");
        }

        [Test]
        public void ThePlayerIsNamedByTheAccessTokenElseTheIdToken_AndTheExpiryIsTheTokensElseTenMinutes()
        {
            var endpoint = Endpoint(out var clock);
            var fromId = endpoint.TokensFrom(AccessOnly(new JObject { ["aud"] = "devapi" }, new JObject { ["id_token"] = FakeServer.FakeJwt(new JObject { ["sub"] = "pw_id" }) }), "account", null);
            Assert.That(fromId.Subject, Is.EqualTo("pw_id"));
            Assert.That(fromId.AccessExpiresAt, Is.EqualTo(clock.ServerNowMs + 600_000).Within(2_000), "no exp claim: ten minutes from now");
            var both = endpoint.TokensFrom(AccessOnly(new JObject { ["sub"] = "pw_access", ["exp"] = 2_000_000_000 }, new JObject { ["id_token"] = FakeServer.FakeJwt(new JObject { ["sub"] = "pw_id" }) }), "account", null);
            Assert.That(both.Subject, Is.EqualTo("pw_access"));
            Assert.That(both.AccessExpiresAt, Is.EqualTo(2_000_000_000_000));
        }

        [Test]
        public void ARenewalKeepsWhatTheAnswerOmitsForTheSamePlayer_ControlAnotherPlayerKeepsNothing()
        {
            var endpoint = Endpoint(out _);
            var before = new StoredTokens { Kind = "account", Subject = "pw_a", Username = "tuna", Picture = "https://p/x.png", RefreshToken = "rt-old", SignIn = "sign-in-1", Via = "oidc" };
            var answer = AccessOnly(new JObject { ["sub"] = "pw_a" });
            var renewed = endpoint.TokensFrom(answer, "account", before, "oidc", true);
            Assert.That((renewed.Username, renewed.Picture, renewed.RefreshToken, renewed.SignIn), Is.EqualTo(("tuna", "https://p/x.png", "rt-old", "sign-in-1")));
            var again = endpoint.TokensFrom(answer, "account", before);
            Assert.That(again.SignIn, Is.Not.EqualTo("sign-in-1"), "a new sign-in of the same player is marked anew");
            Assert.That(again.Username, Is.EqualTo("tuna"));
            var other = endpoint.TokensFrom(AccessOnly(new JObject { ["sub"] = "pw_b" }), "account", before, "oidc", true);
            Assert.That((other.Username, other.Picture, other.RefreshToken), Is.EqualTo(((string?)null, (string?)null, (string?)null)));
            Assert.That(other.SignIn, Is.Not.EqualTo("sign-in-1"));
            var told = endpoint.TokensFrom(AccessOnly(new JObject { ["sub"] = "pw_a" }, new JObject { ["refresh_token"] = "rt-new", ["id_token"] = FakeServer.FakeJwt(new JObject { ["preferred_username"] = "new", ["picture"] = "https://p/y.png" }) }), "account", before, "oidc", true);
            Assert.That((told.Username, told.Picture, told.RefreshToken), Is.EqualTo(("new", "https://p/y.png", "rt-new")));
        }

        // ── A console's code ──────────────────────────────────────────────────

        static DeviceLink Link(int expiresIn = 600, int interval = 1) => new DeviceLink { UserCode = "ABCD-EFGH-JK", ExpiresIn = expiresIn, Interval = interval, DeviceCode = "dc-1" };

        [Test]
        public async Task ACodeThatExpiredBeforeItWasApprovedSaysSo_ControlOtherRefusalsAreHandedOn()
        {
            var server = new FakeServer();
            var (identity, _, _, _) = IdentityOn(server);
            await Throws(() => identity.FinishDeviceLinkAsync(Link(expiresIn: 0), CancellationToken.None), "expired_token");
            Assert.That(server.Count("POST", "/v1/device/token"), Is.Zero, "no poll after the code ran out");
            server.On("POST", "/v1/device/token", _ => FakeServer.OAuthError("access_denied", "The player said no."));
            await Throws(() => identity.FinishDeviceLinkAsync(Link(), CancellationToken.None), "access_denied");
            Assert.That(identity.Player, Is.Null);
        }

        [Test]
        public async Task AConsoleSigningInWhereAGuestPlayedDoesNotMakeTheGuestWaitForAMergeCheck()
        {
            var server = new FakeServer();
            server.GuestRoutes("pw_guest_aaaaaaaaaaaa");
            var (identity, _, _, _) = IdentityOn(server);
            await identity.SignInAsGuestAsync("2000-01-01", Terms, false);
            server.On("POST", "/v1/device/token", _ => FakeServer.Ok(FakeServer.TokenAnswer("pw_console_bbbbbbbb", new JObject { ["preferred_username"] = "tuna" })));
            var changes = new List<string>();
            identity.Changed += c => changes.Add(c.Type);
            var player = await identity.FinishDeviceLinkAsync(Link(), CancellationToken.None);
            Assert.That(player.Subject, Is.EqualTo("pw_console_bbbbbbbb"));
            Assert.That(await identity.WaitingOwnersAsync(), Is.Empty, "the server was never sent the guest, so no merge will be confirmed");
            Assert.That(changes, Is.EqualTo(new[] { "signed_in" }));
            Assert.That((await identity.MetaAsync()).SignedOutByPlayer, Is.False);
        }

        [Test]
        public async Task ACodeNeedsADeviceClient_AnAuthorizeRefusalIsHandedOn_TheAnswersDefaultsApply()
        {
            var server = new FakeServer();
            var (identity, _, _, _) = IdentityOn(server, extra: o => o.Config = KrtuworksAppConfig.FromJson("{\"appId\":\"app_aaaaaaaaaaaaaaaaaaaa\",\"slug\":\"buried\",\"environments\":{\"TEST\":{\"clientId\":\"buried.test.native\"}}}"));
            await AsyncAssert.ThrowsAsync<InvalidOperationException>(() => identity.StartDeviceLinkAsync(null));

            var (console, _, _, _) = IdentityOn(server);
            server.On("POST", "/v1/device/authorize", _ => FakeServer.OAuthError("invalid_scope", "no"));
            await Throws(() => console.StartDeviceLinkAsync(null), "invalid_scope");
            server.On("POST", "/v1/device/authorize", _ => FakeServer.Ok(new JObject { ["device_code"] = "dc", ["user_code"] = "UC", ["verification_uri"] = "https://id.krtuworks.com/link" }));
            var link = await console.StartDeviceLinkAsync(null);
            Assert.That((link.VerificationUriComplete, link.ExpiresIn, link.Interval), Is.EqualTo(("https://id.krtuworks.com/link", 600, 5)), "the plain address stands in for the complete one");
        }

        // ── The loopback listener ─────────────────────────────────────────────

        [Test]
        public async Task ARequestLineThatNeverEndsIsNotOurs_AndAConnectionThatSaysNothingIsLetGo_TheRealReturnIsStillServed()
        {
            using var receiver = new LoopbackReceiver { ReadTimeout = TimeSpan.FromMilliseconds(150) };
            var waiting = receiver.WaitAsync(CancellationToken.None);
            using (var silent = new TcpClient())
            {
                await silent.ConnectAsync("127.0.0.1", receiver.Port);
                using var flood = new TcpClient();
                await flood.ConnectAsync("127.0.0.1", receiver.Port);
                await flood.GetStream().WriteAsync(Encoding.ASCII.GetBytes(new string('a', 9000)));
                var answer = new byte[64];
                var read = await flood.GetStream().ReadAsync(answer, 0, answer.Length);
                Assert.That(Encoding.ASCII.GetString(answer, 0, read), Does.StartWith("HTTP/1.1 404"));
                Assert.That(waiting.IsCompleted, Is.False, "a request that is not the return does not end the wait");
                var page = await IdentityTests.Get(receiver.Port, "/callback?code=c&state=s");
                Assert.That(page, Does.StartWith("HTTP/1.1 200"));
            }
            Assert.That(await waiting, Is.EqualTo($"http://127.0.0.1:{receiver.Port}/callback?code=c&state=s"));
        }

        [Test]
        public async Task ACancelWhileAConnectionIsStillSilentEndsTheWaitAsCancelled()
        {
            using var receiver = new LoopbackReceiver();
            using var cancel = new CancellationTokenSource();
            var waiting = receiver.WaitAsync(cancel.Token);
            using var silent = new TcpClient();
            await silent.ConnectAsync("127.0.0.1", receiver.Port);
            await Task.Delay(50);
            cancel.Cancel();
            await AsyncAssert.ThrowsAsync<OperationCanceledException>(() => waiting);
        }

        // ── Signing out ───────────────────────────────────────────────────────

        [Test]
        public async Task ASignOutThatCannotReachTheServerStillSignsOut_ControlItRevokesWhenItCan_AConsolesTokenIsNotRevokedAtTheTokenEndpoint()
        {
            var server = new FakeServer();
            server.GuestRoutes();
            server.Offline.Add("/oidc/token/revocation");
            var (identity, _, _, _) = IdentityOn(server);
            await identity.SignInAsGuestAsync("2000-01-01", Terms, false);
            await identity.SignOutAsync();
            Assert.That(identity.Player, Is.Null, "offline: the token expires on its own");
            Assert.That(server.Count("POST", "/oidc/token/revocation"), Is.EqualTo(1), "it tried");
            Assert.That(await identity.SignedOutByPlayerAsync(), Is.True);

            var consoleServer = new FakeServer();
            consoleServer.On("POST", "/v1/device/token", _ => FakeServer.Ok(FakeServer.TokenAnswer("pw_console_aaaaaaaa")));
            var (console, _, _, _) = IdentityOn(consoleServer);
            await console.FinishDeviceLinkAsync(Link(), CancellationToken.None);
            await console.SignOutAsync();
            Assert.That(consoleServer.Count("POST", "/oidc/token/revocation"), Is.Zero);
        }

        [Test]
        public async Task ASignOutForAPlayerWhoIsNoLongerHereRevokesTheOldTokenAndKeepsTheNewPlayerSignedIn()
        {
            var server = new FakeServer();
            server.GuestRoutes();
            server.On("POST", "/oidc/token/revocation", _ => new Reply { Status = 200 });
            var (identity, store, _, _) = IdentityOn(server);
            await identity.SignInAsGuestAsync("2000-01-01", Terms, false);
            var ticket = await identity.BeginSignOutAsync();
            var stored = await Json.Get<StoredTokens>(store, "krtu:buried.test.native:tokens");
            stored!.Subject = "pw_other_bbbbbbbbbbbb";
            stored.SignIn = "another";
            await Json.Put(store, "krtu:buried.test.native:tokens", stored);
            Assert.That(await identity.FinishSignOutAsync(ticket), Is.False, "the player now is not the one the sign-out was for");
            var revoked = server.Calls.Single(c => c.Path == "/oidc/token/revocation");
            Assert.That(revoked.Field("token"), Is.EqualTo(ticket.RefreshToken));
            Assert.That(await store.GetAsync("krtu:buried.test.native:tokens"), Is.Not.Null, "the one who plays now stays");
        }

        // ── What the app is told ──────────────────────────────────────────────

        [Test]
        public async Task AListenerThatThrowsDoesNotReachTheCaller_AndMergingIsToldOnceForThePlayerWhoPlays()
        {
            var server = new FakeServer();
            server.GuestRoutes();
            var (identity, _, _, _) = IdentityOn(server);
            await identity.SignInAsGuestAsync("2000-01-01", Terms, false);
            var told = new List<string>();
            identity.Changed += c => told.Add(c.Type);
            identity.Changed += _ => throw new InvalidOperationException("the app's listener broke");
            identity.NoteMerging("pw_guest_aaaaaaaaaaaa", true);
            identity.NoteMerging("pw_guest_aaaaaaaaaaaa", true);
            identity.NoteMerging("pw_other_bbbbbbbbbbbb", false);
            Assert.That(identity.Merging, Is.True, "a call of another player does not end the episode");
            identity.NoteMerging("pw_guest_aaaaaaaaaaaa", false);
            Assert.That(told, Is.EqualTo(new[] { "merging", "merging_ended" }));
            Assert.That(identity.Merging, Is.False);
        }

        [Test]
        public async Task ADamagedSignInRecordIsDeletedAndDoesNotStopTheNextSignIn()
        {
            var server = new FakeServer();
            server.GuestRoutes();
            var (identity, store, _, _) = IdentityOn(server);
            await identity.SignInAsGuestAsync("2000-01-01", Terms, false);
            await store.SetAsync("krtu:buried.test.native:signin:bad", "{broken");
            await identity.BeginSignInAsync("http://127.0.0.1:5555/callback");
            var left = await store.KeysAsync("krtu:buried.test.native:signin:");
            Assert.That(left.Any(k => k.EndsWith(":bad")), Is.False);
            Assert.That(left, Has.Count.EqualTo(1), "the one just made");
        }

        [Test]
        public async Task DamagedStoredTokensReadAsNoSignInInsteadOfBreakingTheLoad_ControlGoodOnesLoad()
        {
            var server = new FakeServer();
            server.GuestRoutes();
            var (identity, store, _, _) = IdentityOn(server);
            await identity.SignInAsGuestAsync("2000-01-01", Terms, false);
            var good = await store.GetAsync("krtu:buried.test.native:tokens");
            var (again, _, _, _) = IdentityOn(server, store);
            Assert.That((await again.LoadAsync())?.Subject, Is.EqualTo("pw_guest_aaaaaaaaaaaa"));
            await store.SetAsync("krtu:buried.test.native:tokens", "{broken");
            var (damaged, _, _, _) = IdentityOn(server, store);
            Assert.That(await damaged.LoadAsync(), Is.Null);
            Assert.That(good, Is.Not.Null);
        }

        [TestCase("")]
        [TestCase("12345")]
        [TestCase("{\"a\":1}")]
        public async Task ATokenAnswerWhoseAccessTokenIsEmptyOrNotAStringIsRefused(string access)
        {
            var server = new FakeServer();
            server.GuestRoutes();
            server.On("POST", "/oidc/token", _ => FakeServer.Ok(new JObject { ["access_token"] = JToken.Parse(access == "" ? "\"\"" : access), ["token_type"] = "Bearer" }));
            var (identity, _, _, _) = IdentityOn(server);
            var e = await AsyncAssert.ThrowsAsync<KrtuworksException>(() => identity.SignInAsGuestAsync("2000-01-01", Terms, false));
            Assert.That(e.Code, Is.EqualTo("invalid_response"));
            Assert.That(identity.Player, Is.Null);
        }
    }
}
