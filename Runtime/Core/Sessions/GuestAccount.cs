#nullable enable
using System.Collections.Generic;
using System.Threading.Tasks;
using Krtuworks.Internal;
using Newtonsoft.Json.Linq;

namespace Krtuworks
{
    /// <summary>A guest's own account (no e-mail, no account site: the device key proves it): its deletion and its data copy.</summary>
    internal sealed class GuestAccount
    {
        readonly Resolved options;
        readonly Identity identity;
        readonly IHttpTransport http;
        readonly Clock clock;
        readonly SessionKeeper sessions;
        readonly System.Func<Task> flush;

        /// <param name="flush">Sends what waits before the account goes.</param>
        internal GuestAccount(Resolved options, Identity identity, IHttpTransport http, Clock clock, SessionKeeper sessions, System.Func<Task> flush)
        {
            this.options = options;
            this.identity = identity;
            this.http = http;
            this.clock = clock;
            this.sessions = sessions;
            this.flush = flush;
        }

        async Task<JObject> CallAsync(string path, string purpose, Dictionary<string, string?> extra)
        {
            var fields = new Dictionary<string, string?>(extra) { ["client_id"] = options.ClientId, ["assertion"] = await identity.GuestProofAsync(purpose) };
            var answer = await Wire.Send(http, clock, Wire.Form($"{options.IdOrigin}{path}", fields));
            if (answer.Status >= 400) throw Wire.ErrorOf(answer);
            return answer.Json ?? new JObject();
        }

        internal async Task<string> RequestDeletionAsync()
        {
            await Background.Quietly(flush());
            var answer = await CallAsync("/v1/guest/deletion", "delete", new Dictionary<string, string?> { ["confirm"] = "true" });
            sessions.Close();
            return (string?)answer["deletionDate"] ?? "";
        }

        internal async Task<string> CancelDeletionAsync() =>
            (string?)(await CallAsync("/v1/guest/deletion/cancel", "cancel_deletion", new Dictionary<string, string?>()))["status"] ?? "";

        internal Task<JObject> DataExportAsync(bool request) =>
            CallAsync("/v1/guest/data-export", "export_download", request ? new Dictionary<string, string?> { ["request"] = "true" } : new Dictionary<string, string?>());
    }
}
