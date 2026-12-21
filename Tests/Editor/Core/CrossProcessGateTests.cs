#nullable enable
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using NUnit.Framework;

namespace Krtuworks.Tests
{
    /// <summary>
    /// Two real copies of the game on one store, each changing the same stored record (a banner impression on the ledger's one line, a step on one purchase record): the section
    /// that reads the record and writes it back is held across the processes that share the store, so no change is lost. The control run gives the store the scope a phone
    /// declares: the race itself.
    /// </summary>
    public class CrossProcessGateTests
    {
        const int Each = 60;

#if KRTU_PROCESS_HELPER
        static async Task<int> TotalAfterAsync(string kind, bool locked)
        {
            var root = CrossProcessHelper.NewRoot();
            try
            {
                string[] Flags() => new[] { $"--kind={kind}", $"--count={Each}" }.Concat(locked ? new string[0] : new[] { "--single" }).ToArray();
                if (kind == "records") await CrossProcessHelper.RunAloneAsync(root, "gate", "seed", $"--kind={kind}", "--seed", "--count=0");
                await CrossProcessHelper.RunTogetherAsync(root, "gate", Flags(), Flags());
                var counted = await CrossProcessHelper.RunAloneAsync(root, "gate", "counter", $"--kind={kind}", "--total");
                return (int)counted["total"]!;
            }
            finally { Directory.Delete(root, true); }
        }
#endif

        static void NeedsTheHelper()
        {
#if !KRTU_PROCESS_HELPER
            Assert.Ignore("Needs a second process: the .NET test project starts its own program as the other copy of the game.");
#endif
        }

        [Test]
        public async Task TwoProcessesCountingBannerImpressionsOnTheSharedLedgerLoseNone_ControlWithoutTheScopeSomeAreLost()
        {
            NeedsTheHelper();
#if KRTU_PROCESS_HELPER
            Assert.That(await TotalAfterAsync("ledger", true), Is.EqualTo(2 * Each), "every impression of both copies is on the ledger");
            Assert.That(await TotalAfterAsync("ledger", false), Is.LessThan(2 * Each), "control: without the scope the copies overwrite each other's line");
#endif
            await Task.CompletedTask;
        }

        [Test]
        public async Task TwoProcessesChangingAPurchaseRecordLoseNoStep_ControlWithoutTheScopeSomeAreLost()
        {
            NeedsTheHelper();
#if KRTU_PROCESS_HELPER
            Assert.That(await TotalAfterAsync("records", true), Is.EqualTo(2 * Each), "every step of both copies is in the record");
            Assert.That(await TotalAfterAsync("records", false), Is.LessThan(2 * Each), "control: without the scope the copies overwrite each other's change");
#endif
            await Task.CompletedTask;
        }
    }
}
