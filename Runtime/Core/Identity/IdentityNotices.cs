#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace Krtuworks
{
    /// <summary>
    /// What the app is told of who plays, in the order the state changed and never while the identity lock is held. A notice is queued where the state
    /// changes (under the lock, so the queue order is the order of the changes); one drainer delivers the queue once no identity section is open,
    /// one notice at a time. A listener may call any identity API: what it causes is queued behind the notice it is handling and delivered by the
    /// drainer that is already running, so the thread that told a change may go on before anyone heard it.
    /// </summary>
    internal sealed class IdentityNotices
    {
        readonly object gate = new object();
        readonly Queue<Action> queue = new Queue<Action>();
        readonly List<(long Target, TaskCompletionSource<bool> Heard)> waiters = new List<(long, TaskCompletionSource<bool>)>();
        int sections;
        bool draining;
        int drainer;
        long told;
        long delivered;

        internal event Action<IdentityChange>? Changed;
        /// <summary>The server said the account of a player who already left this device is deleted.</summary>
        internal event Action<string>? LeftDeleted;

        internal void Tell(IdentityChange change) => Post(() => Listeners.Tell(Changed, change));

        internal void TellLeftDeleted(string subject) => Post(() => Listeners.Tell(LeftDeleted, subject));

        /// <summary>Marks an identity section open until the returned handle is disposed: that releases <paramref name="inner"/> first, then delivers what was queued meanwhile.</summary>
        internal IDisposable Open(IDisposable inner)
        {
            lock (gate) sections++;
            return new Section(this, inner);
        }

        /// <summary>Completes once every notice told before the call was delivered (at once on the thread delivering them: a listener would wait for itself).</summary>
        internal Task HeardAsync()
        {
            lock (gate)
            {
                if (delivered >= told || (draining && drainer == Environment.CurrentManagedThreadId)) return Task.CompletedTask;
                var heard = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                waiters.Add((told, heard));
                return heard.Task;
            }
        }

        /// <summary>How many notices were told so far.</summary>
        internal long ToldSoFar
        {
            get
            {
                lock (gate) return told;
            }
        }

        void Post(Action deliver)
        {
            lock (gate)
            {
                queue.Enqueue(deliver);
                told++;
            }
            Drain();
        }

        void Drain()
        {
            lock (gate)
            {
                if (sections > 0 || draining) return;
                draining = true;
                drainer = Environment.CurrentManagedThreadId;
            }
            while (true)
            {
                Action next;
                lock (gate)
                {
                    if (queue.Count == 0 || sections > 0)
                    {
                        draining = false;
                        drainer = 0;
                        return;
                    }
                    next = queue.Dequeue();
                }
                try { next(); }
                catch (Exception) { /* the app's listener: Listeners.Tell already keeps one's failure from the others */ }
                Delivered();
            }
        }

        void Delivered()
        {
            List<TaskCompletionSource<bool>> heard;
            lock (gate)
            {
                delivered++;
                heard = waiters.Where(w => w.Target <= delivered).Select(w => w.Heard).ToList();
                waiters.RemoveAll(w => w.Target <= delivered);
            }
            foreach (var waiter in heard) waiter.SetResult(true);
        }

        sealed class Section : IDisposable
        {
            readonly IdentityNotices owner;
            IDisposable? inner;

            internal Section(IdentityNotices owner, IDisposable inner)
            {
                this.owner = owner;
                this.inner = inner;
            }

            public void Dispose()
            {
                var held = System.Threading.Interlocked.Exchange(ref inner, null);
                if (held == null) return;
                try { held.Dispose(); }
                finally
                {
                    lock (owner.gate) owner.sections--;
                    owner.Drain();
                }
            }
        }
    }
}
