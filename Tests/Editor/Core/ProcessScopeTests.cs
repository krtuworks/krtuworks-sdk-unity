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
    /// <summary>The identity lock reaches every process that shares the secret store: taken here first, then through the store's scope, and let go on every way out.</summary>
    public class ProcessScopeTests
    {
        const string Terms = "TERMS:v1 PRIVACY:v2";
        const string LockName = "krtu:buried.test.native:identity";

        /// <summary>A scope that records how it was used, and that can refuse.</summary>
        sealed class RecordingScope : ProcessScope
        {
            internal readonly List<string> Events = new List<string>();
            internal bool Refuse;
            internal int Held;

            static async Task DisposeLater(Task<IDisposable> pending) => (await pending).Dispose();

            public override async Task<IDisposable> TakeAsync(string name)
            {
                // The lock of this process must already be ours: asking for it from here has to wait.
                var other = Locks.InProcess(name);
                var free = await Task.WhenAny(other, Task.Delay(150)) == other;
                if (free) (await other).Dispose();
                else _ = DisposeLater(other);
                Events.Add(free ? $"take {name} (process lock NOT held)" : $"take {name} (process lock held)");
                if (Refuse) throw NotTaken(name, TimeSpan.FromSeconds(1));
                Interlocked.Increment(ref Held);
                return new Release(this);
            }

            sealed class Release : IDisposable
            {
                readonly RecordingScope scope;
                internal Release(RecordingScope scope) => this.scope = scope;

                public void Dispose()
                {
                    scope.Events.Add("release");
                    Interlocked.Decrement(ref scope.Held);
                }
            }
        }

        sealed class ScopedStore : ISecretStore, IProcessScoped
        {
            readonly MemoryStore inner = new MemoryStore();
            public ScopedStore(ProcessScope scope) => ProcessScope = scope;
            public ProcessScope ProcessScope { get; }
            public Task<string?> GetAsync(string key) => inner.GetAsync(key);
            public Task SetAsync(string key, string value) => inner.SetAsync(key, value);
            public Task DeleteAsync(string key) => inner.DeleteAsync(key);
            public Task<IReadOnlyList<string>> KeysAsync(string prefix) => inner.KeysAsync(prefix);
        }

        /// <summary>A store that says nothing of its scope (what an app's own store is).</summary>
        sealed class PlainStore : ISecretStore
        {
            readonly MemoryStore inner = new MemoryStore();
            public Task<string?> GetAsync(string key) => inner.GetAsync(key);
            public Task SetAsync(string key, string value) => inner.SetAsync(key, value);
            public Task DeleteAsync(string key) => inner.DeleteAsync(key);
            public Task<IReadOnlyList<string>> KeysAsync(string prefix) => inner.KeysAsync(prefix);
        }

        static (FakeServer Server, Identity Identity) Rig(ISecretStore secrets)
        {
            var server = new FakeServer();
            server.GuestRoutes();
            var options = server.Options(null, null, o => { o.Secrets = secrets; });
            return (server, new Identity(Resolved.From(options), new MemoryStore(), secrets, server, new Clock(), null));
        }

        [Test]
        public async Task TheIdentityLockIsTakenInThisProcessFirstThenThroughTheStoreAndLetGoOnEveryWayOut_ControlAFreeScopeLetsTheStepRun()
        {
            var scope = new RecordingScope();
            var (server, identity) = Rig(new ScopedStore(scope));
            await identity.SignInAsGuestAsync("2000-01-01", Terms, false);
            Assert.That(scope.Events, Is.Not.Empty, "the sign-in went through the store's scope");
            Assert.That(scope.Events.Where(e => e.StartsWith("take")), Is.All.EqualTo($"take {LockName} (process lock held)"), "this process's lock comes first");
            Assert.That(scope.Held, Is.Zero, "and every hold was let go");
            var (free, _) = (await Locks.InProcess(LockName), 0);
            free.Dispose();

            // The grant failing inside the section: both locks are still let go.
            var failing = new RecordingScope();
            var (broken, other) = Rig(new ScopedStore(failing));
            broken.On("POST", "/oidc/device-key/challenge", _ => new Reply { Status = 500, Json = new Newtonsoft.Json.Linq.JObject() });
            await AsyncAssert.ThrowsAsync<KrtuworksException>(() => other.SignInAsGuestAsync("2000-01-01", Terms, false));
            Assert.That(failing.Held, Is.Zero, "a section that fails lets the store's lock go");
            (await Locks.InProcess(LockName)).Dispose();
            Assert.That(server.Calls, Is.Not.Empty);
        }

        [Test]
        public async Task AnIdentityLockThatCannotBeTakenFailsTheStepWithoutGoingOn_ControlAStoreWithNoScopeAndAFreeScopeRunTheSameStep()
        {
            var refusing = new RecordingScope { Refuse = true };
            var (server, identity) = Rig(new ScopedStore(refusing));
            var failure = await AsyncAssert.ThrowsAsync<KrtuworksException>(() => identity.SignInAsGuestAsync("2000-01-01", Terms, false));
            Assert.That(failure.Code, Is.EqualTo("secret_storage_unavailable"));
            Assert.That(server.Calls, Is.Empty, "no call went out without the lock");
            (await Locks.InProcess(LockName)).Dispose();
            Assert.That(identity.Player, Is.Null);

            var (plainServer, plain) = Rig(new PlainStore());
            Assert.That((await plain.SignInAsGuestAsync("2000-01-01", Terms, false)).Kind, Is.EqualTo(PlayerKind.Guest), "control: a store that names no scope behaves as it always did");
            Assert.That(plainServer.Calls, Is.Not.Empty);
        }

        static IEnumerable<Type> SecretStoresOf(System.Reflection.Assembly assembly) =>
            assembly.GetTypes().Where(t => t.IsClass && !t.IsAbstract && typeof(ISecretStore).IsAssignableFrom(t) && !t.Namespace!.EndsWith(".Tests"));

        [Test]
        public void EverySecretStoreNamesItsProcessScope_ControlACustomStoreWithoutOneIsReadAsSingleProcess()
        {
            var stores = SecretStoresOf(typeof(ISecretStore).Assembly).ToList();
            Assert.That(stores.Select(t => t.Name), Does.Contain("SealedFileStore").And.Contain("MemoryStore"), "the walk found the stores");
            var silent = stores.Where(t => !typeof(IProcessScoped).IsAssignableFrom(t)).Select(t => t.Name).ToList();
            Assert.That(silent, Is.Empty, "a secret store of the SDK that does not name its scope: " + string.Join(", ", silent));
            Assert.That(typeof(PlainStore).GetInterfaces(), Has.No.Member(typeof(IProcessScoped)), "control: the walk would have found a store with no declaration");
            Assert.That(new MemoryStore().ProcessScope, Is.SameAs(ProcessScope.Single));
        }
    }
}
