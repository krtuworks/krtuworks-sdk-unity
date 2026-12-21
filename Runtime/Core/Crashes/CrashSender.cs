#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace Krtuworks.Internal
{
    /// <summary>
    /// Sends the waiting reports of the signed-in player, oldest first: the report, then the picture, the frame sequence and the dump
    /// the server asked for in its answer. A report that cannot go now waits for its backoff time; one the server refuses for good is dropped.
    /// </summary>
    internal sealed class CrashSender
    {
        const long RetryMs = 60_000;
        static readonly HashSet<int> ReportRefused = new HashSet<int> { 400, 413 };
        static readonly HashSet<string> ReportRefusedCodes = new HashSet<string> { "report_id_reused" };
        /// <summary>A file the server can never take (too late, too big, not wanted, the report gone); `<part>_exists` is done.</summary>
        static readonly HashSet<int> FileRefused = new HashSet<int> { 400, 404, 409, 411, 413, 415 };
        static readonly HashSet<string> FileLater = new HashSet<string> { "app_transferring", "account_merging" };

        readonly Api api;
        readonly CrashQueue queue;
        readonly CrashDumpFolders dumps;
        readonly Func<string?> subject;
        readonly Dictionary<string, long> waitUntil = new Dictionary<string, long>();
        readonly QueueIsolation isolation = new QueueIsolation(1);

        internal CrashSender(Api api, CrashQueue queue, CrashDumpFolders dumps, Func<string?> subject)
        {
            this.api = api;
            this.queue = queue;
            this.dumps = dumps;
            this.subject = subject;
        }

        internal void ResetBackoff()
        {
            lock (waitUntil) waitUntil.Clear();
        }

        static bool Flag(JToken? from, string name) => from?[name]?.Type == JTokenType.Boolean && (bool)from[name]!;

        internal async Task<CrashFlushResult> FlushAsync()
        {
            var result = new CrashFlushResult();
            var player = subject();
            if (player == null) return result;
            var now = CrashTime.NowMs;
            string? parked = null;
            var waiting = await queue.ListAsync(player);
            lock (waitUntil)
                foreach (var id in waitUntil.Keys.Where(id => waiting.All(q => q.W.ReportId != id)).ToList()) waitUntil.Remove(id);
            foreach (var (key, w) in waiting.OrderBy(q => q.W.MadeAt))
            {
                lock (waitUntil)
                {
                    if (waitUntil.TryGetValue(w.ReportId, out var until) && until > now) continue;
                }
                try
                {
                    await SendOneAsync(key, w, player, result);
                    await queue.DeleteAsync(key);
                    Forget(w);
                    isolation.Served(new[] { w.ReportId });
                    result.Sent += 1;
                }
                catch (Exception e)
                {
                    if (await DroppedForGoodAsync(key, w, e as KrtuworksException, result)) continue;
                    if (e is KrtuworksException { Status: 500, AuthLayer: false, Waiting: false } server)
                    {
                        // An error of the server's own: this report goes after the others, and is given up only when the server keeps taking others.
                        if (isolation.Refused(new[] { w.ReportId }) == Refusal.GiveUp)
                        {
                            if (w.DumpId != null) await dumps.FinishAsync(w.DumpId);
                            await queue.DeleteAsync(key);
                            Forget(w);
                            result.Dropped.Add(new CrashDropped { ReportId = w.ReportId, Code = server.Code, Part = PartLeft(w) });
                            continue;
                        }
                        lock (waitUntil) waitUntil[w.ReportId] = now + RetryMs;
                        parked ??= server.Code;
                        continue;
                    }
                    result.StoppedBy = WaitAfter(w, e, now);
                    return result;
                }
            }
            result.StoppedBy = parked;
            return result;
        }

        /// <summary>What the report still had to send when it was given up.</summary>
        static string PartLeft(WaitingCrash w) =>
            w.CrashId == null ? "report" : w.Screenshot != null && w.Wants?.Screenshot == true ? "screenshot" : w.Replay != null && w.Wants?.Replay == true ? "replay" : "dump";

        void Forget(WaitingCrash w)
        {
            lock (waitUntil) waitUntil.Remove(w.ReportId);
        }

        async Task SendOneAsync(string key, WaitingCrash w, string player, CrashFlushResult result)
        {
            if (w.CrashId == null)
            {
                var answer = await api.PlayerAsync("/v1/me/crashes", new PlayerCall { Method = "POST", Json = w.Body, Owner = player });
                var report = answer.Json?["report"];
                w.CrashId = (string?)report?["id"] ?? throw new KrtuworksException("invalid_answer", "The server answered without the report.");
                var asks = report?["wants"];
                w.Wants = new CrashWants { Screenshot = Flag(asks, "screenshot"), Replay = Flag(asks, "replay"), Dump = Flag(asks, "dump") };
                if (Pending(w)) await queue.PutAtAsync(key, w);
            }
            var wants = w.Wants ?? new CrashWants();
            if (w.Screenshot != null && wants.Screenshot)
            {
                await SendFileAsync(w, "screenshot", player, result);
                w.Screenshot = null;
                if (Pending(w)) await queue.PutAtAsync(key, w);
            }
            if (w.Replay != null && wants.Replay)
            {
                await SendFileAsync(w, "replay", player, result);
                w.Replay = null;
                if (Pending(w)) await queue.PutAtAsync(key, w);
            }
            if (w.DumpId != null) await SendDumpAsync(w, wants.Dump, player, result);
        }

        /// <summary>A report the server refuses for good (before it has taken it) is dropped with its dump folder.</summary>
        async Task<bool> DroppedForGoodAsync(string key, WaitingCrash w, KrtuworksException? failure, CrashFlushResult result)
        {
            if (failure == null || w.CrashId != null || failure.KeepsQueued || !(ReportRefused.Contains(failure.Status) || ReportRefusedCodes.Contains(failure.Code))) return false;
            if (w.DumpId != null) await dumps.FinishAsync(w.DumpId);
            await queue.DeleteAsync(key);
            Forget(w);
            result.Dropped.Add(new CrashDropped { ReportId = w.ReportId, Code = failure.Code, Part = "report" });
            return true;
        }

        /// <summary>
        /// Anything else (no answer, a busy or closed server, a player in a merge, a ban, the module off for now, a token that could
        /// not be had, a store that failed) keeps the report for later: when it is tried again, and the reason the send stopped.
        /// </summary>
        string WaitAfter(WaitingCrash w, Exception e, long now)
        {
            var failure = e as KrtuworksException;
            var code = failure?.Code ?? "network_error";
            if (code != "context_changed")
            {
                var wait = failure == null ? RetryMs : failure.RetryAfter.HasValue ? (long)(failure.RetryAfter.Value * 1000) : failure.Waiting ? Retry.WaitingMs : RetryMs;
                lock (waitUntil) waitUntil[w.ReportId] = now + wait;
            }
            return code;
        }

        static bool Pending(WaitingCrash w) =>
            (w.Screenshot != null && w.Wants?.Screenshot == true) || (w.Replay != null && w.Wants?.Replay == true) || w.DumpId != null;

        /// <summary>A picture the report asked for; one it already has is done, one refused for good is let go.</summary>
        async Task SendFileAsync(WaitingCrash w, string part, string player, CrashFlushResult result)
        {
            var path = $"/v1/me/crashes/{Uri.EscapeDataString(w.CrashId!)}/{part}";
            PlayerCall call;
            if (part == "screenshot")
            {
                byte[] bytes;
                try { bytes = Convert.FromBase64String(w.Screenshot!.Bytes); }
                catch (FormatException)
                {
                    // A picture that cannot be read back can never be sent: the report goes without it.
                    result.Dropped.Add(new CrashDropped { ReportId = w.ReportId, Code = "invalid_screenshot", Part = part });
                    return;
                }
                call = new PlayerCall { Method = "PUT", Body = bytes, Headers = new Dictionary<string, string> { ["content-type"] = w.Screenshot.Type }, Owner = player };
            }
            else
            {
                var frames = new JArray(w.Replay!.Select(f => (JToken)new JObject { ["at"] = f.At, ["image"] = f.Image }));
                call = new PlayerCall { Method = "PUT", Json = new JObject { ["frames"] = frames }, Owner = player };
            }
            await PutFileAsync(w, part, path, call, result);
        }

        /// <summary>The native crash's dump: sent when the report's answer asks for it; the crash folder goes once the dump is taken or refused for good.</summary>
        async Task SendDumpAsync(WaitingCrash w, bool wanted, string player, CrashFlushResult result)
        {
            var id = w.DumpId!;
            if (!wanted)
            {
                await dumps.FinishAsync(id);
                return;
            }
            var bytes = await dumps.ReadAsync(id);
            if (bytes == null || bytes.Length > CrashFolderSource.MaxDumpBytes || !CrashDumpFolders.IsDump(bytes))
            {
                result.Dropped.Add(new CrashDropped { ReportId = w.ReportId, Code = bytes == null ? "dump_missing" : "invalid_dump", Part = "dump" });
                await dumps.FinishAsync(id);
                return;
            }
            var path = $"/v1/me/crashes/{Uri.EscapeDataString(w.CrashId!)}/dump";
            var call = new PlayerCall { Method = "PUT", Body = bytes, Headers = new Dictionary<string, string> { ["content-type"] = "application/octet-stream" }, Owner = player };
            await PutFileAsync(w, "dump", path, call, result);
            await dumps.FinishAsync(id);
        }

        async Task PutFileAsync(WaitingCrash w, string part, string path, PlayerCall call, CrashFlushResult result)
        {
            try
            {
                await api.PlayerAsync(path, call);
            }
            catch (KrtuworksException e) when (FileRefused.Contains(e.Status) && !e.KeepsQueued && !FileLater.Contains(e.Code))
            {
                // A file the report already has is done; one refused for good is let go.
                if (e.Code != $"{part}_exists" && e.Code != $"{part}_not_wanted") result.Dropped.Add(new CrashDropped { ReportId = w.ReportId, Code = e.Code, Part = part });
            }
        }
    }
}
