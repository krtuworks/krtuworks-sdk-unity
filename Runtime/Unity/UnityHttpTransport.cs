#nullable enable
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine.Networking;

namespace Krtuworks.Unity
{
    /// <summary>
    /// The SDK's HTTP through UnityWebRequest (every platform, WebGL included). Runs on the main thread: the
    /// SDK's awaits come back to Unity's synchronization context. No answer at all, or one cut short in its body, is `network_error`; an
    /// HTTP error status is an answer like any other.
    /// </summary>
    public sealed class UnityHttpTransport : IHttpTransport
    {
        /// <summary>Headers UnityWebRequest sets itself and refuses from the caller.</summary>
        static readonly HashSet<string> Managed = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "content-length", "host", "accept-encoding" };

        /// <summary>The time a call with little to move is given; a call with a big body, or a big answer once its headers told the size, is given more (<see cref="HttpLimits.SecondsFor"/>).</summary>
        public int TimeoutSeconds = HttpLimits.BaseSeconds;

        public Task<HttpAnswer> SendAsync(HttpCall call)
        {
            var sent = call.Body?.Length ?? 0;
            // The engine's own timeout cannot change while a request runs: it is the longest any answer may need and only backs KeepTime up.
            var request = new UnityWebRequest(call.Url, call.Method) { downloadHandler = new DownloadHandlerBuffer(), timeout = SecondsFor(sent + HttpLimits.LargestAnswerBytes) };
            if (call.Body != null)
            {
                request.uploadHandler = new UploadHandlerRaw(call.Body);
                if (call.Headers.TryGetValue("content-type", out var type)) request.uploadHandler.contentType = type;
            }
            foreach (var h in call.Headers)
            {
                if (!Managed.Contains(h.Key)) request.SetRequestHeader(h.Key, h.Value);
            }
            var done = new TaskCompletionSource<HttpAnswer>();
            var operation = request.SendWebRequest();
            operation.completed += _ =>
            {
                try
                {
                    // A status with a body cut short (DataProcessingError) is no answer: the caller would read half a body as the server's word.
                    if (request.result == UnityWebRequest.Result.ConnectionError || request.result == UnityWebRequest.Result.DataProcessingError || request.responseCode == 0)
                    {
                        done.SetException(new KrtuworksException("network_error", $"No answer from {new Uri(call.Url).Host}: {request.error}"));
                        return;
                    }
                    var answer = new HttpAnswer { Status = (int)request.responseCode, Body = request.downloadHandler?.data ?? Array.Empty<byte>() };
                    var headers = request.GetResponseHeaders();
                    if (headers != null) foreach (var h in headers) answer.Headers[h.Key] = h.Value;
                    done.SetResult(answer);
                }
                finally { request.Dispose(); }
            };
            _ = KeepTime(request, sent, done.Task);
            return done.Task;
        }

        int SecondsFor(long bytes) => TimeoutSeconds - HttpLimits.BaseSeconds + HttpLimits.SecondsFor(bytes);

        /// <summary>Ends the request when its time is up: the time of its body and, once the answer's headers came, of the answer.</summary>
        async Task KeepTime(UnityWebRequest request, long sent, Task done)
        {
            for (var elapsed = 0; !done.IsCompleted; elapsed++)
            {
                if (elapsed >= SecondsFor(sent + HttpLimits.AnnouncedBytes(request.GetResponseHeader("content-length"))))
                {
                    request.Abort();
                    return;
                }
                await KrtuworksRunner.Delay(TimeSpan.FromSeconds(1), CancellationToken.None);
            }
        }
    }
}
