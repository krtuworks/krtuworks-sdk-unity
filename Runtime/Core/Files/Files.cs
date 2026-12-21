#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Krtuworks.Internal
{
    /// <summary>
    /// The player's files in the app's slots, the rules of
    /// krtuworks-sdk-js/src/files.ts: a save is written to the store first, sent with its upload id as the
    /// Idempotency-Key and asked about until it is final; a conflict comes back with the slot's current
    /// version for the game's choice screen.
    /// </summary>
    internal sealed class Files : PlayerData
    {
        internal static readonly TimeSpan PollLimit = TimeSpan.FromSeconds(60);
        /// <summary>
        /// How long after its last send an upload the server does not know can still arrive (an edge holds a
        /// whole request before it reaches the server). Past it, a save no one heard of is gone.
        /// </summary>
        const long ArrivalWindowMs = 15 * 60_000;

        readonly Resolved opts;
        readonly Api api;
        readonly IKrtuStore store;
        readonly Func<string?> subject;
        readonly Func<int> generation;
        /// <summary>Whether the owner's account is erased on this device: a save of such an owner is not kept.</summary>
        readonly Func<string, bool> erased;
        readonly Action onSaved;
        /// <summary>Per slot (and device), bumped by every save started here: a read compares it before and after.</summary>
        readonly Dictionary<string, int> revisions = new Dictionary<string, int>();
        /// <summary>Ends the waits that retry a save after a rate limit (the client's shutdown).</summary>
        internal CancellationToken Stop;
        readonly FilePacing pacing;
        readonly UploadLanes lanes;
        readonly FileConflicts conflicts;
        /// <summary>Per lane: the saves still being stored, so they join the lane in the order they were made.</summary>
        readonly Dictionary<string, Task> entering = new Dictionary<string, Task>();

        internal Files(Resolved opts, Api api, IKrtuStore store, Func<string?> subject, Func<int> generation, Func<string, bool> erased, Action onSaved)
        {
            this.erased = erased;
            this.opts = opts;
            this.api = api;
            this.store = store;
            this.subject = subject;
            this.generation = generation;
            this.onSaved = onSaved;
            lanes = new UploadLanes(opts.ClientId, store);
            conflicts = new FileConflicts(opts, api, SlotPath, ListFor);
            pacing = new FilePacing((wait, cancel) => opts.Delay(wait, cancel));
        }

        static string RevisionKey(string slot, string? device) => $"{slot}\u0000{device ?? ""}";
        int Revision(string key) => revisions.TryGetValue(key, out var r) ? r : 0;
        string FilesPath => $"/v1/apps/{Uri.EscapeDataString(opts.Slug)}/files";
        string SlotPath(string slot) => $"{FilesPath}/{Uri.EscapeDataString(slot)}";
        static long Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        static KrtuworksException Dropped() => new KrtuworksException("account_deleted", "The account was deleted; the save was dropped.", 401);

        static KrtuworksException Replaced() => new KrtuworksException("save_replaced", "A newer save of this slot took the place of this one before it was sent.", 409);

        internal Task<SlotList> ListAsync() => ListFor(null);

        internal async Task<SlotList> ListFor(string? owner)
        {
            var answer = await api.PlayerAsync(FilesPath, new PlayerCall { Owner = owner });
            return answer.Json?.ToObject<SlotList>() ?? new SlotList();
        }

        internal static Dictionary<string, string?> Query(params (string key, string? value)[] pairs) => pairs.ToDictionary(p => p.key, p => p.value);

        /// <summary>A slot's current version; null when `ifNoneMatch` (a version id held) is still current.</summary>
        internal async Task<FileRead?> ReadAsync(string slot, SaveDevice? device, string? ifNoneMatch, string? owner = null)
        {
            var revisionKey = RevisionKey(slot, device?.Id);
            var revision = Revision(revisionKey);
            var query = Query(("device", device?.Id), ("platform", opts.Platform));
            foreach (var info in device?.Info ?? new Dictionary<string, string>()) query[info.Key] = info.Value;
            var headers = new Dictionary<string, string>();
            if (ifNoneMatch != null) headers["if-none-match"] = ifNoneMatch;
            var answer = await api.PlayerAsync(SlotPath(slot), new PlayerCall { Query = query, Headers = headers, Accept = new[] { 304 }, Owner = owner });
            if (answer.Status == 304) return null;
            var etag = answer.Raw.Header("etag");
            return new FileRead
            {
                Bytes = answer.Raw.Body,
                NewerLocalSave = Revision(revisionKey) != revision,
                SimilarDevice = answer.Raw.Header("x-krtu-similar-device") == "true",
                VersionId = etag?.Replace("W/", "").Replace("\"", ""),
                Generation = long.TryParse(answer.Raw.Header("x-krtu-generation"), out var g) ? g : 0,
                Sha256 = answer.Raw.Header("x-krtu-sha256") ?? "",
                SavedAt = answer.Raw.Header("x-krtu-saved-at") ?? "",
            };
        }

        /// <summary>
        /// Saves a new version of `slot`. Completes with the new version once the server activated it; throws
        /// `file_conflict` (`Details["current"]`: the version now in the slot) when another one came first, and
        /// `save_replaced` when a newer save of the slot took its place before it was sent.
        /// </summary>
        /// <param name="conditional">Whether `baseVersion` is meant (null = the slot must be empty); SETTINGS-like slots need neither.</param>
        /// <param name="owner">The player the save is for; when another one plays now, nothing is saved (`context_changed`). Default: whoever plays now.</param>
        /// <param name="coalesce">SETTINGS and DEVICE_SETTINGS: written at most once per slot every 30 seconds, the newest content wins (an older one waiting is replaced).</param>
        internal async Task<FileVersion> SaveAsync(string slot, byte[] data, bool conditional, string? baseVersion, SaveDevice? device, string? owner = null, bool coalesce = false)
        {
            var player = subject() ?? throw new KrtuworksException("signed_out", "No player is signed in.");
            if (erased(player)) throw Dropped();
            if (owner != null && owner != player) throw new KrtuworksException("context_changed", "The player changed; nothing was saved.");
            var revisionKey = RevisionKey(slot, device?.Id);
            revisions[revisionKey] = Revision(revisionKey) + 1;
            var upload = new PendingUpload
            {
                UploadId = Ids.UuidV4(),
                Owner = player,
                Slot = slot,
                Device = device?.Id,
                Base = baseVersion,
                Conditional = conditional,
                Sha256 = Ids.Sha256Hex(data),
                Bytes = data,
                DeviceInfo = device?.Info,
                SavedAt = Now(),
                V = 2,
            };
            var lane = lanes.Lock(upload);
            Task<Task<FileVersion>> step;
            lock (entering)
            {
                entering.TryGetValue(lane, out var previous);
                step = Enter(previous, upload, coalesce);
                entering[lane] = step;
            }
            Task<FileVersion>? sent = null;
            try
            {
                sent = await step;
                return await sent;
            }
            finally
            {
                if (coalesce && sent != null) pacing.Remove(sent);
                lock (entering)
                {
                    if (entering.TryGetValue(lane, out var last) && last == step) entering.Remove(lane);
                }
            }
        }

        /// <summary>
        /// Stores `upload` once the lane's earlier saves are stored, then starts it: the saves of a lane join it in
        /// the order they were made, so a large save stored after a smaller, newer one still counts as the older.
        /// </summary>
        async Task<Task<FileVersion>> Enter(Task? previous, PendingUpload upload, bool coalesce)
        {
            if (previous != null)
            {
                try { await previous; }
                catch (Exception) { /* that save's caller heard of it */ }
            }
            upload.Order = await lanes.NextOrderAsync(upload);
            await Json.Put(store, lanes.Key(upload.UploadId), upload);
            if (erased(upload.Owner)) throw Dropped();
            if (!coalesce) return Pump(upload, (_, __, ___) => { });
            var write = WriteSettingsAsync(upload);
            pacing.Add(write);
            return write;
        }

        /// <summary>Waits for the lane's turn, then sends; a newer save of the lane replaces this one meanwhile.</summary>
        Task<FileVersion> WriteSettingsAsync(PendingUpload upload) => pacing.WhenDueAsync(lanes.Lock(upload), () => Pump(upload, (_, __, ___) => { }));

        /// <summary>The app pauses or ends: the settings writes that wait for their turn go now, and are waited for.</summary>
        internal async Task FlushSettingsAsync()
        {
            Task[] stored;
            lock (entering) stored = entering.Values.ToArray();
            foreach (var step in stored)
            {
                try { await step; }
                catch (Exception) { /* the caller of that save heard of it */ }
            }
            await pacing.ReleaseAsync();
        }

        /// <summary>
        /// Sends `target` in its lane's order. An earlier save of the lane that was never sent is replaced by the
        /// newer one; an earlier save that was sent is settled first (asked how it ended, or sent again with its
        /// id), so an older copy never lands after a newer one. `target` itself is replaced when a newer save of
        /// the lane waits behind it, unsent. `tell` hears what became of the earlier ones.
        /// </summary>
        async Task<FileVersion> Pump(PendingUpload target, Action<PendingUpload, string, string?> tell)
        {
            using (await Locks.Take(lanes.Lock(target), store))
            {
                var lane = await lanes.LaneAsync(target);
                var at = lane.FindIndex(u => u.UploadId == target.UploadId);
                if (at < 0) return await SettledElsewhere(target);
                // The earlier ones never sent go first: this save replaces them whatever became of the others.
                var sentEarlier = new List<PendingUpload>();
                foreach (var earlier in lane.Take(at))
                {
                    if (await lanes.SentAtAsync(earlier) != null) sentEarlier.Add(earlier);
                    else
                    {
                        await lanes.ForgetAsync(earlier.UploadId);
                        tell(earlier, "replaced", null);
                    }
                }
                foreach (var earlier in sentEarlier)
                {
                    var (outcome, code) = await SettleEarlier(earlier);
                    tell(earlier, outcome, code);
                }
                if (at < lane.Count - 1 && await lanes.SentAtAsync(target) == null)
                {
                    await lanes.ForgetAsync(target.UploadId);
                    throw Replaced();
                }
                return await Send(target);
            }
        }

        /// <summary>
        /// An earlier save of a lane that was sent and whose outcome is not known here: how it ended, before
        /// anything newer goes. Throws when it has not ended yet (or the server cannot be asked): the lane waits.
        /// </summary>
        async Task<(string Outcome, string? Code)> SettleEarlier(PendingUpload upload)
        {
            JObject? state;
            try
            {
                state = (await api.PlayerAsync($"{SlotPath(upload.Slot)}/uploads/{upload.UploadId}", new PlayerCall { Owner = upload.Owner })).Json;
            }
            catch (KrtuworksException err) when (err.Code == "upload_not_found")
            {
                // The server never had it. A save with a version check is replaced at once: should it still arrive,
                // the newer save holds the slot and the check refuses it. One without a check could land over the
                // newer save, so it is replaced only once it can no longer arrive.
                if (upload.Conditional || Now() - (await lanes.SentAtAsync(upload) ?? 0) >= ArrivalWindowMs)
                {
                    await lanes.ForgetAsync(upload.UploadId);
                    return ("replaced", null);
                }
                // It may still be on its way: sent again with its id, the server takes both as one upload.
                try
                {
                    await Send(upload);
                    return ("saved", null);
                }
                catch (KrtuworksException sent) when (!sent.Retryable && !sent.KeepsQueued && sent.Code != "upload_pending")
                {
                    return ("refused", sent.Code);
                }
            }
            var status = (string?)state?["status"];
            if (status == "ACTIVATED")
            {
                await lanes.ForgetAsync(upload.UploadId);
                onSaved();
                return ("saved", null);
            }
            if (status == "REJECTED")
            {
                await lanes.ForgetAsync(upload.UploadId);
                return ("refused", (string?)state?["code"] ?? "write_failed");
            }
            throw new KrtuworksException("upload_pending", "An earlier save of this slot is still being written; this one goes after it.", 202, null, new JObject { ["uploadId"] = upload.UploadId });
        }

        /// <summary>The save's record is gone: another flow finished or replaced it; the server says how it ended.</summary>
        async Task<FileVersion> SettledElsewhere(PendingUpload upload)
        {
            JObject? state;
            try
            {
                state = (await api.PlayerAsync($"{SlotPath(upload.Slot)}/uploads/{upload.UploadId}", new PlayerCall { Owner = upload.Owner })).Json;
            }
            catch (KrtuworksException err) when (err.Code == "upload_not_found")
            {
                throw Replaced();
            }
            return await Settle(upload, state);
        }

        async Task<FileVersion> Send(PendingUpload upload)
        {
            var headers = new Dictionary<string, string> { ["idempotency-key"] = upload.UploadId, ["content-type"] = "application/octet-stream" };
            if (upload.Conditional)
            {
                if (upload.Base != null) headers["if-match"] = upload.Base;
                else headers["if-none-match"] = "*";
            }
            var query = Query(("platform", opts.Platform), ("build", opts.Build), ("device", upload.Device));
            foreach (var info in upload.DeviceInfo ?? new Dictionary<string, string>()) query[info.Key] = info.Value;
            await Json.Put(store, lanes.SentKey(upload.UploadId), Now());
            // The mark carries no owner, so the fence of an erasure does not hold it back: an erased owner's mark is taken away again here.
            if (erased(upload.Owner))
            {
                await lanes.ForgetAsync(upload.UploadId);
                throw Dropped();
            }
            Answer answer;
            try
            {
                answer = await api.PlayerAsync(SlotPath(upload.Slot), new PlayerCall { Method = "PUT", Query = query, Headers = headers, Body = upload.Bytes, Accept = new[] { 202 }, Owner = upload.Owner });
            }
            catch (KrtuworksException err)
            {
                // Only a refusal of the save itself ends it. A failure that can pass (no answer, a busy server, a frozen app, a merge
                // or a ban being settled, a token that could not be had) leaves it for a later try; a rate limit schedules that try.
                if (err.Code == "too_many_writes") RetryLater(upload, err.RetryAfter);
                else if (!err.Retryable && !err.KeepsQueued && err.Code != "account_deleted") await lanes.ForgetAsync(upload.UploadId);
                throw;
            }
            if (answer.Status == 201) return await Done(upload, answer.Json?["file"]?.ToObject<FileVersion>(), null);
            return await Settle(upload, answer.Json);
        }

        /// <summary>
        /// A save the server rate-limited is sent again when the limit passes (one wait per lane), not only at the next save or launch.
        /// </summary>
        void RetryLater(PendingUpload upload, double? retryAfterSeconds)
        {
            var lane = lanes.Lock(upload);
            if (!pacing.BeginRetry(lane)) return;
            _ = RetryAfterAsync(upload, lane, retryAfterSeconds ?? 10);
        }

        async Task RetryAfterAsync(PendingUpload upload, string lane, double seconds)
        {
            try
            {
                await opts.Delay(TimeSpan.FromSeconds(Math.Max(1, seconds) + 0.25), Stop);
            }
            catch (OperationCanceledException)
            {
                pacing.EndRetry(lane);
                return;
            }
            pacing.EndRetry(lane);
            try
            {
                if (await store.GetAsync(lanes.Key(upload.UploadId)) == null) return;
                await Pump(upload, (_, __, ___) => { });
            }
            catch (KrtuworksException) { /* a rate limit schedules the next try itself; anything else waits for the next launch or save */ }
        }

        /// <summary>The player's account is gone: the saves waiting for it are dropped.</summary>
        internal override async Task DeleteAsync(string owner)
        {
            await Erasing.AllAsync(
                () => Erasing.EachAsync(store.KeysAsync(lanes.Prefix), async key =>
                {
                    var upload = await Json.Get<PendingUpload>(store, key);
                    if (upload?.Owner == owner) await lanes.ForgetAsync(upload.UploadId);
                }),
                () => lanes.ForgetOrdersAsync(owner));
        }

        /// <summary>Reads an upload's state (200 again or 202) until it is final.</summary>
        async Task<FileVersion> Settle(PendingUpload upload, JObject? state)
        {
            var started = DateTimeOffset.UtcNow;
            var gen = generation();
            var wait = 1000;
            var current = state;
            while (true)
            {
                var status = (string?)current?["status"];
                if (status == "ACTIVATED") return await Done(upload, null, (string?)current?["file"]?["id"]);
                if (status == "REJECTED")
                {
                    await lanes.ForgetAsync(upload.UploadId);
                    var code = (string?)current?["code"] ?? "write_failed";
                    var details = new JObject { ["upload"] = current };
                    // A refusal read back after a lost answer carries no `current`: the slot's version now is what the game's choice screen needs.
                    if (code == "file_conflict") await AddCurrentAsync(upload, details);
                    throw new KrtuworksException(code, "The save was refused.", 409, null, details);
                }
                if (DateTimeOffset.UtcNow - started > PollLimit)
                    throw new KrtuworksException("upload_pending", "The save is still being written; it is finished on a later launch.", 202, null, new JObject { ["uploadId"] = upload.UploadId });
                await opts.Delay(TimeSpan.FromMilliseconds(wait), System.Threading.CancellationToken.None);
                wait = Math.Min(8000, wait * 2);
                // Another player now: this upload is asked about with its own player's token on a later sign-in.
                if (generation() != gen) throw new KrtuworksException("context_changed", "The player changed while the save was being written; it is finished when that player signs in again.");
                var answer = await api.PlayerAsync($"{SlotPath(upload.Slot)}/uploads/{upload.UploadId}", new PlayerCall { Owner = upload.Owner });
                current = answer.Json;
            }
        }

        async Task AddCurrentAsync(PendingUpload upload, JObject details)
        {
            try
            {
                var list = await ListFor(upload.Owner);
                var slot = list.Slots.FirstOrDefault(sl => sl.Key == upload.Slot);
                var version = upload.Device == null ? slot?.File : slot?.Devices.FirstOrDefault(d => d.Device == upload.Device);
                if (version != null) details["current"] = JObject.FromObject(version);
            }
            catch (KrtuworksException) { /* without it the game reads the slot itself */ }
        }

        async Task<FileVersion> Done(PendingUpload upload, FileVersion? file, string? versionId)
        {
            await lanes.ForgetAsync(upload.UploadId);
            onSaved();
            if (file != null) return file;
            // An answer replayed from the upload's record names the version; read the slot for the whole of it.
            var list = await ListFor(upload.Owner);
            var slot = list.Slots.FirstOrDefault(s => s.Key == upload.Slot);
            var versions = new List<FileVersion?> { slot?.File }.Concat(slot?.Devices ?? new List<FileVersion>()).Where(v => v != null).Select(v => v!).ToList();
            return versions.FirstOrDefault(v => v.Id == versionId) ?? versions.FirstOrDefault()
                ?? throw new KrtuworksException("file_not_found", "The saved version is no longer the slot's.", 404);
        }

        /// <summary>
        /// Saves left unfinished by an earlier launch (an answer lost, a 202, made offline): finishes the
        /// signed-in player's, the newest of each slot (and device) last; an older one never sent is replaced.
        /// </summary>
        internal async Task<List<ResumedUpload>> ResumeAsync()
        {
            var owner = subject();
            var output = new List<ResumedUpload>();
            if (owner == null) return output;
            var ids = new HashSet<string>((await store.KeysAsync(lanes.Prefix)).Select(k => k.Substring(lanes.Prefix.Length)));
            foreach (var key in await store.KeysAsync(lanes.SentPrefix)) if (!ids.Contains(key.Substring(lanes.SentPrefix.Length))) await store.DeleteAsync(key);
            var newest = new Dictionary<string, PendingUpload>();
            var order = new List<string>();
            foreach (var id in ids)
            {
                var upload = await Json.Get<PendingUpload>(store, lanes.Key(id));
                if (upload == null || upload.Owner != owner) continue;
                var lane = lanes.Lock(upload);
                if (!newest.TryGetValue(lane, out var held)) order.Add(lane);
                if (held == null || UploadLanes.Compare(held, upload) < 0) newest[lane] = upload;
            }
            void Tell(PendingUpload u, string outcome, string? code) => output.Add(new ResumedUpload { UploadId = u.UploadId, Slot = u.Slot, Outcome = outcome, Code = code });
            foreach (var lane in order)
            {
                var upload = newest[lane];
                try
                {
                    // Sent again with the same id and bytes: the server answers what the first one did.
                    await Pump(upload, Tell);
                    Tell(upload, "saved", null);
                }
                catch (KrtuworksException err)
                {
                    Tell(upload, err.Code == "save_replaced" ? "replaced" : err.Code == "upload_pending" || err.Retryable || err.KeepsQueued ? "waiting" : "refused", err.Code);
                }
            }
            return output;
        }

        /// <summary>Saves of another player waiting on this device (a merged account's): the game asks the player what to keep.</summary>
        internal async Task<List<WaitingSave>> WaitingForAsync(string owner)
        {
            var output = new List<WaitingSave>();
            foreach (var key in await store.KeysAsync(lanes.Prefix))
            {
                var upload = await Json.Get<PendingUpload>(store, key);
                if (upload?.Owner == owner) output.Add(new WaitingSave { UploadId = upload.UploadId, Slot = upload.Slot, SavedAt = upload.SavedAt });
            }
            return output;
        }

        /// <summary>
        /// A save another player left waiting (a merged account's) that the player chose to keep:
        /// saved now as this player's, over `baseVersion` (the slot's version the player saw), with a new upload id.
        /// </summary>
        internal async Task<FileVersion> AdoptWaitingAsync(string uploadId, string? baseVersion)
        {
            var waiting = await Json.Get<PendingUpload>(store, lanes.Key(uploadId)) ?? throw new KrtuworksException("upload_not_found", "No such waiting save on this device.", 404);
            var device = waiting.Device == null ? null : new SaveDevice { Id = waiting.Device, Info = waiting.DeviceInfo ?? new Dictionary<string, string>() };
            var saved = await SaveAsync(waiting.Slot, waiting.Bytes, true, baseVersion, device);
            await lanes.ForgetAsync(uploadId);
            return saved;
        }

        /// <summary>A waiting save the player chose not to keep.</summary>
        internal Task DiscardWaitingAsync(string uploadId) => lanes.ForgetAsync(uploadId);

        /// <summary>Offers the platform cloud's copy of a SAVE or PROFILE slot for the player's choice; see <see cref="FileConflicts.OfferAsync"/>.</summary>
        internal Task<FileVersion> OfferAsync(string slot, byte[] data, string current, string sessionId, string? owner = null) => conflicts.OfferAsync(slot, data, current, sessionId, owner);

        /// <summary>After a merge: keep `keep` (the slot's version or the merged one) over `current` (the one the player saw).</summary>
        internal Task<FileVersion> ResolveAsync(string slot, string keep, string current) => conflicts.ResolveAsync(slot, keep, current);
    }
}
