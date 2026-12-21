#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;

namespace Krtuworks.Internal
{
    /// <summary>What became of a batch the server refused with an error of its own: <c>Retry</c> after a wait, <c>Split</c> at once, <c>Behind</c> (one event; the caller puts it behind everything waiting), or <c>Dropped</c> (one event).</summary>
    internal enum Isolation { Retry, Split, Behind, Dropped }

    /// <summary>
    /// Finds the event a server refuses for ever (a 500 that no wait changes) without blocking the ones behind it and without losing
    /// events to an outage. A batch refused <see cref="SplitAfter"/> times in a row goes back as two halves, the second one first, and the queue
    /// then sends smaller batches. One event refused <see cref="SuspectAfter"/> times is put at the back of the queue (`others` says something else waits); it is given up only when the
    /// server answered another batch of the queue after its last refusal and then refuses it again, so a server that is simply down never costs an
    /// event (and one that stays down leaves the event to the queue's age limit).
    /// </summary>
    internal static class EventIsolation
    {
        /// <summary>How many times in a row a batch is refused with a server error before it is cut in two to find what the server chokes on.</summary>
        internal const int SplitAfter = 3;
        /// <summary>How many times in a row one event alone is refused with a server error before it can be given up.</summary>
        internal const int SuspectAfter = 5;

        /// <param name="others">Something else waits in the queue.</param>
        internal static Isolation Failed(EventQueueState state, FrozenBatch batch, long nowMs, bool others)
        {
            var held = state.Batch;
            if (held == null || held.BatchId != batch.BatchId) return Isolation.Retry;
            held.Failures++;
            if (batch.Events.Count > 1)
            {
                if (held.Failures < SplitAfter) return Isolation.Retry;
                var half = (batch.Events.Count + 1) / 2;
                state.Pending = batch.Events.Skip(half).Concat(batch.Events.Take(half)).Concat(state.Pending).ToList();
                state.Limit = half;
                state.Batch = null;
                return Isolation.Split;
            }
            var id = batch.Events[0].Id;
            state.Suspects.TryGetValue(id, out var suspect);
            suspect ??= new Suspect();
            if (suspect.Fails >= SuspectAfter && state.OkAt > suspect.At)
            {
                state.Suspects.Remove(id);
                state.Dropped += 1;
                state.Batch = null;
                return Isolation.Dropped;
            }
            state.Suspects[id] = new Suspect { Fails = suspect.Fails + 1, At = nowMs };
            if (!others) return Isolation.Retry;
            state.Batch = null;
            return Isolation.Behind;
        }

        /// <summary>The server took a batch: it is up, and what that batch held is not suspected.</summary>
        internal static void Accepted(EventQueueState state, FrozenBatch batch, long nowMs, bool others)
        {
            state.OkAt = nowMs;
            foreach (var e in batch.Events) state.Suspects.Remove(e.Id);
            if (state.Pending.Count == 0 && !others) state.Limit = null;
        }
    }

    internal sealed class Suspect
    {
        [Newtonsoft.Json.JsonProperty("fails")] public int Fails;
        [Newtonsoft.Json.JsonProperty("at")] public long At;
    }
}
