#nullable enable
#if UNITY_SERVER || UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Krtuworks.Internal;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace Krtuworks.Tests
{
    /// <summary>The server-side bot pool helper (krtuworks-sdk-js/test/server.test.ts).</summary>
    public class ServerBotsTests
    {
        static JObject Bot(int n) => new JObject
        {
            ["subject"] = $"bot_{n}", ["username"] = $"Bot {n}", ["picture"] = n % 2 == 1 ? (JToken)$"https://img.example/{n}.png" : JValue.CreateNull(), ["country"] = "TR", ["joinedOn"] = "2026-01-02",
        };

        sealed class Stand
        {
            internal readonly FakeServer Server = new FakeServer();
            internal readonly Dictionary<string, JArray> Drawn = new Dictionary<string, JArray>();
            internal int Next = 1;
            internal int Tokens;
            internal int Lose;
            internal Func<FakeCall, Reply?>? Special;

            internal Stand()
            {
                Server.On("POST", "/oidc/token", _ =>
                {
                    Tokens++;
                    return FakeServer.Ok(new JObject { ["access_token"] = $"tok_{Tokens}", ["expires_in"] = 600, ["token_type"] = "Bearer" });
                });
                Server.On("POST", "/v1/apps/buried/bots/draw", call =>
                {
                    var special = Special?.Invoke(call);
                    if (special != null) return special;
                    var id = (string)call.Json!["drawId"]!;
                    var count = (int)call.Json["count"]!;
                    if (!Drawn.TryGetValue(id, out var bots)) Drawn[id] = bots = new JArray(Enumerable.Range(0, Math.Min(count, 3)).Select(_ => (JToken)Bot(Next++)));
                    if (Lose > 0)
                    {
                        Lose--;
                        throw new KrtuworksException("network_error", "connection reset");
                    }
                    return FakeServer.Ok(new JObject { ["bots"] = bots.DeepClone(), ["requested"] = count, ["available"] = 3 });
                });
            }

            internal KrtuworksServerBots Bots() => new KrtuworksServerBots("buried", new ServerCredential { ClientId = "cid", ClientSecret = "sec" }, Server);
        }

        [Test]
        public async Task ADrawSendsCountAndExcludeWithAServerTokenAndGivesTheBots_ControlAShortPoolIsNotAnError()
        {
            var s = new Stand();
            var bots = s.Bots();
            var first = await bots.DrawAsync(new BotDrawInput { Count = 2, Exclude = new[] { "bot_9" } });
            Assert.That(first.Bots.Select(b => b.Subject), Is.EqualTo(new[] { "bot_1", "bot_2" }));
            Assert.That(first.Bots[0].Picture, Is.EqualTo("https://img.example/1.png"));
            Assert.That(first.Bots[1].Picture, Is.Null);
            Assert.That(first.Requested, Is.EqualTo(2));
            Assert.That(first.Available, Is.EqualTo(3));
            Assert.That(first.DrawId, Does.Match("^[0-9a-f]{8}-[0-9a-f]{4}-7"));
            var token = s.Server.Calls[0];
            Assert.That(token.Path, Is.EqualTo("/oidc/token"));
            Assert.That(token.Header("authorization"), Is.EqualTo("Basic " + Convert.ToBase64String(Encoding.ASCII.GetBytes("cid:sec"))));
            Assert.That(token.Field("grant_type"), Is.EqualTo("client_credentials"));
            Assert.That(token.Field("resource"), Is.EqualTo("https://dev.krtuworks.com"));
            Assert.That(token.Field("scope"), Is.EqualTo("app:server"));
            var draw = s.Server.Calls[1];
            Assert.That(draw.Header("authorization"), Is.EqualTo("Bearer tok_1"));
            Assert.That((string)draw.Json!["drawId"]!, Is.EqualTo(first.DrawId));
            Assert.That((int)draw.Json["count"]!, Is.EqualTo(2));
            Assert.That(draw.Json["exclude"]!.Select(t => (string?)t), Is.EqualTo(new[] { "bot_9" }));
            await bots.DrawAsync(new BotDrawInput { Count = 1 });
            Assert.That(s.Tokens, Is.EqualTo(1), "the token is kept for the next draw");
            var many = await bots.DrawAsync(new BotDrawInput { Count = 10 });
            Assert.That(many.Bots.Count, Is.EqualTo(3));
            Assert.That(many.Requested, Is.EqualTo(10));
        }

        [Test]
        public async Task ADrawWhoseAnswerWasLostIsRepeatedWithTheErrorsDrawIdAndGivesTheSameBots_ControlAFreshCallDrawsAnew()
        {
            var s = new Stand();
            var bots = s.Bots();
            s.Lose = 1;
            string? lost = null;
            try { await bots.DrawAsync(new BotDrawInput { Count = 2 }); }
            catch (KrtuworksException err)
            {
                Assert.That(err.Code, Is.EqualTo("network_error"));
                lost = KrtuworksServerBots.DrawIdOf(err);
            }
            Assert.That(lost, Is.Not.Null);
            var again = await bots.DrawAsync(new BotDrawInput { Count = 2, DrawId = lost });
            Assert.That(again.Bots.Select(b => b.Subject), Is.EqualTo(new[] { "bot_1", "bot_2" }));
            Assert.That(again.DrawId, Is.EqualTo(lost));
            var fresh = await bots.DrawAsync(new BotDrawInput { Count = 2 });
            Assert.That(fresh.Bots.Select(b => b.Subject), Is.EqualTo(new[] { "bot_3", "bot_4" }));
        }

        [Test]
        public async Task TheServersRefusalsComeBackWithTheirCodesAndTheDrawId_503IsRetryableAPermanentRefusalIsNot()
        {
            foreach (var (status, code, retryable) in new[] { (403, "bot_pool_not_enabled", false), (403, "insufficient_scope", false), (409, "draw_id_reused", false), (409, "draw_id_expired", false), (503, "service_unavailable", true) })
            {
                var s = new Stand { Special = _ => new Reply { Status = status, Json = new JObject { ["error"] = new JObject { ["code"] = code, ["message"] = code } } } };
                var err = await AsyncAssert.ThrowsAsync<KrtuworksException>(() => s.Bots().DrawAsync(new BotDrawInput { Count = 1 }));
                Assert.That(err.Code, Is.EqualTo(code));
                Assert.That(err.Status, Is.EqualTo(status));
                Assert.That(err.Retryable, Is.EqualTo(retryable), code);
                Assert.That(KrtuworksServerBots.DrawIdOf(err), Does.Match("^[0-9a-f]{8}-"));
            }
        }

        [Test]
        public async Task ATokenTheServerRefusedIsAskedForAgainOnce_InvalidInputNeverLeavesTheProcess_ControlValidInputGoesOut()
        {
            var refused = true;
            var s = new Stand();
            s.Special = call =>
            {
                if (!refused) return null;
                refused = false;
                return new Reply { Status = 401, Json = new JObject { ["error"] = new JObject { ["code"] = "invalid_token", ["message"] = "x" } } };
            };
            var bots = s.Bots();
            Assert.That((await bots.DrawAsync(new BotDrawInput { Count = 1 })).Bots.Count, Is.EqualTo(1));
            Assert.That(s.Tokens, Is.EqualTo(2));
            var sent = s.Server.Calls.Count;
            await AsyncAssert.ThrowsAsync<ArgumentException>(() => bots.DrawAsync(new BotDrawInput { Count = 0 }));
            await AsyncAssert.ThrowsAsync<ArgumentException>(() => bots.DrawAsync(new BotDrawInput { Count = 101 }));
            await AsyncAssert.ThrowsAsync<ArgumentException>(() => bots.DrawAsync(new BotDrawInput { Count = 1, DrawId = "not-a-uuid" }));
            await AsyncAssert.ThrowsAsync<ArgumentException>(() => bots.DrawAsync(new BotDrawInput { Count = 1, Exclude = Enumerable.Range(0, 501).Select(i => $"b{i}").ToList() }));
            Assert.That(s.Server.Calls.Count, Is.EqualTo(sent));
        }
    }
}
#endif
