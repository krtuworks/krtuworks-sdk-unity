#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Krtuworks.Internal
{
    /// <summary>
    /// The engine's crash folders and what became of each: found ones with a real dump become NATIVE reports whose dump follows
    /// the report. A folder is deleted only once its dump was taken or refused for good (marked done); while its report waits it is
    /// marked queued and left alone.
    /// </summary>
    internal sealed class CrashDumpFolders
    {
        /// <summary>The engine reads no crash folders: nothing is found, nothing can be read.</summary>
        sealed class NoSource : ICrashDumpSource
        {
            public Task<IReadOnlyList<CrashDump>> FindAsync() => Task.FromResult<IReadOnlyList<CrashDump>>(new List<CrashDump>());
            public Task<byte[]?> ReadAsync(string id) => Task.FromResult<byte[]?>(null);
            public Task DiscardAsync(string id) => Task.CompletedTask;
        }

        const int DumpsKept = 200;
        const long OldestDumpMs = 29L * 86_400_000;

        readonly Resolved opts;
        readonly IKrtuStore store;
        readonly ICrashDumpSource source;
        readonly CrashQueue queue;
        readonly CrashFixedNotes fixedNotes;
        readonly Func<string> owner;

        internal CrashDumpFolders(Resolved opts, IKrtuStore store, ICrashDumpSource? source, CrashQueue queue, CrashFixedNotes fixedNotes, Func<string> owner)
        {
            this.opts = opts;
            this.store = store;
            Configured = source != null;
            this.source = source ?? new NoSource();
            this.queue = queue;
            this.fixedNotes = fixedNotes;
            this.owner = owner;
        }

        /// <summary>The engine reads crash folders at all.</summary>
        internal bool Configured { get; }

        string Key => $"krtu:{opts.ClientId}:crashDumps";

        internal static bool IsDump(byte[] head) => head.Length >= 4 && head[0] == (byte)'M' && head[1] == (byte)'D' && head[2] == (byte)'M' && head[3] == (byte)'P';

        /// <summary>Changes the folders' state under one hold, in this process and in every process that shares the store: the launch and the sender both write it.</summary>
        async Task ChangeAsync(Action<DumpsDone> change)
        {
            using (await Locks.Take($"{Key}:lock", store))
            {
                var state = await Json.Get<DumpsDone>(store, Key) ?? new DumpsDone();
                change(state);
                if (state.Done.Count > DumpsKept) state.Done.RemoveRange(0, state.Done.Count - DumpsKept);
                await Json.Put(store, Key, state);
            }
        }

        /// <summary>The folder's dump was taken by the server or refused for good (or there was none to send): the folder goes and is marked done, so a folder the system would not release is removed again, never reported.</summary>
        internal async Task FinishAsync(string id)
        {
            await CrashTime.Quietly(source.DiscardAsync(id));
            await ChangeAsync(d =>
            {
                d.Queued.Remove(id);
                if (!d.Done.Contains(id)) d.Done.Add(id);
            });
        }

        internal Task<byte[]?> ReadAsync(string id) => source.ReadAsync(id);

        /// <summary>
        /// Each folder not handled before with a real dump becomes a NATIVE report (no frames: the server groups it once it has read the
        /// dump) for the launch that died just before it, else for this player and build. The report is in the durable queue first,
        /// then the folder is recorded as queued: a kill before that reports the folder again at the next launch.
        /// </summary>
        internal async Task<DumpPickup> PickUpAsync(List<Launch> dead)
        {
            var pickup = new DumpPickup();
            IReadOnlyList<CrashDump> found;
            try { found = await source.FindAsync(); }
            catch (Exception) { return pickup; }
            if (found.Count == 0) return pickup;
            var waiting = await queue.DumpIdsAsync();
            foreach (var d in found)
            {
                var state = await Json.Get<DumpsDone>(store, Key) ?? new DumpsDone();
                if (state.Done.Contains(d.Id))
                {
                    await CrashTime.Quietly(source.DiscardAsync(d.Id));
                    continue;
                }
                if (waiting.Contains(d.Id))
                {
                    // Its report waits (offline, or a kill came between keeping it and recording the folder): the folder stays for its dump.
                    if (!state.Queued.Contains(d.Id)) await ChangeAsync(x => x.Queued.Add(d.Id));
                    continue;
                }
                var at = d.At.ToUnixTimeMilliseconds();
                if (d.Bytes > CrashFolderSource.MaxDumpBytes || !IsDump(d.Head) || CrashTime.NowMs - at > OldestDumpMs)
                {
                    await FinishAsync(d.Id);
                    continue;
                }
                await ReportAsync(d, at, dead, pickup);
            }
            return pickup;
        }

        async Task ReportAsync(CrashDump d, long at, List<Launch> dead, DumpPickup pickup)
        {
            var match = dead.Where(l => l.BeatAt <= at).OrderBy(l => l.BeatAt).LastOrDefault();
            var who = match?.Owner ?? owner();
            var id = Ids.UuidV4();
            var body = CrashBody.Make(new CrashBodyInput
            {
                ReportId = id,
                Kind = "NATIVE",
                Handled = false,
                Fatal = true,
                Opts = opts,
                Build = match?.Build,
                SessionId = match?.SessionId,
                OccurredAt = CrashTime.Iso(at),
                UsedMb = match?.UsedMb,
                AvailableMb = match?.AvailableMb,
                LowMemory = match?.LowMemory,
            });
            await queue.PutAsync(who, new WaitingCrash { ReportId = id, MadeAt = CrashTime.NowMs, Body = body, DumpId = d.Id });
            await ChangeAsync(x => { if (!x.Queued.Contains(d.Id)) x.Queued.Add(d.Id); });
            await fixedNotes.KeepRecordAsync(who);
            if (match != null) pickup.ReportOf[match.Id] = id;
            else pickup.Unmatched = (id, CrashTime.Iso(at));
        }
    }

    /// <summary>The reports a pickup made: by the launch that died (its native report), and the one no launch matches.</summary>
    internal sealed class DumpPickup
    {
        internal readonly Dictionary<string, string> ReportOf = new Dictionary<string, string>();
        internal (string Id, string At)? Unmatched;
    }
}
