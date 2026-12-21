#nullable enable
using System;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Krtuworks.Mobile;
using NUnit.Framework;

namespace Krtuworks.Tests
{
    /// <summary>The device proof bridges over a native helper: App Attest's attestation and assertions, Play Integrity's token, each bound to the server's challenge.</summary>
    public class DeviceProofBridgeTests
    {
        static string HashOf(string challenge) => Convert.ToBase64String(SHA256.Create().ComputeHash(Encoding.UTF8.GetBytes(challenge)));

        [Test]
        public async Task AppAttestAssertsWithTheKeyTheServerKnows_AndAttestsANewOneWhenItDoesNot()
        {
            var native = new FakeNative()
                .Answer("keyId", "{\"keyId\":\"key-1\"}")
                .Answer("assert", "{\"assertion\":\"YXNzZXJ0\"}")
                .Answer("attest", "{\"keyId\":\"key-2\",\"attestation\":\"YXR0ZXN0\"}");
            var bridge = new AppAttestBridge(native);
            Assert.AreEqual("key-1", await bridge.KeyIdAsync());
            var asserted = await bridge.ProveAsync("challenge-1", true);
            Assert.AreEqual("key-1", (string?)asserted["keyId"]);
            Assert.AreEqual("YXNzZXJ0", (string?)asserted["assertion"]);
            var assertCall = native.Calls.Find(c => c.Method == "assert");
            CollectionAssert.AreEqual(new[] { "key-1", HashOf("challenge-1") }, assertCall.Args, "the client data hash is the SHA-256 of the challenge");
            Assert.AreEqual(0, native.Count("attest"), "a known key is not attested again");

            var attested = await bridge.ProveAsync("challenge-2", false);
            Assert.AreEqual("key-2", (string?)attested["keyId"]);
            Assert.AreEqual("YXR0ZXN0", (string?)attested["attestation"]);
            CollectionAssert.AreEqual(new[] { HashOf("challenge-2") }, native.Calls.Find(c => c.Method == "attest").Args);
            await bridge.ProveAsync("challenge-3", null);
            Assert.AreEqual(2, native.Count("attest"), "with nothing said of the key, a new one is attested");
        }

        [Test]
        public async Task AppAttestGivesNoProofWhenTheServiceRefuses_ControlItsAnswerIsPassedOn()
        {
            var refused = new AppAttestBridge(new FakeNative().Answer("keyId", "{}").Answer("attest", "{\"error\":\"licence_proof_unavailable\"}"));
            Assert.IsNull(await refused.KeyIdAsync(), "no key made yet");
            Assert.AreEqual("licence_proof_unavailable", (await AsyncAssert.ThrowsAsync<KrtuworksException>(() => refused.ProveAsync("c", false))).Code);
            var half = new AppAttestBridge(new FakeNative().Answer("attest", "{\"keyId\":\"k\"}"));
            Assert.AreEqual("licence_proof_unavailable", (await AsyncAssert.ThrowsAsync<KrtuworksException>(() => half.ProveAsync("c", false))).Code, "a key without its attestation is no proof");
            var fine = new AppAttestBridge(new FakeNative().Answer("attest", "{\"keyId\":\"k\",\"attestation\":\"YQ==\"}"));
            Assert.AreEqual("YQ==", (string?)(await fine.ProveAsync("c", false))["attestation"]);
        }

        [Test]
        public async Task PlayIntegrityAsksForATokenWhoseRequestHashIsTheChallenge_ForTheCloudProject()
        {
            var native = new FakeNative().Answer("token", "{\"token\":\"integrity-token\"}");
            var bridge = new PlayIntegrityBridge(native, "123456");
            Assert.IsNull(await bridge.KeyIdAsync(), "Play Integrity keeps no key");
            var proof = await bridge.ProveAsync("challenge-1", null);
            Assert.AreEqual("integrity-token", (string?)proof["integrityToken"]);
            CollectionAssert.AreEqual(new[] { "123456", "challenge-1" }, native.Calls[0].Args);
        }

        [Test]
        public async Task PlayIntegrityWithoutItsCloudProjectOrATokenGivesNoProof()
        {
            var unset = new FakeNative().Answer("token", "{\"token\":\"t\"}");
            Assert.AreEqual("licence_proof_unavailable", (await AsyncAssert.ThrowsAsync<KrtuworksException>(() => new PlayIntegrityBridge(unset, "").ProveAsync("c", null))).Code);
            Assert.AreEqual(0, unset.Count("token"), "nothing is asked without the project");
            var empty = new PlayIntegrityBridge(new FakeNative().Answer("token", "{}"), "1");
            Assert.AreEqual("licence_proof_unavailable", (await AsyncAssert.ThrowsAsync<KrtuworksException>(() => empty.ProveAsync("c", null))).Code);
        }
    }
}
