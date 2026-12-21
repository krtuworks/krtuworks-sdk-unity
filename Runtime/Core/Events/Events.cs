#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Krtuworks.Internal
{
    /// <summary>
    /// Telemetry events, the rules of krtuworks-sdk-js/src/events.ts:
    /// every event is made with its id and bound to the player it is about (`anon` before any account; that
    /// queue goes to the first player). Queued events are written to the store before they are sent; a batch
    /// is frozen before its first send and sent again unchanged after a failure (the server hashes platform +
    /// build + events); each event's answer is read on its own: accepted, duplicate and rejected leave the
    /// queue, retry goes back with its id into a new batch.
    /// </summary>
    internal sealed class EventQueue : PlayerQueue, IBackoffQueue
    {
        /// <summary>The server's refusal while the app does not ship on this platform yet: the events wait for the platform to be added.</summary>
        const string PlatformNotRegistered = "platform_not_registered";
        const int MaxEvents = 50_000;
        const int MaxBytes = 20 * 1024 * 1024;
        static readonly TimeSpan MaxAge = TimeSpan.FromDays(30);
        const int BatchEvents = 500;
        const int SentLimit = 256 * 1024;
        /// <summary>Batches are built under this raw size and halved when gzip still overshoots the server's 256 KB.</summary>
        const int RawLimit = 1_500_000;
        /// <summary>The queue's own record keeps at most this many events in front; a larger older one is moved into stored records.</summary>
        const int HeadMax = BatchEvents * 4;
        /// <summary>Room the queue's own record (a head and a frozen batch) can take beyond the written records: the exact limit check starts this close.</summary>
        const int SlackEvents = BatchEvents * 8;
        const int SlackBytes = RawLimit * 4;
        /// <summary>A queue over its limit is cut to this share of it, so the cut is not paid again at the next write.</summary>
        const double CutTo = 0.95;

        readonly Resolved opts;
        readonly IKrtuStore store;
        readonly Clock clock;
        readonly Api api;
        readonly Func<string?> subject;
        readonly List<(string owner, WireEvent ev)> buffer = new List<(string, WireEvent)>();
        bool persistSoon;
        long notBefore;
        long backoffMs;
        long lastStamp;
        long lastChunkMs;
        /// <summary>Owners whose record from an older SDK version was looked at in this process.</summary>
        readonly HashSet<string> adopted = new HashSet<string>();

        internal EventQueue(Resolved opts, IKrtuStore store, Clock clock, Api api, Func<string?> subject)
        {
            this.opts = opts;
            this.store = store;
            this.clock = clock;
            this.api = api;
            this.subject = subject;
        }

        static long NowMs => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        string Key(string owner) => $"krtu:{opts.ClientId}:events:{owner}";
        static int SizeOf(WireEvent e) => EventLog.SizeOf(e);
        EventLog Log(string owner) => new EventLog(store, Key(owner));

        /// <summary>A time later than every one this queue stamped before, even inside one millisecond: "after" in the isolation rules means after.</summary>
        long Stamp()
        {
            lock (buffer) return lastStamp = Math.Max(NowMs, lastStamp + 1);
        }

        /// <summary>Sorts after every id this queue made before, even inside one millisecond.</summary>
        string ChunkId()
        {
            lock (buffer) return Ids.UuidV7(lastChunkMs = Math.Max(NowMs, lastChunkMs + 1));
        }

        async Task<EventQueueState> Load(string owner) => await Json.Get<EventQueueState>(store, Key(owner)) ?? new EventQueueState();

        /// <summary>The whole queue in one state (the events in front and every stored record, in order): for the rare moves, not the hot paths.</summary>
        async Task<EventQueueState> LoadAll(string owner)
        {
            var state = await Load(owner);
            var log = Log(owner);
            var seen = new HashSet<string>(state.Pending.Select(e => e.Id));
            state.Pending.AddRange((await log.ReadAll(await log.List())).Where(e => seen.Add(e.Id)));
            return state;
        }

        async Task Save(string owner, EventQueueState state)
        {
            var bare = state.Pending.Count == 0 && state.Batch == null && state.Dropped == state.Reported;
            // The isolation memory of a queue that still holds stored records is kept with them.
            var keeps = bare && (state.Limit.HasValue || state.Suspects.Count > 0) && (await Log(owner).List()).Count > 0;
            if (bare && !keeps) await store.DeleteAsync(Key(owner));
            else await Json.Put(store, Key(owner), state);
        }

        /// <summary>Removes everything of `owner`'s queue.</summary>
        async Task Erase(string owner)
        {
            var log = Log(owner);
            await Erasing.AllAsync(() => store.DeleteAsync(Key(owner)), async () => await log.Remove(await log.List()));
        }

        /// <summary>Makes an event now, for whoever plays now. Kept in memory for a moment, then written to the store.</summary>
        internal WireEvent Add(string type, JObject? data, EventPosition? position, string? sessionId, int? schemaVersion)
        {
            var made = new WireEvent
            {
                Id = Ids.UuidV7(),
                Type = type,
                CreatedAt = Clock.IsoNow(),
                LaunchId = clock.LaunchId,
                MonotonicMs = clock.MonotonicMs,
                ServerOffsetMs = clock.ServerOffsetMs.HasValue ? (long?)Math.Round(clock.ServerOffsetMs.Value) : null,
                SessionId = sessionId,
                SchemaVersion = schemaVersion,
                Position = position,
                Data = data,
            };
            bool schedule;
            lock (buffer)
            {
                buffer.Add((subject() ?? Anonymous, made));
                schedule = !persistSoon;
                persistSoon = true;
            }
            if (schedule) _ = PersistLater();
            return made;
        }

        async Task PersistLater()
        {
            await opts.Delay(TimeSpan.FromSeconds(1), System.Threading.CancellationToken.None);
            try { await PersistAsync(); }
            catch (Exception) { /* the next persist or flush writes them */ }
        }

        /// <summary>Writes the events made since the last write; drops the oldest when the queue is full or too old.</summary>
        internal async Task PersistAsync()
        {
            List<(string owner, WireEvent ev)> taken;
            lock (buffer)
            {
                taken = new List<(string, WireEvent)>(buffer);
                buffer.Clear();
                persistSoon = false;
            }
            var written = new HashSet<string>();
            try
            {
                foreach (var group in taken.GroupBy(t => t.owner))
                {
                    using (await Locks.Take(Key(group.Key), store))
                    {
                        var log = Log(group.Key);
                        await log.Append(group.Select(g => g.ev).ToList(), ChunkId());
                        // Housekeeping after the events are safe: a failure here must not put them back in memory to be written twice.
                        try { await KeepUp(group.Key, log); }
                        catch (Exception) { /* the next write does it */ }
                    }
                    written.Add(group.Key);
                }
            }
            catch (Exception)
            {
                // The store refused (full, locked): what it has not taken goes back to wait for the next write.
                lock (buffer) buffer.InsertRange(0, taken.Where(t => !written.Contains(t.owner)));
                throw;
            }
        }

        /// <summary>After a write: looks at an older version's record once, merges small records, and cuts the queue when it nears its limit.</summary>
        async Task KeepUp(string owner, EventLog log)
        {
            if (!adopted.Contains(owner))
            {
                var state = await Load(owner);
                var dropped = state.Dropped;
                Trim(state);
                var spilled = await Spill(state, log);
                if (spilled || state.Dropped != dropped) await Save(owner, state);
                adopted.Add(owner);
            }
            await log.Compact();
            var chunks = await log.List();
            var count = chunks.Sum(c => (long)c.Count);
            var bytes = chunks.Sum(c => (long)c.Bytes);
            if (count + SlackEvents <= MaxEvents && bytes + SlackBytes <= MaxBytes) return;
            await Shed(owner, log, chunks);
        }

        /// <summary>Moves the events in front of the queue beyond what a batch takes into stored records placed before the others.</summary>
        async Task<bool> Spill(EventQueueState state, EventLog log)
        {
            if (state.Pending.Count <= HeadMax) return false;
            await log.Prepend(state.Pending.Skip(BatchEvents).ToList(), 0);
            state.Pending = state.Pending.Take(BatchEvents).ToList();
            return true;
        }

        /// <summary>Cuts the oldest events when the whole queue is over its limit, down to a little under it.</summary>
        async Task Shed(string owner, EventLog log, List<EventChunk> chunks)
        {
            var state = await Load(owner);
            var framed = state.Pending.Concat(state.Batch?.Events ?? new List<WireEvent>()).ToList();
            var count = framed.Count + chunks.Sum(c => (long)c.Count);
            var bytes = framed.Sum(SizeOf) + chunks.Sum(c => (long)c.Bytes);
            if (count <= MaxEvents && bytes <= MaxBytes) return;
            var needEvents = Math.Max(0, count - (long)(MaxEvents * CutTo));
            var needBytes = Math.Max(0, bytes - (long)(MaxBytes * CutTo));
            var cut = 0;
            var dropped = 0;
            while (cut < state.Pending.Count && (needEvents > 0 || needBytes > 0))
            {
                needEvents--;
                needBytes -= SizeOf(state.Pending[cut]);
                cut++;
                dropped++;
            }
            state.Pending = state.Pending.Skip(cut).ToList();
            foreach (var chunk in chunks)
            {
                if (needEvents <= 0 && needBytes <= 0) break;
                if ((needEvents <= 0 || chunk.Count <= needEvents) && (needBytes <= 0 || chunk.Bytes <= needBytes))
                {
                    await log.Remove(new[] { chunk });
                    needEvents -= chunk.Count;
                    needBytes -= chunk.Bytes;
                    dropped += chunk.Count;
                    continue;
                }
                long wantEvents = needEvents, wantBytes = needBytes;
                var taken = await log.Consume(new[] { chunk }, e =>
                {
                    if (wantEvents <= 0 && wantBytes <= 0) return EventVerdict.Stop;
                    wantEvents--;
                    wantBytes -= SizeOf(e);
                    return EventVerdict.Drop;
                });
                await taken.Commit();
                dropped += taken.Dropped;
                break;
            }
            state.Dropped += dropped;
            await Save(owner, state);
        }

        /// <summary>
        /// Drops the events older than the age limit, counted on the server's clock (the event's own clock reading is moved by the
        /// offset it was made with, and "now" is the server's now), so a device clock that was wrong never ages an event out.
        /// </summary>
        void Trim(EventQueueState state)
        {
            var oldest = clock.ServerNowMs - (long)MaxAge.TotalMilliseconds;
            var before = state.Pending.Count;
            state.Pending = state.Pending.Where(e => !DateTimeOffset.TryParse(e.CreatedAt, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var at) || at.ToUnixTimeMilliseconds() + (e.ServerOffsetMs ?? 0) >= oldest).ToList();
            var bytes = state.Pending.Sum(SizeOf) + (state.Batch?.Events.Sum(SizeOf) ?? 0);
            var count = state.Pending.Count + (state.Batch?.Events.Count ?? 0);
            var cut = 0;
            while (state.Pending.Count > cut && (count > MaxEvents || bytes > MaxBytes))
            {
                bytes -= SizeOf(state.Pending[cut]);
                count--;
                cut++;
            }
            state.Pending = state.Pending.Skip(cut).ToList();
            state.Dropped += before - state.Pending.Count;
        }

        /// <summary>Events waiting for `owner` (written and not yet written).</summary>
        internal async Task<int> SizeAsync(string owner)
        {
            var state = await Load(owner);
            var stored = (await Log(owner).List()).Sum(c => c.Count);
            int inMemory;
            lock (buffer) inMemory = buffer.Count(b => b.owner == owner);
            return state.Pending.Count + (state.Batch?.Events.Count ?? 0) + stored + inMemory;
        }

        /// <summary>The player's account is gone: what waited for it, written or not, is dropped.</summary>
        public override async Task DropAsync(string owner)
        {
            lock (buffer) buffer.RemoveAll(b => b.owner == owner);
            using (await Locks.Take(Key(owner), store)) await Erase(owner);
        }

        /// <summary>
        /// Moves `from`'s queue to `to`: the events made before any account go to the first player; a merged
        /// account's go to the one it went into (the server counts each event once by its id, and a batch it
        /// took under the old account answers the same under the new one).
        /// </summary>
        public override async Task MoveAsync(string from, string to)
        {
            if (from == to) return;
            await PersistAsync();
            var first = string.CompareOrdinal(from, to) < 0 ? from : to;
            var second = first == from ? to : from;
            using (await Locks.Take(Key(first), store))
            using (await Locks.Take(Key(second), store))
            {
                var source = await LoadAll(from);
                if (source.Pending.Count == 0 && source.Batch == null && source.Dropped == source.Reported) return;
                // The dropped count leaves the source before it reaches the target: a move cut short between
                // the writes loses it rather than says it twice.
                var unsaid = source.Dropped - source.Reported;
                if (unsaid > 0)
                {
                    var own = await Load(from);
                    own.Reported = own.Dropped;
                    await Save(from, own);
                }
                var target = await LoadAll(to);
                // A move run again after it was cut short brings events the target holds already: they go once.
                var held = new HashSet<string>(target.Pending.Concat(target.Batch?.Events ?? new List<WireEvent>()).Select(e => e.Id));
                if (source.Batch != null && source.Batch.BatchId != target.Batch?.BatchId)
                {
                    if (target.Batch != null) target.Pending.InsertRange(0, source.Batch.Events.Where(e => !held.Contains(e.Id)));
                    else target.Batch = source.Batch;
                }
                target.Pending.AddRange(source.Pending.Where(e => !held.Contains(e.Id)));
                target.Dropped += Math.Max(0, unsaid);
                Trim(target);
                await Save(to, target);
                // What the target held in stored records is now in front of its queue, so those records go.
                var targetLog = Log(to);
                await targetLog.Remove(await targetLog.List());
                await Erase(from);
            }
        }

        /// <summary>
        /// Takes the oldest events (in front of the queue, then the stored records) into a new batch. The stored records are
        /// changed only by `commit`, after the caller has kept the batch, so a crash in between sends an event twice at worst.
        /// </summary>
        async Task<(FrozenBatch? Batch, Func<Task> Commit)> Freeze(EventQueueState state, EventLog log, int limit)
        {
            await Spill(state, log);
            var oldest = clock.ServerNowMs - (long)MaxAge.TotalMilliseconds;
            var events = new List<WireEvent>();
            long bytes = 0;
            EventVerdict Decide(WireEvent e)
            {
                if (DateTimeOffset.TryParse(e.CreatedAt, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var at) && at.ToUnixTimeMilliseconds() + (e.ServerOffsetMs ?? 0) < oldest) return EventVerdict.Drop;
                var size = SizeOf(e) + 1;
                if (events.Count >= limit || (events.Count > 0 && bytes + size > RawLimit)) return EventVerdict.Stop;
                events.Add(e);
                bytes += size;
                return EventVerdict.Take;
            }
            var used = 0;
            var stopped = false;
            foreach (var e in state.Pending)
            {
                var verdict = Decide(e);
                if (verdict == EventVerdict.Stop)
                {
                    stopped = true;
                    break;
                }
                if (verdict == EventVerdict.Drop) state.Dropped++;
                used++;
            }
            state.Pending = state.Pending.Skip(used).ToList();
            Func<Task> commit = () => Task.CompletedTask;
            if (!stopped)
            {
                var read = await log.Consume(await log.List(), e =>
                {
                    var verdict = Decide(e);
                    if (verdict == EventVerdict.Drop) state.Dropped++;
                    return verdict;
                });
                commit = read.Commit;
            }
            var batch = events.Count == 0 ? null : new FrozenBatch { BatchId = Ids.UuidV7(), Platform = opts.Platform, Build = opts.Build, Events = events };
            return (batch, commit);
        }

        /// <summary>The dropped-events count, said once as an SDK error event (if the app keeps errors).</summary>
        WireEvent? DroppedNotice(EventQueueState state, bool errorsOn)
        {
            var unsaid = state.Dropped - state.Reported;
            if (unsaid <= 0) return null;
            state.Reported = state.Dropped;
            if (!errorsOn) return null;
            return new WireEvent
            {
                Id = Ids.UuidV7(),
                Type = "error",
                CreatedAt = Clock.IsoNow(),
                LaunchId = clock.LaunchId,
                MonotonicMs = clock.MonotonicMs,
                Data = new JObject
                {
                    ["kind"] = "other",
                    ["message"] = $"{unsaid} events were dropped on this device: the queue was full, too old or refused for good",
                    ["fingerprint"] = "sdk.events_dropped",
                    ["handled"] = true,
                },
            };
        }

        /// <summary>
        /// Sends the signed-in player's queue, batch by batch, until it is empty or a send fails (the frozen
        /// batch then waits, unchanged, for the next flush).
        /// </summary>
        internal async Task<FlushResult> FlushAsync(bool errorsOn, int maxBatches = 20)
        {
            await PersistAsync();
            var owner = subject();
            var result = new FlushResult();
            if (owner == null)
            {
                result.StoppedBy = "signed_out";
                return result;
            }
            if (NowMs < notBefore)
            {
                result.StoppedBy = "waiting";
                return result;
            }
            var limit = BatchEvents;
            for (var round = 0; round < maxBatches; round++)
            {
                FrozenBatch? batch;
                using (await Locks.Take(Key(owner), store))
                {
                    var state = await Load(owner);
                    if (state.Batch == null)
                    {
                        var log = Log(owner);
                        var notice = DroppedNotice(state, errorsOn);
                        if (notice != null) await log.Append(new[] { notice }, ChunkId());
                        var frozen = await Freeze(state, log, state.Limit.HasValue ? Math.Min(limit, state.Limit.Value) : limit);
                        state.Batch = frozen.Batch;
                        await Save(owner, state);
                        await frozen.Commit();
                    }
                    batch = state.Batch;
                }
                if (batch == null) return result;
                var outcome = await SendBatch(owner, batch, result);
                if (outcome == "split")
                {
                    limit = Math.Max(1, batch.Events.Count / 2);
                    continue;
                }
                if (outcome != "done")
                {
                    result.StoppedBy = outcome;
                    return result;
                }
                limit = BatchEvents;
            }
            return result;
        }

        static byte[] Gzip(byte[] raw)
        {
            using var output = new MemoryStream();
            using (var zip = new GZipStream(output, CompressionLevel.Optimal, true)) zip.Write(raw, 0, raw.Length);
            return output.ToArray();
        }

        async Task<string> SendBatch(string owner, FrozenBatch batch, FlushResult result)
        {
            var text = Json.Write(new JObject
            {
                ["batchId"] = batch.BatchId,
                ["platform"] = batch.Platform,
                ["build"] = batch.Build,
                ["sentAt"] = Clock.IsoNow(),
                ["launchId"] = clock.LaunchId,
                ["monotonicMs"] = clock.MonotonicMs,
                ["events"] = JArray.FromObject(batch.Events, JsonSerializer.Create(Json.Settings)),
            });
            var body = Gzip(Encoding.UTF8.GetBytes(text));
            if (body.Length > SentLimit && batch.Events.Count > 1)
            {
                await Unfreeze(owner, batch);
                return "split";
            }
            Answer answer;
            try
            {
                answer = await api.PlayerAsync("/v1/events", new PlayerCall
                {
                    Method = "POST",
                    Body = body,
                    Headers = new Dictionary<string, string> { ["content-type"] = "application/json", ["content-encoding"] = "gzip" },
                    Owner = owner,
                });
            }
            catch (KrtuworksException err)
            {
                return await Failed(owner, batch, err);
            }
            backoffMs = 0;
            var json = answer.Json ?? new JObject();
            var retryIds = new HashSet<string>((json["retry"] as JArray ?? new JArray()).Select(r => (string?)r["id"] ?? ""));
            var rejected = (json["rejected"] as JArray ?? new JArray()).Select(r => ((string?)r["id"] ?? "", (string?)r["code"] ?? "")).ToList();
            using (await Locks.Take(Key(owner), store))
            {
                var state = await Load(owner);
                if (state.Batch?.BatchId == batch.BatchId)
                {
                    state.Pending.InsertRange(0, batch.Events.Where(e => retryIds.Contains(e.Id)));
                    state.Batch = null;
                    EventIsolation.Accepted(state, batch, Stamp(), (await Log(owner).List()).Count > 0);
                    await Save(owner, state);
                }
            }
            result.Sent += batch.Events.Count - retryIds.Count - rejected.Count;
            result.Rejected.AddRange(rejected);
            if (retryIds.Count > 0)
            {
                // `retry` is for now (the app's events of the day, a build cap): wait before the next batch.
                notBefore = NowMs + 60_000;
                return "retry";
            }
            return "done";
        }

        /// <summary>A batch never taken by the server goes back to the front of the queue (only before any answer said otherwise).</summary>
        async Task Unfreeze(string owner, FrozenBatch batch)
        {
            using (await Locks.Take(Key(owner), store))
            {
                var state = await Load(owner);
                if (state.Batch?.BatchId != batch.BatchId) return;
                state.Pending.InsertRange(0, batch.Events);
                state.Batch = null;
                await Save(owner, state);
            }
        }

        async Task<string> Failed(string owner, FrozenBatch batch, KrtuworksException err)
        {
            if (err.Code == "payload_too_large" && batch.Events.Count > 1)
            {
                await Unfreeze(owner, batch);
                return "split";
            }
            if (err.Code == "batch_id_reused")
            {
                // The id was spent on other events (a store restored from another device): same events, new id.
                await Unfreeze(owner, batch);
                return "done";
            }
            var notShippedYet = err.Code == PlatformNotRegistered;
            if (err.Status == 500 && !err.AuthLayer && !err.Waiting)
            {
                // An error of the server's own, not of the network or a busy gateway: after a few in a row the batch is cut to find what it chokes on.
                Isolation outcome;
                using (await Locks.Take(Key(owner), store))
                {
                    var state = await Load(owner);
                    var log = Log(owner);
                    var others = state.Pending.Count > 0 || (await log.List()).Count > 0;
                    outcome = EventIsolation.Failed(state, batch, Stamp(), others);
                    // The event refused alone goes behind everything waiting; it is written before the batch that held it is let go.
                    if (outcome == Isolation.Behind) await log.Append(batch.Events, ChunkId());
                    await Save(owner, state);
                }
                if (outcome != Isolation.Retry) return outcome == Isolation.Split || outcome == Isolation.Behind ? "split" : "done";
            }
            if ((err.Status == 400 || err.Status == 413) && !err.KeepsQueued && !notShippedYet)
            {
                // The batch itself can never be taken: drop it rather than block every later event.
                using (await Locks.Take(Key(owner), store))
                {
                    var state = await Load(owner);
                    if (state.Batch?.BatchId == batch.BatchId)
                    {
                        state.Dropped += batch.Events.Count;
                        state.Batch = null;
                        await Save(owner, state);
                    }
                }
                return err.Code;
            }
            // A refusal that can lift (a frozen app, a merge, a module off), a failure of the token and an app that does not
            // ship on this platform yet keep the batch, with a long wait.
            notBefore = NowMs + Retry.DelayMs(err, ref backoffMs, notShippedYet);
            return err.Code;
        }

        /// <summary>Lets the next flush try at once (back online, or the player changed).</summary>
        public void ResetBackoff()
        {
            notBefore = 0;
            backoffMs = 0;
        }
    }
}
