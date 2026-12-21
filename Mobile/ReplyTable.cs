#nullable enable
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Krtuworks.Mobile
{
    /// <summary>
    /// The calls waiting for a native answer, by request number: iOS helpers answer through one callback with the number they were
    /// given. An answer is delivered once; a number nobody waits for (already answered, or never asked) is ignored.
    /// </summary>
    public sealed class ReplyTable
    {
        readonly object gate = new object();
        readonly Dictionary<int, TaskCompletionSource<string>> waiting = new Dictionary<int, TaskCompletionSource<string>>();
        int last;

        /// <summary>A new request number and the task its answer completes.</summary>
        public Task<string> Open(out int request)
        {
            var source = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (gate)
            {
                request = ++last;
                waiting[request] = source;
            }
            return source.Task;
        }

        public bool Complete(int request, string answer) => Take(request)?.TrySetResult(answer) ?? false;

        /// <summary>The call could not even start: the task fails with <paramref name="failure"/>.</summary>
        public bool Fail(int request, Exception failure) => Take(request)?.TrySetException(failure) ?? false;

        TaskCompletionSource<string>? Take(int request)
        {
            lock (gate)
            {
                if (!waiting.TryGetValue(request, out var source)) return null;
                waiting.Remove(request);
                return source;
            }
        }

        public int Waiting
        {
            get { lock (gate) return waiting.Count; }
        }
    }
}
