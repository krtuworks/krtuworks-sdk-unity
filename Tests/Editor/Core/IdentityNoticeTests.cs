#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Krtuworks.Internal;
using NUnit.Framework;

namespace Krtuworks.Tests
{
    /// <summary>The app is told of identity changes after the identity lock, in the order the state changed, and its handler may call any identity API.</summary>
    public class IdentityNoticeTests
    {
        const string Terms = "TERMS:v1 PRIVACY:v2";
        const int GiveUpMs = 5000;

        static Identity NewIdentity()
        {
            var server = new FakeServer();
            server.GuestRoutes();
            var shared = new MemoryStore();
            return new Identity(Resolved.From(server.Options(shared)), shared, shared, server, new Clock(), null);
        }

        [Test]
        public async Task AHandlerThatBlocksOnASignInAndASignOutCompletes_TheNoticesComeInTheOrderTheStateChanged()
        {
            var identity = NewIdentity();
            var told = new List<string>();
            var handled = new List<bool>();
            identity.Changed += c =>
            {
                lock (told) told.Add(c.Type);
                if (c.Type != "signed_out" || handled.Count > 0) return;
                // The handler waits for a sign-in and a sign-out to finish: with the notice told under the identity lock they wait for that lock and this never ends.
                // Off the caller's synchronization context: where it is one thread (Unity's main thread) the SDK's awaits resume on the thread this handler blocks.
                handled.Add(Task.Run(() => identity.SignInAsGuestAsync("2000-01-01", Terms, false)).Wait(GiveUpMs));
                handled.Add(Task.Run(() => identity.SignOutAsync()).Wait(GiveUpMs));
            };
            await identity.SignInAsGuestAsync("2000-01-01", Terms, false);
            await identity.SignOutAsync();
            await WaitFor(() => { lock (told) return told.Count >= 4; });
            Assert.That(handled, Is.EqualTo(new[] { true, true }), "the handler's calls finished while the handler ran");
            Assert.That(told, Is.EqualTo(new[] { "guest", "signed_out", "guest", "signed_out" }));
            Assert.That(identity.Player, Is.Null);
        }

        [Test]
        public async Task ASignInMadeWhileALateSignOutNoticeIsBeingHandledIsToldAfterIt_NeverBefore()
        {
            var identity = NewIdentity();
            await identity.SignInAsGuestAsync("2000-01-01", Terms, false);
            var told = new List<string>();
            var inHandler = new ManualResetEventSlim();
            var release = new ManualResetEventSlim();
            identity.Changed += c =>
            {
                lock (told) told.Add(c.Type);
                if (c.Type != "signed_out") return;
                inHandler.Set();
                release.Wait(GiveUpMs);
            };
            var ticket = await identity.BeginSignOutAsync();
            var signingOut = Task.Run(() => identity.FinishSignOutAsync(ticket));
            Assert.That(inHandler.Wait(GiveUpMs), Is.True, "the sign-out notice reached the handler");
            var signingIn = identity.SignInAsGuestAsync("2000-01-01", Terms, false);
            var finished = await Task.WhenAny(signingIn, Task.Delay(GiveUpMs));
            Assert.That(finished, Is.SameAs(signingIn), "the sign-in does not wait for the handler of the older notice");
            lock (told) Assert.That(told, Is.EqualTo(new[] { "signed_out" }), "the newer notice waits behind the one being handled");
            release.Set();
            Assert.That(await signingOut, Is.True);
            await WaitFor(() => { lock (told) return told.Count >= 2; });
            Assert.That(told, Is.EqualTo(new[] { "signed_out", "guest" }));
            Assert.That(identity.Player, Is.Not.Null);
        }

        [Test]
        public async Task AListenerThatWaitsForTheNoticesOnTheThreadDeliveringThemGoesOn_ControlWithNothingQueuedHeardIsDoneAtOnce()
        {
            var identity = NewIdentity();
            Assert.That(identity.HeardAsync().IsCompleted, Is.True);
            var waited = new List<bool>();
            identity.Changed += c =>
            {
                if (c.Type == "signed_out") lock (waited) waited.Add(identity.HeardAsync().Wait(GiveUpMs));
            };
            await identity.SignInAsGuestAsync("2000-01-01", Terms, false);
            await identity.SignOutAsync();
            await WaitFor(() => { lock (waited) return waited.Count == 1; });
            Assert.That(waited, Is.EqualTo(new[] { true }), "the handler's wait ended on the thread delivering to it");
        }

        [Test]
        public async Task ControlAHandlerThatDoesNothingSeesTheSameSequence()
        {
            var identity = NewIdentity();
            var told = new List<string>();
            identity.Changed += c => told.Add(c.Type);
            await identity.SignInAsGuestAsync("2000-01-01", Terms, false);
            identity.NoteMerging(identity.Player!.Subject, true);
            identity.NoteMerging(identity.Player!.Subject, false);
            await identity.SignOutAsync();
            Assert.That(told, Is.EqualTo(new[] { "guest", "merging", "merging_ended", "signed_out" }));
        }

        static async Task WaitFor(Func<bool> done)
        {
            var until = DateTime.UtcNow.AddMilliseconds(GiveUpMs);
            while (!done() && DateTime.UtcNow < until) await Task.Delay(5);
            Assert.That(done(), Is.True, "the notices arrived");
        }
    }
}
