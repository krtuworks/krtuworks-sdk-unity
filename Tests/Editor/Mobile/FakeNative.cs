#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Krtuworks.Mobile;

namespace Krtuworks.Tests
{
    /// <summary>A native helper that answers from a script and remembers what it was asked, in order.</summary>
    sealed class FakeNative : INativeCall
    {
        readonly object gate = new object();
        readonly List<(string Method, string[] Args)> calls = new List<(string, string[])>();
        readonly Dictionary<string, Func<string[], string>> answers = new Dictionary<string, Func<string[], string>>();

        public FakeNative Answer(string method, string json) => Answer(method, _ => json);

        public FakeNative Answer(string method, Func<string[], string> make)
        {
            answers[method] = make;
            return this;
        }

        public List<(string Method, string[] Args)> Calls
        {
            get { lock (gate) return calls.ToList(); }
        }

        public int Count(string method) => Calls.Count(c => c.Method == method);

        public Task<string> InvokeAsync(string method, params string[] args)
        {
            lock (gate) calls.Add((method, args));
            return answers.TryGetValue(method, out var make) ? Task.FromResult(make(args)) : Task.FromException<string>(new InvalidOperationException($"no answer scripted for {method}"));
        }
    }
}
