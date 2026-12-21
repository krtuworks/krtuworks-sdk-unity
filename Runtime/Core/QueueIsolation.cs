#nullable enable
using System;
using System.Collections.Generic;

namespace Krtuworks.Internal
{
    /// <summary>What to do after a request was refused with an error of the server's own (a 500): wait and send the same again, send fewer at once, leave the item for last, or give it up.</summary>
    internal enum Refusal { Retry, Split, Park, GiveUp }

    /// <summary>
    /// Keeps one item the server refuses for ever from blocking the others of a queue, without ever dropping an item because the
    /// server was down. Repeated refusals of a request of several items cut how many go in one request (and answers bring it back);
    /// one item refused alone is sent after the others; it is given up only when the server took another item of the queue after
    /// its last refusal and refuses it again, so a server that is simply down never costs an item. A queue that must never lose an
    /// item (<c>keeps</c>) never gives one up: a refused item waits behind the others, held for a growing pause (up to an hour).
    /// </summary>
    internal sealed class QueueIsolation
    {
        readonly int most;
        readonly bool keeps;
        readonly Dictionary<string, long> holds = new Dictionary<string, long>();
        readonly object gate = new object();
        readonly Dictionary<string, (int Fails, long At)> suspects = new Dictionary<string, (int, long)>();
        /// <summary>Counts what happened in order, so that "after" never depends on a clock's resolution.</summary>
        long step;
        long okAt;
        int streak;
        int cap;

        internal QueueIsolation(int most, bool keeps = false)
        {
            this.most = most;
            this.keeps = keeps;
            cap = most;
        }

        /// <summary>How many items one request may carry now.</summary>
        internal int Limit
        {
            get { lock (gate) return cap; }
        }

        /// <summary>Whether `id` was refused alone before: it goes after the items that were not.</summary>
        internal bool Suspected(string id)
        {
            lock (gate) return suspects.ContainsKey(id);
        }

        /// <summary>Whether `id` is held back for a pause after being refused alone (only in a queue that keeps its items).</summary>
        internal bool Held(string id)
        {
            lock (gate) return holds.TryGetValue(id, out var until) && until > DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        }

        /// <summary>The network is back or the player changed: nothing is held for its pause any more.</summary>
        internal void Release()
        {
            lock (gate) holds.Clear();
        }

        /// <summary>The server took `ids` (any answer that settles them): it is up, and they are not suspected.</summary>
        internal void Served(IEnumerable<string> ids)
        {
            lock (gate)
            {
                okAt = ++step;
                streak = 0;
                cap = Math.Min(most, cap * 2);
                foreach (var id in ids)
                {
                    suspects.Remove(id);
                    holds.Remove(id);
                }
            }
        }

        /// <summary>`ids` were sent in one request and the server refused it with an error of its own.</summary>
        internal Refusal Refused(IReadOnlyList<string> ids)
        {
            lock (gate)
            {
                if (ids.Count > 1)
                {
                    streak++;
                    if (streak < EventIsolation.SplitAfter) return Refusal.Retry;
                    streak = 0;
                    cap = Math.Max(1, (ids.Count + 1) / 2);
                    return Refusal.Split;
                }
                var id = ids[0];
                suspects.TryGetValue(id, out var seen);
                if (!keeps && seen.Fails >= EventIsolation.SuspectAfter && okAt > seen.At)
                {
                    suspects.Remove(id);
                    return Refusal.GiveUp;
                }
                suspects[id] = (seen.Fails + 1, ++step);
                if (keeps) holds[id] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + Math.Min(3_600_000L, 5_000L << Math.Min(seen.Fails, 10));
                return Refusal.Park;
            }
        }
    }
}
