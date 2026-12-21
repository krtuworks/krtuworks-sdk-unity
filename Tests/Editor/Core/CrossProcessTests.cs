#nullable enable
using System;
using System.Linq;
using System.Threading.Tasks;
using Krtuworks.Internal;
using NUnit.Framework;

namespace Krtuworks.Tests
{
    /// <summary>
    /// Two real copies of the game on one store (the .NET test project starts its own program as the second one; in the engine's runner these are ignored).
    /// What each copy does is the same on both sides of every test; the control run gives the secret store the scope a phone declares, which is the race itself.
    /// </summary>
    public class CrossProcessTests
    {
#if KRTU_PROCESS_HELPER
        static string[] Grants(string root) => CrossProcessHelper.Log(root).Where(l => l.StartsWith("grant ")).ToArray();

        static string[] Keys(string root) => Grants(root).Select(l => l.Split(' ')[1]).Distinct().ToArray();

        static string[] Refreshes(string root) => CrossProcessHelper.Log(root).Where(l => l.StartsWith("refresh ")).ToArray();

        static string[] Replays(string root) => CrossProcessHelper.Log(root).Where(l => l.StartsWith("replay ")).ToArray();
#endif

        static void NeedsTheHelper()
        {
#if !KRTU_PROCESS_HELPER
            Assert.Ignore("Needs a second process: the .NET test project starts its own program as the other copy of the game.");
#endif
        }

        [Test]
        public async Task TwoProcessesStartingForTheFirstTimeOnOneStoreMakeOneKeyAndOneGuest_ControlOneProcessAloneAndTheSameRunWithoutTheLock()
        {
            NeedsTheHelper();
#if KRTU_PROCESS_HELPER
            // The second copy read the empty key slot and was held up (400 ms) while the first made its key and its guest.
            var shared = CrossProcessHelper.NewRoot();
            try
            {
                var answers = await CrossProcessHelper.RunTogetherAsync(shared, "first-launch", new string[0], new[] { "--stale-key-read=400" });
                Assert.That(Keys(shared), Has.Length.EqualTo(1), "the server heard of one key");
                Assert.That(Grants(shared), Has.Length.EqualTo(1), "and made one guest: the copy that waited took what the other wrote");
                Assert.That(answers[0]["subject"]!.ToString(), Is.EqualTo(answers[1]["subject"]!.ToString()), "both copies play the same guest");
                var stored = await CrossProcessHelper.StoredAsync<StoredTokens>(shared, "tokens");
                var key = await CrossProcessHelper.StoredAsync<DeviceKey>(shared, "deviceKey");
                Assert.That(stored!.Subject, Is.EqualTo(answers[0]["subject"]!.ToString()), "the tokens the device keeps are that guest's");
                Assert.That(Keys(shared)[0], Is.EqualTo(key!.Thumbprint), "and the key it keeps is the one the server knows");
            }
            finally { System.IO.Directory.Delete(shared, true); }

            // Control: a copy alone is as it was.
            var alone = CrossProcessHelper.NewRoot();
            try
            {
                await CrossProcessHelper.RunAloneAsync(alone, "first-launch", "one");
                Assert.That(Grants(alone), Has.Length.EqualTo(1));
            }
            finally { System.IO.Directory.Delete(alone, true); }

            // Control: the same two copies on a store that declares one process only (a phone's) race: two keys, two guests, and the device keeps one of them.
            var raced = CrossProcessHelper.NewRoot();
            try
            {
                var answers = await CrossProcessHelper.RunTogetherAsync(raced, "first-launch", new[] { "--single" }, new[] { "--single", "--stale-key-read=400" });
                Assert.That(Keys(raced), Has.Length.EqualTo(2), "without the lock the run is the race the lock closes");
                Assert.That(answers[0]["subject"]!.ToString(), Is.Not.EqualTo(answers[1]["subject"]!.ToString()));
            }
            finally { System.IO.Directory.Delete(raced, true); }
#endif
            await Task.CompletedTask;
        }

        [Test]
        public async Task TwoProcessesRefreshingTheSameTokensSpendTheRefreshTokenOnce_ControlWithoutTheLockTheSecondOneIsRefusedAsAReplay()
        {
            NeedsTheHelper();
#if KRTU_PROCESS_HELPER
            foreach (var locked in new[] { true, false })
            {
                var root = CrossProcessHelper.NewRoot();
                try
                {
                    var flags = locked ? new string[0] : new[] { "--single" };
                    await CrossProcessHelper.RunAloneAsync(root, "first-launch", "seed", flags);
                    var answers = await CrossProcessHelper.RunTogetherAsync(root, "refresh", flags, flags);
                    if (locked)
                    {
                        Assert.That(Refreshes(root), Has.Length.EqualTo(1), "the refresh token was spent once: " + string.Join(" | ", CrossProcessHelper.Log(root)));
                        Assert.That(Replays(root), Is.Empty, "the other copy took the tokens the first wrote and asked for nothing");
                        Assert.That(Grants(root), Has.Length.EqualTo(1), "and no guest was signed in again");
                        Assert.That(answers[0]["access"]!.ToString(), Is.EqualTo(answers[1]["access"]!.ToString()), "both play on the same access token");
                    }
                    else Assert.That(Replays(root), Is.Not.Empty, "without the lock the same run replays a spent refresh token");
                }
                finally { System.IO.Directory.Delete(root, true); }
            }
#endif
            await Task.CompletedTask;
        }

        [Test]
        public async Task AnIdentityLockAnotherProcessHoldsIsGivenUpAfterTheWaitAndTheStepDoesNotRun_ControlTheLockIsFreeWhenItsHolderEnds()
        {
            NeedsTheHelper();
#if KRTU_PROCESS_HELPER
            var root = CrossProcessHelper.NewRoot();
            try
            {
                var directory = CrossProcessHelper.SecretsOf(root);
                var holder = CrossProcessHelper.Start(root, "hold", "holder");
                Assert.That(await Task.WhenAny(holder.Answered.Task, Task.Delay(TimeSpan.FromSeconds(60))), Is.SameAs(holder.Answered.Task), "the holder took the lock");
                var brief = new SealedFileStore(directory, new CrossProcessHelper.FixedMaster(), ProcessScope.SharedFolder(directory, TimeSpan.FromMilliseconds(400)));
                var server = new FakeServer();
                server.GuestRoutes();
                var options = server.Options(null, null, o => { o.Secrets = brief; });
                var identity = new Identity(Resolved.From(options), new MemoryStore(), brief, server, new Clock(), null);
                var failure = await AsyncAssert.ThrowsAsync<KrtuworksException>(() => identity.SignInAsGuestAsync("2000-01-01", "TERMS:v1 PRIVACY:v2", false));
                Assert.That(failure.Code, Is.EqualTo("secret_storage_unavailable"));
                Assert.That(server.Calls, Is.Empty, "the step did not run without the lock");

                // Control: the holder ends (it is killed here, as a crash would end it): the lock is free at once and the same step runs.
                holder.Process.Kill(true);
                await holder.Process.WaitForExitAsync();
                var player = await identity.SignInAsGuestAsync("2000-01-01", "TERMS:v1 PRIVACY:v2", false);
                Assert.That(player.Kind, Is.EqualTo(PlayerKind.Guest));
            }
            finally { System.IO.Directory.Delete(root, true); }
#endif
            await Task.CompletedTask;
        }
    }
}
