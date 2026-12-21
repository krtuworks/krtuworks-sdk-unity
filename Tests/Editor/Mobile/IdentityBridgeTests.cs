#nullable enable
using System;
using System.Threading.Tasks;
using Krtuworks.Mobile;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace Krtuworks.Tests
{
    /// <summary>The game identity bridge over a native helper: the proofs the server takes, and no proof (null) whenever the player is not signed in to the game service or the helper fails.</summary>
    public class IdentityBridgeTests
    {
        const string GameCenterAnswer = "{\"gameCenter\":{\"playerIdKind\":\"TEAM\",\"playerId\":\"T:abc\",\"teamPlayerId\":\"T:abc\",\"gamePlayerId\":\"G:def\",\"bundleId\":\"com.test.app\"," +
            "\"publicKeyUrl\":\"https://static.gc.apple.com/public-key/gc-prod-4.cer\",\"signature\":\"c2ln\",\"salt\":\"c2FsdA==\",\"timestamp\":1766000000123}}";

        [Test]
        public async Task GameCenterGivesTheSignedProofWithEveryField()
        {
            var bridge = new GameCenterBridge(new FakeNative().Answer("identityProof", GameCenterAnswer));
            var made = (await bridge.GetProofAsync())!;
            Assert.AreEqual("GAME_CENTER", made.Provider, "the proof says which identity it is from");
            var proof = made.Proof;
            Assert.AreEqual("TEAM", (string?)proof["playerIdKind"]);
            Assert.AreEqual("T:abc", (string?)proof["playerId"]);
            Assert.AreEqual("T:abc", (string?)proof["teamPlayerId"]);
            Assert.AreEqual("G:def", (string?)proof["gamePlayerId"]);
            Assert.AreEqual("com.test.app", (string?)proof["bundleId"]);
            Assert.AreEqual("https://static.gc.apple.com/public-key/gc-prod-4.cer", (string?)proof["publicKeyUrl"]);
            Assert.AreEqual("c2ln", (string?)proof["signature"]);
            Assert.AreEqual("c2FsdA==", (string?)proof["salt"]);
            Assert.AreEqual(1766000000123L, (long)proof["timestamp"]!, "milliseconds, as GameKit gave them");
        }

        [Test]
        public async Task TheProofIsTheGrantsProofAndASessionOpenWrapsItUnderTheServicesKey()
        {
            var bridge = new GameCenterBridge(new FakeNative().Answer("identityProof", GameCenterAnswer));
            var made = (await bridge.GetProofAsync())!;
            Assert.AreEqual("c2ln", (string?)made.Proof["signature"], "a sign-in grant carries the proof object itself");
            Assert.IsNull(made.Proof["gameCenter"], "not wrapped: the token endpoint refuses a wrapped proof");
            var session = made.ForSession();
            Assert.AreEqual("c2ln", (string?)session["gameCenter"]!["signature"]);
            Assert.AreEqual(1766000000123L, (long)session["gameCenter"]!["timestamp"]!);
            Assert.IsNull(session["playGames"]);
        }

        [Test]
        public async Task GameCenterWaitsForGameKitsFirstAnswerAndThenGivesTheProof()
        {
            var asked = 0;
            var native = new FakeNative().Answer("identityProof", _ => ++asked <= 3 ? "{\"pending\":true}" : GameCenterAnswer);
            var bridge = new GameCenterBridge(native) { PollMs = 1 };
            var made = await bridge.GetProofAsync();
            Assert.IsNotNull(made, "GameKit signed the player in a moment after the first question");
            Assert.AreEqual(4, native.Count("identityProof"));
        }

        [Test]
        public async Task GameCenterGivesUpWhenGameKitNeverAnswers_AndAnAnswerOfNoPlayerIsNotWaitedFor()
        {
            var silent = new FakeNative().Answer("identityProof", "{\"pending\":true}");
            Assert.IsNull(await new GameCenterBridge(silent) { WaitMs = 60, PollMs = 5 }.GetProofAsync(), "bounded");
            Assert.Greater(silent.Count("identityProof"), 1, "it did ask again");
            var signedOut = new FakeNative().Answer("identityProof", "{}");
            Assert.IsNull(await new GameCenterBridge(signedOut) { WaitMs = 5_000, PollMs = 5 }.GetProofAsync());
            Assert.AreEqual(1, signedOut.Count("identityProof"), "control: GameKit answered, no player, no waiting");
        }

        [Test]
        public async Task TheClientShuttingDownEndsTheWait()
        {
            var native = new FakeNative().Answer("identityProof", "{\"pending\":true}");
            using var stop = new System.Threading.CancellationTokenSource();
            var waiting = new GameCenterBridge(native) { WaitMs = 60_000, PollMs = 5 }.GetProofAsync(stop.Token);
            await Task.Delay(30);
            Assert.IsFalse(waiting.IsCompleted);
            stop.Cancel();
            var done = await Task.WhenAny(waiting, Task.Delay(5_000));
            Assert.AreSame(waiting, done, "the wait ended with the shutdown, not with its bound");
            Assert.IsNull(await waiting);
        }

        [TestCase("{}")]
        [TestCase("{\"error\":\"bridge_failed\"}")]
        [TestCase("{\"gameCenter\":{\"playerId\":\"T:abc\"}}")]
        [TestCase("not json")]
        public async Task GameCenterWithoutAWholeProofIsNoProof(string answer)
        {
            var bridge = new GameCenterBridge(new FakeNative().Answer("identityProof", answer));
            Assert.IsNull(await bridge.GetProofAsync());
        }

        [Test]
        public async Task PlayGamesGivesTheServerAuthCodeAndAsksWithTheServerClientId()
        {
            var native = new FakeNative().Answer("serverAuthCode", "{\"serverAuthCode\":\"4/0Abc\"}");
            var bridge = new PlayGamesBridge(native, "1234.apps.googleusercontent.com");
            var proof = await bridge.GetProofAsync();
            Assert.AreEqual("PLAY_GAMES", proof!.Provider);
            Assert.AreEqual("4/0Abc", (string?)proof.Proof["serverAuthCode"]);
            Assert.AreEqual("4/0Abc", (string?)proof.ForSession()["playGames"]!["serverAuthCode"]);
            Assert.IsNull(proof.ForSession()["gameCenter"]);
            CollectionAssert.AreEqual(new[] { "1234.apps.googleusercontent.com" }, native.Calls[0].Args);
        }

        [TestCase("{}")]
        [TestCase("{\"serverAuthCode\":\"\"}")]
        [TestCase("{\"error\":\"bridge_failed\"}")]
        public async Task PlayGamesWithoutACodeIsNoProof(string answer)
        {
            var bridge = new PlayGamesBridge(new FakeNative().Answer("serverAuthCode", answer), "1234.apps.googleusercontent.com");
            Assert.IsNull(await bridge.GetProofAsync());
        }

        [Test]
        public async Task PlayGamesWithoutAServerClientIdNeverAsksTheHelper()
        {
            var native = new FakeNative().Answer("serverAuthCode", "{\"serverAuthCode\":\"4/0Abc\"}");
            Assert.IsNull(await new PlayGamesBridge(native, "").GetProofAsync());
            Assert.AreEqual(0, native.Calls.Count);
        }

        [Test]
        public async Task AHelperThatThrowsIsNoProofNotAnException()
        {
            Assert.IsNull(await new GameCenterBridge(new FakeNative()).GetProofAsync());
        }
    }
}
