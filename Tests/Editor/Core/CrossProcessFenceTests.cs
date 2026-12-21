#nullable enable
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using NUnit.Framework;

namespace Krtuworks.Tests
{
    /// <summary>
    /// Two real copies of the game on one store: one erases an account while the other holds a write for it. The erasure leaves a permanent mark in the store,
    /// so the write that lands afterwards takes itself away (control: a write for another account stays).
    /// </summary>
    public class CrossProcessFenceTests
    {
        const string Client = "krtu:buried.test.native:";

        [Test]
        public async Task AWriteTheOtherCopyHeldWhileTheFirstErasedItsOwnerDoesNotSurvive_ControlAnotherOwnersWriteStays()
        {
            await Task.CompletedTask;
#if !KRTU_PROCESS_HELPER
            Assert.Ignore("Needs a second process: the .NET test project starts its own program as the other copy of the game.");
#else
            var root = CrossProcessHelper.NewRoot();
            try
            {
                var fence = new[] { "--role=fence", "--subject=pw_gone", "--after-ms=100" };
                var held = new[] { "--role=held", "--subject=pw_gone", "--other=pw_stays", "--hold-ms=900" };
                await CrossProcessHelper.RunTogetherAsync(root, "fence-race", fence, held);
                var store = new FileStore(Path.Combine(root, "store"), offThread: true);
                Assert.That(await store.GetAsync($"{Client}events:pw_gone"), Is.Null, "the write held while the account was erased is gone");
                Assert.That(await store.GetAsync($"{Client}events:pw_stays"), Is.EqualTo("{}"), "control: the write of another account stays");
                Assert.That((await store.KeysAsync(Client)).Any(k => k.Contains("pw_gone")), Is.False, "and no key of the store names the deleted account");
            }
            finally { Directory.Delete(root, true); }
#endif
        }
    }
}
