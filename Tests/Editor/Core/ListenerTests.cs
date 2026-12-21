#nullable enable
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Krtuworks.Internal;
using NUnit.Framework;

namespace Krtuworks.Tests
{
    /// <summary>One app listener that throws does not stop the ones after it, on every public event.</summary>
    public class ListenerTests
    {
        const string Terms = "TERMS:v1 PRIVACY:v2";

        [Test]
        public async Task AClientEventReachesEveryListenerAfterOneThatThrew_ControlWithNoThrowingOneAllAreTold()
        {
            var server = new FakeServer();
            server.GuestRoutes();
            server.ConfigRoute(new Newtonsoft.Json.Linq.JObject());
            server.AcceptEvents(new List<Newtonsoft.Json.Linq.JObject>());
            var krtu = await KrtuworksClient.InitializeAsync(server.Options());
            var told = new List<string>();
            krtu.IdentityChanged += _ => throw new InvalidOperationException("the app's listener broke");
            krtu.IdentityChanged += c => told.Add(c.Type);
            await krtu.SignInAsGuestAsync("2000-01-01", Terms);
            Assert.That(told, Is.EqualTo(new[] { "guest" }));
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task TheIdentityReachesEveryListenerAfterOneThatThrew()
        {
            var server = new FakeServer();
            server.GuestRoutes();
            var shared = new MemoryStore();
            var identity = new Identity(Resolved.From(server.Options(shared)), shared, shared, server, new Clock(), null);
            var told = new List<string>();
            identity.Changed += _ => throw new InvalidOperationException("the app's listener broke");
            identity.Changed += c => told.Add(c.Type);
            await identity.SignInAsGuestAsync("2000-01-01", Terms, false);
            identity.NoteMerging("pw_guest_aaaaaaaaaaaa", true);
            Assert.That(told, Is.EqualTo(new[] { "guest", "merging" }));
        }

        [Test]
        public void TheAnnouncementBadgeReachesEveryListenerAfterOneThatThrew()
        {
            var badges = new AnnouncementBadges(() => "pw_a", () => false);
            var told = new List<int>();
            badges.Changed += _ => throw new InvalidOperationException("the app's listener broke");
            badges.Changed += n => told.Add(n);
            badges.Set("pw_a", 3);
            Assert.That(told, Is.EqualTo(new[] { 3 }));
        }

        [Test]
        public void TheHelperTellsEachOneByOne_ANullListIsNobody()
        {
            Action<int>? list = null;
            Listeners.Tell(list, 1);
            var told = new List<int>();
            list += _ => throw new InvalidOperationException("the app's listener broke");
            list += n => told.Add(n);
            list += _ => throw new InvalidOperationException("and another");
            list += n => told.Add(n * 2);
            Listeners.Tell(list, 5);
            Assert.That(told, Is.EqualTo(new[] { 5, 10 }));
            var plain = 0;
            Action? bare = () => throw new InvalidOperationException("x");
            bare += () => plain++;
            Listeners.Tell(bare);
            Assert.That(plain, Is.EqualTo(1));
        }
    }
}
