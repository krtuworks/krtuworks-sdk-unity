#nullable enable
using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Krtuworks.Internal
{
    /// <summary>
    /// Calls to the studio's own server with the player's narrow token. The owner is the player playing when the call starts (or the one named);
    /// nothing is sent with another player's token, and an answer that arrives after the player changed is dropped. A 401 from the studio drops the token
    /// kept for the player; the call is not made again (it may not be repeatable).
    /// </summary>
    internal sealed class StudioCalls
    {
        readonly Resolved opts;
        readonly Identity identity;
        readonly IHttpTransport http;
        readonly StudioTokens tokens;

        internal StudioCalls(Resolved opts, Identity identity, IHttpTransport http, StudioTokens tokens)
        {
            this.opts = opts;
            this.identity = identity;
            this.http = http;
            this.tokens = tokens;
        }

        static KrtuworksException ContextChanged() => new KrtuworksException("context_changed", "The player changed while the call ran; it was dropped.");

        bool Playing(string owner, int generation) => identity.Generation == generation && identity.Player?.Subject == owner;

        internal async Task<string> TokenAsync()
        {
            var generation = identity.Generation;
            var owner = identity.Player?.Subject ?? throw IdentityState.SignedOut();
            return await tokens.GetAsync(owner, generation);
        }

        internal async Task<StudioResponse> SendAsync(string url, StudioRequest request)
        {
            var call = Build(url, request);
            var generation = identity.Generation;
            var owner = request.Owner ?? identity.Player?.Subject ?? throw IdentityState.SignedOut();
            var token = await tokens.GetAsync(owner, generation);
            if (!Playing(owner, generation)) throw ContextChanged();
            call.Headers["authorization"] = $"Bearer {token}";
            var answer = await SendWithinAsync(call, request.TimeoutMs);
            if (answer.Status == 401) tokens.Drop(owner, token);
            if (!Playing(owner, generation)) throw ContextChanged();
            return new StudioResponse { Status = answer.Status, Headers = new Dictionary<string, string>(answer.Headers, StringComparer.OrdinalIgnoreCase), Body = answer.Body };
        }

        /// <summary>The request, checked: an https address (http only for this machine) and one kind of body.</summary>
        static HttpCall Build(string url, StudioRequest request)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var address) || (address.Scheme != Uri.UriSchemeHttps && !(address.Scheme == Uri.UriSchemeHttp && address.IsLoopback)))
                throw new KrtuworksException("invalid_request", "The studio server's address is an https address (http only for this machine).");
            if (request.Json != null && request.Body != null) throw new KrtuworksException("invalid_request", "A call carries a JSON body or a raw one, not both.");
            var call = new HttpCall { Method = request.Method, Url = url, Body = request.Body };
            foreach (var h in request.Headers ?? new Dictionary<string, string>()) call.Headers[h.Key] = h.Value;
            if (request.Json != null)
            {
                call.Headers["content-type"] = "application/json";
                call.Body = Encoding.UTF8.GetBytes(request.Json.ToString(Newtonsoft.Json.Formatting.None));
            }
            return call;
        }

        async Task<HttpAnswer> SendWithinAsync(HttpCall call, int? timeoutMs)
        {
            var sending = http.SendAsync(call);
            if (timeoutMs == null) return await sending;
            using var cancelWait = new CancellationTokenSource();
            var first = await Task.WhenAny(sending, opts.Delay(TimeSpan.FromMilliseconds(timeoutMs.Value), cancelWait.Token));
            if (first != sending)
            {
                _ = sending.ContinueWith(late => late.Exception, TaskContinuationOptions.OnlyOnFaulted);
                throw new KrtuworksException("network_error", $"No answer from {new Uri(call.Url).Host} within {timeoutMs} ms.");
            }
            cancelWait.Cancel();
            return await sending;
        }
    }
}
