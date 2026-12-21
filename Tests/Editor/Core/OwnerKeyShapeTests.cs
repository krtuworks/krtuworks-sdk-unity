#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Krtuworks.Internal;
using NUnit.Framework;

namespace Krtuworks.Tests
{
    /// <summary>
    /// What the device keeps for a player must be known to the fence of an erasure: every key an owner of that data deletes names the player by a family of
    /// <see cref="OwnerKeys"/>. A new owner of such data whose keys hide the player fails here until its family is a line in that list.
    /// </summary>
    public class OwnerKeyShapeTests
    {
        const string Client = "buried.test.native";
        const string P = "krtu:buried.test.native:";
        const string A = "pw_guest_aaaaaaaaaaaa";

        /// <summary>The marks of the uploads carry no owner (the files part takes an erased owner's marks away itself); they are the only keys a deletion reaches that do not name the owner. The save counter of a lane names its player and is a listed family.</summary>
        static readonly string[] UnownedMarks = { "uploadSent:", "uploadLane:" };

        /// <summary>Records what is deleted and scanned (a scan answers with one key whose record names the owner).</summary>
        sealed class Probe : IKrtuStore
        {
            internal readonly List<string> Deleted = new List<string>();
            internal readonly List<string> Scanned = new List<string>();

            public Task<string?> GetAsync(string key) => Task.FromResult<string?>(key.EndsWith(":x", StringComparison.Ordinal) ? $"{{\"owner\":\"{A}\"}}" : null);
            public Task SetAsync(string key, string value) => Task.CompletedTask;

            public Task DeleteAsync(string key)
            {
                Deleted.Add(key);
                return Task.CompletedTask;
            }

            public Task<IReadOnlyList<string>> KeysAsync(string prefix)
            {
                Scanned.Add(prefix);
                return Task.FromResult<IReadOnlyList<string>>(new[] { prefix + "x" });
            }
        }

        static async Task<List<(List<string> deleted, List<string> scanned)>> TouchedAsync(Probe probe, IEnumerable<PlayerData> owners)
        {
            var seen = new List<(List<string>, List<string>)>();
            foreach (var owner in owners)
            {
                probe.Deleted.Clear();
                probe.Scanned.Clear();
                try { await owner.DeleteAsync(A); }
                catch (Exception) { /* what the probe cannot answer is not the subject here */ }
                seen.Add((probe.Deleted.ToList(), probe.Scanned.ToList()));
            }
            return seen;
        }

        static List<string> Escaped(List<(List<string> deleted, List<string> scanned)> seen)
        {
            var families = OwnerKeys.KeyPrefixes(Client).Concat(OwnerKeys.RecordPrefixes(Client)).Concat(OwnerKeys.JsonKeyPrefixes(Client)).Concat(UnownedMarks.Select(m => P + m)).ToList();
            var escaped = new List<string>();
            for (var i = 0; i < seen.Count; i++)
            {
                foreach (var key in seen[i].deleted)
                    if (OwnerKeys.OwnerOfWrite(Client, key, $"{{\"owner\":\"{A}\"}}") != A && !UnownedMarks.Any(m => key.StartsWith(P + m, StringComparison.Ordinal))) escaped.Add($"owner #{i} deletes {key}");
                foreach (var prefix in seen[i].scanned)
                    if (!families.Any(f => prefix.StartsWith(f, StringComparison.Ordinal) || f.StartsWith(prefix, StringComparison.Ordinal))) escaped.Add($"owner #{i} scans {prefix}");
            }
            return escaped;
        }

        sealed class Hidden : PlayerData
        {
            readonly IKrtuStore store;
            internal Hidden(IKrtuStore store) => this.store = store;
            internal override Task DeleteAsync(string owner) => store.DeleteAsync($"{P}newqueue:00000000");
        }

        [Test]
        public async Task EveryOwnerOfAPlayersDataNamesThePlayerInTheKeysItDeletes_ControlAnOwnerThatHidesThePlayerEscapes()
        {
            var probe = new Probe();
            var server = new FakeServer();
            var services = new ClientServices(server.Options(null, null, o => o.Store = probe), new ClientHooks());
            var real = await TouchedAsync(probe, services.PlayerOwners());
            Assert.That(real.Count(one => one.deleted.Count + one.scanned.Count > 0), Is.GreaterThanOrEqualTo(10), "the probe reached the owners");
            Assert.That(Escaped(real), Is.Empty);
            var hidden = await TouchedAsync(probe, new PlayerData[] { new Hidden(probe) });
            Assert.That(Escaped(hidden), Is.EqualTo(new[] { $"owner #0 deletes {P}newqueue:00000000" }));
            Assert.That(OwnerKeys.OwnerOfKey(Client, $"{P}economy:pending:{A}"), Is.EqualTo(A), "the longer family is read first");
            Assert.That(OwnerKeys.OwnerOfKey(Client, $"{P}events:anon"), Is.Null, "the anonymous owner is never erased");
            Assert.That(OwnerKeys.OwnerOfKey(Client, $"{P}statKinds"), Is.Null);
        }

