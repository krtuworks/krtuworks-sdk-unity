#nullable enable
using System;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Newtonsoft.Json;

namespace Krtuworks.Mobile
{
    /// <summary>
    /// A native helper on iOS: one C function of the app that takes the method name, a JSON array of text arguments and a request
    /// number, and answers later through <see cref="Reply"/> with that number and JSON text. The helpers answer every request exactly once.
    /// </summary>
    public sealed class IosNative : INativeCall
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate void Reply(int request, IntPtr json);

        /// <summary>The function the helper exports, as declared with <c>[DllImport("__Internal")]</c>.</summary>
        public delegate void Entry(string method, string argsJson, int request, Reply reply);

        static readonly ReplyTable Table = new ReplyTable();
        /// <summary>Held in a field: the native side keeps the function pointer, so the delegate must outlive every call.</summary>
        static readonly Reply Handler = OnReply;

        readonly Entry entry;

        public IosNative(Entry entry) => this.entry = entry;

        [AOT.MonoPInvokeCallback(typeof(Reply))]
        static void OnReply(int request, IntPtr json) => Table.Complete(request, Marshal.PtrToStringUTF8(json) ?? "{}");

        public Task<string> InvokeAsync(string method, params string[] args)
        {
            var answer = Table.Open(out var request);
            try
            {
                entry(method, new JArray(args).ToString(Formatting.None), request, Handler);
            }
            catch (Exception failure)
            {
                Table.Fail(request, new KrtuworksException("bridge_failed", $"The iOS helper {method} failed: {failure.Message}", inner: failure));
            }
            return answer;
        }
    }
}
