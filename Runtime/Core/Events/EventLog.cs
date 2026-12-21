#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace Krtuworks.Internal
{
    /// <summary>One stored record of waiting events: what its key says (id, level, how many events, how many bytes) is known without reading it.</summary>
    internal sealed class EventChunk
    {
        internal string Key = "";
        /// <summary>Sorts the records into the order their events were made; a merged record keeps the id of its oldest.</summary>
        internal string Id = "";
        internal int Level;
        internal int Count;
        internal int Bytes;
    }

    internal enum EventVerdict { Take, Drop, Stop }

    /// <summary>What a walk over the stored records found. Nothing is changed until <see cref="Commit"/> runs.</summary>
    internal sealed class EventsRead
    {
        internal List<WireEvent> Taken = new List<WireEvent>();
        internal int Dropped;
        internal Func<Task> Commit = () => Task.CompletedTask;
    }

    /// <summary>
    /// The waiting events of one queue that were written after the queue's own record, one stored record per write. A write
    /// costs what it adds; records of one level are merged <see cref="MergeAt"/> at a time into one of the next, so each event
    /// is rewritten about once per level and the number of records stays small. Callers hold the queue's lock.
    /// </summary>
    internal sealed class EventLog
    {
        /// <summary>How many records of one level are merged into one of the next level.</summary>
        internal const int MergeAt = 8;

        readonly IKrtuStore store;
        readonly string queueKey;

        internal EventLog(IKrtuStore store, string queueKey)
        {
            this.store = store;
            this.queueKey = queueKey;
        }

        string Prefix => queueKey + ":p:";

        string KeyOf(string id, int level, int count, int bytes) => $"{Prefix}{id}:{level}:{count}:{bytes}";

        internal static int SizeOf(WireEvent e) => Encoding.UTF8.GetByteCount(Json.Write(e));

        static int SizeOf(IEnumerable<WireEvent> events) => events.Sum(SizeOf);

        EventChunk? Parse(string key)
        {
            var parts = key.Substring(Prefix.Length).Split(':');
            if (parts.Length != 4) return null;
            if (!int.TryParse(parts[1], out var level) || !int.TryParse(parts[2], out var count) || !int.TryParse(parts[3], out var bytes)) return null;
            return new EventChunk { Key = key, Id = parts[0], Level = level, Count = count, Bytes = bytes };
        }

        /// <summary>The records in the order of their events.</summary>
        internal async Task<List<EventChunk>> List()
        {
            var chunks = (await store.KeysAsync(Prefix)).Select(Parse).Where(c => c != null).Select(c => c!).ToList();
            return chunks.OrderBy(c => c.Id, StringComparer.Ordinal).ThenBy(c => c.Level).ToList();
        }

        /// <summary>Writes `events` as one new record after everything waiting.</summary>
        internal async Task Append(IReadOnlyList<WireEvent> events, string id)
        {
            if (events.Count == 0) return;
            await Put(id, 0, events);
        }

        /// <summary>Writes `events` as records placed before every other, in order (`first` makes the ids of this call sort among themselves); they start a level up, being old and large.</summary>
        internal async Task Prepend(IReadOnlyList<WireEvent> events, int first)
        {
            for (var i = 0; i < events.Count; i += 500)
            {
                var part = events.Skip(i).Take(500).ToList();
                var id = $"00000000-{first + i / 500:x4}-7000-8000-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds():x12}";
                await Put(id, 1, part);
            }
        }

        async Task Put(string id, int level, IReadOnlyList<WireEvent> events) => await store.SetAsync(KeyOf(id, level, events.Count, SizeOf(events)), Json.Write(events));

        internal async Task<List<WireEvent>> Read(EventChunk chunk) => Json.Read<List<WireEvent>>(await store.GetAsync(chunk.Key)) ?? new List<WireEvent>();

        internal async Task Remove(IEnumerable<EventChunk> chunks)
        {
            await Erasing.EachAsync(chunks, c => store.DeleteAsync(c.Key));
        }

        /// <summary>
        /// Reads the events from the front, one record at a time, and asks `decide` about each: Take gives it to the caller, Drop
        /// discards it (counted), Stop ends the walk and leaves it and everything after it. Nothing is changed yet: Commit deletes the
        /// records read to their end and rewrites the one left part way, so the caller can keep what it took somewhere safe first (a
        /// cut-short commit leaves events in both places, and the server counts an id once).
        /// </summary>
        internal async Task<EventsRead> Consume(IReadOnlyList<EventChunk> chunks, Func<WireEvent, EventVerdict> decide)
        {
            var read = new EventsRead();
            var steps = new List<Func<Task>>();
            foreach (var chunk in chunks)
            {
                var events = await Read(chunk);
                var used = 0;
                var stopped = false;
                foreach (var e in events)
                {
                    var verdict = decide(e);
                    if (verdict == EventVerdict.Stop)
                    {
                        stopped = true;
                        break;
                    }
                    if (verdict == EventVerdict.Take) read.Taken.Add(e);
                    else read.Dropped++;
                    used++;
                }
                var captured = chunk;
                var rest = events.Skip(used).ToList();
                if (used == events.Count) steps.Add(() => store.DeleteAsync(captured.Key));
                else if (used > 0) steps.Add(() => Rewrite(captured, rest));
                if (stopped) break;
            }
            read.Commit = async () =>
            {
                foreach (var step in steps) await step();
            };
            return read;
        }

        /// <summary>Replaces a record's events (the key says how many there are, so it changes): written first, the old key deleted after.</summary>
        async Task Rewrite(EventChunk chunk, IReadOnlyList<WireEvent> events)
        {
            await Put(chunk.Id, chunk.Level, events);
            await store.DeleteAsync(chunk.Key);
        }

        /// <summary>Merges the oldest <see cref="MergeAt"/> records of the lowest level that holds that many, until no level does.</summary>
        internal async Task Compact()
        {
            for (;;)
            {
                var group = MergeGroup(await List());
                if (group.Count == 0) return;
                var events = await ReadAll(group);
                var key = KeyOf(group[0].Id, group[0].Level + 1, events.Count, group.Sum(c => c.Bytes));
                await store.SetAsync(key, Json.Write(events));
                await Remove(group.Where(c => c.Key != key));
            }
        }

        /// <summary>Every event of every record, in order, each id once (a record written twice by a cut-short rewrite counts once).</summary>
        internal async Task<List<WireEvent>> ReadAll(IEnumerable<EventChunk> chunks)
        {
            var seen = new HashSet<string>();
            var events = new List<WireEvent>();
            foreach (var chunk in chunks)
                foreach (var e in await Read(chunk))
                    if (seen.Add(e.Id)) events.Add(e);
            return events;
        }

        /// <summary>The records to merge now: the oldest <see cref="MergeAt"/> of the lowest level that has that many (none if no level does).</summary>
        internal static List<EventChunk> MergeGroup(IReadOnlyList<EventChunk> chunks)
        {
            var full = chunks.GroupBy(c => c.Level).Where(g => g.Count() >= MergeAt).Select(g => g.Key).OrderBy(l => l).Cast<int?>().FirstOrDefault();
            return full == null ? new List<EventChunk>() : chunks.Where(c => c.Level == full).Take(MergeAt).ToList();
        }
    }
}
