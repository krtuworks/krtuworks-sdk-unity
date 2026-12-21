#nullable enable
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Krtuworks.Internal;
using Newtonsoft.Json.Linq;

namespace Krtuworks
{
    /// <summary>The economy's requests for the signed-in player, and what a failed one tells.</summary>
    internal sealed class EconomyCalls
    {
        readonly Api api;
        readonly Func<string?> subject;
        readonly Func<int> generation;

        internal EconomyCalls(Api api, Func<string?> subject, Func<int> generation)
        {
            this.api = api;
            this.subject = subject;
            this.generation = generation;
        }

        internal string? Subject => subject();
        /// <summary>The sign-in the player plays in now (A, then B, then A again is a new sign-in).</summary>
        internal int Turn => generation();

        internal string Player() => subject() ?? throw new KrtuworksException("signed_out", "No player is signed in.");

        /// <summary>The flow's player still plays, in the same sign-in.</summary>
        internal void StillOwner(string owner, int turn)
        {
            if (subject() != owner || generation() != turn) throw new KrtuworksException("context_changed", "The player changed while the purchase ran; nothing more was sent.");
        }

        internal Task<Answer> Call(string owner, int? turn, string path, string method = "GET", JObject? json = null, Dictionary<string, string?>? query = null) =>
            api.PlayerAsync(path, new PlayerCall { Method = method, Json = json, Query = query, Owner = owner, ExpectGeneration = turn });

        /// <summary>The server was not reached or did not answer (a refusal or a change of player is an answer).</summary>
        internal static bool NoAnswer(KrtuworksException err) => err.Status == 0 && err.Code != "context_changed";

        /// <summary>
        /// Whether a failed write may have been committed by the server: anything but a refusal that was answered (4xx) or a failure
        /// before the request was sent. A cut or missing answer, a timeout and a 5xx leave it unknown.
        /// </summary>
        internal static bool MayHaveReachedServer(Exception err)
        {
            if (err is not KrtuworksException e) return true;
            if (e.AuthLayer || e.Code == "signed_out") return false;
            if (e.Code == "network_error") return true;
            return !(e.Status >= 400 && e.Status < 500);
        }
    }
}
