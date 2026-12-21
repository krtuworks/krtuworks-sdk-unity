#nullable enable
using System;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace Krtuworks.Internal
{
    /// <summary>The purchase's server calls for the player who plays: the order, its sync, its proof (sent again after a lost answer), and the checks that the player is still the one the flow began for.</summary>
    internal sealed class StoreOrders
    {
        /// <summary>The waits before each repeat of a transaction whose answer was lost.</summary>
        internal static readonly int[] ProofRetryWaitsMs = { 500, 1500 };

        readonly Resolved options;
        readonly Api api;
        readonly Func<string?> subject;
        readonly Func<int> generation;
        readonly Func<bool, Task<string?>> sessionId;
        readonly CancellationToken stop;

        internal StoreOrders(Resolved options, Api api, Func<string?> subject, Func<int> generation, Func<bool, Task<string?>> sessionId, CancellationToken stop)
        {
            this.options = options;
            this.api = api;
            this.subject = subject;
            this.generation = generation;
            this.sessionId = sessionId;
            this.stop = stop;
        }

        internal string Player() => subject() ?? throw new KrtuworksException("signed_out", "No player is signed in.");

        internal int Turn() => generation();

        internal string? PlayerOrNull() => subject();

        internal void StillOwner(string owner, int turn)
        {
            if (subject() != owner || generation() != turn) throw new KrtuworksException("context_changed", "The player changed while the purchase ran; nothing more was sent.");
        }

        internal static bool NoAnswer(KrtuworksException err) => err.Status == 0 && err.Code != "context_changed";

        /// <summary>
        /// The call did not settle the matter, so what it was about is still open: no answer, a busy or failing server, a gateway's own page
        /// (no server code), or credentials that could not be got. Only the server's own refusal (a code it named) is a definite no.
        /// </summary>
        internal static bool Unsettled(KrtuworksException err) =>
            err.Code != "context_changed" && (err.Retryable || err.AuthLayer || err.Code.StartsWith("http_", StringComparison.Ordinal));

        static string PathOf(string purchaseId, string action) => $"/v1/me/economy/purchases/{Uri.EscapeDataString(purchaseId)}{action}";

        internal Task<Answer> CallAsync(string owner, int turn, string path, string method = "GET", JObject? json = null) =>
            api.PlayerAsync(path, new PlayerCall { Method = method, Json = json, Owner = owner, ExpectGeneration = turn });

        /// <summary>An open session, or `session_not_open` saying what the session was for.</summary>
        internal async Task<string> SessionAsync(string what) =>
            await sessionId(true) ?? throw new KrtuworksException("session_not_open", $"{what} needs an open session; none could be opened.", 422);

        internal async Task<Purchase> FetchAsync(string owner, int turn, string purchaseId) =>
            EconomyParse.PurchaseFrom((await CallAsync(owner, turn, PathOf(purchaseId, ""))).Json?["purchase"] as JObject ?? new JObject());

        internal async Task<StoreAnswer> SyncOnceAsync(string owner, int turn, string purchaseId) =>
            Read(await CallAsync(owner, turn, PathOf(purchaseId, "/sync"), "POST", new JObject()));

        /// <summary>The answer's purchase; an answer that names none (a gateway's page that came back as a success) settled nothing.</summary>
        static StoreAnswer Read(Answer answer)
        {
            var read = StoreAnswer.From(answer);
            if (read.Purchase.Id.Length == 0) throw new KrtuworksException("purchase_unreadable", "The answer named no purchase.", 502);
            return read;
        }

        internal async Task<StoreAnswer> SendProofAsync(string owner, int turn, string purchaseId, StoreProof proof)
        {
            var session = await SessionAsync("A purchase");
            var body = new JObject { ["sessionId"] = session, ["proof"] = proof.Wire };
            // The server answers the same receipt to every send of the same transaction, so a lost answer is sent again.
            for (var attempt = 0; ; attempt++)
            {
                try { return Read(await CallAsync(owner, turn, PathOf(purchaseId, "/proof"), "POST", body)); }
                catch (KrtuworksException err)
                {
                    if (!NoAnswer(err) || attempt >= ProofRetryWaitsMs.Length) throw;
                }
                await options.Delay(TimeSpan.FromMilliseconds(ProofRetryWaitsMs[attempt]), stop);
            }
        }

        internal Task<Answer> DuplicateRequestedAsync(string owner, int turn, string purchaseId, string session) =>
            CallAsync(owner, turn, PathOf(purchaseId, "/duplicate/requested"), "POST", new JObject { ["sessionId"] = session });
    }
}
