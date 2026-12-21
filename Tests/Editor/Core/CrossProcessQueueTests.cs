#nullable enable
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using NUnit.Framework;

namespace Krtuworks.Tests
{
    /// <summary>
    /// Two real copies of the game on one store, each adding to the same queue: the section that reads the queue and writes it back is held across the processes that
    /// share the store (the scope the store names), so no addition is lost. The control run gives the store the scope a phone declares: the race itself.
    /// </summary>
    public class CrossProcessQueueTests
    {
        const int Each = 60;

#if KRTU_PROCESS_HELPER
        static async Task<int> WaitingAfterAsync(string kind, bool locked)
        {
            var root = CrossProcessHelper.NewRoot();
            try
            {
                string[] Flags() => new[] { $"--kind={kind}", $"--count={Each}" }.Concat(locked ? new string[0] : new[] { "--single" }).ToArray();
                await CrossProcessHelper.RunTogetherAsync(root, "add", Flags(), Flags());
                var counted = await CrossProcessHelper.RunAloneAsync(root, "add", "counter", $"--kind={kind}", "--count-only");
                return (int)counted["waiting"]!;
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
        public async Task TwoProcessesReportingProgressLoseNothing_ControlWithoutTheScopeSomeAreLost()
        {
            NeedsTheHelper();
#if KRTU_PROCESS_HELPER
            Assert.That(await WaitingAfterAsync("progress", true), Is.EqualTo(2 * Each), "every unlock of both copies is kept");
            Assert.That(await WaitingAfterAsync("progress", false), Is.LessThan(2 * Each), "control: without the scope the copies overwrite each other's record");
#endif
            await Task.CompletedTask;
        }

        [Test]
        public async Task TwoProcessesQueueingEventsLoseNone()
        {
            NeedsTheHelper();
#if KRTU_PROCESS_HELPER
            Assert.That(await WaitingAfterAsync("events", true), Is.EqualTo(2 * Each), "every event of both copies is kept");
#endif
            await Task.CompletedTask;
        }

        [Test]
        public async Task AnotherCopyHoldingTheEventQueuesSectionKeepsThisCopyFromWriting_ControlWithoutTheScopeItWritesAtOnce()
        {
            NeedsTheHelper();
#if KRTU_PROCESS_HELPER
            foreach (var locked in new[] { true, false })
            {
                var root = CrossProcessHelper.NewRoot();
                try
                {
                    // The other copy holds the section the queue's own key names (the anonymous player's events) through the scope of the shared folder.
                    var holder = CrossProcessHelper.Start(root, "hold", "holder", $"--lock={CrossProcessHelper.Prefix}events:anon");
                    await holder.Answered.Task;
                    var adder = CrossProcessHelper.Start(root, "add", "adder", new[] { "--kind=events", "--count=5", "--alone" }.Concat(locked ? new string[0] : new[] { "--single" }).ToArray());
                    if (locked)
                    {
                        await Task.Delay(2500);
                        Assert.That(adder.Answered.Task.IsCompleted, Is.False, "it waits for the section while the other copy holds it");
                        await holder.Process.StandardInput.WriteLineAsync();
                        await adder.ResultAsync();
                    }
                    else
                    {
                        await adder.ResultAsync();
                        Assert.That(holder.Process.HasExited, Is.False, "control: without the scope it wrote while the other copy still held the section");
                        await holder.Process.StandardInput.WriteLineAsync();
                    }
                    await holder.ResultAsync();
                    var counted = await CrossProcessHelper.RunAloneAsync(root, "add", "counter", "--kind=events", "--count-only");
                    Assert.That((int)counted["waiting"]!, Is.EqualTo(5));
                }
                finally { Directory.Delete(root, true); }
            }
#endif
            await Task.CompletedTask;
        }
    }
}
