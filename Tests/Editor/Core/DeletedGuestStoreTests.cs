#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Krtuworks.Internal;
using NUnit.Framework;

namespace Krtuworks.Tests
{
    /// <summary>A deleted guest (and a merged one) ends in the running game whatever part of the local cleanup the store refuses.</summary>
    public class DeletedGuestStoreTests
    {
        const string Terms = "TERMS:v1 PRIVACY:v2";
        const string Guest = "pw_guest_aaaaaaaaaaaa";
        const string Prefix = "krtu:buried.test.native:";

        /// <summary>A store that refuses the calls named by <see cref="Refuses"/> while <see cref="Broken"/>.</summary>
        sealed class FaultyStore : ISecretStore
        {
            internal readonly MemoryStore Inner = new MemoryStore();
            internal bool Broken;
            internal Func<string, string, bool> Refuses = (_, _) => false;

            void Check(string op, string key)
            {
                if (Broken && Refuses(op, key)) throw new InvalidOperationException("the store refused");
            }

            public Task<string?> GetAsync(string key) => Inner.GetAsync(key);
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
            internal FaultyStore Store = new FaultyStore();
            internal Identity Identity = null!;
            internal readonly List<IdentityChange> Changes = new List<IdentityChange>();
            internal string KeyRefusal = "";
        }

        static async Task<Rig> Start(string why, Func<string, string, bool> refuses)
        {
            var rig = new Rig { KeyRefusal = why };
            var server = new FakeServer();
            server.GuestRoutes(Guest);
            var opts = Resolved.From(server.Options(new MemoryStore()));
            rig.Identity = new Identity(opts, rig.Store, rig.Store, server, new Clock(), null);
            await rig.Identity.SignInAsGuestAsync("2000-01-01", Terms, false);
            var routes = server.RouteFor("POST", "/oidc/token");
            server.OnAsync("POST", "/oidc/token", async call =>
            {
                if (call.Field("grant_type") == "refresh_token") return FakeServer.OAuthError("invalid_grant", "grant request is invalid");
                if (call.Field("grant_type") == Identity.DeviceKeyGrant && rig.KeyRefusal != "") return FakeServer.OAuthError("invalid_grant", rig.KeyRefusal);
                return await routes(call);
            });
            rig.Identity.Changed += rig.Changes.Add;
            rig.Store.Refuses = refuses;
            rig.Store.Broken = true;
            return rig;
        }

        static IEnumerable<TestCaseData> Failures()
        {
            yield return new TestCaseData((Func<string, string, bool>)((op, key) => op == "delete" && key == Prefix + "deviceKey")).SetName("DeviceKeyDelete");
            yield return new TestCaseData((Func<string, string, bool>)((op, key) => op == "set" && key == Prefix + "meta")).SetName("MetaSave");
            yield return new TestCaseData((Func<string, string, bool>)((op, key) => op == "delete" && key == Prefix + "tokens")).SetName("TokenDelete");
            yield return new TestCaseData((Func<string, string, bool>)((_, _) => false)).SetName("NothingRefused_Control");
        }

        [TestCaseSource(nameof(Failures))]
        public async Task ADeletedGuestEndsInThisProcessWithOneSignOutWhateverTheStoreRefuses_TheRestIsDoneOnTheNextGuestCall(Func<string, string, bool> refuses)
        {
            var rig = await Start("account_deleted", refuses);
            await rig.Store.Inner.SetAsync(Prefix + "meta", Json.Write(new IdentityMeta { GuestRequest = new GuestRequest { BirthDate = "2000-01-01", AcceptedTerms = Terms } }));
            var e = await AsyncAssert.ThrowsAsync<KrtuworksException>(() => rig.Identity.AccessTokenAsync(true));
            Assert.That(e.Code, Is.EqualTo("account_deleted"), e.Message);
            Assert.That(rig.Identity.Player, Is.Null, "no player is left in memory");
            Assert.That(rig.Changes.Select(c => (c.Type, c.Reason, c.PreviousSubject)), Is.EqualTo(new[] { ("signed_out", (string?)"account_deleted", (string?)Guest) }), "one sign-out");
            rig.Store.Broken = false;
            rig.KeyRefusal = "";
            var again = await AsyncAssert.ThrowsAsync<KrtuworksException>(() => rig.Identity.SignInAsGuestAsync(null, null, false));
            Assert.That(again.Code, Is.EqualTo("birth_date_required"), "the age screen comes again");
            var key = await Json.Get<DeviceKey>(rig.Store, Prefix + "deviceKey");
            Assert.That(key?.Subject, Is.Null, "the deleted guest's key is gone (only a new unknown key may stand)");
            Assert.That((await Json.Get<IdentityMeta>(rig.Store, Prefix + "meta"))?.GuestRequest, Is.Null, "the kept age answers are dropped");
            Assert.That(rig.Changes.Count, Is.EqualTo(1), "the retry tells nothing again");
        }

        [TestCase(true)]
        [TestCase(false)]
        public async Task AMergedGuestEndsEvenWhenTheStoreRefusesToRecordTheMergeCheck_ControlAWorkingStoreRecordsTheOwner(bool broken)
        {
            var rig = await Start("account_merged", (op, key) => broken && op == "set" && key == Prefix + "meta");
            var e = await AsyncAssert.ThrowsAsync<KrtuworksException>(() => rig.Identity.AccessTokenAsync(true));
            Assert.That(e.Code, Is.EqualTo("account_merged"));
            Assert.That(rig.Identity.Player, Is.Null);
            Assert.That(rig.Changes.Count(c => c.Type == "merged"), Is.EqualTo(1));
            rig.Store.Broken = false;
            Assert.That(await rig.Identity.WaitingOwnersAsync(), Is.EqualTo(new[] { Guest }), "the owner still waits for its merge check");
        }
    }
}
