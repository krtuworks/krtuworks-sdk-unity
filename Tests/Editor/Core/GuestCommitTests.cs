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
    /// The tokens of a guest are the commit point of the guest sign-in (nothing after them fails the call, the app is told once), and a start-over about a
    /// refused key drops it only when nobody opened it since, whatever a store failure in a first attempt did to what this client remembers.
    /// </summary>
    public class GuestCommitTests
    {
        const string Terms = "TERMS:v1 PRIVACY:v2";
        const string Guest = "pw_guest_aaaaaaaaaaaa";
        const string Prefix = "krtu:buried.test.native:";
        const string KeyName = Prefix + "deviceKey";
        const string TokensName = Prefix + "tokens";

        /// <summary>A store that refuses, once or for good, the calls a test names.</summary>
        sealed class FlakyStore : ISecretStore, IProcessScoped
        {
            internal readonly MemoryStore Inner = new MemoryStore();
            internal Func<string, string, bool>? Once;
            internal Func<string, string, bool>? Always;
            public ProcessScope ProcessScope => ProcessScope.Single;

            void Check(string op, string key)
            {
                if (Always != null && Always(op, key)) throw new InvalidOperationException("the store refused");
                if (Once != null && Once(op, key))
                {
                    Once = null;
                    throw new InvalidOperationException("the store refused once");
                }
            }

            public Task<string?> GetAsync(string key)
            {
                Check("get", key);
                return Inner.GetAsync(key);
            }

            public Task<IReadOnlyList<string>> KeysAsync(string prefix) => Inner.KeysAsync(prefix);

            public Task SetAsync(string key, string value)
            {
                Check("set", key);
                return Inner.SetAsync(key, value);
            }

            public Task DeleteAsync(string key)
            {
                Check("delete", key);
                return Inner.DeleteAsync(key);
            }
        }

        sealed class Rig
        {
            internal readonly FakeServer Server = new FakeServer();
            internal readonly FlakyStore Store = new FlakyStore();
            internal int RefuseKeys;

            internal Rig()
            {
                Server.GuestRoutes(Guest);
                var original = Server.RouteFor("POST", "/oidc/token");
                Server.OnAsync("POST", "/oidc/token", async call =>
                {
                    if (call.Field("grant_type") == Identity.DeviceKeyGrant && RefuseKeys > 0)
                    {
                        RefuseKeys -= 1;
                        return FakeServer.OAuthError("invalid_grant", "The device key proof was refused: the challenge is unknown, used or expired.");
                    }
                    return await original(call);
                });
            }

            internal Identity NewIdentity() => new Identity(Resolved.From(Server.Options(new MemoryStore(), null, o => { o.Store = Store; o.Secrets = Store; })), Store, Store, Server, new Clock(), null);

            /// <summary>The refusal screen's key and attempt number (what the ready-made screen passes back with the choice).</summary>
            internal async Task<(string Thumbprint, long Attempt)> Screen(Identity identity)
            {
                RefuseKeys = 1;
                var e = await AsyncAssert.ThrowsAsync<KrtuworksException>(() => identity.SignInAsGuestAsync(null, null, false));
                Assert.That(e.Code, Is.EqualTo("device_key_refused"));
                return ((string)e.Details["keyThumbprint"]!, (long)e.Details["keyAttempt"]!);
            }

            internal async Task<string> Refused(Identity identity) => (await Screen(identity)).Thumbprint;

            internal async Task<string?> KeyThumbprint() => (JObject.Parse((await Store.Inner.GetAsync(KeyName)) ?? "{}"))["thumbprint"]?.ToString();
        }

        static async Task<string?> CodeOf(Func<Task> work)
        {
            try
            {
                await work();
                return null;
            }
            catch (KrtuworksException e) { return e.Code; }
        }

        [Test]
        public async Task AReadOfTheDeviceKeyThatFailsAfterTheGuestIsSignedInDoesNotFailTheCall_OneEventTheSessionIsStored_ControlNoFault()
        {
            foreach (var fault in new[] { true, false })
            {
                var rig = new Rig();
                var identity = rig.NewIdentity();
                var heard = new List<IdentityChange>();
                identity.Changed += heard.Add;
                var tokensWritten = false;
                if (fault)
                {
                    rig.Store.Once = (op, key) =>
                    {
                        if (op == "set" && key == TokensName) tokensWritten = true;
                        return tokensWritten && op == "get" && key == KeyName;
                    };
                }
                var player = await identity.SignInAsGuestAsync("2000-01-01", Terms, false);
                Assert.That(player.Subject, Is.EqualTo(Guest), $"fault {fault}: the call returns the player");
                Assert.That(heard.Count(c => c.Type == "guest"), Is.EqualTo(1), $"fault {fault}: the app is told once");
                Assert.That(await rig.Store.Inner.GetAsync(TokensName), Is.Not.Null, $"fault {fault}: the session is stored");
                Assert.That((await identity.SignInAsGuestAsync(null, null, false)).Subject, Is.EqualTo(Guest));
                Assert.That(heard.Count(c => c.Type == "guest"), Is.EqualTo(1), $"fault {fault}: asking again does not tell again");
            }
        }

        [Test]
        public async Task AStoreThatRefusesTheSessionItselfDoesNotFailTheGuestCallEither_TheGuestPlaysFromMemoryToldOnce()
        {
            var rig = new Rig();
            var identity = rig.NewIdentity();
            var heard = new List<IdentityChange>();
            identity.Changed += heard.Add;
            rig.Store.Always = (op, key) => op == "set" && key == TokensName;
            var player = await identity.SignInAsGuestAsync("2000-01-01", Terms, false);
            Assert.That(player.Subject, Is.EqualTo(Guest));
            Assert.That(heard.Count(c => c.Type == "guest"), Is.EqualTo(1));
            Assert.That(identity.Player?.Subject, Is.EqualTo(Guest));
            Assert.That((await identity.SignInAsGuestAsync(null, null, false)).Subject, Is.EqualTo(Guest));
            Assert.That(heard.Count(c => c.Type == "guest"), Is.EqualTo(1));
        }

        [TestCase("with the key and attempt of the screen")]
        [TestCase("with the key of the screen")]
        [TestCase("without a key")]
        public async Task AStaleNewGuestChoiceDropsTheKeyOnlyWhenNobodyOpenedItSinceTheRefusal_FourRows(string form)
        {
            foreach (var row in new[] { "nobody", "otherInGame", "refusedClientLeft", "otherLeft" })
            {
                var rig = new Rig();
                var a = rig.NewIdentity();
                var b = rig.NewIdentity();
                await b.SignInAsGuestAsync("2000-01-01", Terms, false);
                await b.SignOutAsync();
                var (thumbprint, attempt) = await rig.Screen(a);
                if (row == "otherInGame" || row == "otherLeft")
                {
                    await b.SignInAsGuestAsync(null, null, false);
                    if (row == "otherLeft") await b.SignOutAsync();
                }
                if (row == "refusedClientLeft")
                {
                    await a.SignInAsGuestAsync(null, null, false);
                    await a.SignOutAsync();
                }
                if (form == "without a key") await a.StartNewGuestAsync();
                else if (form == "with the key of the screen") await a.StartNewGuestAsync(thumbprint);
                else await a.StartNewGuestAsync(thumbprint, attempt);
                var kept = row != "nobody";
                Assert.That(await rig.Store.Inner.GetAsync(KeyName) != null, Is.EqualTo(kept), $"{row}: the key {(kept ? "stays" : "goes")}");
                var next = rig.NewIdentity();
                var outcome = await CodeOf(() => next.SignInAsGuestAsync(null, null, false));
                Assert.That(outcome, Is.EqualTo(kept ? null : "birth_date_required"), $"{row}: the next sign-in without answers");
            }
        }

        [Test]
        public async Task AnOldRefusalScreenCannotDropAKeyThatWasOpenedAfterItEvenWhenANewerRefusalOfTheSameKeyCameSince_AScreenOfItsOwnAttemptCan()
        {
            var rig = new Rig();
            var a = rig.NewIdentity();
            var b = rig.NewIdentity();
            await b.SignInAsGuestAsync("2000-01-01", Terms, false);
            await b.SignOutAsync();
            var first = await rig.Screen(a);
            await b.SignInAsGuestAsync(null, null, false);
            await b.SignOutAsync();
            var second = await rig.Screen(a);
            Assert.That(second.Thumbprint, Is.EqualTo(first.Thumbprint));
            Assert.That(second.Attempt, Is.GreaterThan(first.Attempt));
            await a.StartNewGuestAsync(first.Thumbprint, first.Attempt);
            Assert.That(await rig.KeyThumbprint(), Is.EqualTo(first.Thumbprint), "the old screen leaves the key");
            await a.StartNewGuestAsync(second.Thumbprint, second.Attempt);
            Assert.That(await rig.KeyThumbprint(), Is.Null, "control: the screen of the newest refusal, nobody opened since, drops it");
        }

        [Test]
        public async Task AStoreThatCannotTakeTheCountStopsTheAttemptBeforeTheServerIsAsked_ThenTheRetryOpensAndTheOldScreenKeepsTheKey()
        {
            var rig = new Rig();
            var a = rig.NewIdentity();
            var b = rig.NewIdentity();
            await b.SignInAsGuestAsync("2000-01-01", Terms, false);
            await b.SignOutAsync();
            var first = await rig.Screen(a);
            var grants = rig.Server.Count("POST", "/oidc/token");
            rig.Store.Once = (op, key) => op == "set" && key == KeyName;
            Assert.That(await CodeOf(() => b.SignInAsGuestAsync(null, null, false)), Is.EqualTo("storage_unavailable"));
            Assert.That(rig.Server.Count("POST", "/oidc/token"), Is.EqualTo(grants), "the server was not asked");
            Assert.That(b.Player, Is.Null, "no guest opened with a count that was not kept");
            await b.SignInAsGuestAsync(null, null, false);
            await b.SignOutAsync();
            await a.StartNewGuestAsync(first.Thumbprint, first.Attempt);
            Assert.That(await rig.KeyThumbprint(), Is.EqualTo(first.Thumbprint));
        }

        [Test]
        public async Task AChoiceWhoseAttemptNumberIsUnknownOrAStoreThatDoesNotAnswerKeepsTheKey_ControlTheScreenOfAnUnopenedRefusalDropsIt()
        {
            var rig = new Rig();
            var a = rig.NewIdentity();
            var other = rig.NewIdentity();
            await other.SignInAsGuestAsync("2000-01-01", Terms, false);
            await other.SignOutAsync();
            var shown = await rig.Screen(a);
            await other.StartNewGuestAsync(shown.Thumbprint);
            Assert.That(await rig.KeyThumbprint(), Is.EqualTo(shown.Thumbprint), "a client that never saw this refusal and names no attempt changes nothing");
            rig.Store.Once = (op, key) => op == "get" && key == KeyName;
            try { await a.StartNewGuestAsync(shown.Thumbprint, shown.Attempt); } catch (Exception) { }
            Assert.That(await rig.KeyThumbprint(), Is.EqualTo(shown.Thumbprint), "an unreadable key is kept");
            await a.StartNewGuestAsync(shown.Thumbprint, shown.Attempt);
            Assert.That(await rig.KeyThumbprint(), Is.Null);
        }

        [TestCase(true, "read")]
        [TestCase(true, "delete")]
        [TestCase(false, "read")]
        [TestCase(false, "delete")]
        public async Task AFirstAttemptTheStoreFailedDoesNotLetTheRetryDropTheKeyAnotherClientMadeAfterStartingOver(bool withKey, string failure)
        {
            var rig = new Rig();
            var a = rig.NewIdentity();
            var c = rig.NewIdentity();
            var b = rig.NewIdentity();
            await b.SignInAsGuestAsync("2000-01-01", Terms, false);
            await b.SignOutAsync();
            var k = await rig.Refused(a);
            await rig.Refused(c);
            await c.StartNewGuestAsync(k);
            await c.SignInAsGuestAsync("2000-01-01", Terms, false);
            await c.SignOutAsync();
            var k2 = await rig.KeyThumbprint();
            Assert.That(k2, Is.Not.EqualTo(k));
            rig.Store.Once = (op, key) => op == (failure == "read" ? "get" : "delete") && key == KeyName;
            try { await a.StartNewGuestAsync(withKey ? k : null); } catch (Exception) { }
            await a.StartNewGuestAsync(withKey ? k : null);
            Assert.That(await rig.KeyThumbprint(), Is.EqualTo(k2), $"{failure} failure first: the key of the newer guest stays");
        }

        [Test]
        public async Task ControlAfterAFailedFirstAttemptTheRetryStillDropsTheRefusedKeyNobodyOpened()
        {
            var rig = new Rig();
            var a = rig.NewIdentity();
            var b = rig.NewIdentity();
            await b.SignInAsGuestAsync("2000-01-01", Terms, false);
            await b.SignOutAsync();
            await rig.Refused(a);
            rig.Store.Once = (op, key) => op == "get" && key == KeyName;
            try { await a.StartNewGuestAsync(); } catch (Exception) { }
            await a.StartNewGuestAsync();
            Assert.That(await rig.Store.Inner.GetAsync(KeyName), Is.Null);
        }
    }
}
