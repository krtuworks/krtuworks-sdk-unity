#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Krtuworks.Internal;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace Krtuworks.Tests
{
    /// <summary>
    /// Two real copies of the game erasing two accounts on one store: the erasure note is changed under the lock of every process that shares the store, so neither
    /// loses the other's entry and a finished account does not come back. The control run gives the secret store the scope a phone declares: the race itself.
    /// </summary>
    public class CrossProcessErasureTests
    {
        const string Note = "krtu:buried.test.native:erasing";

#if KRTU_PROCESS_HELPER
        static FileStore StoreOf(string root) => new FileStore(Path.Combine(root, "store"), offThread: true);

        static async Task SeedAsync(string root, string subject, int keys, bool noted)
        {
            var store = StoreOf(root);
            for (var i = 0; i < keys; i++) await store.SetAsync($"data:{subject}:{i}", "{}");
            if (noted) await store.SetAsync(Note, new JArray(subject).ToString(Newtonsoft.Json.Formatting.None));
        }

        static async Task<string[]> NamedAsync(string root)
        {
            var text = await StoreOf(root).GetAsync(Note);
            return text == null ? Array.Empty<string>() : JArray.Parse(text).Select(t => (string)t!).OrderBy(x => x, StringComparer.Ordinal).ToArray();
        }

        static async Task<string[]> DataAsync(string root, string subject) => (await StoreOf(root).KeysAsync($"data:{subject}:")).ToArray();
#endif

        static void NeedsTheHelper()
        {
#if !KRTU_PROCESS_HELPER
            Assert.Ignore("Needs a second process: the .NET test project starts its own program as the other copy of the game.");
#endif
        }

        [Test]
        public async Task TwoProcessesErasingTwoAccountsLoseNoNoteEntry_AHalfDoneAccountIsCleanedAtTheNextLaunch_ControlWithoutTheScopeTheEntryIsLost()
        {
            NeedsTheHelper();
#if KRTU_PROCESS_HELPER
            foreach (var locked in new[] { true, false })
            {
                var root = CrossProcessHelper.NewRoot();
                try
                {
                    await SeedAsync(root, "x", 3, false);
                    await SeedAsync(root, "y", 3, false);
                    // The first copy writes the note for x (after a 100 ms read) and ends before it removes anything; the second reads the list slowly (700 ms), erases y completely and writes its list after the first one's.
                    string[] Flags(int readMs, params string[] more) => (locked ? new string[0] : new[] { "--single" }).Concat(new[] { $"--slow-note-read={readMs}" }).Concat(more).ToArray();
                    var one = Flags(100, "--subject=x", "--die-after-note");
                    var two = Flags(700, "--subject=y");
                    await CrossProcessHelper.RunTogetherAsync(root, "erase", one, two);
                    Assert.That(await DataAsync(root, "y"), Is.Empty, "the finished account is gone");
                    // The launch after: it finishes what the note names.
                    await CrossProcessHelper.RunAloneAsync(root, "erase", "reopen", locked ? new[] { "--finish-left" } : new[] { "--single", "--finish-left" });
                    if (locked)
                    {
                        Assert.That(await DataAsync(root, "x"), Is.Empty, "the half-done account was named by the note and is cleaned at the next launch");
                        Assert.That(await NamedAsync(root), Is.Empty, "and the note is gone");
                    }
                    else
                    {
                        Assert.That(await DataAsync(root, "x"), Has.Length.EqualTo(3), "control: without the scope the entry of the half-done account was lost, so nothing cleans it");
                    }
                }
                finally { Directory.Delete(root, true); }
            }
#endif
            await Task.CompletedTask;
        }

        [Test]
        public async Task AnAccountThatFinishedIsNotWrittenBackByAnotherProcessThatReadTheNoteBefore_ControlWithoutTheScopeItComesBack()
        {
            NeedsTheHelper();
#if KRTU_PROCESS_HELPER
            foreach (var locked in new[] { true, false })
            {
                var root = CrossProcessHelper.NewRoot();
                try
                {
                    // x was named by an earlier launch and has nothing left; this launch finishes it while another copy starts erasing y.
                    await SeedAsync(root, "x", 0, true);
                    await SeedAsync(root, "y", 2, false);
                    // The copy that starts y reads the list slowly (700 ms) and writes it after the other copy has taken x off.
                    string[] Flags(int readMs, params string[] more) => (locked ? new string[0] : new[] { "--single" }).Concat(new[] { $"--slow-note-read={readMs}" }).Concat(more).ToArray();
                    var finishing = Flags(100, "--finish-left");
                    var starting = Flags(700, "--subject=y", "--die-after-note");
                    await CrossProcessHelper.RunTogetherAsync(root, "erase", finishing, starting);
                    var named = await NamedAsync(root);
                    if (locked) Assert.That(named, Is.EqualTo(new[] { "y" }), "the note names the half-done account only: the finished one stayed off");
                    else Assert.That(named, Does.Contain("x"), "control: without the scope the stale list brought the finished account back");
                }
                finally { Directory.Delete(root, true); }
            }
#endif
            await Task.CompletedTask;
        }
    }
}
