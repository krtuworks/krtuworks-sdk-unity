#nullable enable
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace Krtuworks.Internal
{
    /// <summary>
    /// The narrow token of the player (`POST /v1/server-token`): made from the player's access token under the owner guard, kept until 30 seconds
    /// before it ends, one fetch at a time per player and sign-in. Whatever is kept belongs to the sign-in it was made in, so a token never
    /// reaches another player or a later sign-in of the same one.
    /// </summary>
    internal sealed class StudioTokens
    {
        /// <summary>A token is not used inside this time before it ends.</summary>
        const long MarginMs = 30_000;

        sealed class Kept
        {
            internal string Token = "";
            internal int Generation;
            internal long UntilMs;
        }

        readonly Resolved opts;
        readonly Api api;
        readonly Identity identity;
        readonly Clock clock;
        readonly object gate = new object();
        readonly Dictionary<string, Kept> kept = new Dictionary<string, Kept>();
        readonly Dictionary<(string Owner, int Generation), TaskCompletionSource<string>> flights = new Dictionary<(string, int), TaskCompletionSource<string>>();

        internal StudioTokens(Resolved opts, Api api, Identity identity, Clock clock)
        {
            this.opts = opts;
            this.api = api;
            this.identity = identity;
            this.clock = clock;
        }

        /// <summary>The token kept for <paramref name="owner"/> in the sign-in <paramref name="generation"/>, or a new one.</summary>
        internal async Task<string> GetAsync(string owner, int generation)
        {
            TaskCompletionSource<string>? running;
            TaskCompletionSource<string>? flight = null;
            lock (gate)
            {
                if (kept.TryGetValue(owner, out var have) && have.Generation == generation && identity.Generation == generation && clock.MonotonicMs < have.UntilMs) return have.Token;
                if (!flights.TryGetValue((owner, generation), out running))
                {
                    flight = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                    flights[(owner, generation)] = flight;
                }
            }
            if (flight == null) return await running!.Task;
            try
            {
                flight.SetResult(await FetchAsync(owner, generation));
            }
            catch (Exception err)
            {
                flight.SetException(err);
            }
            finally
            {
                lock (gate) flights.Remove((owner, generation));
            }
            return await flight.Task;
        }

        async Task<string> FetchAsync(string owner, int generation)
        {
            var call = new PlayerCall { Method = "POST", Owner = owner, ExpectGeneration = generation };
            var answer = await api.GuardedAsync(call, subjectToken =>
                Wire.Form($"{opts.IdOrigin}/v1/server-token", new Dictionary<string, string?> { ["client_id"] = opts.ClientId, ["subject_token"] = subjectToken }));
            var token = answer.Json?["access_token"];
            var lives = answer.Json?["expires_in"];
            if (token?.Type != JTokenType.String || lives == null || (lives.Type != JTokenType.Integer && lives.Type != JTokenType.Float))
                throw new KrtuworksException("invalid_response", "The server-token answer has no token.");
            var text = (string)token!;
            var untilMs = clock.MonotonicMs + (long)((double)lives * 1000) - MarginMs;
            lock (gate)
            {
                if (identity.Generation == generation && untilMs > clock.MonotonicMs) kept[owner] = new Kept { Token = text, Generation = generation, UntilMs = untilMs };
            }
            return text;
        }

        /// <summary>The studio refused <paramref name="token"/>: it is not used again (a newer one kept meanwhile stays).</summary>
        internal void Drop(string owner, string token)
        {
            lock (gate)
            {
                if (kept.TryGetValue(owner, out var have) && have.Token == token) kept.Remove(owner);
            }
        }

        /// <summary>The player changed, signed out, merged or was deleted: nothing kept is used again.</summary>
        internal void Clear()
        {
            lock (gate) kept.Clear();
        }
    }
}
