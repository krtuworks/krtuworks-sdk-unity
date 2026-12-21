#nullable enable
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Krtuworks.Internal;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace Krtuworks.Tests
{
    /// <summary>
    /// The banner ledger holds the lines of several accounts in one record, so no key names the erased account: its lines are taken out by the erasure and by the
    /// sweep of what another copy of the game erased, under the ledger's own lock; the lines of the other accounts stay.
    /// </summary>
    public class SharedOwnerRecordTests
    {
        const string Client = "buried.test.native";
        const string Key = "krtu:buried.test.native:ads:banner";
        const string Gone = "pw_guest_aaaaaaaaaaaa";
        const string Stays = "pw_guest_bbbbbbbbbbbb";

        sealed class Copy
        {
            internal readonly ErasedOwners Erased = new ErasedOwners(Client);
            internal readonly IKrtuStore Store;
            internal readonly AdsBannerLedger Ledger;

            internal Copy(MemoryStore shared)
            {
                Store = Erased.Guard(shared);
                var options = Resolved.From(new FakeServer().Options(null, null, o => o.Store = Store));
                // Adding counts never asks the server.
                Ledger = new AdsBannerLedger(options, Store, null!, () => null, CancellationToken.None);
            }

            internal OwnerErasure Erasure() =>
                new OwnerErasure(Store, Client, ProcessScope.Single, Erased.FenceAsync, new PlayerData[] { new SharedOwnerRecords(Store, Client) }, () => null, _ => Task.FromResult(true));
        }

        static async Task<string[]> OwnersAsync(IKrtuStore store)
        {
            var raw = await store.GetAsync(Key);
            return raw == null ? Array.Empty<string>() : JArray.Parse(raw).Select(d => (string)d["owner"]!).Distinct().OrderBy(o => o, StringComparer.Ordinal).ToArray();
        }

        static async Task SeedAsync(Copy copy)
        {
            await copy.Ledger.AddAsync(Gone, "s1", "strip", 3);
            await copy.Ledger.AddAsync(Stays, "s1", "strip", 5);
            await copy.Ledger.AddAsync(Gone, "s2", "strip", 1);
        }

        [Test]
        public async Task AnErasedAccountsBannerLinesAreTakenOutOfTheSharedLedger_ControlTheOtherAccountsLinesStay_AndALateCountForTheErasedOneIsDropped()
        {
            var shared = new MemoryStore();
            var copy = new Copy(shared);
            await SeedAsync(copy);
            Assert.That(await OwnersAsync(shared), Is.EqualTo(new[] { Gone, Stays }));

            await copy.Erasure().EraseAsync(Gone);

            Assert.That(await OwnersAsync(shared), Is.EqualTo(new[] { Stays }), "only the account that stays has lines");
            var kept = JArray.Parse((await shared.GetAsync(Key))!);
            Assert.That(kept.Single()["count"]!.Value<int>(), Is.EqualTo(5), "control: the line that stays is whole");
            await copy.Ledger.AddAsync(Gone, "s3", "strip", 2);
            Assert.That(await OwnersAsync(shared), Is.EqualTo(new[] { Stays }), "a count that was on its way for the erased account does not land");
        }

        [Test]
        public async Task TheRecordGoesWhenTheErasedAccountHadTheOnlyLines()
        {
            var shared = new MemoryStore();
            var copy = new Copy(shared);
            await copy.Ledger.AddAsync(Gone, "s1", "strip", 3);
            await copy.Erasure().EraseAsync(Gone);
            Assert.That(await shared.GetAsync(Key), Is.Null);
        }

        [Test]
        public async Task AnotherCopysErasureLeavesNoLinesOfTheAccountInTheSharedLedger_AStartSweepFinishesWhatItLeft_ControlTheOtherAccountsLinesStay()
        {
            var shared = new MemoryStore();
            var first = new Copy(shared);
            var second = new Copy(shared);
            await SeedAsync(first);

            // The first copy only got as far as its mark (it ended before it took any line out): the second copy finds the mark at its start.
            await first.Erased.FenceAsync(Gone);
            Assert.That(await OwnersAsync(shared), Is.EqualTo(new[] { Gone, Stays }), "the mark alone takes nothing out");

            await second.Erased.SweepAsync();

            Assert.That(await OwnersAsync(shared), Is.EqualTo(new[] { Stays }));
            Assert.That(JArray.Parse((await shared.GetAsync(Key))!).Single()["count"]!.Value<int>(), Is.EqualTo(5), "control: the line that stays is whole");
        }

        [Test]
        public async Task ASweepWithNoMarkLeavesTheLedgerAsItIs()
        {
            var shared = new MemoryStore();
            var copy = new Copy(shared);
            await SeedAsync(copy);
            var before = await shared.GetAsync(Key);
            await copy.Erased.SweepAsync();
            Assert.That(await shared.GetAsync(Key), Is.EqualTo(before));
        }

        [Test]
        public async Task ALedgerThatCannotBeReadIsLeftAloneByTheErasure()
        {
            var shared = new MemoryStore();
            var copy = new Copy(shared);
            await shared.SetAsync(Key, "{broken");
            await copy.Erasure().EraseAsync(Gone);
            Assert.That(await shared.GetAsync(Key), Is.EqualTo("{broken"));
        }
    }
}
