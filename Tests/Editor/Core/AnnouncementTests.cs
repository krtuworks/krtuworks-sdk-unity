#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Krtuworks.Internal;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace Krtuworks.Tests
{
    /// <summary>Announcements: the launch's window, the inbox, the badge, the event queue and the open screen (krtuworks-sdk-js/test/announcements.test.ts).</summary>
    public class AnnouncementTests
    {
        const string Terms = "TERMS:v1 PRIVACY:v2";
        static string Id(int n) => $"ann_{n.ToString().PadLeft(20, '0')}";
        static string Ticket(int n) => $"v1.k1.{("a" + n).PadRight(43, 'x')}";
        static Task Tick(int ms = 20) => Task.Delay(ms);

        sealed class Ann
        {
            internal int N;
            internal string? Title;
            internal JObject? Button = new JObject { ["label"] = "Open", ["kind"] = "url", ["target"] = "https://example.com/a" };
            internal string? InboxUntil;
            internal string? ButtonUntil;
            internal string State = "visible";
        }

        static JObject Raw(Ann a)
        {
            var now = DateTimeOffset.UtcNow;
            return new JObject
            {
                ["id"] = Id(a.N), ["title"] = a.Title ?? $"Title {a.N}", ["body"] = $"Line one\nline two {a.N}", ["locale"] = "en", ["image"] = null,
                ["button"] = a.Button, ["priority"] = 0, ["startsAt"] = now.AddHours(-1).ToString("o"), ["endsAt"] = now.AddHours(24).ToString("o"),
                ["inboxUntil"] = a.InboxUntil ?? now.AddHours(48).ToString("o"),
                ["buttonUntil"] = a.ButtonUntil ?? (a.Button == null ? null : now.AddHours(24).ToString("o")),
                ["repeatHours"] = 24, ["ticket"] = Ticket(a.N),
            };
        }

        /// <summary>The server's four announcement endpoints, with switches for the cases.</summary>
        sealed class Rig
        {
            internal readonly FakeServer Server = new FakeServer();
            internal readonly MemoryStore Store;
            internal List<Ann> Anns = new List<Ann> { new Ann { N = 1 }, new Ann { N = 2 } };
            internal bool ModuleOn = true;
            internal int Unread = 2;
            internal long SettingsVersion = 1;
            internal int OfflineDays = 7;
            internal int OpenRefreshSeconds = 50;
            internal TaskCompletionSource<bool>? PopupHold;
            internal TaskCompletionSource<bool>? CheckHold;
            /// <summary>One gate per check call, in call order (answers can be let go in any order).</summary>
            internal readonly Queue<TaskCompletionSource<bool>> CheckGates = new Queue<TaskCompletionSource<bool>>();
            /// <summary>One gate per check call, waited after the answer was made (an answer held on the way, saying what was true when it was made).</summary>
            internal readonly Queue<TaskCompletionSource<bool>> CheckLateGates = new Queue<TaskCompletionSource<bool>>();
            /// <summary>One gate per popup call, waited after the answer was made.</summary>
            internal readonly Queue<TaskCompletionSource<bool>> PopupLateGates = new Queue<TaskCompletionSource<bool>>();
            /// <summary>One gate per inbox call, waited after the answer was made (an answer held on the way).</summary>
            internal readonly Queue<TaskCompletionSource<bool>> InboxGates = new Queue<TaskCompletionSource<bool>>();
            internal int CheckMax = 10;
            internal int EventsMax = 30;
            internal bool RateLimited;
            internal List<string> RecentIgnored = new List<string>();
            internal readonly Dictionary<int, string> EventStatus = new Dictionary<int, string>();
            internal readonly List<JObject> Sent = new List<JObject>();
            internal readonly JObject Config = new JObject();
            internal readonly Action BumpConfig;
            internal long Now = 1_800_000_000_000;
            internal KrtuworksClient Krtu = null!;

            internal Rig(MemoryStore? store = null)
            {
                Store = store ?? new MemoryStore();
                Server.GuestRoutes();
                BumpConfig = Server.ConfigRoute(Config);
                Server.On("GET", "/v1/me/telemetry-opt-out", _ => FakeServer.Ok(new JObject { ["optedOut"] = false, ["updatedAt"] = null, ["consentVersion"] = 4 }));
                Server.OnAsync("POST", "/v1/me/announcements/popup", async call =>
                {
                    var hold = PopupHold;
                    if (hold != null) await hold.Task;
                    if (!ModuleOn) return Off();
                    var pages = new JArray(Anns.Select(Raw));
                    var revision = $"r{string.Join("", Anns.Select(a => a.N))}u{Unread}i{RecentIgnored.Count}";
                    var settings = Settings();
                    if ((string?)call.Json!["knownRevision"] == revision)
                    {
                        settings["unchanged"] = true;
                        settings["revision"] = revision;
                        settings["serverTime"] = Clock.IsoNow();
                        return FakeServer.Ok(settings);
                    }
                    settings["revision"] = revision;
                    settings["pages"] = pages;
                    settings["more"] = false;
                    settings["unreadCount"] = Unread;
                    settings["nextChangeAt"] = null;
                    settings["eventsMax"] = EventsMax;
                    settings["recentMax"] = 1000;
                    settings["recentIgnored"] = new JArray(RecentIgnored);
                    settings["recentTruncated"] = false;
                    settings["serverTime"] = Clock.IsoNow();
                    TaskCompletionSource<bool>? late = null;
                    lock (PopupLateGates) if (PopupLateGates.Count > 0) late = PopupLateGates.Dequeue();
                    if (late != null) await late.Task;
                    return FakeServer.Ok(settings);
                });
                Server.OnAsync("GET", "/v1/me/announcements/inbox", async call =>
                {
                    var reply = Inbox(call);
                    TaskCompletionSource<bool>? gate = null;
                    lock (InboxGates) if (InboxGates.Count > 0) gate = InboxGates.Dequeue();
                    if (gate != null) await gate.Task;
                    return reply;
                });
                Server.OnAsync("POST", "/v1/me/announcements/check", async call =>
                {
                    var hold = CheckHold;
                    if (hold != null) await hold.Task;
                    TaskCompletionSource<bool>? gate = null;
                    lock (CheckGates) if (CheckGates.Count > 0) gate = CheckGates.Dequeue();
                    if (gate != null) await gate.Task;
                    if (!ModuleOn) return Off();
                    var items = (JArray)call.Json!["items"]!;
                    if (items.Count > CheckMax) return new Reply { Status = 400, Json = new JObject { ["error"] = new JObject { ["code"] = "too_many_items", ["message"] = "x" }, ["maxItems"] = CheckMax } };
                    var reply = FakeServer.Ok(With(Settings(), new JObject
                    {
                        ["items"] = new JArray(items.Select(i =>
                        {
                            var a = Anns.FirstOrDefault(x => Id(x.N) == (string)i["id"]!);
                            var state = a?.State ?? "withdrawn";
                            return new JObject { ["id"] = i["id"], ["surface"] = i["surface"], ["state"] = state, ["item"] = state == "visible" ? Raw(a!) : null };
                        })),
                        ["serverTime"] = Clock.IsoNow(),
                    }));
                    TaskCompletionSource<bool>? late = null;
                    lock (CheckLateGates) if (CheckLateGates.Count > 0) late = CheckLateGates.Dequeue();
                    if (late != null) await late.Task;
                    return reply;
                });
                Server.On("POST", "/v1/me/announcements/events", call =>
                {
                    if (RateLimited) return new Reply { Status = 429, Json = new JObject { ["error"] = new JObject { ["code"] = "events_rate_limited", ["message"] = "x" }, ["retryAfter"] = 30 } };
                    var events = (JArray)call.Json!["events"]!;
                    if (events.Count > EventsMax) return new Reply { Status = 413, Json = new JObject { ["error"] = new JObject { ["code"] = "too_many_events", ["message"] = "x" }, ["eventsMax"] = EventsMax } };
                    lock (Sent) Sent.Add(call.Json!);
                    return FakeServer.Ok(new JObject
                    {
                        ["accepted"] = events.Count,
                        ["results"] = new JArray(events.Select(e => new JObject
                        {
                            ["entryId"] = e["entryId"], ["id"] = e["id"], ["type"] = e["type"],
                            ["status"] = EventStatus.TryGetValue(int.Parse(((string)e["id"]!).Substring(4)), out var s) ? s : "ok",
                        })),
                        ["unreadCount"] = ModuleOn ? (JToken)Unread : JValue.CreateNull(),
                    });
                });
            }

            Reply Inbox(FakeCall call)
            {
                if (!ModuleOn) return Off();
                var etag = $"W/\"{string.Join("", Anns.Select(a => a.N))}\"";
                var reply = call.Header("if-none-match") == etag ? new Reply { Status = 304 } : FakeServer.Ok(With(Settings(), new JObject
                {
                    ["items"] = new JArray(Anns.Select(a => With(Raw(a), new JObject { ["read"] = false, ["closed"] = false, ["popupEnded"] = false }))),
                    ["unreadCount"] = Unread, ["serverTime"] = Clock.IsoNow(),
                }));
                reply.Headers["etag"] = etag;
                return reply;
            }

            static Reply Off() => new Reply { Status = 403, Json = new JObject { ["error"] = new JObject { ["code"] = "module_disabled", ["message"] = "off" } } };
            JObject Settings() => new JObject { ["openRefreshSeconds"] = OpenRefreshSeconds, ["offlineDays"] = OfflineDays, ["settingsVersion"] = SettingsVersion };

            static JObject With(JObject a, JObject b)
            {
                a.Merge(b);
                return a;
            }

            internal List<JObject> Events()
            {
                lock (Sent) return Sent.SelectMany(b => ((JArray)b["events"]!).Cast<JObject>()).ToList();
            }

            internal int Popups => Server.Count("POST", "/v1/me/announcements/popup");

            internal async Task<KrtuworksClient> Start(Action<KrtuworksOptions>? extra = null, bool ready = true)
            {
                Krtu = await KrtuworksClient.InitializeAsync(Server.Options(Store, extra: o =>
                {
                    o.Locale = "en";
                    o.WallClockMs = () => Now;
                    FakeServer.NoTicks(o);
                    extra?.Invoke(o);
                }));
                await Krtu.SignInAsGuestAsync("2000-01-01", Terms);
                if (ready) await Krtu.ReadyAsync();
                return Krtu;
            }
        }

        [Test]
        public async Task TheLaunchReadGivesTheWindowAndAPauseShowsOnlyWhatWasNotAPageInThisLaunch()
        {
            var rig = new Rig();
            var krtu = await rig.Start();
            var first = await krtu.Announcements.GetPopupAsync();
            Assert.That(first.Pages.Select(p => p.Id), Is.EqualTo(new[] { Id(1), Id(2) }));
            Assert.That(first.Pages[0].Body, Is.EqualTo("Line one\nline two 1"));
            var read = rig.Server.Calls.First(c => c.Path == "/v1/me/announcements/popup").Json!;
            Assert.That((string?)read["platform"], Is.EqualTo("WINDOWS"));
            Assert.That((string?)read["locale"], Is.EqualTo("en"));
            Assert.That(((JArray)read["recent"]!).Count, Is.EqualTo(0));
            var screen = krtu.Announcements.OpenWindow(first.Pages);
            screen.Close();
            await Tick();
            rig.Anns.Add(new Ann { N = 3 });
            var again = await krtu.Announcements.GetPopupAsync();
            // Control: the new one comes; the two offered in this launch do not, though the server sent them.
            Assert.That(again.Pages.Select(p => p.Id), Is.EqualTo(new[] { Id(3) }));
            var second = rig.Server.Calls.Where(c => c.Path == "/v1/me/announcements/popup").ElementAt(1).Json!;
            Assert.That(((JArray)second["recent"]!).Select(r => (string)r["id"]!).OrderBy(x => x), Is.EqualTo(new[] { Id(1), Id(2) }));
            Assert.That(second["recent"]![0]!["at"]!.Type, Is.EqualTo(JTokenType.Integer));
            Assert.That(second["knownRevision"]!.Type, Is.EqualTo(JTokenType.String));
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task TheLaunchReadNamesTheSessionTheLaunchOpens_ControlSessionsOffNamesNone()
        {
            var rig = new Rig();
            var opened = new List<string>();
            rig.Server.On("POST", "/v1/sessions", call =>
            {
                lock (opened) opened.Add((string)call.Json!["clientSessionId"]!);
                return new Reply { Status = 201, Json = new JObject { ["session"] = new JObject { ["id"] = "ses_1", ["startedAt"] = Clock.IsoNow() }, ["heartbeatSeconds"] = 60 } };
            });
            var krtu = await rig.Start(o => o.Sessions = true);
            await krtu.Announcements.GetPopupAsync();
            var named = (string?)rig.Server.Calls.First(c => c.Path == "/v1/me/announcements/popup").Json!["session"];
            Assert.That(named, Is.Not.Null);
            Assert.That(opened, Is.EqualTo(new[] { named }));
            await krtu.ShutdownAsync();
            var off = new Rig();
            var plain = await off.Start();
            await plain.Announcements.GetPopupAsync();
            Assert.That(off.Server.Calls.First(c => c.Path == "/v1/me/announcements/popup").Json!["session"], Is.Null);
            await plain.ShutdownAsync();
        }

        [Test]
        public async Task ALaunchReadSlowerThanThreeSecondsOpensNoWindowAtTheMenu_ThePauseReadsAgain()
        {
            var rig = new Rig { PopupHold = new TaskCompletionSource<bool>() };
            var krtu = await rig.Start(ready: false);
            var hold = rig.PopupHold!;
            _ = Task.Delay(3_500).ContinueWith(_ =>
            {
                rig.PopupHold = null;
                hold.TrySetResult(true);
            });
            var started = DateTimeOffset.UtcNow;
            var atMenu = await krtu.Announcements.GetPopupAsync();
            var waited = (DateTimeOffset.UtcNow - started).TotalMilliseconds;
            Assert.That(waited, Is.GreaterThan(2_500).And.LessThan(3_400));
            Assert.That(atMenu.Pages, Is.Empty);
            await Tick(700);
            await krtu.ReadyAsync();
            var atPause = await krtu.Announcements.GetPopupAsync();
            Assert.That(atPause.Pages.Select(p => p.Id), Is.EqualTo(new[] { Id(1), Id(2) }));
            Assert.That(rig.Popups, Is.EqualTo(2));
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task AGateScreenComesFirst_ControlNoGateAWindow()
        {
            foreach (var gate in new[] { new JObject { ["maintenance"] = new JObject { ["enabled"] = true, ["message"] = "x" } }, new JObject { ["minVersion"] = "9.0.0" } })
            {
                var rig = new Rig();
                rig.Config.Merge(gate);
                var krtu = await rig.Start();
                await krtu.RefreshConfigAsync();
                Assert.That((await krtu.Announcements.GetPopupAsync()).Pages, Is.Empty);
                await krtu.FlushAsync();
                Assert.That(rig.Events(), Is.Empty);
                await krtu.ShutdownAsync();
            }
            var open = new Rig();
            var client = await open.Start();
            await client.RefreshConfigAsync();
            Assert.That((await client.Announcements.GetPopupAsync()).Pages.Count, Is.EqualTo(2));
            await client.ShutdownAsync();
        }

        [Test]
        public async Task Offline_NoWindowFromTheCopy_TheInboxCopyIsStaleWithoutWhatEnded_AndNothingWhenTooOld()
        {
            var soon = DateTimeOffset.UtcNow.AddSeconds(2).ToString("o");
            var rig = new Rig { OfflineDays = 1, SettingsVersion = 3 };
            rig.Anns = new List<Ann> { new Ann { N = 1 }, new Ann { N = 2, InboxUntil = soon }, new Ann { N = 3, ButtonUntil = soon } };
            var krtu = await rig.Start();
            var fresh = await krtu.Announcements.GetInboxAsync();
            Assert.That(fresh.Stale, Is.False);
            Assert.That(fresh.Items.Count, Is.EqualTo(3));
            await krtu.Announcements.GetPopupAsync();
            rig.Server.Offline.Add("/v1/me/announcements/popup");
            rig.Server.Offline.Add("/v1/me/announcements/inbox");
            await Tick(2_100);
            Assert.That((await krtu.Announcements.GetPopupAsync()).Pages, Is.Empty);
            var stale = await krtu.Announcements.GetInboxAsync();
            Assert.That(stale.Stale, Is.True);
            Assert.That(stale.Items.Select(i => i.Id), Is.EqualTo(new[] { Id(1), Id(3) }));
            Assert.That(stale.Items[1].Button, Is.Null);
            Assert.That(krtu.Announcements.Settings.OfflineDays, Is.EqualTo(1));
            var key = (await rig.Store.KeysAsync("krtu:")).First(k => k.Contains(":announcements:pw_") && !k.Contains(":q:"));
            var copy = JObject.Parse((await rig.Store.GetAsync(key))!);
            copy["inbox"]!["validatedAt"] = (long)copy["inbox"]!["validatedAt"]! - 2 * 86_400_000L;
            await rig.Store.SetAsync(key, copy.ToString());
            Assert.That((await krtu.Announcements.GetInboxAsync()).Items, Is.Empty);
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task TheInboxRevalidatesWithItsEtag_OpeningOneReadsItAndLowersTheBadgeAtOnce()
        {
            var rig = new Rig();
            var krtu = await rig.Start();
            var told = new List<int>();
            krtu.Announcements.Changed += n => { lock (told) told.Add(n); };
            Assert.That((await krtu.Announcements.GetInboxAsync()).UnreadCount, Is.EqualTo(2));
            var two = await krtu.Announcements.GetInboxAsync();
            var calls = rig.Server.Calls.Where(c => c.Path == "/v1/me/announcements/inbox").ToList();
            Assert.That(calls[0].Header("if-none-match"), Is.Null);
            Assert.That(calls[1].Header("if-none-match"), Is.EqualTo("W/\"12\""));
            Assert.That(two.Items.Count, Is.EqualTo(2));
            var screen = krtu.Announcements.OpenInbox(two.Items.Cast<AnnouncementItem>().ToList());
            screen.Show(Id(1));
            await Tick();
            Assert.That(krtu.Announcements.UnreadCount, Is.EqualTo(1));
            screen.Close();
            rig.Unread = 1;
            await krtu.FlushAsync();
            var seen = rig.Events().Where(e => (string?)e["type"] == "seen").ToList();
            Assert.That(seen.Count, Is.EqualTo(1));
            Assert.That((string?)seen[0]["surface"], Is.EqualTo("inbox"));
            Assert.That((string?)seen[0]["ticket"], Is.EqualTo(Ticket(1)));
            lock (told) Assert.That(told, Does.Contain(1));
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task TheWindow_OfferedForEveryPage_SeenAndCloseOnlyForPagesLookedAt()
        {
            var rig = new Rig();
            rig.Anns.Add(new Ann { N = 3 });
            var krtu = await rig.Start();
            var screen = krtu.Announcements.OpenWindow((await krtu.Announcements.GetPopupAsync()).Pages);
            screen.Show(Id(2));
            screen.Show(Id(2));
            screen.Close();
            await Tick(50);
            await krtu.FlushAsync();
            var events = rig.Events();
            Assert.That(events.Where(e => (string?)e["type"] == "offered").Select(e => (string)e["id"]!).OrderBy(x => x), Is.EqualTo(new[] { Id(1), Id(2), Id(3) }));
            var seen = events.Where(e => (string?)e["type"] == "seen").ToList();
            Assert.That(seen.Select(e => (string)e["id"]!).OrderBy(x => x), Is.EqualTo(new[] { Id(1), Id(2) }));
            var closes = events.Where(e => (string?)e["type"] == "close").ToList();
            // Control: page 3 was never looked at, so it is not closed.
            Assert.That(closes.Select(e => (string)e["id"]!).OrderBy(x => x), Is.EqualTo(new[] { Id(1), Id(2) }));
            foreach (var close in closes)
            {
                var view = seen.First(s => (string?)s["id"] == (string?)close["id"]);
                Assert.That((string?)close["impressionId"], Is.EqualTo((string?)view["impressionId"]));
                Assert.That((long)close["seenAt"]!, Is.EqualTo((long)view["at"]!));
            }
            Assert.That(events.All(e => (bool)e["statsAllowed"]! && (long?)e["consentVersion"] == 4), Is.True);
            Assert.That((string?)rig.Sent[0]["build"], Is.EqualTo("1.0.0"));
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task UnknownConsentSendsStatsAllowedFalseAndNoVersion_ControlAKnownChoiceSendsItsVersion()
        {
            var rig = new Rig();
            rig.Server.On("GET", "/v1/me/telemetry-opt-out", _ => new Reply { Status = 503, Json = new JObject { ["error"] = new JObject { ["code"] = "unavailable", ["message"] = "x" } } });
            var krtu = await rig.Start();
            krtu.Announcements.OpenWindow((await krtu.Announcements.GetPopupAsync()).Pages).Close();
            await Tick(50);
            await krtu.FlushAsync();
            Assert.That(rig.Events(), Is.Not.Empty);
            Assert.That(rig.Events().All(e => !(bool)e["statsAllowed"]! && e["consentVersion"]!.Type == JTokenType.Null), Is.True);
            await krtu.ShutdownAsync();
            var known = new Rig();
            var client = await known.Start();
            client.Announcements.OpenWindow((await client.Announcements.GetPopupAsync()).Pages).Close();
            await Tick(50);
            await client.FlushAsync();
            Assert.That(known.Events().All(e => (bool)e["statsAllowed"]! && (long?)e["consentVersion"] == 4), Is.True);
            await client.ShutdownAsync();
        }

        [Test]
        public async Task TheRecordLeavesOnlyWhatRecentIgnoredNames()
        {
            var rig = new Rig();
            var krtu = await rig.Start();
            var screen = krtu.Announcements.OpenWindow((await krtu.Announcements.GetPopupAsync()).Pages);
            screen.Close();
            await Tick(50);
            rig.RecentIgnored = new List<string> { Id(1) };
            await krtu.Announcements.GetPopupAsync();
            rig.RecentIgnored = new List<string>();
            await krtu.Announcements.GetPopupAsync();
            var reads = rig.Server.Calls.Where(c => c.Path == "/v1/me/announcements/popup").Select(c => c.Json!).ToList();
            Assert.That(((JArray)reads[1]["recent"]!).Select(r => (string)r["id"]!).OrderBy(x => x), Is.EqualTo(new[] { Id(1), Id(2) }));
            Assert.That(((JArray)reads[2]["recent"]!).Select(r => (string)r["id"]!), Is.EqualTo(new[] { Id(2) }));
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task AnUnchangedAnswerKeepsTheKeptPages_ALowerSettingsVersionNeverTakesBackAHigherOne()
        {
            var rig = new Rig { SettingsVersion = 5, OpenRefreshSeconds = 30 };
            var krtu = await rig.Start();
            await krtu.Announcements.GetPopupAsync();
            Assert.That(krtu.Announcements.Settings.OpenRefreshSeconds, Is.EqualTo(30));
            rig.SettingsVersion = 4;
            rig.OpenRefreshSeconds = 50;
            var again = await krtu.Announcements.GetPopupAsync();
            Assert.That(again.Pages.Count, Is.EqualTo(2));
            Assert.That(krtu.Announcements.Settings.OpenRefreshSeconds, Is.EqualTo(30));
            rig.SettingsVersion = 6;
            rig.OpenRefreshSeconds = 20;
            await krtu.Announcements.GetInboxAsync();
            Assert.That(krtu.Announcements.Settings.OpenRefreshSeconds, Is.EqualTo(20));
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task ModuleOff_ReadsAnswerNothing_EventsStillGo_ALateBadgeIsNotApplied_BackOnTheInboxIsRead()
        {
            var rig = new Rig();
            var krtu = await rig.Start();
            var popup = await krtu.Announcements.GetPopupAsync();
            rig.Server.Offline.Add("/v1/me/announcements/events");
            krtu.Announcements.OpenWindow(popup.Pages).Close();
            await Tick(50);
            await krtu.RefreshConfigAsync();
            rig.ModuleOn = false;
            rig.Config["modules"] = new JObject { ["announcements"] = false };
            rig.BumpConfig();
            await krtu.RefreshConfigAsync();
            Assert.That(krtu.Announcements.UnreadCount, Is.EqualTo(0));
            Assert.That((await krtu.Announcements.GetPopupAsync()).Pages, Is.Empty);
            Assert.That((await krtu.Announcements.GetInboxAsync()).Items, Is.Empty);
            rig.Server.Offline.Remove("/v1/me/announcements/events");
            rig.ModuleOn = true;
            rig.Unread = 3;
            await krtu.FlushAsync();
            Assert.That(rig.Events().Any(e => (string?)e["type"] == "close"), Is.True);
            Assert.That(krtu.Announcements.UnreadCount, Is.EqualTo(0));
            // Control: on again, the inbox is read in the same run and its badge is the one told.
            rig.Unread = 1;
            var told = new List<int>();
            krtu.Announcements.Changed += n => { lock (told) told.Add(n); };
            var before = rig.Server.Count("GET", "/v1/me/announcements/inbox");
            rig.Config.Remove("modules");
            rig.BumpConfig();
            await krtu.RefreshConfigAsync();
            await Tick(100);
            Assert.That(rig.Server.Count("GET", "/v1/me/announcements/inbox"), Is.EqualTo(before + 1));
            Assert.That(krtu.Announcements.UnreadCount, Is.EqualTo(1));
            lock (told) Assert.That(told, Is.EqualTo(new[] { 1 }));
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task OffAndOnAgainWhileAReadIsOnItsWay_ItsAnswerIsDropped_ControlALaterReadIsKept()
        {
            var rig = new Rig();
            var krtu = await rig.Start();
            await krtu.RefreshConfigAsync();
            await krtu.Announcements.GetPopupAsync();
            rig.PopupHold = new TaskCompletionSource<bool>();
            var pending = krtu.Announcements.GetPopupAsync();
            await Tick();
            rig.Config["modules"] = new JObject { ["announcements"] = false };
            rig.BumpConfig();
            await krtu.RefreshConfigAsync();
            rig.Config.Remove("modules");
            rig.BumpConfig();
            await krtu.RefreshConfigAsync();
            rig.Anns.Add(new Ann { N = 3 });
            var hold = rig.PopupHold;
            rig.PopupHold = null;
            hold.TrySetResult(true);
            Assert.That((await pending).Pages, Is.Empty);
            Assert.That((await krtu.Announcements.GetPopupAsync()).Pages.Select(p => p.Id), Is.EqualTo(new[] { Id(1), Id(2), Id(3) }));
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task TheQueueGoesInPiecesOfEventsMax_413ReSplits_429StopsAndKeepsAll()
        {
            var rig = new Rig();
            rig.Anns = Enumerable.Range(1, 34).Select(n => new Ann { N = n }).ToList();
            var krtu = await rig.Start();
            var pages = (await krtu.Announcements.GetPopupAsync()).Pages;
            rig.Server.Offline.Add("/v1/me/announcements/events");
            foreach (var p in pages) await krtu.Announcements.MarkOfferedAsync(new[] { p.Id });
            foreach (var p in pages) await krtu.Announcements.MarkSeenAsync(p.Id, AnnouncementSurfaces.Inbox);
            foreach (var p in pages.Take(32)) await krtu.Announcements.ClickAsync(p.Id, AnnouncementSurfaces.Inbox);
            Assert.That(await krtu.Announcements.WaitingAsync(), Is.EqualTo(100));
            rig.Server.Offline.Remove("/v1/me/announcements/events");
            rig.RateLimited = true;
            var limited = await krtu.Announcements.FlushAsync();
            Assert.That(limited.StoppedBy, Is.EqualTo("events_rate_limited"));
            Assert.That(await krtu.Announcements.WaitingAsync(), Is.EqualTo(100));
            // Control: the wait is over (the device clock moved past it); the server's limit fell to 25.
            rig.RateLimited = false;
            rig.EventsMax = 25;
            rig.Now += 31_000;
            var result = await krtu.Announcements.FlushAsync();
            Assert.That(result.Sent, Is.EqualTo(100));
            lock (rig.Sent) Assert.That(rig.Sent.Select(b => ((JArray)b["events"]!).Count), Is.EqualTo(new[] { 25, 25, 25, 25 }));
            Assert.That(await krtu.Announcements.WaitingAsync(), Is.EqualTo(0));
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task AFullQueueDropsTheOldestOffered_ThenAPopupSeenWithoutAClose_ThenKeepsNothingNew()
        {
            var rig = new Rig();
            rig.Anns = Enumerable.Range(1, 101).Select(n => new Ann { N = n }).ToList();
            var krtu = await rig.Start();
            var pages = (await krtu.Announcements.GetPopupAsync()).Pages;
            rig.Server.Offline.Add("/v1/me/announcements/events");
            await krtu.Announcements.MarkOfferedAsync(new[] { pages[0].Id });
            await krtu.Announcements.MarkSeenAsync(pages[1].Id, AnnouncementSurfaces.Popup);
            for (var i = 2; i < 100; i++) await krtu.Announcements.ClickAsync(pages[i].Id, AnnouncementSurfaces.Inbox);
            Assert.That(await krtu.Announcements.WaitingAsync(), Is.EqualTo(100));
            await krtu.Announcements.ClickAsync(pages[100].Id, AnnouncementSurfaces.Inbox);
            await krtu.Announcements.MarkSeenAsync(pages[2].Id, AnnouncementSurfaces.Inbox);
            Assert.That(await krtu.Announcements.WaitingAsync(), Is.EqualTo(100));
            await krtu.Announcements.MarkOfferedAsync(new[] { pages[4].Id });
            Assert.That(await krtu.Announcements.WaitingAsync(), Is.EqualTo(100));
            rig.Server.Offline.Remove("/v1/me/announcements/events");
            await krtu.Announcements.FlushAsync();
            var events = rig.Events();
            Assert.That(events.Count(e => (string?)e["type"] == "offered"), Is.EqualTo(0));
            Assert.That(events.Where(e => (string?)e["type"] == "seen").Select(e => (string)e["surface"]!), Is.EqualTo(new[] { "inbox" }));
            Assert.That(events.Count(e => (string?)e["type"] == "click"), Is.EqualTo(99));
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task DeferredEventsStayAndAreNotChosenAgainFor10Minutes_ControlAfterTheWaitTheyGo()
        {
            var rig = new Rig();
            rig.EventStatus[1] = "deferred";
            var krtu = await rig.Start();
            var pages = (await krtu.Announcements.GetPopupAsync()).Pages;
            await krtu.Announcements.MarkSeenAsync(pages[0].Id, AnnouncementSurfaces.Inbox);
            await krtu.Announcements.MarkSeenAsync(pages[1].Id, AnnouncementSurfaces.Inbox);
            rig.EventsMax = 1;
            await krtu.Announcements.FlushAsync();
            Assert.That(await krtu.Announcements.WaitingAsync(), Is.EqualTo(1));
            Assert.That(rig.Events().Select(e => (string)e["id"]!), Is.EqualTo(new[] { Id(1), Id(2) }));
            Assert.That(krtu.Announcements.Due, Is.False);
            await krtu.Announcements.FlushAsync();
            Assert.That(rig.Events().Count, Is.EqualTo(2));
            rig.EventStatus.Remove(1);
            rig.Now += Announcements.DeferredWaitMs;
            Assert.That(krtu.Announcements.Due, Is.True);
            await krtu.Announcements.FlushAsync();
            Assert.That(await krtu.Announcements.WaitingAsync(), Is.EqualTo(0));
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task TheOpenWindowChecksItsPages_ScheduledAndEndedAndUnknownStatesLeave_DeferredStaysWithoutAButton()
        {
            var rig = new Rig();
            rig.Anns = Enumerable.Range(1, 5).Select(n => new Ann { N = n }).ToList();
            var krtu = await rig.Start();
            var screen = krtu.Announcements.OpenWindow((await krtu.Announcements.GetPopupAsync()).Pages);
            await Tick(50);
            rig.Anns = new List<Ann>
            {
                new Ann { N = 1, State = "scheduled" }, new Ann { N = 2, State = "ended" }, new Ann { N = 3, State = "paused" },
                new Ann { N = 4, State = "deferred" }, new Ann { N = 5, Title = "Fixed typo" },
            };
            await screen.RoundAsync();
            Assert.That(screen.Items.Select(i => i.Id), Is.EqualTo(new[] { Id(4), Id(5) }));
            Assert.That(screen.Uncertain(Id(4)), Is.True);
            Assert.That(screen.Button(Id(4)), Is.Null);
            Assert.That(screen.Items[1].Title, Is.EqualTo("Fixed typo"));
            Assert.That(screen.Button(Id(5)), Is.Not.Null);
            var checks = await krtu.Announcements.CheckAsync(new[] { (Id(1), "popup"), (Id(2), "popup") });
            Assert.That(checks.Select(c => c.State), Is.EqualTo(new[] { "scheduled", "ended" }));
            Assert.That(checks.All(c => c.Item == null), Is.True);
            // Control: the key is back; the deferred one is visible again with its button.
            rig.Anns = new List<Ann> { new Ann { N = 4 }, new Ann { N = 5 } };
            await screen.RoundAsync();
            Assert.That(screen.Uncertain(Id(4)), Is.False);
            Assert.That(screen.Button(Id(4)), Is.Not.Null);
            screen.Close();
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task ARoundOverTheItemLimitIsSplitInTheSameRound()
        {
            var rig = new Rig();
            rig.Anns = Enumerable.Range(1, 10).Select(n => new Ann { N = n }).ToList();
            var krtu = await rig.Start();
            var screen = krtu.Announcements.OpenInbox((await krtu.Announcements.GetInboxAsync()).Items.Cast<AnnouncementItem>().ToList());
            await Tick(50);
            rig.CheckMax = 6;
            rig.Anns = rig.Anns.Take(9).ToList();
            await screen.RoundAsync();
            Assert.That(screen.Items.Count, Is.EqualTo(9));
            var checks = rig.Server.Calls.Where(c => c.Path == "/v1/me/announcements/check").Select(c => ((JArray)c.Json!["items"]!).Count).ToList();
            Assert.That(checks.Skip(checks.Count - 3), Is.EqualTo(new[] { 10, 6, 4 }));
            screen.Close();
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task APressAsksFirst_VisibleGivesTheCurrentTargetAndClosesTheWindow_WithdrawnOpensNothing()
        {
            var rig = new Rig();
            var krtu = await rig.Start();
            var screen = krtu.Announcements.OpenWindow((await krtu.Announcements.GetPopupAsync()).Pages);
            await Tick(50);
            rig.Anns[0].Button = new JObject { ["label"] = "Go", ["kind"] = "deeplink", ["target"] = "store/season-pass" };
            var action = await screen.PressAsync(Id(1));
            Assert.That(action?.Kind, Is.EqualTo("deeplink"));
            Assert.That(action?.Target, Is.EqualTo("store/season-pass"));
            Assert.That(screen.IsOpen, Is.False);
            await Tick(50);
            await krtu.FlushAsync();
            var click = rig.Events().Single(e => (string?)e["type"] == "click");
            Assert.That((string?)click["impressionId"], Is.EqualTo((string?)rig.Events().First(e => (string?)e["type"] == "seen" && (string?)e["id"] == Id(1))["impressionId"]));
            var inbox = krtu.Announcements.OpenInbox((await krtu.Announcements.GetInboxAsync()).Items.Cast<AnnouncementItem>().ToList());
            await Tick(50);
            inbox.Show(Id(2));
            rig.Anns = new List<Ann> { new Ann { N = 1 } };
            Assert.That(await inbox.PressAsync(Id(2)), Is.Null);
            Assert.That(inbox.Items.Select(i => i.Id), Is.EqualTo(new[] { Id(1) }));
            inbox.Close();
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task APressAnsweredAfterThePlayerMovedOnOrClosedOpensNothing()
        {
            var rig = new Rig();
            var krtu = await rig.Start();
            var screen = krtu.Announcements.OpenWindow((await krtu.Announcements.GetPopupAsync()).Pages);
            await Tick(50);
            rig.CheckHold = new TaskCompletionSource<bool>();
            var pressed = screen.PressAsync(Id(1));
            screen.Show(Id(2));
            var hold = rig.CheckHold;
            rig.CheckHold = null;
            hold.TrySetResult(true);
            Assert.That(await pressed, Is.Null);
            rig.CheckHold = new TaskCompletionSource<bool>();
            screen.Show(Id(1));
            var again = screen.PressAsync(Id(1));
            screen.Close();
            hold = rig.CheckHold;
            rig.CheckHold = null;
            hold.TrySetResult(true);
            Assert.That(await again, Is.Null);
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task AnOlderRoundAnswerNeverOverridesANewerRound_ControlALaterRoundApplies()
        {
            var rig = new Rig();
            var krtu = await rig.Start();
            var screen = krtu.Announcements.OpenInbox((await krtu.Announcements.GetInboxAsync()).Items.Cast<AnnouncementItem>().ToList());
            await Tick(50);
            rig.CheckHold = new TaskCompletionSource<bool>();
            var older = screen.RoundAsync();
            await Tick();
            var hold = rig.CheckHold;
            rig.CheckHold = null;
            rig.Anns[1].Title = "New";
            await screen.RoundAsync();
            Assert.That(screen.Items[1].Title, Is.EqualTo("New"));
            rig.Anns[1].State = "deferred";
            hold.TrySetResult(true);
            await older;
            Assert.That(screen.Uncertain(Id(2)), Is.False);
            Assert.That(screen.Items[1].Title, Is.EqualTo("New"));
            await screen.RoundAsync();
            Assert.That(screen.Uncertain(Id(2)), Is.True);
            screen.Close();
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task AMergeMovesTheQueue_RunAgainItAddsNothingTwice_ClosesAreNeverDroppedForRoom()
        {
            var rig = new Rig();
            var krtu = await rig.Start();
            var to = krtu.Player!.Subject;
            string Prefix(string o) => $"krtu:buried.test.native:announcements:{o}:q:";
            JObject Entry(string o, int n, string type) => new JObject
            {
                ["entryId"] = $"0193a000-0000-7000-8000-{n.ToString().PadLeft(12, '0')}", ["owner"] = o, ["madeMs"] = n, ["id"] = Id(n), ["ticket"] = Ticket(n),
                ["type"] = type, ["surface"] = "popup", ["impressionId"] = $"0193a000-0000-4000-8000-{n.ToString().PadLeft(12, '0')}", ["at"] = 1_800_000_000,
                ["seenAt"] = 1_800_000_000, ["statsAllowed"] = false, ["consentVersion"] = null, ["platform"] = "WINDOWS", ["build"] = "1.0.0",
            };
            for (var n = 1; n <= 60; n++) await rig.Store.SetAsync(Prefix("pw_old") + (string)Entry("pw_old", n, "close")["entryId"]!, Entry("pw_old", n, "close").ToString());
            for (var n = 61; n <= 120; n++) await rig.Store.SetAsync(Prefix(to) + (string)Entry(to, n, "x")["entryId"]!, Entry(to, n, n % 2 == 1 ? "close" : "offered").ToString());
            await krtu.Announcements.MoveAsync("pw_old", to);
            Assert.That((await rig.Store.KeysAsync(Prefix(to))).Count, Is.EqualTo(100));
            Assert.That((await rig.Store.KeysAsync(Prefix("pw_old"))).Count, Is.EqualTo(0));
            await krtu.Announcements.MoveAsync("pw_old", to);
            Assert.That((await rig.Store.KeysAsync(Prefix(to))).Count, Is.EqualTo(100));
            await krtu.ShutdownAsync();
        }

        /// <summary>A store whose writes of queued events wait while blocked.</summary>
        sealed class BlockingStore : IKrtuStore
        {
            internal readonly MemoryStore Inner = new MemoryStore();
            internal TaskCompletionSource<bool>? Held;
            public Task<string?> GetAsync(string key) => Inner.GetAsync(key);
            public async Task SetAsync(string key, string value)
            {
                var held = Held;
                if (held != null && key.Contains(":announcements:") && key.Contains(":q:")) await held.Task;
                await Inner.SetAsync(key, value);
            }
            public Task DeleteAsync(string key) => Inner.DeleteAsync(key);
            public Task<IReadOnlyList<string>> KeysAsync(string prefix) => Inner.KeysAsync(prefix);
        }

        [Test]
        public async Task AScreenGivesAtMostOneAction_TwoPressesAnsweredInReverseWhileTheClickWriteWaits_ControlNoThird()
        {
            var rig = new Rig();
            var blocking = new BlockingStore();
            rig.Krtu = await KrtuworksClient.InitializeAsync(rig.Server.Options(extra: o =>
            {
                o.Locale = "en";
                o.Store = blocking;
                o.Secrets = blocking.Inner;
            }));
            await rig.Krtu.SignInAsGuestAsync("2000-01-01", Terms);
            await rig.Krtu.ReadyAsync();
            var krtu = rig.Krtu;
            var screen = krtu.Announcements.OpenWindow((await krtu.Announcements.GetPopupAsync()).Pages);
            await Tick(80);
            var first = new TaskCompletionSource<bool>();
            var second = new TaskCompletionSource<bool>();
            lock (rig.CheckGates)
            {
                rig.CheckGates.Enqueue(first);
                rig.CheckGates.Enqueue(second);
            }
            blocking.Held = new TaskCompletionSource<bool>();
            var pressA = screen.PressAsync(Id(1));
            await Tick();
            var pressB = screen.PressAsync(Id(1));
            await Tick();
            second.TrySetResult(true);
            await Tick(50);
            Assert.That(screen.IsOpen, Is.False);
            first.TrySetResult(true);
            Assert.That(await pressA, Is.Null);
            Assert.That(await screen.PressAsync(Id(1)), Is.Null);
            var held = blocking.Held;
            blocking.Held = null;
            held.TrySetResult(true);
            var action = await pressB;
            Assert.That(action?.Target, Is.EqualTo("https://example.com/a"));
            await krtu.FlushAsync();
            Assert.That(rig.Events().Count(e => (string?)e["type"] == "click"), Is.EqualTo(1));
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task APressBeforeTheWindowsFirstCheckWaitsForIt_ThenCarriesOn_AWithdrawnPageLeavesAtThatCheckAndOpensNothing()
        {
            var rig = new Rig();
            var held = new TaskCompletionSource<bool>();
            lock (rig.CheckGates) rig.CheckGates.Enqueue(held);
            var krtu = await rig.Start();
            var screen = krtu.Announcements.OpenWindow((await krtu.Announcements.GetPopupAsync()).Pages);
            await Tick();
            Assert.That(screen.Confirmed(Id(1)), Is.False);
            Assert.That(screen.Button(Id(1)), Is.Not.Null, "the button is drawn before the check");
            var checks = rig.Server.Count("POST", "/v1/me/announcements/check");
            var pressed = screen.PressAsync(Id(1));
            await Tick(30);
            Assert.That(pressed.IsCompleted, Is.False, "the press waits for the first check");
            Assert.That(rig.Server.Count("POST", "/v1/me/announcements/check"), Is.EqualTo(checks), "and asks nothing of its own yet");
            held.TrySetResult(true);
            var action = await pressed;
            Assert.That(action?.Kind, Is.EqualTo("url"));
            Assert.That(action?.Target, Is.EqualTo("https://example.com/a"));
            Assert.That(screen.IsOpen, Is.False);

            var held2 = new TaskCompletionSource<bool>();
            lock (rig.CheckGates) rig.CheckGates.Enqueue(held2);
            var second = krtu.Announcements.OpenInbox((await krtu.Announcements.GetInboxAsync()).Items.Cast<AnnouncementItem>().ToList());
            await Tick();
            second.Show(Id(1));
            var pressed2 = second.PressAsync(Id(1));
            rig.Anns = new List<Ann> { new Ann { N = 2 } };
            held2.TrySetResult(true);
            Assert.That(await pressed2, Is.Null);
            Assert.That(second.Items.Select(i => i.Id), Is.EqualTo(new[] { Id(2) }));
            Assert.That(second.IsOpen, Is.True);
            second.Close();
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task APressWaitingForTheFirstCheckEndsWhenTheScreenCloses_ControlItsOwnCheckAnswers()
        {
            var rig = new Rig();
            var held = new TaskCompletionSource<bool>();
            lock (rig.CheckGates) rig.CheckGates.Enqueue(held);
            var krtu = await rig.Start();
            var screen = krtu.Announcements.OpenWindow((await krtu.Announcements.GetPopupAsync()).Pages);
            await Tick();
            var pressed = screen.PressAsync(Id(1));
            await Tick(30);
            Assert.That(pressed.IsCompleted, Is.False);
            screen.Close();
            Assert.That(await pressed, Is.Null);
            held.TrySetResult(true);
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task APressTheServerDoesNotAnswerInTimeLeavesTheAnnouncementUncertain_ControlTheNextRoundConfirmsIt()
        {
            var rig = new Rig();
            var krtu = await rig.Start();
            var screen = krtu.Announcements.OpenWindow((await krtu.Announcements.GetPopupAsync()).Pages);
            await Tick(50);
            Assert.That(screen.Confirmed(Id(1)), Is.True);
            rig.Server.Offline.Add("/v1/me/announcements/check");
            Assert.That(await screen.PressAsync(Id(1)), Is.Null);
            Assert.That(screen.Uncertain(Id(1)), Is.True);
            Assert.That(screen.Button(Id(1)), Is.Null);
            Assert.That(screen.IsOpen, Is.True);
            rig.Server.Offline.Remove("/v1/me/announcements/check");
            await screen.RoundAsync();
            Assert.That(screen.Uncertain(Id(1)), Is.False);
            Assert.That(screen.Button(Id(1)), Is.Not.Null);
            screen.Close();
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task Inbox200_200_AnOlderAnswerThatComesLastBringsBackNoWithdrawnItemNorBadge()
        {
            var rig = new Rig();
            var krtu = await rig.Start();
            await krtu.Announcements.GetInboxAsync();
            rig.Unread = 1;
            rig.Anns = new List<Ann> { new Ann { N = 1 } };
            var old = new TaskCompletionSource<bool>();
            lock (rig.InboxGates) rig.InboxGates.Enqueue(old);
            var older = krtu.Announcements.GetInboxAsync();
            await Tick();
            rig.Anns = new List<Ann>();
            rig.Unread = 0;
            Assert.That((await krtu.Announcements.GetInboxAsync()).Items, Is.Empty);
            old.TrySetResult(true);
            Assert.That((await older).Items, Is.Empty);
            Assert.That(krtu.Announcements.UnreadCount, Is.EqualTo(0));
            rig.Server.Offline.Add("/v1/me/announcements/inbox");
            var offline = await krtu.Announcements.GetInboxAsync();
            Assert.That(offline.Items, Is.Empty);
            Assert.That(offline.UnreadCount, Is.EqualTo(0));
            rig.Server.Offline.Remove("/v1/me/announcements/inbox");
            // Control: a newer answer is taken.
            rig.Anns = new List<Ann> { new Ann { N = 3 } };
            rig.Unread = 1;
            Assert.That((await krtu.Announcements.GetInboxAsync()).Items.Select(i => i.Id), Is.EqualTo(new[] { Id(3) }));
            Assert.That(krtu.Announcements.UnreadCount, Is.EqualTo(1));
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task Inbox200_304_A304ConfirmingTheCopyANewerAnswerReplacedDoesNotMakeItFresh_ControlTheStoredCopysOwn304Does()
        {
            var rig = new Rig();
            var krtu = await rig.Start();
            await krtu.Announcements.GetInboxAsync();
            var one = new TaskCompletionSource<bool>();
            var two = new TaskCompletionSource<bool>();
            lock (rig.InboxGates)
            {
                rig.InboxGates.Enqueue(one);
                rig.InboxGates.Enqueue(two);
            }
            rig.Anns = new List<Ann> { new Ann { N = 1 } };
            var first = krtu.Announcements.GetInboxAsync();
            await Tick(50);
            rig.Anns = new List<Ann> { new Ann { N = 1 }, new Ann { N = 2 } };
            var second = krtu.Announcements.GetInboxAsync();
            await Tick(50);
            one.TrySetResult(true);
            await first;
            var key = (await rig.Store.KeysAsync("krtu:")).First(k => k.Contains(":announcements:pw_") && !k.Contains(":q:"));
            var copy = JObject.Parse((await rig.Store.GetAsync(key))!);
            Assert.That(((JArray)copy["inbox"]!["items"]!).Count, Is.EqualTo(1));
            copy["inbox"]!["validatedAt"] = (long)copy["inbox"]!["validatedAt"]! - 30 * 86_400_000L;
            await rig.Store.SetAsync(key, copy.ToString());
            two.TrySetResult(true);
            await second;
            rig.Server.Offline.Add("/v1/me/announcements/inbox");
            Assert.That((await krtu.Announcements.GetInboxAsync()).Items, Is.Empty);
            rig.Server.Offline.Remove("/v1/me/announcements/inbox");
            rig.Anns = new List<Ann> { new Ann { N = 1 } };
            Assert.That((await krtu.Announcements.GetInboxAsync()).Stale, Is.False);
            rig.Server.Offline.Add("/v1/me/announcements/inbox");
            Assert.That((await krtu.Announcements.GetInboxAsync()).Items.Select(i => i.Id), Is.EqualTo(new[] { Id(1) }));
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task InboxInTwoClientsOnOneStore_OneClientsLateOlderAnswerLeavesTheNewerCopy()
        {
            var rig = new Rig();
            var a = await rig.Start();
            var b = await KrtuworksClient.InitializeAsync(rig.Server.Options(rig.Store, extra: o => o.Locale = "en"));
            await b.ReadyAsync();
            rig.Anns = new List<Ann> { new Ann { N = 1 } };
            rig.Unread = 1;
            var old = new TaskCompletionSource<bool>();
            lock (rig.InboxGates) rig.InboxGates.Enqueue(old);
            var older = a.Announcements.GetInboxAsync();
            await Tick();
            rig.Anns = new List<Ann>();
            rig.Unread = 0;
            Assert.That((await b.Announcements.GetInboxAsync()).Items, Is.Empty);
            old.TrySetResult(true);
            Assert.That((await older).Items, Is.Empty);
            rig.Server.Offline.Add("/v1/me/announcements/inbox");
            Assert.That((await b.Announcements.GetInboxAsync()).Items, Is.Empty);
            Assert.That((await a.Announcements.GetInboxAsync()).Items, Is.Empty);
            await b.ShutdownAsync();
            await a.ShutdownAsync();
        }

        [Test]
        public async Task SharedSettingsInTwoClients_ALateVersion2NeverOverwritesVersion3_TooManyEventsMovesOnlyThePieceSize_ControlVersion4()
        {
            var rig = new Rig();
            var a = await rig.Start();
            var b = await KrtuworksClient.InitializeAsync(rig.Server.Options(rig.Store, extra: o => o.Locale = "en"));
            await b.ReadyAsync();
            await a.Announcements.GetInboxAsync();
            var one = new[] { (Id(1), "popup") };
            await b.Announcements.CheckAsync(one);
            rig.SettingsVersion = 3;
            rig.OfflineDays = 1;
            await a.Announcements.CheckAsync(one);
            rig.SettingsVersion = 2;
            rig.OfflineDays = 5;
            await b.Announcements.CheckAsync(one);
            async Task<JObject> Stored() => JObject.Parse((await rig.Store.GetAsync("krtu:buried.test.native:announcements-settings"))!);
            Assert.That((long)(await Stored())["settingsVersion"]!, Is.EqualTo(3));
            Assert.That((int)(await Stored())["offlineDays"]!, Is.EqualTo(1));
            Assert.That(b.Announcements.Settings.SettingsVersion, Is.EqualTo(3));
            var pages = (await b.Announcements.GetPopupAsync()).Pages;
            rig.EventsMax = 1;
            await b.Announcements.MarkSeenAsync(pages[0].Id, AnnouncementSurfaces.Inbox);
            await b.Announcements.MarkSeenAsync(pages[1].Id, AnnouncementSurfaces.Inbox);
            await b.Announcements.FlushAsync();
            Assert.That((int)(await Stored())["eventsMax"]!, Is.EqualTo(1));
            Assert.That((long)(await Stored())["settingsVersion"]!, Is.EqualTo(3));
            Assert.That((int)(await Stored())["offlineDays"]!, Is.EqualTo(1));
            // Control: version 4 is taken.
            rig.SettingsVersion = 4;
            rig.OfflineDays = 2;
            await b.Announcements.CheckAsync(one);
            Assert.That((long)(await Stored())["settingsVersion"]!, Is.EqualTo(4));
            Assert.That((int)(await Stored())["offlineDays"]!, Is.EqualTo(2));
            await b.ShutdownAsync();
            await a.ShutdownAsync();
        }

        [Test]
        public async Task AnUnknownForAnEventMovedFromAMergedAccountIsTriedOnceMore_ControlTheOwnUnknownIsDroppedAtOnce()
        {
            var rig = new Rig();
            var krtu = await rig.Start();
            var to = krtu.Player!.Subject;
            string Prefix(string o) => $"krtu:buried.test.native:announcements:{o}:q:";
            JObject Entry(string o, int n) => new JObject
            {
                ["entryId"] = $"0193a000-0000-7000-8000-{n.ToString().PadLeft(12, '0')}", ["owner"] = o, ["madeMs"] = n, ["id"] = Id(n), ["ticket"] = Ticket(n),
                ["type"] = "close", ["surface"] = "popup", ["impressionId"] = $"0193a000-0000-4000-8000-{n.ToString().PadLeft(12, '0')}", ["at"] = 1_800_000_000,
                ["seenAt"] = 1_800_000_000, ["statsAllowed"] = false, ["consentVersion"] = null, ["platform"] = "WINDOWS", ["build"] = "1.0.0",
            };
            await rig.Store.SetAsync(Prefix("pw_old") + (string)Entry("pw_old", 7)["entryId"]!, Entry("pw_old", 7).ToString());
            await rig.Store.SetAsync(Prefix(to) + (string)Entry(to, 8)["entryId"]!, Entry(to, 8).ToString());
            rig.EventStatus[7] = "unknown";
            rig.EventStatus[8] = "unknown";
            await krtu.Announcements.MoveAsync("pw_old", to);
            await krtu.Announcements.FlushAsync();
            var left = await rig.Store.KeysAsync(Prefix(to));
            Assert.That(left.Count, Is.EqualTo(1));
            var kept = JObject.Parse((await rig.Store.GetAsync(left[0]))!);
            Assert.That((string?)kept["id"], Is.EqualTo(Id(7)));
            Assert.That((bool)kept["unknownRetried"]!, Is.True);
            rig.Now += Announcements.DeferredWaitMs;
            await krtu.Announcements.FlushAsync();
            Assert.That((await rig.Store.KeysAsync(Prefix(to))).Count, Is.EqualTo(0));
            await krtu.ShutdownAsync();
        }

        const string SettingsKey = "krtu:buried.test.native:announcements-settings";
        static string CopyKeyOf(string owner) => $"krtu:buried.test.native:announcements:{owner}";

        [Test]
        public async Task ATicketOnlyTheKeptCopyHolds_QueuesItsEvent_ControlAnIdNoCopyHoldsQueuesNothing()
        {
            var rig = new Rig();
            rig.Server.Offline.Add("/v1/me/announcements/popup");
            rig.Server.Offline.Add("/v1/me/announcements/inbox");
            rig.Server.Offline.Add("/v1/me/announcements/events");
            var a = await rig.Start();
            var b = await KrtuworksClient.InitializeAsync(rig.Server.Options(rig.Store, extra: o => o.Locale = "en"));
            await b.ReadyAsync();
            rig.Server.Offline.Remove("/v1/me/announcements/inbox");
            await a.Announcements.GetInboxAsync();
            await b.Announcements.MarkSeenAsync(Id(1), AnnouncementSurfaces.Inbox);
            Assert.That(await b.Announcements.WaitingAsync(), Is.EqualTo(1));
            await b.Announcements.MarkSeenAsync(Id(99), AnnouncementSurfaces.Inbox);
            Assert.That(await b.Announcements.WaitingAsync(), Is.EqualTo(1));
            await b.ShutdownAsync();
            await a.ShutdownAsync();
        }

        [Test]
        public async Task SettingsTheStoreLost_AreWrittenBackWithTheNewPieceSize()
        {
            var rig = new Rig { SettingsVersion = 5, OfflineDays = 3 };
            var krtu = await rig.Start();
            await krtu.Announcements.GetInboxAsync();
            Assert.That((long)JObject.Parse((await rig.Store.GetAsync(SettingsKey))!)["settingsVersion"]!, Is.EqualTo(5));
            await rig.Store.DeleteAsync(SettingsKey);
            rig.EventsMax = 1;
            rig.Server.Offline.Add("/v1/me/announcements/events");
            await krtu.Announcements.MarkSeenAsync(Id(1), AnnouncementSurfaces.Inbox);
            await krtu.Announcements.MarkSeenAsync(Id(2), AnnouncementSurfaces.Inbox);
            rig.Server.Offline.Remove("/v1/me/announcements/events");
            await krtu.Announcements.FlushAsync();
            var stored = JObject.Parse((await rig.Store.GetAsync(SettingsKey))!);
            Assert.That((int)stored["eventsMax"]!, Is.EqualTo(1));
            Assert.That((long)stored["settingsVersion"]!, Is.EqualTo(5));
            Assert.That((int)stored["offlineDays"]!, Is.EqualTo(3));
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task AReadAnsweringModuleOffTakesTheBadgeAndEmptiesAnOpenSection_ControlBeforeItTheSectionHeldBoth()
        {
            var rig = new Rig();
            var krtu = await rig.Start();
            var inbox = await krtu.Announcements.GetInboxAsync();
            var screen = krtu.Announcements.OpenInbox(inbox.Items);
            Assert.That(screen.Items.Count, Is.EqualTo(2));
            Assert.That(krtu.Announcements.UnreadCount, Is.EqualTo(2));
            rig.ModuleOn = false;
            Assert.That((await krtu.Announcements.GetInboxAsync()).Items, Is.Empty);
            Assert.That(screen.Items, Is.Empty);
            Assert.That(krtu.Announcements.UnreadCount, Is.EqualTo(0));
            screen.Close();
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task AMergeMovesTheDeviceRecordToo_TheLaterOfTwoTimesWins_TheOldCopyGoes()
        {
            var rig = new Rig();
            var krtu = await rig.Start();
            await krtu.Announcements.GetPopupAsync();
            var to = krtu.Player!.Subject;
            await rig.Store.SetAsync(CopyKeyOf("pw_old"), new JObject { ["offered"] = new JObject { [Id(5)] = 1000, [Id(6)] = 50 } }.ToString());
            await rig.Store.SetAsync(CopyKeyOf(to), new JObject { ["offered"] = new JObject { [Id(6)] = 900 } }.ToString());
            await krtu.Announcements.MoveAsync("pw_old", to);
            var offered = (JObject)JObject.Parse((await rig.Store.GetAsync(CopyKeyOf(to)))!)["offered"]!;
            Assert.That((long)offered[Id(5)]!, Is.EqualTo(1000));
            Assert.That((long)offered[Id(6)]!, Is.EqualTo(900));
            Assert.That(await rig.Store.GetAsync(CopyKeyOf("pw_old")), Is.Null);
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task APieceTheServerRefusesIsDropped_ControlAnAnsweredOneIsSentOnce()
        {
            var rig = new Rig();
            var krtu = await rig.Start();
            await krtu.Announcements.GetInboxAsync();
            var refuse = true;
            var original = rig.Server.RouteFor("POST", "/v1/me/announcements/events");
            rig.Server.OnAsync("POST", "/v1/me/announcements/events", call => refuse
                ? Task.FromResult(new Reply { Status = 400, Json = new JObject { ["error"] = new JObject { ["code"] = "invalid_body", ["message"] = "x" } } })
                : original(call));
            await krtu.Announcements.MarkSeenAsync(Id(1), AnnouncementSurfaces.Inbox);
            await krtu.Announcements.FlushAsync();
            Assert.That(await krtu.Announcements.WaitingAsync(), Is.EqualTo(0));
            Assert.That(rig.Events(), Is.Empty);
            refuse = false;
            await krtu.Announcements.MarkSeenAsync(Id(2), AnnouncementSurfaces.Inbox);
            await krtu.Announcements.FlushAsync();
            Assert.That(rig.Events().Select(e => (string?)e["id"]), Is.EqualTo(new[] { Id(2) }));
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task TheRateLimitsWaitStopsASecondFlushWithoutARequest_ControlAfterTheWaitItSends()
        {
            var rig = new Rig { RateLimited = true };
            var krtu = await rig.Start();
            await krtu.Announcements.GetInboxAsync();
            await krtu.Announcements.MarkSeenAsync(Id(1), AnnouncementSurfaces.Inbox);
            var first = await krtu.Announcements.FlushAsync();
            Assert.That(first.StoppedBy, Is.EqualTo("events_rate_limited"));
            var calls = rig.Server.Count("POST", "/v1/me/announcements/events");
            var second = await krtu.Announcements.FlushAsync();
            Assert.That(second.StoppedBy, Is.EqualTo("events_rate_limited"));
            Assert.That(rig.Server.Count("POST", "/v1/me/announcements/events"), Is.EqualTo(calls));
            rig.Now += 31_000;
            rig.RateLimited = false;
            Assert.That((await krtu.Announcements.FlushAsync()).Sent, Is.EqualTo(1));
            await krtu.ShutdownAsync();
        }

        /// <summary>A host that draws the announcements by handing the screen to a script.</summary>
        sealed class AnnouncementHost : IUiHost, IUiAnnouncementHost
        {
            internal readonly List<string> Seen = new List<string>();
            internal Func<IAnnouncementScreen, Task<AnnouncementAction?>> OnWindow = s => Task.FromResult<AnnouncementAction?>(null);
            internal Func<IAnnouncementScreen, bool, Task<AnnouncementAction?>> OnInbox = (s, stale) => Task.FromResult<AnnouncementAction?>(null);

            public IUiDialog Show(UiScreen screen) => throw new InvalidOperationException("no screen expected");
            public IUiReminder Remind() => throw new InvalidOperationException("no reminder expected");

            public Task<AnnouncementAction?> ShowAnnouncementsAsync(IAnnouncementScreen screen)
            {
                Seen.Add("window:" + string.Join(",", screen.Items.Select(i => i.Id)));
                return OnWindow(screen);
            }

            public Task<AnnouncementAction?> ShowAnnouncementInboxAsync(IAnnouncementScreen screen, bool stale)
            {
                Seen.Add($"inbox:{stale}:" + string.Join(",", screen.Items.Select(i => i.Id)));
                return OnInbox(screen, stale);
            }
        }

        [Test]
        public async Task TheReadyMadeWindowOpensOnTheLaunchPagesAndHandsBackThePressedAction_TheSectionOpensOnTheInbox_NoPageNoWindow()
        {
            var rig = new Rig();
            var krtu = await rig.Start();
            var host = new AnnouncementHost
            {
                OnWindow = s =>
                {
                    s.Show(s.Items[0].Id);
                    return s.PressAsync(s.Items[0].Id);
                },
                OnInbox = (s, stale) =>
                {
                    s.Close();
                    return Task.FromResult<AnnouncementAction?>(null);
                },
            };
            var ui = new KrtuworksUi(krtu, host, new KrtuworksUiOptions { Mode = UiSignInMode.None, LinkReminder = false, AskAfterCrash = false, PlatformSaveConflicts = false, Locale = "en" });
            var action = await ui.ShowAnnouncementsAsync();
            Assert.That(host.Seen[0], Is.EqualTo($"window:{Id(1)},{Id(2)}"));
            Assert.That(action?.Id, Is.EqualTo(Id(1)));
            Assert.That(action?.Target, Is.EqualTo("https://example.com/a"));
            Assert.That(await ui.ShowAnnouncementInboxAsync(), Is.Null);
            Assert.That(host.Seen[1], Is.EqualTo($"inbox:False:{Id(1)},{Id(2)}"));
            // Every page was offered in this launch: no window at the next pause.
            Assert.That(await ui.ShowAnnouncementsAsync(), Is.Null);
            Assert.That(host.Seen.Count, Is.EqualTo(2));
            ui.Dispose();
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task TheReadyMadeWindowMarksAPageSeenOnlyOnceTheHostDrewIt_AHostThatNeverDrawsLeavesNoSeen_ControlOneThatShowsTheFirstPageLeavesOne()
        {
            foreach (var draws in new[] { false, true })
            {
                var rig = new Rig();
                var krtu = await rig.Start();
                var host = new AnnouncementHost
                {
                    OnWindow = s =>
                    {
                        if (draws) s.Show(s.Items[0].Id);
                        s.Close();
                        return Task.FromResult<AnnouncementAction?>(null);
                    },
                };
                var ui = new KrtuworksUi(krtu, host, new KrtuworksUiOptions { Mode = UiSignInMode.None, LinkReminder = false, AskAfterCrash = false, PlatformSaveConflicts = false, Locale = "en" });
                await ui.ShowAnnouncementsAsync();
                await krtu.FlushAsync();
                Assert.That(rig.Events().Count(e => (string?)e["type"] == "offered"), Is.GreaterThan(0), "delivery is still recorded");
                Assert.That(rig.Events().Count(e => (string?)e["type"] == "seen"), Is.EqualTo(draws ? 1 : 0));
                ui.Dispose();
                await krtu.ShutdownAsync();
            }
        }

        [Test]
        public async Task AHostThatDrawsNoAnnouncementsShowsNone_ControlOneThatDoesGetsTheScreen()
        {
            var rig = new Rig();
            var krtu = await rig.Start();
            var plain = new ScriptedNoAnnouncements();
            var ui = new KrtuworksUi(krtu, plain, new KrtuworksUiOptions { Mode = UiSignInMode.None, LinkReminder = false, AskAfterCrash = false, PlatformSaveConflicts = false, Locale = "en" });
            Assert.That(await ui.ShowAnnouncementsAsync(), Is.Null);
            Assert.That(await ui.ShowAnnouncementInboxAsync(), Is.Null);
            ui.Dispose();
            var host = new AnnouncementHost();
            var drawing = new KrtuworksUi(krtu, host, new KrtuworksUiOptions { Mode = UiSignInMode.None, LinkReminder = false, AskAfterCrash = false, PlatformSaveConflicts = false, Locale = "en" });
            await drawing.ShowAnnouncementInboxAsync();
            Assert.That(host.Seen, Has.Count.EqualTo(1));
            drawing.Dispose();
            await krtu.ShutdownAsync();
        }

        sealed class ScriptedNoAnnouncements : IUiHost
        {
            public IUiDialog Show(UiScreen screen) => throw new InvalidOperationException("no screen expected");
            public IUiReminder Remind() => throw new InvalidOperationException("no reminder expected");
        }

        [Test]
        public void TheWindowIgnoresAOrEnterForHalfASecondAfterItAppears_ControlThenItTakesThem()
        {
            var now = 1_000L;
            var guard = new UiInputGuard(() => now);
            Assert.That(guard.Open, Is.False);
            now += 499;
            Assert.That(guard.Open, Is.False);
            now += 1;
            Assert.That(guard.Open, Is.True);
        }

        [Test]
        public void ControllerGlyphsComeOnlyAfterControllerInput_MouseKeyAndTouchTakeThemAway()
        {
            var mode = new UiInputMode();
            var changes = 0;
            mode.Changed += () => changes++;
            Assert.That(mode.Controller, Is.False, "a screen starts without glyphs");
            mode.NoteNavigation(10);
            Assert.That(mode.Controller, Is.True, "a navigation event with no key or pointer in its frame is the controller's");
            mode.NotePointer(11);
            Assert.That(mode.Controller, Is.False);
            mode.NoteNavigation(12);
            mode.NoteKey(13);
            Assert.That(mode.Controller, Is.False);
            mode.NoteNavigation(14);
            Assert.That(mode.Controller, Is.True);
            Assert.That(changes, Is.EqualTo(5));
            // Control: the arrow key that moves the focus brings its key event in the same frame, so it is not the controller.
            mode.NoteKey(20);
            mode.NoteNavigation(20);
            Assert.That(mode.Controller, Is.False);
            // The same for a click.
            mode.NotePointer(30);
            mode.NoteNavigation(30);
            Assert.That(mode.Controller, Is.False);
        }

        [Test]
        public async Task APressAnsweredAfterANewerCheckChangedTheButton_RemovedRetargetedOrDeferredOpensNothingOld_ControlNothingChangedGivesTheAction()
        {
            async Task<AnnouncementAction?> Run(Action<Rig>? change)
            {
                var rig = new Rig();
                var krtu = await rig.Start();
                var screen = krtu.Announcements.OpenWindow((await krtu.Announcements.GetPopupAsync()).Pages);
                await Tick(80);
                var held = new TaskCompletionSource<bool>();
                lock (rig.CheckLateGates) rig.CheckLateGates.Enqueue(held);
                var press = screen.PressAsync(Id(1));
                await Tick(40);
                if (change != null)
                {
                    change(rig);
                    await screen.RoundAsync();
                }
                held.TrySetResult(true);
                var action = await press;
                screen.Dispose();
                await krtu.ShutdownAsync();
                return action;
            }
            Assert.That((await Run(null))?.Target, Is.EqualTo("https://example.com/a"));
            Assert.That(await Run(r => r.Anns[0].Button = null), Is.Null);
            Assert.That(await Run(r => r.Anns[0].State = "deferred"), Is.Null);
            Assert.That((await Run(r => r.Anns[0].Button = new JObject { ["label"] = "Open", ["kind"] = "url", ["target"] = "https://example.com/new" }))?.Target, Is.EqualTo("https://example.com/new"));
        }

        [Test]
        public async Task AnOlderPopupReadAnsweredAfterANewerOneGivesTheCallerNothing_ControlASingleReadGivesItsPages()
        {
            var rig = new Rig();
            var krtu = await rig.Start();
            Assert.That((await krtu.Announcements.GetPopupAsync()).Pages.Count, Is.EqualTo(2));
            rig.Anns.Add(new Ann { N = 3 });
            var held = new TaskCompletionSource<bool>();
            lock (rig.PopupLateGates) rig.PopupLateGates.Enqueue(held);
            var old = krtu.Announcements.GetPopupAsync();
            await Tick(40);
            // The older read was answered with three pages; they are withdrawn before a newer read.
            rig.Anns.Clear();
            rig.Unread = 0;
            Assert.That((await krtu.Announcements.GetPopupAsync()).Pages, Is.Empty);
            held.TrySetResult(true);
            Assert.That((await old).Pages, Is.Empty);
            var other = new Rig();
            var otherKrtu = await other.Start();
            Assert.That((await otherKrtu.Announcements.GetPopupAsync()).Pages.Count, Is.EqualTo(2));
            await krtu.ShutdownAsync();
            await otherKrtu.ShutdownAsync();
        }

        [Test]
        public async Task ASectionPressWhosePlayerWentBackToTheListOpensNothing_AStaleSectionIsStaleNoMoreAfterAReadThatCame_ControlThePlayerStillOnItGetsTheAction()
        {
            async Task<AnnouncementAction?> Run(bool leave)
            {
                var rig = new Rig();
                var krtu = await rig.Start();
                var screen = krtu.Announcements.OpenInbox((await krtu.Announcements.GetInboxAsync()).Items.Cast<AnnouncementItem>().ToList());
                await Tick(80);
                screen.Show(Id(1));
                var held = new TaskCompletionSource<bool>();
                lock (rig.CheckLateGates) rig.CheckLateGates.Enqueue(held);
                var press = screen.PressAsync(Id(1));
                await Tick(40);
                if (leave) screen.Show(null);
                held.TrySetResult(true);
                var action = await press;
                await krtu.ShutdownAsync();
                return action;
            }
            Assert.That((await Run(false))?.Target, Is.EqualTo("https://example.com/a"));
            Assert.That(await Run(true), Is.Null);

            var second = new Rig();
            var krtu2 = await second.Start();
            var stale = krtu2.Announcements.OpenInbox((await krtu2.Announcements.GetInboxAsync()).Items.Cast<AnnouncementItem>().ToList(), true);
            Assert.That(stale.Stale, Is.True);
            krtu2.Announcements.Foreground();
            await Tick(120);
            Assert.That(stale.Stale, Is.False);
            Assert.That(krtu2.Announcements.OpenInbox((await krtu2.Announcements.GetInboxAsync()).Items.Cast<AnnouncementItem>().ToList()).Stale, Is.False);
            stale.Dispose();
            await krtu2.ShutdownAsync();
        }

        [Test]
        public void TheAnnouncementTextsAreInTheEnglishSet_AGamesOwnSentenceWins()
        {
            var texts = new UiTexts();
            foreach (var key in new[] { "ann.title", "ann.close", "ann.previous", "ann.next", "ann.back", "ann.page", "ann.stale", "ann.gone", "ann.empty", "ann.unread" })
                Assert.That(texts.Has(key), Is.True, key);
            Assert.That(texts.Get("ann.stale"), Is.EqualTo("May be out of date"));
            Assert.That(texts.Get("ann.page", ("n", "2"), ("total", "5")), Is.EqualTo("2 of 5"));
            Assert.That(new UiTexts(new Dictionary<string, string> { ["ann.empty"] = "Duyuru yok" }).Get("ann.empty"), Is.EqualTo("Duyuru yok"));
        }
        [Test]
        public async Task AnEventTheServerRefusesWithAnErrorOfItsOwnDoesNotBlockTheOnesBehindIt_AndIsGivenUpOnlyAfterTheServerKeptTakingOthers_ControlADownServerGivesNothingUp()
        {
            var rig = new Rig();
            var krtu = await rig.Start();
            var popup = await krtu.Announcements.GetPopupAsync();
            rig.Server.Offline.Add("/v1/me/announcements/events");
            var screen = krtu.Announcements.OpenWindow(popup.Pages);
            screen.Show(Id(1));
            screen.Show(Id(2));
            screen.Close();
            // The two pages seen and closed: four events, written in the background.
            for (var i = 0; i < 500 && await krtu.Announcements.WaitingAsync() < 4; i++) await Tick(10);
            await Tick(100);
            rig.Server.Offline.Remove("/v1/me/announcements/events");
            var total = await krtu.Announcements.WaitingAsync();
            var queued = new List<string>();
            foreach (var key in (await rig.Store.KeysAsync("krtu:buried.test.native:announcements:")).Where(k => k.Contains(":q:")))
            {
                var entry = JObject.Parse((await rig.Store.GetAsync(key))!);
                queued.Add($"{entry["type"]}:{entry["id"]}");
            }
            Assert.That(total, Is.GreaterThanOrEqualTo(4));
            var take = rig.Server.RouteFor("POST", "/v1/me/announcements/events");
            var down = true;
            rig.Server.OnAsync("POST", "/v1/me/announcements/events", async call => down || ((JArray)call.Json!["events"]!).Any(e => (string?)e["id"] == Id(1))
                ? new Reply { Status = 500, Json = new JObject { ["error"] = new JObject { ["code"] = "internal_error", ["message"] = "x" } } }
                : await take(call));
            for (var i = 0; i < 14; i++) await krtu.Announcements.FlushAsync();
            Assert.That(await krtu.Announcements.WaitingAsync(), Is.EqualTo(total), "a server that is down: nothing given up, however often");
            down = false;
            for (var i = 0; i < 20; i++) await krtu.Announcements.FlushAsync();
            // A refused event is given up when the server takes another one first and then refuses it again: here is another one.
            await krtu.Announcements.MarkSeenAsync(Id(2), AnnouncementSurfaces.Inbox);
            for (var i = 0; i < 3; i++) await krtu.Announcements.FlushAsync();
            Assert.That(rig.Sent.SelectMany(b => (JArray)b["events"]!).Any(), Is.True, $"the other announcement's events went; the queue held {string.Join(" ", queued)}");
            Assert.That(rig.Sent.SelectMany(b => (JArray)b["events"]!).All(e => (string?)e["id"] != Id(1)), Is.True, "none of the refused announcement's events was taken");
            Assert.That(await krtu.Announcements.WaitingAsync(), Is.EqualTo(0), "the refused ones were given up once the server kept taking others");
            await krtu.ShutdownAsync();
        }

    }
}
