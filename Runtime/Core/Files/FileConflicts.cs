#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace Krtuworks.Internal
{
    /// <summary>The two calls that settle a slot's conflict: the platform cloud's copy offered for the player's choice, and the choice after a merge.</summary>
    internal sealed class FileConflicts
    {
        readonly Resolved opts;
        readonly Api api;
        readonly Func<string, string> slotPath;
        readonly Func<string?, Task<SlotList>> listFor;

        internal FileConflicts(Resolved opts, Api api, Func<string, string> slotPath, Func<string?, Task<SlotList>> listFor)
        {
            this.opts = opts;
            this.api = api;
            this.slotPath = slotPath;
            this.listFor = listFor;
        }

        /// <summary>
        /// Offers the platform cloud's copy of a SAVE or PROFILE slot for the player's choice (Steam sync, Steam Cloud):
        /// it waits as the slot's `Conflict`, the current version (`current`, the one it was compared with) stays.
        /// Completes with the waiting version. Not kept in the store: an offer lost is made again on the next sync,
        /// and the server answers `conflict_pending` for one already waiting.
        /// </summary>
        internal async Task<FileVersion> OfferAsync(string slot, byte[] data, string current, string sessionId, string? owner = null)
        {
            var headers = new Dictionary<string, string> { ["idempotency-key"] = Ids.UuidV4(), ["content-type"] = "application/octet-stream", ["if-match"] = current };
            var query = Files.Query(("platform", opts.Platform), ("sessionId", sessionId), ("build", opts.Build));
            var answer = await api.PlayerAsync($"{slotPath(slot)}/offer", new PlayerCall { Method = "PUT", Query = query, Headers = headers, Body = data, Accept = new[] { 202 }, Owner = owner });
            var started = DateTimeOffset.UtcNow;
            var wait = 1000;
            var state = answer.Json;
            while ((string?)state?["status"] != "ACTIVATED")
            {
                if ((string?)state?["status"] == "REJECTED")
                    throw new KrtuworksException((string?)state?["code"] ?? "write_failed", "The offer was refused.", 409, null, new JObject { ["upload"] = state });
                if (DateTimeOffset.UtcNow - started > Files.PollLimit)
                    throw new KrtuworksException("upload_pending", "The offer is still being written; the next sync looks again.", 202);
                await opts.Delay(TimeSpan.FromMilliseconds(wait), System.Threading.CancellationToken.None);
                wait = Math.Min(8000, wait * 2);
                state = (await api.PlayerAsync($"{slotPath(slot)}/uploads/{(string?)state?["uploadId"]}", new PlayerCall { Owner = owner })).Json;
            }
            var list = await listFor(owner);
            return list.Slots.FirstOrDefault(s => s.Key == slot)?.Conflict
                ?? throw new KrtuworksException("file_not_found", "The offered copy is no longer waiting in the slot.", 404);
        }

        /// <summary>After a merge: keep `keep` (the slot's version or the merged one) over `current` (the one the player saw).</summary>
        internal async Task<FileVersion> ResolveAsync(string slot, string keep, string current)
        {
            var answer = await api.PlayerAsync($"{slotPath(slot)}/resolve", new PlayerCall { Method = "POST", Json = new JObject { ["keep"] = keep, ["current"] = current } });
            return answer.Json?["file"]?.ToObject<FileVersion>() ?? throw new KrtuworksException("invalid_response", "The answer names no file.");
        }    }
}
