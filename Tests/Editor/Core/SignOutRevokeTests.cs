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
    /// <summary>
    /// A revocation never ends a grant a newer sign-in uses: it is sent under the identity lock, so a sign-in of the same account cannot complete between
    /// the check and the answer. The server here keeps grants as the identity server does (one live grant per account that a new sign-in reuses, a refresh
    /// token that belongs to a grant, a revocation that ends the whole grant at the moment the server processes it).
    /// </summary>
    public class SignOutRevokeTests
    {
        const string Account = "pw_acct_aaaaaaaaaaaa";
        const string Back = "http://127.0.0.1:5555/callback";

        sealed class Hold
        {
            internal readonly TaskCompletionSource<bool> Reached = new TaskCompletionSource<bool>();
            internal readonly TaskCompletionSource<bool> Open = new TaskCompletionSource<bool>();
            internal bool EffectFirst;
        }

        sealed class GrantServer
        {
            internal readonly FakeServer Server = new FakeServer();
            internal readonly MemoryStore Store = new MemoryStore();
            readonly Dictionary<string, (string Player, bool Alive)> grants = new Dictionary<string, (string, bool)>();
            readonly Dictionary<string, string> tokens = new Dictionary<string, string>();
            readonly Dictionary<string, string> liveOf = new Dictionary<string, string>();
            int grantsMade;
            int n;
            internal Hold? Held;
            internal string? Nonce;
            internal string AccountSubject = Account;

            internal GrantServer()
            {
                Server.GuestRoutes("pw_guest_aaaaaaaaaaaa");
                Server.OnAsync("POST", "/oidc/token", call =>
                {
                    var grant = call.Field("grant_type");
                    lock (grants)
                    {
                        if (grant == "authorization_code") return Task.FromResult(FakeServer.Ok(Issue(AccountSubject, new JObject { ["nonce"] = Nonce, ["preferred_username"] = "x" })));
                        if (grant == "refresh_token")
                        {
                            tokens.TryGetValue(call.Field("refresh_token")!, out var id);
                            if (id == null || !grants[id].Alive) return Task.FromResult(FakeServer.OAuthError("invalid_grant", "grant request is invalid"));
                            return Task.FromResult(FakeServer.Ok(Issue(grants[id].Player, null, id)));
                        }
                    }
                    return Task.FromResult(FakeServer.OAuthError("unsupported_grant_type", ""));
                });
                Server.OnAsync("POST", "/oidc/token/revocation", async call =>
                {
                    var token = call.Field("token")!;
                    void Kill()
                    {
                        lock (grants)
                        {
                            if (tokens.TryGetValue(token, out var id)) grants[id] = (grants[id].Player, false);
                        }
                    }
                    var hold = Held;
                    Held = null;
                    if (hold == null) Kill();
                    else
                    {
                        hold.Reached.TrySetResult(true);
                        if (hold.EffectFirst) Kill();
                        await hold.Open.Task;
                        if (!hold.EffectFirst) Kill();
                    }
                    return FakeServer.Ok(new JObject());
                });
            }

            JObject Issue(string player, JObject? extra, string? grantId = null)
            {
                var id = grantId;
                if (id == null && (!liveOf.TryGetValue(player, out id) || !grants[id].Alive))
                {
                    id = $"g{++grantsMade}";
                    grants[id] = (player, true);
                    liveOf[player] = id;
                }
                var answer = FakeServer.TokenAnswer(player, extra);
                var refresh = $"rt-g-{++n}";
                tokens[refresh] = id!;
                answer["refresh_token"] = refresh;
                return answer;
            }

            internal bool[] GrantsAlive() { lock (grants) return grants.Values.Select(g => g.Alive).ToArray(); }

            internal Identity NewIdentity() => new Identity(Resolved.From(Server.Options(Store)), Store, Store, Server, new Clock(), null);

            internal Hold HoldNextRevocation(bool effectFirst = false) => Held = new Hold { EffectFirst = effectFirst };

            internal async Task<string> WebSignIn(Identity identity)
            {
                var url = await identity.BeginSignInAsync(Back, false);
                var q = new Uri(url).Query.TrimStart('?').Split('&').Select(p => p.Split('=')).ToDictionary(p => p[0], p => Uri.UnescapeDataString(p[1]));
                Nonce = q["nonce"];
                return (await identity.CompleteSignInAsync($"{Back}?code=c&state={q["state"]}")).Subject;
            }
        }

        [Test]
        public async Task AnAccountSigningInAgainWhileItsSignOutRevocationIsHeldKeepsTheNewSession_TheNextRefreshWorks_ControlNotHeld()
        {
            foreach (var held in new[] { true, false })
            {
                var world = new GrantServer();
                var identity = world.NewIdentity();
                Assert.That(await world.WebSignIn(identity), Is.EqualTo(Account));
                var hold = held ? world.HoldNextRevocation() : null;
                var signingOut = identity.SignOutAsync();
                if (hold != null) await hold.Reached.Task;
                else await signingOut;
                var again = world.WebSignIn(identity);
                await Task.Delay(60);
                hold?.Open.TrySetResult(true);
                await signingOut;
                Assert.That(await again, Is.EqualTo(Account));
                await identity.CredentialsAsync(true);
                Assert.That(identity.Player?.Subject, Is.EqualTo(Account), $"held {held}: the new session survives a refresh");
            }
        }

        [Test]
        public async Task AnAccountSigningInAgainWhileOnlyTheAnswerOfItsRevocationIsLateKeepsTheSession()
        {
            var world = new GrantServer();
            var identity = world.NewIdentity();
            await world.WebSignIn(identity);
            var hold = world.HoldNextRevocation(true);
            var signingOut = identity.SignOutAsync();
            await hold.Reached.Task;
            var again = world.WebSignIn(identity);
            await Task.Delay(60);
            hold.Open.TrySetResult(true);
            await signingOut;
            await again;
            await identity.CredentialsAsync(true);
            Assert.That(identity.Player?.Subject, Is.EqualTo(Account));
        }

        [Test]
        public async Task ControlAnotherPlayerSigningInWhileARevocationIsHeldIsNotTouchedAndTheRevocationEndsOnlyTheOldGrant()
        {
            var world = new GrantServer();
            var identity = world.NewIdentity();
            await world.WebSignIn(identity);
            var hold = world.HoldNextRevocation();
            var signingOut = identity.SignOutAsync();
            await hold.Reached.Task;
            world.AccountSubject = "pw_acct_bbbbbbbbbbbb";
            var other = world.WebSignIn(identity);
            await Task.Delay(60);
            hold.Open.TrySetResult(true);
            await signingOut;
            Assert.That(await other, Is.EqualTo("pw_acct_bbbbbbbbbbbb"));
            await identity.CredentialsAsync(true);
            Assert.That(identity.Player?.Subject, Is.EqualTo("pw_acct_bbbbbbbbbbbb"));
            Assert.That(world.GrantsAlive(), Is.EqualTo(new[] { false, true }), "only the old grant ended");
        }
    }
}