        static string RuntimeRoot([System.Runtime.CompilerServices.CallerFilePath] string here = "") => System.IO.Path.GetFullPath(System.IO.Path.Combine(System.IO.Path.GetDirectoryName(here)!, "..", "..", "..", "Runtime"));

        /// <summary>The files that may hold a bare per-instance gate or lock beside store writes, and why: none of them reads a stored record and writes it back.</summary>
        static readonly System.Collections.Generic.Dictionary<string, string> BareGatesAllowed = new System.Collections.Generic.Dictionary<string, string>
        {
            ["Core/Infrastructure.cs"] = "the locks themselves, and a store that lives in this process",
            ["Core/Crashes/CrashLaunchWatch.cs"] = "its own launch's marker, written by that launch only, under a key that names the launch",
            ["Core/Events/StatsConsent.cs"] = "blind writes of the server's answer, in order in this process; every start reads the server again",
            ["Core/Bugs/Bugs.cs"] = "its monitor locks guard the in-memory event and log rings and the wait map; the told-fixes record is changed by ToldFixes under Locks.Take",
            ["Core/Identity/ErasedOwners.cs"] = "the fence's sets in memory; the marks are blind writes",
        };

        static readonly System.Text.RegularExpressions.Regex StoreWrite = new System.Text.RegularExpressions.Regex(@"store\.(SetAsync|DeleteAsync)|Json\.Put\(");

        /// <summary>A source that keeps a bare per-instance gate (a semaphore, or a monitor lock beside store writes) and takes no cross-process section.</summary>
        static bool HoldsABareGate(string source) =>
            source.Contains("SemaphoreSlim") || (source.Contains("lock (") && StoreWrite.IsMatch(source) && !source.Contains("Locks.Take("));

        [Test]
        public void NoStoredRecordIsReadAndWrittenBackUnderABarePerInstanceGate_ControlTheCheckSeesOne()
        {
            Assert.That(HoldsABareGate("readonly SemaphoreSlim gate = new SemaphoreSlim(1, 1);"), Is.True, "control: a semaphore is a bare gate");
            Assert.That(HoldsABareGate("lock (gate) { } await store.SetAsync(k, v);"), Is.True, "control: a monitor lock beside store writes is one");
            Assert.That(HoldsABareGate("lock (gate) { } await store.SetAsync(k, v); using (await Locks.Take(n, store)) { }"), Is.False, "control: a cross-process section clears it");
            var files = System.IO.Directory.GetFiles(RuntimeRoot(), "*.cs", System.IO.SearchOption.AllDirectories).ToDictionary(f => System.IO.Path.GetRelativePath(RuntimeRoot(), f).Replace('\\', '/'), f => System.IO.File.ReadAllText(f));
            var offenders = files.Where(f => !BareGatesAllowed.ContainsKey(f.Key) && HoldsABareGate(f.Value)).Select(f => f.Key).ToList();
            Assert.That(offenders, Is.Empty, "a section that reads a stored record and writes it back is taken with Locks.Take(name, store)");
            Assert.That(BareGatesAllowed.Keys.Where(k => !files.ContainsKey(k)), Is.Empty, "the list of allowed files names files that exist");
        }

        [Test]
        public void EveryRecordThatKeepsLinesNamingTheirOwnerIsKnownToTheErasure()
        {
            // A stored line that carries "owner" is found by the family of its key (a queue, an upload record), or sits in a record of several owners listed in OwnerKeys.Shared.
            var known = new[] { "AnnouncementEvents.cs", "FileModel.cs", "CrashLaunches.cs", "AdsBannerLedger.cs" };
            var found = System.IO.Directory.GetFiles(RuntimeRoot(), "*.cs", System.IO.SearchOption.AllDirectories)
                .Where(f => System.IO.File.ReadAllText(f).Contains("[JsonProperty(\"owner\")]")).Select(f => System.IO.Path.GetFileName(f)).OrderBy(f => f, StringComparer.Ordinal).ToArray();
            Assert.That(found, Is.EqualTo(known.OrderBy(f => f, StringComparer.Ordinal).ToArray()), "a new stored line with an owner is a family of OwnerKeys or an OwnerKeys.Shared line, and a line of this list");
            Assert.That(OwnerKeys.Shared.Select(r => r.KeyOf(Client)), Is.EqualTo(new[] { P + "ads:banner" }));
        }

        [Test]
        public void TheLocksOfStoredRecordsAreTakenThroughTheStoresScope_NoSourceFileTakesTheInProcessLockDirectly()
        {
            var runtime = RuntimeRoot();
            var offenders = System.IO.Directory.GetFiles(runtime, "*.cs", System.IO.SearchOption.AllDirectories)
                .Where(f => !f.EndsWith("Infrastructure.cs", StringComparison.Ordinal))
                .Where(f => System.IO.File.ReadAllText(f).Contains("Locks.InProcess("))
                .Select(f => System.IO.Path.GetFileName(f)).ToList();
            Assert.That(offenders, Is.Empty, "a section that reads a record and writes it back is taken with Locks.Take(name, store)");
        }
    }
}
