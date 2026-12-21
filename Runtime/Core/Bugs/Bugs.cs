#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Krtuworks.Internal;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Krtuworks.Internal
{
    /// <summary>
    /// Bug reports from inside the app, the rules of krtuworks-sdk-js/src/bugs.ts: a report
    /// is kept on the device first and sent when it can be (offline, before the player exists, after a
    /// merge), its screenshot right after it. The body is frozen when the report is made, so sending it
    /// again after a lost answer gets the same report. The last events and log lines are in memory only.
    /// </summary>
    internal sealed class BugReports : PlayerQueue, IBackoffQueue
    {
        internal static readonly string[] Categories = { "CRASH", "GAMEPLAY", "GRAPHICS", "AUDIO", "PERFORMANCE", "CONTROLS", "TEXT", "OTHER" };
        const int MaxDescription = 4000;
        const int MaxScreenshot = 5 * 1024 * 1024;
        const int MaxWaiting = 20;
        const int RingEvents = 50;
        const int EventChars = 1800;
        /// <summary>The server takes at most 100 KB of events; the SDK's own part stays under it so it never costs the player's report.</summary>
        const int EventsChars = 90_000;
        /// <summary>The server's JSON body limit is 256 KiB in bytes, so the SDK's own parts also stay under byte budgets: multi-byte text (CJK, emoji) takes up to three bytes a character.</summary>
        const int EventsBytes = 100_000;
        const int LogBytes = 90_000;
        const int LogChars = 32_768;
        const int LogLine = 1000;
        const long RetryMs = 60_000;
        /// <summary>The report can never be taken as it is: dropped rather than sent forever.</summary>
        static readonly HashSet<int> ReportRefused = new HashSet<int> { 400, 413 };
        static readonly HashSet<string> ReportRefusedCodes = new HashSet<string> { "report_id_reused" };
        /// <summary>The screenshot can never be taken (too late, too big, not a picture, the report gone); `screenshot_exists` is done.</summary>
        static readonly HashSet<int> ScreenshotRefused = new HashSet<int> { 400, 404, 409, 411, 413, 415 };
        /// <summary>A 409 that says "not now", not "never": the screenshot is kept and sent again.</summary>
        static readonly HashSet<string> ScreenshotLater = new HashSet<string> { "app_transferring", "account_merging" };

        readonly Resolved opts;
        readonly IKrtuStore store;
        readonly Api api;
        readonly Func<string> owner;
        readonly Func<string?> subject;
        /// <summary>Tells the game a fix; false when no one listens (the fix then waits for the next look).</summary>
        readonly Func<BugReportView, bool> fixedTold;
        readonly ToldFixes told;
        /// <summary>The history is kept with the owner it was made under; a report takes only its own owner's.</summary>
        sealed class Noted<T>
        {
            internal string Owner = "";
            internal T Item = default!;
        }

        readonly List<Noted<JObject>> events = new List<Noted<JObject>>();
        readonly List<Noted<string>> logLines = new List<Noted<string>>();
        int logChars;
        Noted<double>? lastFps;
        /// <summary>Reports that wait before their next try (in memory: a new launch tries them all again).</summary>
        readonly Dictionary<string, long> waitUntil = new Dictionary<string, long>();
        readonly QueueIsolation isolation = new QueueIsolation(1);

        internal BugReports(Resolved opts, IKrtuStore store, Api api, Func<string> owner, Func<string?> subject, Func<BugReportView, bool> fixedTold)
        {
            this.opts = opts;
            this.store = store;
            this.api = api;
            this.owner = owner;
            this.subject = subject;
            this.fixedTold = fixedTold;
            told = new ToldFixes(store, FixedKey);
        }

        static long NowMs => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        string Prefix(string who) => $"krtu:{opts.ClientId}:bugs:{who}:";
        string FixedKey(string who) => $"krtu:{opts.ClientId}:bugsFixed:{who}";

        /// <summary>The bytes a value takes in the request body.</summary>
        static int JsonBytes(JToken value) => Encoding.UTF8.GetByteCount(value.ToString(Formatting.None));

        static KrtuworksException Refused(string message) => new KrtuworksException("invalid_request", message, 400);

        /// <summary>The picture's type from its first bytes (what the server takes).</summary>
        internal static string? ScreenshotType(byte[] b)
        {
            if (b.Length >= 8 && b[0] == 0x89 && b[1] == 0x50 && b[2] == 0x4e && b[3] == 0x47) return "image/png";
            if (b.Length >= 3 && b[0] == 0xff && b[1] == 0xd8 && b[2] == 0xff) return "image/jpeg";
            if (b.Length >= 12 && Encoding.ASCII.GetString(b, 0, 4) == "RIFF" && Encoding.ASCII.GetString(b, 8, 4) == "WEBP") return "image/webp";
            return null;
        }

        /// <summary>
        /// The body the server takes for a report: the player's words and what the SDK knows of the moment.
        /// Checked here so a report that can never be taken is refused at once instead of waiting in the queue.
        /// </summary>
        internal static JObject ReportBody(BugReportInput input, string reportId, Resolved opts, string? level, double? fps, IReadOnlyList<JObject> events, string log)
        {
            if (!Categories.Contains(input.Category)) throw Refused($"category is one of {string.Join(", ", Categories)}");
            var description = TextLimits.WellFormed(input.Description ?? "").Trim();
            if (description.Length == 0 || description.Length > MaxDescription) throw Refused($"description is what the player wrote, 1-{MaxDescription} characters");
            // The level the SDK saw is cut to fit; one the game names must fit.
            var place = input.Level ?? (level != null ? TextLimits.Clip(level, 200) : null);
            if (place != null && (place.Trim().Length == 0 || place.Length > 200)) throw Refused("level is 1-200 characters");
            var rate = input.Fps ?? fps;
            if (rate.HasValue && (double.IsNaN(rate.Value) || double.IsInfinity(rate.Value) || rate.Value < 0 || rate.Value > 1000)) throw Refused("fps is a number from 0 to 1000");
            var p = input.Position;
            if (p != null && (string.IsNullOrEmpty(p.Area) || p.Area.Length > 100 || double.IsNaN(p.X) || double.IsInfinity(p.X) || double.IsNaN(p.Y) || double.IsInfinity(p.Y)))
                throw Refused("position is {area, x, y, z?}");
            if (input.CrashSessionId != null && !Regex.IsMatch(input.CrashSessionId, "^ses_[0-9a-z]{20}$"))
                throw Refused("crashSessionId is a session id (ses_…)");
            var body = new JObject
            {
                ["reportId"] = reportId,
                ["category"] = input.Category,
                ["description"] = description,
                ["platform"] = opts.Platform,
                ["build"] = opts.Build,
            };
            if (opts.Device != null)
            {
                var device = JObject.FromObject(opts.Device, JsonSerializer.Create(Json.Settings));
                if (device.Count > 0) body["device"] = device;
            }
            if (!string.IsNullOrEmpty(opts.Locale)) body["locale"] = opts.Locale;
            if (place != null) body["level"] = place.Trim();
            if (p != null)
            {
                // The server's bug position is the place alone (no `space`).
                var position = new JObject { ["area"] = p.Area, ["x"] = p.X, ["y"] = p.Y };
                if (p.Z.HasValue) position["z"] = p.Z.Value;
                body["position"] = position;
            }
            if (rate.HasValue) body["fps"] = Math.Round(rate.Value * 10, MidpointRounding.AwayFromZero) / 10;
            var kept = new JArray(events.Select(e => e.DeepClone()));
            while (kept.Count > 0 && (kept.ToString(Formatting.None).Length > EventsChars || JsonBytes(kept) > EventsBytes)) kept.RemoveAt(0);
            if (kept.Count > 0) body["events"] = kept;
            // The log keeps its newest lines.
            while (log.Length > 0 && JsonBytes(new JValue(log)) > LogBytes)
            {
                var cut = log.IndexOf('\n');
                log = cut < 0 ? "" : log.Substring(cut + 1);
            }
            if (log.Length > 0) body["log"] = log;
            if (input.CrashSessionId != null) body["crashSessionId"] = input.CrashSessionId;
            return body;
        }

        /// <summary>
        /// The reports to tell about since the last check: the first check of a player on this device tells
        /// nothing (it only learns what was already fixed); a report made here starts the record empty.
        /// </summary>
        internal static (List<BugReportView> Fixed, FixedState State) NewlyFixed(List<BugReportView> reports, FixedState? state)
        {
            var fixedIds = reports.Where(r => r.Status == "RESOLVED").Select(r => r.Id).ToList();
            if (state == null) return (new List<BugReportView>(), new FixedState { Told = fixedIds.Take(ToldFixes.Kept).ToList() });
            var told = new HashSet<string>(state.Told);
            var newly = reports.Where(r => r.Status == "RESOLVED" && !told.Contains(r.Id)).ToList();
            return (newly, new FixedState { Told = fixedIds.Concat(state.Told).Distinct().Take(ToldFixes.Kept).ToList() });
        }

        /// <summary>An event the SDK kept, for the next report's "last events".</summary>
        internal void NoteEvent(WireEvent e)
        {
            var entry = new JObject { ["type"] = e.Type, ["at"] = e.CreatedAt };
            if (e.Position != null) entry["position"] = JObject.FromObject(e.Position, JsonSerializer.Create(Json.Settings));
            if (e.Data != null && e.Data.ToString(Formatting.None).Length <= EventChars) entry["data"] = e.Data.DeepClone();
            var who = owner();
            lock (events)
            {
                events.Add(new Noted<JObject> { Owner = who, Item = entry });
                if (events.Count > RingEvents) events.RemoveAt(0);
                if (e.Type == "performance" && e.Data?["fps"] is JValue fps && (fps.Type == JTokenType.Float || fps.Type == JTokenType.Integer)) lastFps = new Noted<double> { Owner = who, Item = (double)fps };
            }
        }

        /// <summary>A line for the next report's log (the app's own, and the errors the SDK told).</summary>
        internal void Log(string message)
        {
            var text = message ?? "";
            var line = $"{Clock.IsoNow()} {TextLimits.Clip(text, LogLine)}";
            var who = owner();
            lock (logLines)
            {
                logLines.Add(new Noted<string> { Owner = who, Item = line });
                logChars += line.Length + 1;
                while (logChars > LogChars && logLines.Count > 0)
                {
                    logChars -= logLines[0].Item.Length + 1;
                    logLines.RemoveAt(0);
                }
            }
        }

        internal async Task<string> ReportAsync(BugReportInput input, string? level)
        {
            var who = owner();
            if ((await store.KeysAsync(Prefix(who))).Count >= MaxWaiting)
                throw new KrtuworksException("too_many_reports", $"At most {MaxWaiting} bug reports wait on this device; they are sent when the app is online.", 429);
            WaitingShot? shot = null;
            if (input.Screenshot != null)
            {
                var type = ScreenshotType(input.Screenshot) ?? throw Refused("The screenshot is a PNG, JPEG or WebP picture");
                if (input.Screenshot.Length > MaxScreenshot) throw Refused("The screenshot is at most 5 MB");
                shot = new WaitingShot { Bytes = Convert.ToBase64String(input.Screenshot), Type = type };
            }
            var reportId = Ids.UuidV4();
            List<JObject> recent;
            string log;
            double? fps;
            lock (events)
            {
                recent = events.Where(e => e.Owner == who).Select(e => e.Item).ToList();
                fps = lastFps != null && lastFps.Owner == who ? lastFps.Item : (double?)null;
            }
            lock (logLines) log = string.Join("\n", logLines.Where(l => l.Owner == who).Select(l => l.Item));
            var body = ReportBody(input, reportId, opts, level, fps, recent, log);
            await Json.Put(store, Prefix(who) + reportId, new WaitingBug { ReportId = reportId, MadeAt = NowMs, Body = body, Screenshot = shot });
            var player = subject();
            if (player != null) await told.KeepRecordAsync(player);
            return reportId;
        }

        /// <summary>Reports (with their screenshots) that wait on this device for the player, or for the first player.</summary>
        internal async Task<int> WaitingAsync() => (await store.KeysAsync(Prefix(owner()))).Count;

        /// <summary>Hands one owner's waiting reports and history to another (the anonymous queue to the first player, a confirmed merge).</summary>
        public override async Task MoveAsync(string from, string to)
        {
            if (from == to) return;
            lock (events)
            {
                foreach (var e in events.Where(e => e.Owner == from)) e.Owner = to;
                if (lastFps != null && lastFps.Owner == from) lastFps.Owner = to;
            }
            lock (logLines)
            {
                foreach (var l in logLines.Where(l => l.Owner == from)) l.Owner = to;
            }
            foreach (var key in await store.KeysAsync(Prefix(from)))
            {
                var w = await Json.Get<WaitingBug>(store, key);
                if (w != null) await Json.Put(store, Prefix(to) + w.ReportId, w);
                await store.DeleteAsync(key);
            }
        }

        internal async Task<BugFlushResult> FlushAsync()
        {
            var result = new BugFlushResult();
            var player = subject();
            if (player == null) return result;
            var now = NowMs;
            string? parked = null;
            foreach (var (key, w) in (await WaitingOfAsync(player)).OrderBy(q => q.W.MadeAt))
            {
                lock (waitUntil)
                {
                    if (waitUntil.TryGetValue(w.ReportId, out var until) && until > now) continue;
                }
                try
                {
                    await SendOneAsync(player, key, w, result);
                    isolation.Served(new[] { w.ReportId });
                }
                catch (Exception e)
                {
                    if (await RefusedForGoodAsync(key, w, e as KrtuworksException, result)) continue;
                    if (e is KrtuworksException { Status: 500, AuthLayer: false, Waiting: false } server)
                    {
                        // An error of the server's own: this report goes after the others, and is given up only when the server keeps taking others.
                        if (isolation.Refused(new[] { w.ReportId }) == Refusal.GiveUp)
                        {
                            await store.DeleteAsync(key);
                            lock (waitUntil) waitUntil.Remove(w.ReportId);
                            result.Dropped.Add(new BugDropped { ReportId = w.ReportId, Code = server.Code, ScreenshotOnly = w.BugId != null });
                            continue;
                        }
                        lock (waitUntil) waitUntil[w.ReportId] = now + RetryMs;
                        parked ??= server.Code;
                        continue;
                    }
                    // Anything else (no answer, a busy or closed server, a player in a merge, a ban, the module off for now,
                    // a token that could not be had, a store that failed) keeps the report for later.
                    result.StoppedBy = KeepForLater(w, e as KrtuworksException, now);
                    return result;
                }
            }
            result.StoppedBy = parked;
            return result;
        }

        async Task<List<(string Key, WaitingBug W)>> WaitingOfAsync(string player)
        {
            var queue = new List<(string Key, WaitingBug W)>();
            foreach (var key in await store.KeysAsync(Prefix(player)))
            {
                var w = await Json.Get<WaitingBug>(store, key);
                if (w != null) queue.Add((key, w));
            }
            return queue;
        }

        /// <summary>The report, then its screenshot, then it is off the queue.</summary>
        async Task SendOneAsync(string player, string key, WaitingBug w, BugFlushResult result)
        {
            byte[]? picture = null;
            if (w.Screenshot != null)
            {
                try { picture = Convert.FromBase64String(w.Screenshot.Bytes); }
                catch (FormatException)
                {
                    // A picture that cannot be read back can never be sent: the report goes without it.
                    w.Screenshot = null;
                    await Json.Put(store, key, w);
                    result.Dropped.Add(new BugDropped { ReportId = w.ReportId, Code = "invalid_screenshot", ScreenshotOnly = true });
                }
            }
            if (w.BugId == null)
            {
                var answer = await api.PlayerAsync("/v1/me/bug-reports", new PlayerCall { Method = "POST", Json = w.Body, Owner = player });
                w.BugId = (string?)answer.Json?["report"]?["id"] ?? throw new KrtuworksException("invalid_answer", "The server answered without the report.");
                if (w.Screenshot != null) await Json.Put(store, key, w);
            }
            if (w.Screenshot != null) await SendScreenshotAsync(player, w, picture, result);
            await store.DeleteAsync(key);
            lock (waitUntil) waitUntil.Remove(w.ReportId);
            result.Sent += 1;
        }

        async Task SendScreenshotAsync(string player, WaitingBug w, byte[]? picture, BugFlushResult result)
        {
            try
            {
                await api.PlayerAsync($"/v1/me/bug-reports/{Uri.EscapeDataString(w.BugId!)}/screenshot", new PlayerCall
                {
                    Method = "PUT",
                    Body = picture,
                    Headers = new Dictionary<string, string> { ["content-type"] = w.Screenshot!.Type },
                    Owner = player,
                });
            }
            catch (KrtuworksException e) when (ScreenshotRefused.Contains(e.Status) && !e.KeepsQueued && !ScreenshotLater.Contains(e.Code))
            {
                // The report is in: a screenshot it already has is done, one refused for good is let go.
                if (e.Code != "screenshot_exists") result.Dropped.Add(new BugDropped { ReportId = w.ReportId, Code = e.Code, ScreenshotOnly = true });
            }
        }

        /// <summary>A report the server refused before it had it, for a reason that no retry changes, is let go. True when it was.</summary>
        async Task<bool> RefusedForGoodAsync(string key, WaitingBug w, KrtuworksException? failure, BugFlushResult result)
        {
            if (failure == null || w.BugId != null || failure.KeepsQueued || !(ReportRefused.Contains(failure.Status) || ReportRefusedCodes.Contains(failure.Code))) return false;
            await store.DeleteAsync(key);
            lock (waitUntil) waitUntil.Remove(w.ReportId);
            result.Dropped.Add(new BugDropped { ReportId = w.ReportId, Code = failure.Code });
            return true;
        }

        /// <summary>The report stays; it is tried again after the wait the failure asks for. Returns the code the flush stopped by.</summary>
        string KeepForLater(WaitingBug w, KrtuworksException? failure, long now)
        {
            var code = failure?.Code ?? "network_error";
            if (code != "context_changed")
            {
                var wait = failure == null ? RetryMs : failure.RetryAfter.HasValue ? (long)(failure.RetryAfter.Value * 1000) : failure.Waiting ? Retry.WaitingMs : RetryMs;
                lock (waitUntil) waitUntil[w.ReportId] = now + wait;
            }
            return code;
        }

        /// <summary>The player's reports in this app and environment, newest first; fixes not told yet are told.</summary>
        internal async Task<List<BugReportView>> MineAsync()
        {
            var player = subject();
            var answer = await api.PlayerAsync("/v1/me/bug-reports", new PlayerCall());
            var reports = (answer.Json?["reports"] as JArray)?.ToObject<List<BugReportView>>(JsonSerializer.Create(Json.Settings)) ?? new List<BugReportView>();
            if (player != null)
                await told.TellAsync(player, () => subject() == player, kept => NewlyFixed(reports, kept), report => report.Id, fixedTold);
            if (subject() != player) throw new KrtuworksException("context_changed", "The player changed while the reports were read; they were dropped.");
            return reports;
        }

        /// <summary>At a player's arrival: only when this device keeps a record for them (they reported here, or the app read their reports).</summary>
        internal async Task CheckFixedAsync()
        {
            var player = subject();
            if (player != null && await told.HasRecordAsync(player)) await MineAsync();
        }

        public void ResetBackoff()
        {
            lock (waitUntil) waitUntil.Clear();
        }

        /// <summary>The player's account is gone: their waiting reports, history and fixed-record are dropped.</summary>
        public override async Task DropAsync(string who)
        {
            lock (events) events.RemoveAll(e => e.Owner == who);
            lock (logLines)
            {
                logLines.RemoveAll(l => l.Owner == who);
                logChars = logLines.Sum(l => l.Item.Length + 1);
            }
            await Erasing.AllAsync(() => Erasing.EachAsync(store.KeysAsync(Prefix(who)), store.DeleteAsync), () => store.DeleteAsync(FixedKey(who)));
        }
    }
}
