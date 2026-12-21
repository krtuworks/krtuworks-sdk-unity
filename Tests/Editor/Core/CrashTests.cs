#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Krtuworks.Internal;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace Krtuworks.Tests
{
    /// <summary>Crash reports (krtuworks-sdk-js/test/crashes.test.ts), and the hang watch and Windows dumps of the Unity package.</summary>
    public class CrashTests
    {
        const string Terms = "TERMS:v1 PRIVACY:v2";
        const string Player = "pw_guest_aaaaaaaaaaaa";
        static readonly byte[] Jpeg = { 0xff, 0xd8, 0xff, 0xe0, 1, 2, 3, 4 };

        // ── Stacks ───────────────────────────────────────────────────────────

        [Test]
        public void AUnityStackIsReadTopFirst_TheGamesOwnCodeIsMarked_LinesThatNameNoPlaceHaveNoFile()
        {
            var stack = string.Join("\n",
                "UnityEngine.Debug:LogError (object)",
                "Game.Player:Dig (int) (at Assets/Scripts/Player.cs:42)",
                "Game.World/<Tick>d__3:MoveNext () (at Assets/Scripts/World.cs:10)",
                "UnityEngine.SetupCoroutine:InvokeMoveNext (System.Collections.IEnumerator,intptr)",
                "Native:Bar () (at <filename unknown>:0)",
                "Dig:Run()",
                "");
            var frames = CrashStacks.Parse(stack);
            Assert.That(frames.Select(f => f.Function), Is.EqualTo(new[]
            {
                "UnityEngine.Debug.LogError", "Game.Player.Dig", "Game.World/<Tick>d__3.MoveNext", "UnityEngine.SetupCoroutine.InvokeMoveNext", "Native.Bar", "Dig.Run",
            }));
            Assert.That(frames.Select(f => f.InApp), Is.EqualTo(new bool?[] { false, true, true, false, true, true }));
            Assert.That(frames[1].File, Is.EqualTo("Assets/Scripts/Player.cs"));
            Assert.That(frames[1].Line, Is.EqualTo(42));
            Assert.That(frames[2].File, Is.EqualTo("Assets/Scripts/World.cs"));
            Assert.That(frames[2].Line, Is.EqualTo(10));
            Assert.That(frames[0].File, Is.Null);
            Assert.That(frames[0].Line, Is.Null);
            Assert.That(frames[4].File, Is.Null, "an unknown file is no file");
            Assert.That(frames[4].Line, Is.Null);
            Assert.That(CrashStacks.Parse(null), Is.Empty);
        }

        [Test]
        public void ADotnetStackIsReadTopFirst_MonoAndCoreFormsAndFramesWithoutALocation()
        {
            var stack = string.Join("\n",
                "System.InvalidOperationException: door stuck (code 3)",
                "  at Game.Player.Dig (System.Int32 depth) [0x00012] in /build/Assets/Scripts/Player.cs:42",
                "  at Game.Player.Update () [0x00001] in <5f3a0b>:0",
                "  at X.Y.Z () ",
                "  at System.Threading.Tasks.Task.Run (System.Action a) [0x0] in <abc>:0",
                "  at Game.Program.Main(String[] args) in C:\\src\\Program.cs:line 7",
                "--- End of inner exception stack trace ---");
            var frames = CrashStacks.Parse(stack);
            Assert.That(frames.Select(f => f.Function), Is.EqualTo(new[] { "Game.Player.Dig", "Game.Player.Update", "X.Y.Z", "System.Threading.Tasks.Task.Run", "Game.Program.Main" }));
            Assert.That(frames.Select(f => f.InApp), Is.EqualTo(new bool?[] { true, true, true, false, true }));
            Assert.That(frames[0].File, Is.EqualTo("/build/Assets/Scripts/Player.cs"));
            Assert.That(frames[0].Line, Is.EqualTo(42));
            Assert.That(frames[1].File, Is.Null);
            Assert.That(frames[1].Line, Is.Null);
            Assert.That(frames[2].File, Is.Null);
            Assert.That(frames[2].Line, Is.Null);
            Assert.That(frames[4].File, Is.EqualTo(@"C:\src\Program.cs"));
            Assert.That(frames[4].Line, Is.EqualTo(7));
            // the same method reads the same in either format: grouping does not depend on who printed the stack
            Assert.That(CrashStacks.Parse("Game.Player:Dig (int) (at Assets/Scripts/Player.cs:42)")[0].Function, Is.EqualTo(frames[0].Function));
        }

        [Test]
        public void TheEnginesAndTheFrameworksCodeIsNotTheGames_ControlTheGamesOwnNamespaceIs()
        {
            foreach (var fn in new[] { "UnityEngine.Object.Instantiate", "UnityEditor.Menu.Do", "System.Linq.Enumerable.First", "Mono.Security.X", "Microsoft.Extensions.Y", "Unity.Collections.Z", "Krtuworks.Internal.Api.PlayerAsync", "Krtuworks.Unity.KrtuworksRunner.Update", "Krtuworks.KrtuworksClient.FlushAsync" })
                Assert.That(CrashStacks.IsApp(fn, null), Is.False, fn);
            foreach (var fn in new[] { "Game.Player.Dig", "Player.Dig", "Systems.Physics.Step", "MyUnityEngine.X" })
                Assert.That(CrashStacks.IsApp(fn, null), Is.True, fn);
            Assert.That(CrashStacks.IsApp("Game.Player.Dig", "/Library/PackageCache/com.krtuworks.sdk@1.0/Runtime/Core/Api.cs"), Is.False, "the SDK's own files");
        }

        [Test]
        public void AThrownExceptionNamesItsTypeMessageAndFrames_AnExceptionLoggedByUnityNamesThemToo_ControlOneThatNamesNoType()
        {
            Exception thrown;
            try { throw new RangeException("too far"); }
            catch (Exception e) { thrown = e; }
            var d = CrashStacks.Describe(thrown);
            Assert.That((d.ExceptionType, d.Message), Is.EqualTo(("Krtuworks.Tests.CrashTests+RangeException", "too far")));
            Assert.That(d.Frames[0].Function, Does.Contain("AThrownExceptionNamesItsType"));
            Assert.That(d.Frames[0].InApp, Is.True);

            var logged = CrashStacks.FromLog("InvalidOperationException: door stuck\nbecause", "Game.Player:Dig (int) (at Assets/Scripts/Player.cs:42)\n");
            Assert.That((logged.ExceptionType, logged.Message), Is.EqualTo(("InvalidOperationException", "door stuck\nbecause")));
            Assert.That(logged.Frames.Single().Function, Is.EqualTo("Game.Player.Dig"));
            var odd = CrashStacks.FromLog("something odd happened", "");
            Assert.That((odd.ExceptionType, odd.Message), Is.EqualTo(((string?)null, "something odd happened")));
        }

        sealed class RangeException : Exception
        {
            public RangeException(string message) : base(message) { }
        }

        // ── The body ─────────────────────────────────────────────────────────

        static Resolved Opts() => Resolved.From(new FakeServer().Options(extra: o => o.Device = new DeviceInfo { Os = "Windows", Model = "PC" }));

        static CrashBodyInput Input(bool statsOn) => new CrashBodyInput
        {
            ReportId = "0193a2b4-1c2d-4e3f-8a9b-0c1d2e3f4a5b",
            Kind = "EXCEPTION",
            Handled = false,
            ExceptionType = "System.InvalidOperationException",
            Message = "door stuck",
            Frames = new List<CrashFrame> { new CrashFrame { Function = "Game.Player.Dig", File = "Assets/Scripts/Player.cs", Line = 42, InApp = true } },
            Opts = Opts(),
            SessionId = "ses_aaaaaaaaaaaaaaaaaaaa",
            OccurredAt = "2026-12-01T10:00:00.000Z",
            UsedMb = 100,
            AvailableMb = 900,
            LowMemory = false,
            StatsOn = statsOn,
            Level = "forest/1",
            Position = new EventPosition { Area = "forest", X = 1, Y = 2 },
            Breadcrumbs = new List<JObject> { new JObject { ["at"] = "2026-12-01T09:59:00.000Z", ["type"] = "screen_view" } },
            Log = "a line",
        };

        [Test]
        public void TheCrashItselfAlwaysGoes_WhatThePlayerDidAndWhereOnlyWhileTheirStatisticsAreOn_ControlOnTheyGo()
        {
            var off = CrashBody.Make(Input(false));
            foreach (var key in new[] { "exceptionType", "message", "frames", "device", "memory", "build", "platform", "sessionId" }) Assert.That(off.ContainsKey(key), Is.True, key);
            foreach (var key in new[] { "level", "position", "breadcrumbs", "log" }) Assert.That(off.ContainsKey(key), Is.False, key);
            var on = CrashBody.Make(Input(true));
            Assert.That((string?)on["level"], Is.EqualTo("forest/1"));
            Assert.That(JToken.DeepEquals(on["position"], JObject.Parse("{\"area\":\"forest\",\"x\":1.0,\"y\":2.0}")), Is.True, on["position"]!.ToString());
            Assert.That(((JArray)on["breadcrumbs"]!).Count, Is.EqualTo(1));
            Assert.That((string?)on["log"], Is.EqualTo("a line"));
            Assert.That(JToken.DeepEquals(off["frames"], JArray.Parse("[{\"function\":\"Game.Player.Dig\",\"file\":\"Assets/Scripts/Player.cs\",\"line\":42,\"inApp\":true}]")), Is.True, off["frames"]!.ToString());
        }

        [Test]
        public void AReportFitsTheServer_TheNewestCrumbsAndLogLinesTheTopFrames_AnExceptionNamingNothingStillSaysSomething()
        {
            var input = Input(true);
            input.Breadcrumbs = Enumerable.Range(0, 300).Select(i => new JObject { ["at"] = "x", ["type"] = "t", ["data"] = new JObject { ["text"] = new string('界', 300), ["i"] = i } }).ToList();
            input.Frames = Enumerable.Range(0, 400).Select(i => new CrashFrame { Function = $"f{i}".PadRight(400, 'x'), File = "a.cs", Line = i }).ToList();
            input.Log = string.Join("\n", Enumerable.Range(0, 5000).Select(i => $"line {i} 界界界界"));
            var big = CrashBody.Make(input);
            int Bytes(JToken t) => Encoding.UTF8.GetByteCount(t.ToString(Newtonsoft.Json.Formatting.None));
            var crumbs = (JArray)big["breadcrumbs"]!;
            Assert.That(crumbs.Count, Is.LessThanOrEqualTo(100));
            Assert.That(Bytes(crumbs), Is.LessThanOrEqualTo(60_000));
            Assert.That((int)crumbs.Last!["data"]!["i"]!, Is.EqualTo(299), "the newest stays");
            var frames = (JArray)big["frames"]!;
            Assert.That(Bytes(frames), Is.LessThanOrEqualTo(80_000));
            Assert.That((int)frames[0]["line"]!, Is.EqualTo(0), "the top stays");
            var log = (string)big["log"]!;
            Assert.That(Encoding.UTF8.GetByteCount(log), Is.LessThanOrEqualTo(60_000));
            Assert.That(log, Does.EndWith("line 4999 界界界界"));
            Assert.That(Bytes(big), Is.LessThan(256 * 1024));

            var nothing = Input(true);
            nothing.ExceptionType = null;
            nothing.Message = null;
            nothing.Frames = new List<CrashFrame>();
            Assert.That((string?)CrashBody.Make(nothing)["message"], Is.EqualTo("Unknown error"));
            nothing.Kind = "HANG";
            Assert.That(CrashBody.Make(nothing).ContainsKey("message"), Is.False, "a hang needs none");
        }

        // ── Fixed ────────────────────────────────────────────────────────────

        static CrashIssueView Issue(string id, string status) =>
            new CrashIssueView { Id = id, Title = "t", Status = status, FixedIn = status == "RESOLVED" ? "1.1.0" : null, LastReportedAt = "2026-12-01T00:00:00Z" };

        [Test]
        public void AFixIsToldOnce_TheFirstLookOfAPlayerOnThisDeviceTellsNothingItAlreadyHad_ControlALaterFixIsTold()
        {
            var first = CrashFixedNotes.NewlyFixed(new List<CrashIssueView> { Issue("a", "RESOLVED"), Issue("b", "NEW") }, null);
            Assert.That(first.Fixed, Is.Empty);
            var second = CrashFixedNotes.NewlyFixed(new List<CrashIssueView> { Issue("a", "RESOLVED"), Issue("b", "RESOLVED") }, first.State);
            Assert.That(second.Fixed.Select(i => i.Id), Is.EqualTo(new[] { "b" }));
            Assert.That(CrashFixedNotes.NewlyFixed(new List<CrashIssueView> { Issue("b", "RESOLVED") }, second.State).Fixed, Is.Empty);
        }

        // ── Launches ─────────────────────────────────────────────────────────

        static Launch Marker(string id, long startedAt, long beatAt, bool foreground, bool lowMemory = false, string owner = PlayerData.Anonymous) => new Launch
        {
            Id = id, Owner = owner, Build = "1.0.0", StartedAt = startedAt, BeatAt = beatAt, Foreground = foreground, LowMemory = lowMemory, UsedMb = lowMemory ? 100 : (int?)null, AvailableMb = lowMemory ? 5 : (int?)null,
        };

        [Test]
        public void EarlierLaunches_OneStillBeatingIsAlive_OneGoneInTheBackgroundIsNoCrash_OneGoneInFrontIs_OutOfMemoryOnlyWithTheWarning_TwoEarlyEndsInARowAreALoop()
        {
            const long now = 10_000_000;
            var j = CrashLaunches.Judge(new[]
            {
                Marker("alive", now - 60_000, now - 5_000, true),
                Marker("back", now - 600_000, now - 500_000, false),
                Marker("front", now - 400_000, now - 300_000, true),
                Marker("oom", now - 200_000, now - 100_000, true, true),
            }, now, new long[0]);
            Assert.That(j.Dead.Select(l => l.Id), Is.EqualTo(new[] { "back", "front", "oom" }));
            Assert.That(j.Crashed.Select(l => l.Id), Is.EqualTo(new[] { "front", "oom" }));
            Assert.That(j.Oom.Select(l => l.Id), Is.EqualTo(new[] { "oom" }), "the dead one without a warning is told, not reported");
            Assert.That(j.CrashLoop, Is.False, "they ran past their first seconds");
            var early = CrashLaunches.Judge(new[] { Marker("e2", now - 100_000, now - 90_000, true) }, now, new[] { now - 200_000 });
            Assert.That(early.CrashLoop, Is.True);
            // Control: a long launch between the early ends breaks the loop; old ends fall out of the window.
            Assert.That(CrashLaunches.Judge(new[] { Marker("long", now - 900_000, now - 100_000, true) }, now, new[] { now - 200_000 }).CrashLoop, Is.False);
            Assert.That(CrashLaunches.Judge(new[] { Marker("e3", now - 100_000, now - 90_000, true) }, now, new[] { now - 3_600_000 }).CrashLoop, Is.False);
            // Control: a launch that was a background one never counts, however early.
            Assert.That(CrashLaunches.Judge(new[] { Marker("bg", now - 100_000, now - 90_000, false) }, now, new[] { now - 200_000 }).CrashLoop, Is.False);
        }

        // ── With a fake server ───────────────────────────────────────────────

        sealed class Kept
        {
            internal string Id = "";
            internal JObject Body = new JObject();
            internal string? Screenshot;
            internal int? Replay;
            internal int Dump = -1;
            internal string? DumpType;
        }

        static void CrashRoutes(FakeServer server, Dictionary<string, Kept> kept, CrashWants wants, JObject? crash = null, Func<Reply?>? answer = null, Func<FakeCall, Reply?>? file = null)
        {
            server.On("GET", "/v1/apps/buried/config", _ =>
            {
                var settings = new JObject { ["media"] = true, ["framesPerSecond"] = 2, ["hangSeconds"] = 5 };
                if (crash != null) settings.Merge(crash);
                var reply = FakeServer.Ok(new JObject
                {
                    ["appId"] = "app_x", ["environment"] = "TEST", ["platform"] = "WINDOWS", ["version"] = "1.0", ["config"] = new JObject(), ["switches"] = new JArray(),
                    ["crash"] = settings, ["serverTime"] = Clock.IsoNow(),
                });
                reply.Headers["etag"] = "\"v1\"";
                return reply;
            });
            server.On("GET", "/v1/me/telemetry-opt-out", _ => FakeServer.Ok(new JObject { ["optedOut"] = false, ["updatedAt"] = null }));
            server.AcceptEvents(new List<JObject>());
            var seq = 0;
            server.On("POST", "/v1/me/crashes", call =>
            {
                var forced = answer?.Invoke();
                if (forced != null) return forced;
                var reportId = (string)call.Json!["reportId"]!;
                lock (kept)
                {
                    var known = kept.TryGetValue(reportId, out var k);
                    if (!known)
                    {
                        seq += 1;
                        k = new Kept { Id = $"crr_{seq.ToString().PadLeft(20, 'a')}", Body = call.Json };
                        kept[reportId] = k;
                    }
                    var native = (string?)call.Json["kind"] == "NATIVE";
                    return new Reply
                    {
                        Status = known ? 200 : 201,
                        Json = new JObject
                        {
                            ["created"] = !known,
                            ["report"] = new JObject
                            {
                                ["id"] = k!.Id,
                                ["wants"] = new JObject { ["screenshot"] = wants.Screenshot, ["replay"] = wants.Replay, ["dump"] = native && wants.Dump },
                            },
                        },
                    };
                }
            });
            server.OnPrefix("PUT", "/v1/me/crashes/", call =>
            {
                var forced = file?.Invoke(call);
                if (forced != null) return forced;
                lock (kept)
                {
                    var k = kept.Values.First(x => call.Path.Contains(x.Id));
                    if (call.Path.EndsWith("/screenshot")) k.Screenshot = call.Header("content-type");
                    else if (call.Path.EndsWith("/dump"))
                    {
                        k.Dump = call.Raw.Length;
                        k.DumpType = call.Header("content-type");
                    }
                    else k.Replay = ((JArray)call.Json!["frames"]!).Count;
                    return FakeServer.Ok(new JObject { ["reportId"] = k.Id });
                }
            });
        }

        sealed class FakeCapture : ICrashCapture
        {
            internal int Shots;
            internal int Frames;
            /// <summary>Runs once while the engine is still to draw the picture: a player change before the end of the frame.</summary>
            internal Action? WhileTaking;
            /// <summary>The engine cannot draw the picture.</summary>
            internal bool FailShots;
            void Taking()
            {
                var hook = WhileTaking;
                WhileTaking = null;
                hook?.Invoke();
            }
            public Task<byte[]?> ScreenshotAsync()
            {
                Shots += 1;
                Taking();
                if (FailShots) throw new InvalidOperationException("the engine cannot draw it");
                return Task.FromResult<byte[]?>(Jpeg);
            }
            public Task<byte[]?> FrameAsync()
            {
                Frames += 1;
                Taking();
                return Task.FromResult<byte[]?>(Jpeg);
            }
        }

        static async Task<KrtuworksClient> Started(FakeServer server, MemoryStore? store = null, Action<KrtuworksOptions>? extra = null)
        {
            server.GuestRoutes();
            var krtu = await KrtuworksClient.InitializeAsync(server.Options(store, extra: extra));
            await krtu.RefreshConfigAsync();
            await krtu.SignInAsGuestAsync("2000-01-01", Terms);
            await krtu.ReadyAsync();
            return krtu;
        }

        [Test]
        public async Task ACrashReportTheServerRefusesWithAnErrorOfItsOwnDoesNotBlockTheOnesBehindIt_AndIsGivenUpOnlyAfterTheServerKeptTakingOthers_ControlADownServerGivesNothingUp()
        {
            var server = new FakeServer();
            var kept = new Dictionary<string, Kept>();
            CrashRoutes(server, kept, new CrashWants());
            var take = server.RouteFor("POST", "/v1/me/crashes");
            var down = true;
            server.OnAsync("POST", "/v1/me/crashes", async call => down || (string?)call.Json!["message"] == "poison"
                ? new Reply { Status = 500, Json = new JObject { ["error"] = new JObject { ["code"] = "internal_error", ["message"] = "x" } } }
                : await take(call));
            var krtu = await Started(server, extra: FakeServer.NoTicks);
            try
            {
                down = true;
                foreach (var message in new[] { "poison", "first", "second" }) await krtu.ReportCrashAsync(Thrown(message));
                for (var i = 0; i < 8; i++)
                {
                    await krtu.OnlineAsync();
                }
                Assert.That((await krtu.WaitingAsync()).CrashReports, Is.EqualTo(3), "a server that is down: nothing given up, however often");
                down = false;
                var behind = await krtu.OnlineAsync();
                Assert.That(behind.Crashes.Sent, Is.EqualTo(2), "the two behind the refused one went");
                Assert.That((await krtu.WaitingAsync()).CrashReports, Is.EqualTo(1));
                var last = await krtu.OnlineAsync();
                Assert.That(last.Crashes.Dropped.Select(d => (d.Code, d.Part)), Is.EqualTo(new[] { ("internal_error", "report") }), "refused again after the server took others: given up");
                Assert.That((await krtu.WaitingAsync()).CrashReports, Is.EqualTo(0));
            }
            finally
            {
                await krtu.ShutdownAsync();
            }
        }

        [Test]
        public async Task ARelaunchWithin30SecondsOfACrashIsToldOfItLaterInTheSameRun_MarkedLate_AndItsReportIsMadeThen_ControlOneJudgedAtTheStartIsNotLate()
        {
            var store = new MemoryStore();
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            // Seen alive 28 s ago: still looks alive when this launch starts, and is over 3 s into it.
            await Seed(store, Marker("fresh", now - 60_000, now - 28_000, true, true));
            // Control: gone for good long ago, judged at the start.
            await Seed(store, Marker("long-gone", now - 900_000, now - 800_000, true, false));
            var server = new FakeServer();
            var kept = new Dictionary<string, Kept>();
            CrashRoutes(server, kept, new CrashWants());
            var krtu = await Started(server, store);
            try
            {
                var told = new List<CrashedLastTime>();
                krtu.CrashedLate += told.Add;
                var first = krtu.CrashedLastTime!;
                Assert.That(first.Late, Is.False, "the one judged at the start is not late");
                Assert.That(kept.Count, Is.EqualTo(0));
                var until = DateTime.UtcNow.AddSeconds(15);
                while (told.Count == 0 && DateTime.UtcNow < until) await Task.Delay(100);
                Assert.That(told.Count, Is.EqualTo(1), "told once, some seconds into the run");
                Assert.That(told[0].Late, Is.True);
                Assert.That(told[0].ReportId, Is.Not.Null, "the late one was reported");
                Assert.That(krtu.CrashedLastTime, Is.SameAs(first), "what the start knew stays what the property says");
                await krtu.FlushAsync();
                Assert.That(kept.Values.Single().Body["kind"]!.ToString(), Is.EqualTo("OOM"));
                Assert.That(await store.KeysAsync(Key("launch:fresh")), Is.Empty, "judged once");
            }
            finally
            {
                await krtu.ShutdownAsync();
            }
            var again = await Started(new FakeServer().WithCrashRoutes(), store);
            try
            {
                Assert.That(again.CrashedLastTime, Is.Null);
            }
            finally
            {
                await again.ShutdownAsync();
            }
        }

        static string Key(string suffix) => $"krtu:buried.test.native:{suffix}";

        static InvalidOperationException Thrown(string message)
        {
            try { throw new InvalidOperationException(message); }
            catch (InvalidOperationException e) { return e; }
        }

        [Test]
        public async Task ACrashWaitsOnTheDeviceAndGoes_ALostAnswerSendsTheSameReportAgain_TheSameCrashWithinAMinuteIsOneReport_ControlAnotherCrashGoes()
        {
            var server = new FakeServer();
            var kept = new Dictionary<string, Kept>();
            CrashRoutes(server, kept, new CrashWants());
            var krtu = await Started(server);
            try
            {
                krtu.Track("screen_view", new { screen = "menu" });
                krtu.Log("loaded save 3");
                var made = await krtu.ReportCrashAsync(Thrown("door stuck"));
                Assert.That(made, Is.Not.Null);
                Assert.That(await krtu.ReportCrashAsync(Thrown("door stuck")), Is.Null, "the same crash again");
                Assert.That(await krtu.ReportCrashAsync(new RangeException("other")), Is.Not.Null, "another crash");
                Assert.That((await krtu.WaitingAsync()).CrashReports, Is.EqualTo(2));
                // Injected: the server keeps the first report, its answer is lost on the way.
                server.Offline.Add("/v1/me/crashes");
                var lost = await krtu.FlushAsync();
                Assert.That(lost.Crashes.StoppedBy, Is.EqualTo("network_error"));
                server.Offline.Remove("/v1/me/crashes");
                var sent = await krtu.OnlineAsync();
                Assert.That(sent.Crashes.Sent, Is.EqualTo(2));
                var posted = server.Calls.Where(c => c.Method == "POST" && c.Path == "/v1/me/crashes").Select(c => c.Json!).ToList();
                Assert.That(JToken.DeepEquals(posted[1], posted[0]), Is.True, "the lost one went again exactly as made");
                var first = kept[made!].Body;
                Assert.That((bool)first["handled"]!, Is.True);
                Assert.That((string?)first["exceptionType"], Is.EqualTo("System.InvalidOperationException"));
                Assert.That((string?)first["breadcrumbs"]![0]!["type"], Is.EqualTo("screen_view"), "statistics are on: the last events go");
                StringAssert.EndsWith("loaded save 3", (string)first["log"]!);
                Assert.That((await krtu.WaitingAsync()).CrashReports, Is.EqualTo(0));
            }
            finally
            {
                await krtu.ShutdownAsync();
            }
        }

        [Test]
        public async Task ThePictureAndTheFramesGoOnlyWhenTheReportAsksForThem_ControlAskedTheyGo_AndOnlyWhileStatisticsAreOn()
        {
            foreach (var asked in new[] { true, false })
            {
                var server = new FakeServer();
                var kept = new Dictionary<string, Kept>();
                CrashRoutes(server, kept, new CrashWants { Screenshot = asked, Replay = asked });
                var capture = new FakeCapture();
                var krtu = await Started(server, extra: o => o.CrashCapture = capture);
                try
                {
                    await Task.Delay(1300);
                    var made = await krtu.ReportCrashAsync(new Exception("with pictures"));
                    await krtu.FlushAsync();
                    var k = kept[made!];
                    if (asked)
                    {
                        Assert.That(k.Screenshot, Is.EqualTo("image/jpeg"));
                        Assert.That(k.Replay, Is.Not.Null.And.GreaterThanOrEqualTo(1), "the frames before the crash");
                    }
                    else
                    {
                        Assert.That(k.Screenshot, Is.Null);
                        Assert.That(k.Replay, Is.Null);
                        Assert.That(server.Calls.Count(c => c.Method == "PUT"), Is.EqualTo(0));
                    }
                }
                finally
                {
                    await krtu.ShutdownAsync();
                }
            }
            // Statistics off: no frames are taken and the crash goes without what the player did.
            var quiet = new FakeServer();
            var keptQuiet = new Dictionary<string, Kept>();
            CrashRoutes(quiet, keptQuiet, new CrashWants { Screenshot = true, Replay = true });
            quiet.On("PUT", "/v1/me/telemetry-opt-out", _ => FakeServer.Ok(new JObject { ["optedOut"] = true }));
            var silent = new FakeCapture();
            var krtuQuiet = await Started(quiet, extra: o => o.CrashCapture = silent);
            try
            {
                await krtuQuiet.SetTelemetryOptOutAsync(true);
                var before = silent.Frames;
                krtuQuiet.Track("screen_view", new { screen = "menu" });
                await Task.Delay(1300);
                Assert.That(silent.Frames, Is.EqualTo(before), "no frames while the player's statistics are off");
                var made = await krtuQuiet.ReportCrashAsync(new Exception("quiet"));
                await krtuQuiet.FlushAsync();
                var k = keptQuiet[made!];
                Assert.That(k.Body.ContainsKey("breadcrumbs") || k.Body.ContainsKey("level") || k.Body.ContainsKey("log"), Is.False);
                Assert.That(k.Screenshot, Is.Null, "nothing kept to send even if asked");
                Assert.That(k.Replay, Is.Null);
                Assert.That(silent.Shots, Is.EqualTo(0));
            }
            finally
            {
                await krtuQuiet.ShutdownAsync();
            }
        }

        [Test]
        public async Task TheCrashReportsModuleOffMakesNothing_ControlOnItDoes_AReportRefusedForGoodIsDropped_OneThatCannotGoNowWaits()
        {
            var server = new FakeServer();
            var kept = new Dictionary<string, Kept>();
            Reply? refuse = null;
            CrashRoutes(server, kept, new CrashWants(), answer: () => refuse);
            var krtu = await Started(server);
            try
            {
                var etag = 1;
                server.On("GET", "/v1/apps/buried/config", _ =>
                {
                    etag += 1;
                    var reply = FakeServer.Ok(new JObject
                    {
                        ["appId"] = "app_x", ["environment"] = "TEST", ["platform"] = "WINDOWS", ["version"] = $"{etag}.0",
                        ["config"] = new JObject { ["modules"] = new JObject { ["crashReports"] = false } }, ["switches"] = new JArray(), ["serverTime"] = Clock.IsoNow(),
                    });
                    reply.Headers["etag"] = $"\"v{etag}\"";
                    return reply;
                });
                await krtu.RefreshConfigAsync();
                Assert.That(await krtu.ReportCrashAsync(new Exception("off")), Is.Null);
                Assert.That((await krtu.WaitingAsync()).CrashReports, Is.EqualTo(0));
                server.On("GET", "/v1/apps/buried/config", _ =>
                {
                    etag += 1;
                    var reply = FakeServer.Ok(new JObject { ["appId"] = "app_x", ["environment"] = "TEST", ["platform"] = "WINDOWS", ["version"] = $"{etag}.0", ["config"] = new JObject(), ["switches"] = new JArray(), ["serverTime"] = Clock.IsoNow() });
                    reply.Headers["etag"] = $"\"v{etag}\"";
                    return reply;
                });
                await krtu.RefreshConfigAsync();
                Assert.That(await krtu.ReportCrashAsync(new Exception("waits")), Is.Not.Null, "control: on, it is made");
                refuse = new Reply { Status = 503, Json = new JObject { ["error"] = new JObject { ["code"] = "unavailable", ["message"] = "x" } } };
                var waits = await krtu.FlushAsync();
                Assert.That(waits.Crashes.StoppedBy, Is.EqualTo("unavailable"));
                Assert.That((await krtu.WaitingAsync()).CrashReports, Is.EqualTo(1), "a busy server keeps it");
                refuse = new Reply { Status = 403, Json = new JObject { ["error"] = new JObject { ["code"] = "module_disabled", ["message"] = "off for now" } } };
                var later = await krtu.OnlineAsync();
                Assert.That(later.Crashes.StoppedBy, Is.EqualTo("module_disabled"));
                Assert.That((await krtu.WaitingAsync()).CrashReports, Is.EqualTo(1), "a refusal that can lift keeps it");
                refuse = new Reply { Status = 400, Json = new JObject { ["error"] = new JObject { ["code"] = "invalid_request", ["message"] = "never" } } };
                var dropped = await krtu.OnlineAsync();
                Assert.That(dropped.Crashes.Dropped.Select(d => (d.Code, d.Part)), Is.EqualTo(new[] { ("invalid_request", "report") }));
                Assert.That((await krtu.WaitingAsync()).CrashReports, Is.EqualTo(0));
            }
            finally
            {
                await krtu.ShutdownAsync();
            }
        }

        static Task Seed(MemoryStore store, Launch launch) => store.SetAsync(Key("launch:" + launch.Id), Json.Write(launch));

        [Test]
        public async Task ALaunchThatEndedInFrontIsToldAtTheNextLaunch_ItIsReportedOnlyWithEvidence_ACleanEndTellsNothing()
        {
            var store = new MemoryStore();
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            // Injected: earlier launches that are over, as this device's store keeps them.
            await Seed(store, Marker("old-oom", now - 400_000, now - 300_000, true, true));
            await Seed(store, Marker("old-back", now - 200_000, now - 100_000, false, true));
            var server = new FakeServer();
            var kept = new Dictionary<string, Kept>();
            CrashRoutes(server, kept, new CrashWants());
            var krtu = await Started(server, store);
            try
            {
                var last = krtu.CrashedLastTime!;
                Assert.That(last, Is.Not.Null);
                Assert.That(last.ReportId, Is.Not.Null);
                Assert.That(last.CrashLoop, Is.False);
                await krtu.FlushAsync();
                var oom = kept.Values.Single().Body;
                Assert.That((string?)oom["kind"], Is.EqualTo("OOM"));
                Assert.That((bool?)oom["fatal"], Is.EqualTo(true));
                Assert.That((bool?)oom["handled"], Is.EqualTo(false));
                Assert.That((bool?)oom["memory"]!["lowMemory"], Is.EqualTo(true));
                Assert.That(kept.Count, Is.EqualTo(1), "the one gone in the background is no crash");
                Assert.That(await store.KeysAsync(Key("launch:old")), Is.Empty, "judged once");
            }
            finally
            {
                await krtu.ShutdownAsync();
            }
            // Control: after a clean end the next launch tells nothing.
            var again = await Started(new FakeServer().WithCrashRoutes(), store);
            try
            {
                Assert.That(again.CrashedLastTime, Is.Null);
            }
            finally
            {
                await again.ShutdownAsync();
            }

            // A launch that ended in front without a warning or a dump is told to the game and not reported; two early ends are a crash loop.
            var plain = new MemoryStore();
            await Seed(plain, Marker("old-1", now - 100_000, now - 90_000, true));
            await plain.SetAsync(Key("crashLoop"), Json.Write(new CrashLoopState { Ends = new List<long> { now - 200_000 } }));
            var server2 = new FakeServer();
            var kept2 = new Dictionary<string, Kept>();
            CrashRoutes(server2, kept2, new CrashWants());
            var told = await Started(server2, plain);
            try
            {
                Assert.That(told.CrashedLastTime, Is.Not.Null);
                Assert.That(told.CrashedLastTime!.ReportId, Is.Null);
                Assert.That(told.CrashedLastTime.CrashLoop, Is.True);
                Assert.That(told.CrashedLastTime.Build, Is.EqualTo("1.0.0"));
                await told.FlushAsync();
                Assert.That(kept2, Is.Empty, "no evidence: nothing to report");
                Assert.That(server2.Count("POST", "/v1/me/crashes"), Is.EqualTo(0));
            }
            finally
            {
                await told.ShutdownAsync();
            }
        }

        [Test]
        public async Task TheLaunchMarkerRecordsTheLowMemoryWarningAndWhetherTheAppIsInFront()
        {
            var store = new MemoryStore();
            var server = new FakeServer();
            CrashRoutes(server, new Dictionary<string, Kept>(), new CrashWants());
            var krtu = await Started(server, store);
            try
            {
                bool expectLow = false;
                bool expectFront = true;
                async Task<Launch> Current()
                {
                    for (var i = 0; i < 100; i += 1)
                    {
                        var marker = await Json.Get<Launch>(store, (await store.KeysAsync(Key("launch:"))).Single());
                        if (marker != null && marker.LowMemory == expectLow && marker.Foreground == expectFront) return marker;
                        await Task.Delay(20);
                    }
                    return (await Json.Get<Launch>(store, (await store.KeysAsync(Key("launch:"))).Single()))!;
                }
                var first = await Current();
                Assert.That((first.LowMemory, first.Foreground, first.Build), Is.EqualTo((false, true, "1.0.0")));
                krtu.NoteLowMemory();
                expectLow = true;
                expectFront = false;
                krtu.SetInFront(false);
                var second = await Current();
                Assert.That((second.LowMemory, second.Foreground), Is.EqualTo((true, false)), "control above: no warning, in front");
            }
            finally
            {
                await krtu.ShutdownAsync();
            }
            Assert.That(await store.KeysAsync(Key("launch:")), Is.Empty, "a clean end removes it");
        }

        [Test]
        public async Task AFixedCrashIsToldOnceToTheGameWhenItLooks_NeverToNoOne()
        {
            var server = new FakeServer();
            CrashRoutes(server, new Dictionary<string, Kept>(), new CrashWants());
            var issues = new List<CrashIssueView> { Issue("crs_a", "NEW") };
            server.On("GET", "/v1/me/crashes", _ => FakeServer.Ok(new JObject { ["issues"] = JArray.FromObject(issues), ["serverTime"] = Clock.IsoNow() }));
            var krtu = await Started(server);
            try
            {
                await krtu.ReportCrashAsync(new Exception("here"));
                var told = new List<string>();
                issues = new List<CrashIssueView> { Issue("crs_a", "RESOLVED") };
                // No listener: the fix waits for the next look.
                await krtu.MyCrashesAsync();
                krtu.CrashFixed += i => told.Add(i.Id);
                await krtu.MyCrashesAsync();
                await krtu.MyCrashesAsync();
                Assert.That(told, Is.EqualTo(new[] { "crs_a" }));
            }
            finally
            {
                await krtu.ShutdownAsync();
            }
        }

        [Test]
        public async Task AFixHandlerThatReportsACrashAndWaitsForItCompletesAndTheFixIsToldOnce()
        {
            var server = new FakeServer();
            CrashRoutes(server, new Dictionary<string, Kept>(), new CrashWants());
            var issues = new List<CrashIssueView> { Issue("crs_a", "NEW") };
            server.On("GET", "/v1/me/crashes", _ => FakeServer.Ok(new JObject { ["issues"] = JArray.FromObject(issues), ["serverTime"] = Clock.IsoNow() }));
            var krtu = await Started(server);
            try
            {
                await krtu.ReportCrashAsync(new Exception("here"));
                var told = new List<string>();
                var completed = new List<bool>();
                krtu.CrashFixed += i =>
                {
                    told.Add(i.Id);
                    // The game's handler waits (with a limit, so a regression fails instead of hanging) for the report API on the thread that tells it.
                    completed.Add(krtu.ReportCrashAsync(new Exception("while told")).Wait(8_000));
                };
                issues = new List<CrashIssueView> { Issue("crs_a", "RESOLVED") };
                var look = krtu.MyCrashesAsync();
                Assert.That(await Task.WhenAny(look, Task.Delay(10_000)), Is.SameAs(look), "a handler that waits for the report API must not wait on the look's own section");
                await look;
                await krtu.MyCrashesAsync();
                Assert.That(told, Is.EqualTo(new[] { "crs_a" }));
                Assert.That(completed, Is.EqualTo(new[] { true }), "the report the handler waited for was made");
            }
            finally
            {
                await krtu.ShutdownAsync();
            }
        }

        [Test]
        public async Task AHangIsReportedWhenTheMainLoopStopsWhileTheAppIsInFront_AtMostOnceAMinute_ControlsAnAppInTheBackgroundOrAFreshLoopIsNoHang()
        {
            var server = new FakeServer();
            var kept = new Dictionary<string, Kept>();
            CrashRoutes(server, kept, new CrashWants());
            var capture = new FakeCapture();
            var krtu = await Started(server, extra: o => o.CrashCapture = capture);
            try
            {
                var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                krtu.StampMainLoop();
                await krtu.CheckHangAsync(now + 1_000);
                Assert.That((await krtu.WaitingAsync()).CrashReports, Is.EqualTo(0), "a loop that stamped a second ago is no hang");
                krtu.SetInFront(false);
                await krtu.CheckHangAsync(now + 20_000);
                Assert.That((await krtu.WaitingAsync()).CrashReports, Is.EqualTo(0), "an app in the background stops its loop on purpose");
                krtu.SetInFront(true);
                krtu.StampMainLoop();
                var stamped = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                await krtu.CheckHangAsync(stamped + 10_000);
                Assert.That((await krtu.WaitingAsync()).CrashReports, Is.EqualTo(1));
                await krtu.CheckHangAsync(stamped + 20_000);
                Assert.That((await krtu.WaitingAsync()).CrashReports, Is.EqualTo(1), "at most one a minute");
                await krtu.CheckHangAsync(stamped + 80_000);
                Assert.That((await krtu.WaitingAsync()).CrashReports, Is.EqualTo(2), "a minute later it is reported again");
                await krtu.FlushAsync();
                var hang = kept.Values.Select(k => k.Body).First();
                Assert.That((string?)hang["kind"], Is.EqualTo("HANG"));
                Assert.That((string?)hang["exceptionType"], Is.EqualTo("Hang"));
                Assert.That((bool?)hang["handled"], Is.EqualTo(true));
                Assert.That((bool?)hang["fatal"], Is.EqualTo(false));
                Assert.That((string)hang["message"]!, Does.StartWith("The main loop stopped for 10"));
                Assert.That(capture.Shots, Is.EqualTo(0), "the loop that would take the picture is the one that stopped");
            }
            finally
            {
                await krtu.ShutdownAsync();
            }
        }

        // ── Native dumps (Windows) ───────────────────────────────────────────

        sealed class FakeDumps : ICrashDumpSource
        {
            internal readonly List<CrashDump> Folders = new List<CrashDump>();
            internal readonly Dictionary<string, byte[]> Files = new Dictionary<string, byte[]>();
            internal readonly List<string> Discarded = new List<string>();
            /// <summary>The player's folder cannot be removed (busy): it stays.</summary>
            internal bool KeepFolders;
            /// <summary>Looking for folders fails (the folder is not readable).</summary>
            internal bool FailFind;

            internal void Add(string id, byte[] data, DateTimeOffset at)
            {
                Folders.Add(new CrashDump { Id = id, At = at, Bytes = data.Length, Head = data.Take(4).ToArray() });
                Files[id] = data;
            }

            public Task<IReadOnlyList<CrashDump>> FindAsync() => FailFind ? throw new IOException("not readable") : Task.FromResult<IReadOnlyList<CrashDump>>(Folders.ToList());
            public Task<byte[]?> ReadAsync(string id) => Task.FromResult(Files.TryGetValue(id, out var d) ? d : null);
            public Task DiscardAsync(string id)
            {
                Discarded.Add(id);
                if (KeepFolders) return Task.CompletedTask;
                Folders.RemoveAll(f => f.Id == id);
                Files.Remove(id);
                return Task.CompletedTask;
            }
        }

        static byte[] Minidump(int size) => Encoding.ASCII.GetBytes("MDMP").Concat(Enumerable.Repeat((byte)7, size - 4)).ToArray();

        [Test]
        public async Task ANativeCrashFolderBecomesANativeReportThenItsDump_ANonMinidumpIsNotSent_AFolderIsNeverReportedTwice()
        {
            var store = new MemoryStore();
            var now = DateTimeOffset.UtcNow;
            // Injected: the launch that died in front, with a build of its own, and what its crash left in the temp folder.
            await Seed(store, new Launch { Id = "dead", Owner = PlayerData.Anonymous, Build = "0.9.0", SessionId = "ses_deadaaaaaaaaaaaaaaa", StartedAt = now.AddMinutes(-20).ToUnixTimeMilliseconds(), BeatAt = now.AddSeconds(-100).ToUnixTimeMilliseconds(), Foreground = true });
            var dumps = new FakeDumps { KeepFolders = true };
            dumps.Add("Crash_2026-12-01_1", Minidump(2048), now.AddSeconds(-95));
            dumps.Add("Crash_2026-12-01_2", Encoding.ASCII.GetBytes("not a dump at all"), now.AddSeconds(-60));
            var server = new FakeServer();
            var kept = new Dictionary<string, Kept>();
            CrashRoutes(server, kept, new CrashWants { Dump = true });
            var krtu = await Started(server, store, o => o.CrashDumps = dumps);
            try
            {
                var last = krtu.CrashedLastTime!;
                Assert.That(last.ReportId, Is.Not.Null, "the launch that died is told with its native report");
                await krtu.FlushAsync();
                var report = kept.Values.Single();
                Assert.That((string?)report.Body["kind"], Is.EqualTo("NATIVE"));
                Assert.That((bool?)report.Body["fatal"], Is.EqualTo(true));
                Assert.That((bool?)report.Body["handled"], Is.EqualTo(false));
                Assert.That(((string?)report.Body["build"], (string?)report.Body["sessionId"]), Is.EqualTo(("0.9.0", "ses_deadaaaaaaaaaaaaaaa")), "the dead launch's own build and session");
                Assert.That(report.Body.ContainsKey("frames"), Is.False, "the server groups it once it has read the dump");
                Assert.That(Math.Abs(DateTimeOffset.Parse((string)report.Body["occurredAt"]!).ToUnixTimeSeconds() - now.AddSeconds(-95).ToUnixTimeSeconds()), Is.LessThanOrEqualTo(1));
                Assert.That((report.Dump, report.DumpType), Is.EqualTo((2048, "application/octet-stream")));
                Assert.That(server.Calls.Count(c => c.Method == "PUT"), Is.EqualTo(1), "control above: the minidump went; the other file did not");
                Assert.That(dumps.Discarded, Is.EquivalentTo(new[] { "Crash_2026-12-01_1", "Crash_2026-12-01_2" }), "a taken dump and a refused file both clear their folder");
                Assert.That((await krtu.WaitingAsync()).CrashReports, Is.EqualTo(0));
            }
            finally
            {
                await krtu.ShutdownAsync();
            }
            // A folder the player's system would not let go is not reported again at the next launch.
            var server2 = new FakeServer();
            var kept2 = new Dictionary<string, Kept>();
            CrashRoutes(server2, kept2, new CrashWants { Dump = true });
            var next = await Started(server2, store, o => o.CrashDumps = dumps);
            try
            {
                await next.FlushAsync();
                Assert.That(server2.Count("POST", "/v1/me/crashes"), Is.EqualTo(0));
                Assert.That(next.CrashedLastTime, Is.Null);
            }
            finally
            {
                await next.ShutdownAsync();
            }
        }

        [Test]
        public async Task ADumpTheReportDoesNotAskForIsNotSent_ItsFolderGoes_ControlItIsSentWhenAsked()
        {
            foreach (var asked in new[] { false, true })
            {
                var dumps = new FakeDumps();
                dumps.Add("Crash_a", Minidump(100), DateTimeOffset.UtcNow.AddSeconds(-90));
                var server = new FakeServer();
                var kept = new Dictionary<string, Kept>();
                CrashRoutes(server, kept, new CrashWants { Dump = asked });
                var krtu = await Started(server, extra: o => o.CrashDumps = dumps);
                try
                {
                    await krtu.FlushAsync();
                    Assert.That(kept.Count, Is.EqualTo(1), "an unmatched folder is reported for the current player and build");
                    Assert.That((string?)kept.Values.Single().Body["build"], Is.EqualTo("1.0.0"));
                    Assert.That(server.Calls.Count(c => c.Method == "PUT"), Is.EqualTo(asked ? 1 : 0));
                    Assert.That(dumps.Discarded, Is.EqualTo(new[] { "Crash_a" }));
                    Assert.That(krtu.CrashedLastTime?.ReportId, Is.Not.Null);
                }
                finally
                {
                    await krtu.ShutdownAsync();
                }
            }
        }

        [Test]
        public async Task ADumpThatCannotGoNowStaysForTheNextTry_ADumpTheServerRefusesForGoodIsLetGo()
        {
            var dumps = new FakeDumps();
            dumps.Add("Crash_b", Minidump(100), DateTimeOffset.UtcNow.AddSeconds(-90));
            var server = new FakeServer();
            var kept = new Dictionary<string, Kept>();
            // The report goes; its dump meets a busy server, then a refusal for good.
            Reply? putAnswer = new Reply { Status = 503, Json = new JObject { ["error"] = new JObject { ["code"] = "storage_not_ready", ["message"] = "later" } } };
            CrashRoutes(server, kept, new CrashWants { Dump = true }, file: _ => putAnswer);
            var krtu = await Started(server, extra: o => o.CrashDumps = dumps);
            try
            {
                var busy = await krtu.OnlineAsync();
                Assert.That(busy.Crashes.StoppedBy, Is.EqualTo("storage_not_ready"));
                Assert.That(dumps.Discarded, Is.Empty, "the dump is still needed");
                Assert.That((await krtu.WaitingAsync()).CrashReports, Is.EqualTo(1));
                putAnswer = new Reply { Status = 409, Json = new JObject { ["error"] = new JObject { ["code"] = "dump_too_late", ["message"] = "late" } } };
                var late = await krtu.OnlineAsync();
                Assert.That(late.Crashes.Dropped.Select(d => (d.Code, d.Part)), Is.EqualTo(new[] { ("dump_too_late", "dump") }));
                Assert.That(dumps.Discarded, Is.EqualTo(new[] { "Crash_b" }));
                Assert.That((await krtu.WaitingAsync()).CrashReports, Is.EqualTo(0));
            }
            finally
            {
                await krtu.ShutdownAsync();
            }
        }

        [Test]
        public async Task TheCrashFoldersOfAPlayerAreFoundOldestFirst_ControlAFolderWithoutADumpReadsAsNone()
        {
            var root = Path.Combine(Path.GetTempPath(), "krtu-crash-" + Guid.NewGuid().ToString("N"));
            try
            {
                var newer = Directory.CreateDirectory(Path.Combine(root, "Crash_2026-12-01_120000_000"));
                var older = Directory.CreateDirectory(Path.Combine(root, "Crash_2026-12-01_100000_000"));
                var empty = Directory.CreateDirectory(Path.Combine(root, "Crash_2026-12-01_090000_000"));
                File.WriteAllBytes(Path.Combine(newer.FullName, "crash.dmp"), Minidump(64));
                File.WriteAllBytes(Path.Combine(older.FullName, "crash.dmp"), Minidump(32));
                File.SetLastWriteTimeUtc(Path.Combine(newer.FullName, "crash.dmp"), DateTime.UtcNow.AddMinutes(-10));
                File.SetLastWriteTimeUtc(Path.Combine(older.FullName, "crash.dmp"), DateTime.UtcNow.AddMinutes(-30));
                File.WriteAllText(Path.Combine(empty.FullName, "player.log"), "no dump here");
                Directory.CreateDirectory(Path.Combine(root, "other"));
                var source = new CrashFolderSource(root);
                var found = await source.FindAsync();
                Assert.That(found.Select(f => f.Id), Is.EqualTo(new[] { older.Name, newer.Name, empty.Name }), "by the dump's time; a folder without one by its own");
                var byId = found.ToDictionary(f => f.Id);
                Assert.That(byId[older.Name].Bytes, Is.EqualTo(32L));
                Assert.That(byId[older.Name].Head, Is.EqualTo(Encoding.ASCII.GetBytes("MDMP")));
                Assert.That(byId[empty.Name].Bytes, Is.EqualTo(0));
                Assert.That(byId[empty.Name].Head, Is.Empty);
                Assert.That((await source.ReadAsync(newer.Name))!.Length, Is.EqualTo(64));
                Assert.That(await source.ReadAsync(empty.Name), Is.Null);
                Assert.That(await source.ReadAsync(".."), Is.Null, "a name is a folder under the root, nothing else");
                await source.DiscardAsync(newer.Name);
                await source.DiscardAsync("..");
                Assert.That(Directory.Exists(newer.FullName), Is.False);
                Assert.That(Directory.Exists(root), Is.True);
            }
            finally
            {
                if (Directory.Exists(root)) Directory.Delete(root, true);
            }
        }

        // ── Review fixes: the report's player, its frames, the log's size, the dump's state, the fixed record ──

        sealed class Who
        {
            string owner = "pw_aaaaaaaaaaaa";
            /// <summary>Counts every change of player, as the identity's generation does.</summary>
            internal int Turn;
            internal string Owner
            {
                get => owner;
                set
                {
                    if (value != owner) Turn += 1;
                    owner = value;
                }
            }
            internal bool StatsOn = true;
            internal string Session = "ses_aaaaaaaaaaaaaaaaaaaa";
            internal string Level = "level-A";
        }

        /// <summary>A store whose key listing runs a hook once: the moment another player can sign in while a report waits on the device.</summary>
        sealed class HookedStore : IKrtuStore
        {
            readonly IKrtuStore inner;
            internal Action? OnKeys;
            internal Func<string, bool>? FailSet;
            internal HookedStore(IKrtuStore inner) { this.inner = inner; }
            public Task<string?> GetAsync(string key) => inner.GetAsync(key);
            public Task SetAsync(string key, string value) => FailSet != null && FailSet(key) ? throw new IOException("the process was killed here") : inner.SetAsync(key, value);
            public Task DeleteAsync(string key) => inner.DeleteAsync(key);
            public async Task<IReadOnlyList<string>> KeysAsync(string prefix)
            {
                var keys = await inner.KeysAsync(prefix);
                var hook = OnKeys;
                OnKeys = null;
                hook?.Invoke();
                return keys;
            }
        }

        static CrashReports Bare(Who who, IKrtuStore store, ICrashCapture? capture = null, ICrashDumpSource? dumps = null)
        {
            var opts = Resolved.From(new FakeServer().Options(extra: o =>
            {
                o.CrashCapture = capture ?? new FakeCapture();
                o.CrashDumps = dumps;
                o.HangWatch = false;
                // The frame loop never ticks by itself: the tests take frames by hand.
                o.Delay = (t, c) => Task.Delay(Timeout.Infinite, c);
            }));
            return new CrashReports(opts, store, null!, () => who.Owner, () => who.Turn, () => who.Owner == PlayerData.Anonymous ? null : who.Owner, () => who.Session,
                () => true, () => who.StatsOn, () => new CrashSettings { Media = true, FramesPerSecond = 1, HangSeconds = 5 }, () => who.Level, _ => true);
        }

        static async Task<WaitingCrash> Waiting(IKrtuStore store, string owner, string reportId) =>
            (await Json.Get<WaitingCrash>(store, Key($"crashes:{owner}:{reportId}")))!;

        [Test]
        public async Task AReportCarriesOnlyItsOwnPlayersFrames_FramesTakenForAAreNeverInBsReport_ControlAsReportHasThem()
        {
            var who = new Who();
            var store = new MemoryStore();
            var reports = Bare(who, store);
            reports.ApplySettings();
            await reports.TakeFrameAsync(1000, CancellationToken.None);
            var a = await reports.CaptureAsync(CrashStacks.Describe(Thrown("of A")), new CrashReportInput(), pictures: false);
            who.Owner = "pw_bbbbbbbbbbbb";
            var b = await reports.CaptureAsync(CrashStacks.Describe(Thrown("of B")), new CrashReportInput(), pictures: false);
            Assert.That((await Waiting(store, "pw_aaaaaaaaaaaa", a!)).Replay!.Count, Is.EqualTo(1), "control: A's own frame goes with A's report");
            Assert.That((await Waiting(store, "pw_bbbbbbbbbbbb", b!)).Replay, Is.Null);
            // A frame for B drops A's from the ring: back to A, nothing of A's is left.
            await reports.TakeFrameAsync(1000, CancellationToken.None);
            who.Owner = "pw_aaaaaaaaaaaa";
            var again = await reports.CaptureAsync(CrashStacks.Describe(Thrown("of A again")), new CrashReportInput(), pictures: false);
            Assert.That((await Waiting(store, "pw_aaaaaaaaaaaa", again!)).Replay, Is.Null);
            await reports.EndAsync();
        }

        [Test]
        public async Task AFrameIsDroppedWhenAnyoneElsePlayedBeforeTheEngineDrewIt_AToBAndAToBToA_ControlAnUntouchedFrameStays()
        {
            var who = new Who();
            var store = new MemoryStore();
            var capture = new FakeCapture();
            var reports = Bare(who, store, capture);
            reports.ApplySettings();
            // A asks, B signs in before the end of the frame and A comes back: the picture may be B's.
            capture.WhileTaking = () => { who.Owner = "pw_bbbbbbbbbbbb"; who.Owner = "pw_aaaaaaaaaaaa"; };
            await reports.TakeFrameAsync(1000, CancellationToken.None);
            var there = await reports.CaptureAsync(CrashStacks.Describe(Thrown("after A to B to A")), new CrashReportInput(), pictures: false);
            Assert.That((await Waiting(store, "pw_aaaaaaaaaaaa", there!)).Replay, Is.Null, "A to B to A: the frame is not A's for sure");
            // A asks, B signs in before the end of the frame: the frame is nobody's.
            capture.WhileTaking = () => who.Owner = "pw_bbbbbbbbbbbb";
            await reports.TakeFrameAsync(1000, CancellationToken.None);
            var ofB = await reports.CaptureAsync(CrashStacks.Describe(Thrown("of B")), new CrashReportInput(), pictures: false);
            Assert.That((await Waiting(store, "pw_bbbbbbbbbbbb", ofB!)).Replay, Is.Null, "B's report takes no frame asked for A");
            // Control: no one else plays while the frame is drawn.
            await reports.TakeFrameAsync(1000, CancellationToken.None);
            var control = await reports.CaptureAsync(CrashStacks.Describe(Thrown("of B again")), new CrashReportInput(), pictures: false);
            Assert.That((await Waiting(store, "pw_bbbbbbbbbbbb", control!)).Replay!.Count, Is.EqualTo(1));
            await reports.EndAsync();
        }

        [Test]
        public async Task TheScreenshotIsDroppedWhenAnyoneElsePlayedBeforeTheEngineDrewIt_TheReportStaysAs_ControlAnUntouchedScreenshotGoes()
        {
            var who = new Who();
            var store = new MemoryStore();
            var capture = new FakeCapture();
            var reports = Bare(who, store, capture);
            capture.WhileTaking = () => { who.Owner = "pw_bbbbbbbbbbbb"; who.Owner = "pw_aaaaaaaaaaaa"; };
            var switched = await reports.CaptureAsync(CrashStacks.Describe(Thrown("A to B to A")), new CrashReportInput());
            var kept = await Waiting(store, "pw_aaaaaaaaaaaa", switched!);
            Assert.That(kept.Screenshot, Is.Null);
            Assert.That((string?)kept.Body["message"], Is.EqualTo("A to B to A"), "the report itself is A's moment and stays");
            var control = await reports.CaptureAsync(CrashStacks.Describe(Thrown("untouched")), new CrashReportInput());
            Assert.That((await Waiting(store, "pw_aaaaaaaaaaaa", control!)).Screenshot, Is.Not.Null);
            await reports.EndAsync();
        }

        [Test]
        public void TheRingKeepsTheLastFifteenSeconds_FramesFromBeforeMinutesInTheBackgroundAreNotOfTheCrash_ControlRecentFramesAre()
        {
            var now = 1_000_000_000L;
            Assert.That(CrashPictures.Fresh(new RingFrame { TakenMs = now - 600_000 }, now), Is.False, "ten minutes in the background");
            Assert.That(CrashPictures.Fresh(new RingFrame { TakenMs = now - 15_000 }, now), Is.False);
            Assert.That(CrashPictures.Fresh(new RingFrame { TakenMs = now + 5_000 }, now), Is.False, "a clock set back");
            Assert.That(CrashPictures.Fresh(new RingFrame { TakenMs = now - 14_999 }, now), Is.True);
            Assert.That(CrashPictures.Fresh(new RingFrame { TakenMs = now }, now), Is.True);
        }

        [Test]
        public async Task TheMomentIsReadBeforeAnyWait_APlayerWhoSignsInWhileTheReportIsKeptLendsItNothing_ControlWithTheStatisticsOnTheOwnLevelAndLogGo()
        {
            var who = new Who { StatsOn = false };
            var inner = new MemoryStore();
            var hooked = new HookedStore(inner)
            {
                // Injected: B signs in while the device's store is asked how many reports wait.
                OnKeys = () => { who.Owner = "pw_bbbbbbbbbbbb"; who.StatsOn = true; who.Session = "ses_bbbbbbbbbbbbbbbbbbbb"; who.Level = "level-B"; },
            };
            var reports = Bare(who, hooked);
            reports.Log("a line of A");
            var made = await reports.CaptureAsync(CrashStacks.Describe(Thrown("of A")), new CrashReportInput(), pictures: false);
            var body = (await Waiting(inner, "pw_aaaaaaaaaaaa", made!)).Body;
            Assert.That((string?)body["sessionId"], Is.EqualTo("ses_aaaaaaaaaaaaaaaaaaaa"));
            Assert.That(body.ContainsKey("level") || body.ContainsKey("log"), Is.False, "A's statistics are off: B's choice does not open them");
            Assert.That(await inner.GetAsync(Key("crashesFixed:pw_bbbbbbbbbbbb")), Is.Null, "the record is A's too");
            Assert.That(await inner.GetAsync(Key("crashesFixed:pw_aaaaaaaaaaaa")), Is.Not.Null);

            var who2 = new Who();
            var store2 = new MemoryStore();
            var reports2 = Bare(who2, store2);
            reports2.Log("a line of A");
            var made2 = await reports2.CaptureAsync(CrashStacks.Describe(Thrown("of A again")), new CrashReportInput(), pictures: false);
            var body2 = (await Waiting(store2, "pw_aaaaaaaaaaaa", made2!)).Body;
            Assert.That((string?)body2["level"], Is.EqualTo("level-A"));
            Assert.That((string)body2["log"]!, Does.Contain("a line of A"));
        }

        [Test]
        public void TheLogIsFittedAsTheBodyCarriesIt_CharactersThatEscapeCannotPushAReportPastTheServer_ControlPlainTextKeepsItsLength()
        {
            static int Json(string text) => Encoding.UTF8.GetByteCount(Newtonsoft.Json.JsonConvert.ToString(text));
            var nul = string.Join("\n", Enumerable.Range(0, 2000).Select(i => $"line {i} {new string('\u0000', 25)}"));
            var plain = string.Join("\n", Enumerable.Range(0, 2000).Select(i => $"line {i} {new string('x', 25)}"));
            var withNul = Input(true);
            withNul.Log = nul;
            var a = CrashBody.Make(withNul);
            Assert.That(Json((string)a["log"]!), Is.LessThanOrEqualTo(CrashBody.LogBytes));
            Assert.That(Encoding.UTF8.GetByteCount(a.ToString(Newtonsoft.Json.Formatting.None)), Is.LessThan(256 * 1024));
            var withPlain = Input(true);
            withPlain.Log = plain;
            var b = CrashBody.Make(withPlain);
            Assert.That(Json((string)b["log"]!), Is.InRange(55_000, CrashBody.LogBytes));
        }

        [Test]
        public async Task ADumpWhoseReportWaitsOfflineIsKeptAtTheNextLaunchAndItsDumpGoes_ControlOnceTheDumpIsTakenTheFolderGoes()
        {
            var store = new MemoryStore();
            var dumps = new FakeDumps();
            dumps.Add("Crash_offline", Minidump(512), DateTimeOffset.UtcNow.AddSeconds(-90));
            Reply? forced = new Reply { Status = 503, Json = new JObject { ["error"] = new JObject { ["code"] = "unavailable", ["message"] = "later" } } };
            var server1 = new FakeServer();
            CrashRoutes(server1, new Dictionary<string, Kept>(), new CrashWants { Dump = true }, answer: () => forced);
            var first = await Started(server1, store, o => o.CrashDumps = dumps);
            try
            {
                var offline = await first.OnlineAsync();
                Assert.That(offline.Crashes.StoppedBy, Is.EqualTo("unavailable"));
                Assert.That((await first.WaitingAsync()).CrashReports, Is.EqualTo(1));
            }
            finally
            {
                await first.ShutdownAsync();
            }
            Assert.That(dumps.Folders.Select(f => f.Id), Is.EqualTo(new[] { "Crash_offline" }), "its report still waits: the folder stays");
            var server2 = new FakeServer();
            var kept = new Dictionary<string, Kept>();
            CrashRoutes(server2, kept, new CrashWants { Dump = true });
            var second = await Started(server2, store, o => o.CrashDumps = dumps);
            try
            {
                // The sender may already have run in the background: the end state is what counts.
                var sent = await second.FlushAsync();
                Assert.That(sent.Crashes.Dropped, Is.Empty, "the waiting report's dump is still there");
                Assert.That(kept.Values.Single().Dump, Is.EqualTo(512), "the waiting report sends its dump");
                Assert.That(dumps.Folders, Is.Empty, "control: the dump was taken, the folder goes");
                Assert.That(server2.Count("POST", "/v1/me/crashes"), Is.EqualTo(1), "the folder is not reported twice");
            }
            finally
            {
                await second.ShutdownAsync();
            }
            // Control: the taken folder is done; one the system would not release is removed again, never reported.
            dumps.Add("Crash_offline", Minidump(512), DateTimeOffset.UtcNow.AddSeconds(-90));
            var server3 = new FakeServer();
            CrashRoutes(server3, new Dictionary<string, Kept>(), new CrashWants { Dump = true });
            var third = await Started(server3, store, o => o.CrashDumps = dumps);
            try
            {
                Assert.That(dumps.Folders, Is.Empty);
                Assert.That((await third.WaitingAsync()).CrashReports, Is.EqualTo(0));
            }
            finally
            {
                await third.ShutdownAsync();
            }
        }

        [Test]
        public async Task AKillBetweenFindingTheFolderAndQueueingItsReportReportsTheDumpAtTheNextLaunch_ControlTheFolderWasNotDeleted()
        {
            var inner = new MemoryStore();
            var dumps = new FakeDumps();
            dumps.Add("Crash_killed", Minidump(256), DateTimeOffset.UtcNow.AddSeconds(-90));
            var killed = new HookedStore(inner) { FailSet = key => key.Contains(":crashes:") };
            var server1 = new FakeServer();
            CrashRoutes(server1, new Dictionary<string, Kept>(), new CrashWants { Dump = true });
            var first = await Started(server1, inner, o => { o.CrashDumps = dumps; o.Store = killed; });
            try
            {
                Assert.That((await first.WaitingAsync()).CrashReports, Is.EqualTo(0), "the process died before the report was kept");
            }
            finally
            {
                killed.FailSet = null;
                await first.ShutdownAsync();
            }
            Assert.That(dumps.Folders, Has.Count.EqualTo(1), "control: the folder was not deleted");
            var server2 = new FakeServer();
            var kept = new Dictionary<string, Kept>();
            CrashRoutes(server2, kept, new CrashWants { Dump = true });
            var second = await Started(server2, inner, o => o.CrashDumps = dumps);
            try
            {
                await second.FlushAsync();
                Assert.That(kept.Values.Single().Dump, Is.EqualTo(256), "reported at the next launch, its dump taken");
                Assert.That(dumps.Folders, Is.Empty);
            }
            finally
            {
                await second.ShutdownAsync();
            }
        }

        [Test]
        public async Task AFixedRecordIsKeptForEveryNonAnonymousPlayerWhoseLaunchEndedInFrontOfThem_ControlsABackgroundEndAndAnAnonymousOneKeepNone()
        {
            var store = new MemoryStore();
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            await Seed(store, Marker("oom", now - 400_000, now - 300_000, true, true, "pw_oomoomoomoom"));
            await Seed(store, Marker("plain", now - 400_000, now - 300_000, true, false, "pw_plainplainpl"));
            await Seed(store, Marker("back", now - 400_000, now - 300_000, false, false, "pw_backbackback"));
            await Seed(store, Marker("anon", now - 400_000, now - 300_000, true, false, PlayerData.Anonymous));
            var reports = Bare(new Who { Owner = PlayerData.Anonymous }, store);
            await reports.StartAsync();
            await reports.EndAsync();
            Assert.That(await store.GetAsync(Key("crashesFixed:pw_oomoomoomoom")), Is.Not.Null, "an out-of-memory report was queued for them");
            Assert.That(await store.GetAsync(Key("crashesFixed:pw_plainplainpl")), Is.Not.Null, "an end in front of them with nothing to report");
            Assert.That(await store.GetAsync(Key("crashesFixed:pw_backbackback")), Is.Null, "gone in the background is no crash");
            Assert.That(await store.GetAsync(Key($"crashesFixed:{PlayerData.Anonymous}")), Is.Null, "no player, no record");
        }

        [Test]
        public async Task AWindowsDumpReportKeepsTheFixedRecordOfItsPlayer_ControlAnAnonymousOneKeepsNone()
        {
            var store = new MemoryStore();
            var now = DateTimeOffset.UtcNow;
            await Seed(store, new Launch { Id = "dead", Owner = "pw_dumpdumpdump", Build = "0.9.0", StartedAt = now.AddMinutes(-20).ToUnixTimeMilliseconds(), BeatAt = now.AddSeconds(-100).ToUnixTimeMilliseconds(), Foreground = false });
            var dumps = new FakeDumps();
            dumps.Add("Crash_mine", Minidump(128), now.AddSeconds(-95));
            var reports = Bare(new Who { Owner = PlayerData.Anonymous }, store, dumps: dumps);
            await reports.StartAsync();
            await reports.EndAsync();
            Assert.That((await store.KeysAsync(Key("crashes:pw_dumpdumpdump:"))).Count, Is.EqualTo(1));
            Assert.That(await store.GetAsync(Key("crashesFixed:pw_dumpdumpdump")), Is.Not.Null);
            Assert.That(await store.GetAsync(Key($"crashesFixed:{PlayerData.Anonymous}")), Is.Null);
        }

        // ── Branches of the queue, the send and the capture ──────────────────

        [Test]
        public async Task AGoneAccountDropsItsReportsItsDumpFolderItsFixedRecordAndItsHistory_ControlAnotherPlayersStay()
        {
            var who = new Who();
            var store = new MemoryStore();
            var dumps = new FakeDumps { KeepFolders = true };
            var reports = Bare(who, store, dumps: dumps);
            reports.NoteEvent(new WireEvent { Type = "screen_view", CreatedAt = Clock.IsoNow() });
            reports.Log("of the gone one");
            var gone = await reports.CaptureAsync(CrashStacks.Describe(Thrown("gone")), new CrashReportInput(), pictures: false);
            await Json.Put(store, Key("crashes:pw_aaaaaaaaaaaa:with-dump"), new WaitingCrash { ReportId = "with-dump", DumpId = "Crash_1" });
            who.Owner = "pw_bbbbbbbbbbbb";
            var other = await reports.CaptureAsync(CrashStacks.Describe(Thrown("other")), new CrashReportInput(), pictures: false);
            Assert.That(await store.GetAsync(Key("crashesFixed:pw_aaaaaaaaaaaa")), Is.Not.Null);
            await reports.DropAsync("pw_aaaaaaaaaaaa");
            Assert.That(await store.KeysAsync(Key("crashes:pw_aaaaaaaaaaaa:")), Is.Empty);
            Assert.That(await store.GetAsync(Key("crashesFixed:pw_aaaaaaaaaaaa")), Is.Null);
            Assert.That(dumps.Discarded, Is.EqualTo(new[] { "Crash_1" }));
            Assert.That((await Waiting(store, "pw_bbbbbbbbbbbb", other!)).ReportId, Is.EqualTo(other), "control: the other player's report stays");
            Assert.That(gone, Is.Not.Null);
            await reports.EndAsync();
        }

        [Test]
        public async Task TheLogKeepsTheNewestCharactersOnly_ControlAShortLogKeepsEveryLine()
        {
            var who = new Who();
            var store = new MemoryStore();
            var reports = Bare(who, store);
            reports.Log("first line");
            var short1 = await reports.CaptureAsync(CrashStacks.Describe(Thrown("short")), new CrashReportInput(), pictures: false);
            Assert.That((string)(await Waiting(store, who.Owner, short1!)).Body["log"]!, Does.Contain("first line"));
            for (var i = 0; i < 100; i++) reports.Log(new string('x', 900) + i);
            var long1 = await reports.CaptureAsync(CrashStacks.Describe(Thrown("long")), new CrashReportInput(), pictures: false);
            var log = (string)(await Waiting(store, who.Owner, long1!)).Body["log"]!;
            Assert.That(log.Length, Is.LessThanOrEqualTo(CrashBody.LogChars));
            Assert.That(log, Does.Not.Contain("first line"), "the oldest lines went");
            Assert.That(log, Does.Contain("x99"), "the newest stays");
            await reports.EndAsync();
        }

        [Test]
        public async Task APictureTheEngineCannotDrawLeavesTheReportWithoutIt_ControlADrawnOneIsKept()
        {
            var who = new Who();
            var store = new MemoryStore();
            var capture = new FakeCapture { FailShots = true };
            var reports = Bare(who, store, capture);
            reports.ApplySettings();
            var without = await reports.CaptureAsync(CrashStacks.Describe(Thrown("no picture")), new CrashReportInput());
            Assert.That((await Waiting(store, who.Owner, without!)).Screenshot, Is.Null);
            capture.FailShots = false;
            var with = await reports.CaptureAsync(CrashStacks.Describe(Thrown("with picture")), new CrashReportInput());
            Assert.That((await Waiting(store, who.Owner, with!)).Screenshot, Is.Not.Null);
            await reports.EndAsync();
        }

        [Test]
        public async Task AFullQueueMakesNoReport_AndTheRememberedCrashesAreForgottenOnceTheyAreMany_ControlAFreeQueueMakesOne()
        {
            var who = new Who();
            var store = new MemoryStore();
            var reports = Bare(who, store);
            for (var i = 0; i < 50; i++) await Json.Put(store, Key($"crashes:{who.Owner}:old{i}"), new WaitingCrash { ReportId = $"old{i}" });
            for (var i = 0; i < 205; i++) Assert.That(await reports.CaptureAsync(CrashStacks.Describe(Thrown($"crash {i}")), new CrashReportInput(), pictures: false), Is.Null, $"{i}");
            Assert.That(await reports.WaitingAsync(), Is.EqualTo(50));
            await store.DeleteAsync(Key($"crashes:{who.Owner}:old0"));
            Assert.That(await reports.CaptureAsync(CrashStacks.Describe(Thrown("crash 300")), new CrashReportInput(), pictures: false), Is.Not.Null);
            await reports.EndAsync();
        }

        [Test]
        public async Task APictureThatCannotBeReadBackAndADumpThatIsGoneAreLetGoWithTheirCodes_ControlTheReportItselfGoes()
        {
            var server = new FakeServer();
            var kept = new Dictionary<string, Kept>();
            CrashRoutes(server, kept, new CrashWants { Screenshot = true, Dump = true });
            var store = new MemoryStore();
            var dumps = new FakeDumps();
            var krtu = await Started(server, store, o => o.CrashDumps = dumps);
            try
            {
                var native = new JObject { ["kind"] = "NATIVE", ["reportId"] = "n1" };
                await Json.Put(store, Key($"crashes:{Player}:n1"), new WaitingCrash { ReportId = "n1", MadeAt = 1, Body = native, DumpId = "Crash_gone" });
                await Json.Put(store, Key($"crashes:{Player}:s1"), new WaitingCrash { ReportId = "s1", MadeAt = 2, Body = new JObject { ["reportId"] = "s1" }, Screenshot = new WaitingShot { Bytes = "!!not base64!!", Type = "image/jpeg" } });
                var result = (await krtu.FlushAsync()).Crashes;
                Assert.That(result.Dropped.Select(d => (d.ReportId, d.Code, d.Part)), Is.EquivalentTo(new[] { ("n1", "dump_missing", "dump"), ("s1", "invalid_screenshot", "screenshot") }));
                Assert.That(result.Sent, Is.EqualTo(2), "control: both reports went");
                Assert.That((await krtu.WaitingAsync()).CrashReports, Is.EqualTo(0));
            }
            finally
            {
                await krtu.ShutdownAsync();
            }
        }

        [Test]
        public async Task CrashFoldersThatCannotBeListedLeaveTheLaunchWorking_ControlFoldersThatCanAreFound()
        {
            var store = new MemoryStore();
            var dumps = new FakeDumps { FailFind = true };
            var server = new FakeServer();
            var kept = new Dictionary<string, Kept>();
            CrashRoutes(server, kept, new CrashWants());
            var krtu = await Started(server, store, o => o.CrashDumps = dumps);
            try { Assert.That(krtu.CrashedLastTime, Is.Null); }
            finally { await krtu.ShutdownAsync(); }
            dumps.FailFind = false;
            dumps.Add("Crash_ok", Minidump(64), DateTimeOffset.UtcNow.AddSeconds(-30));
            var server2 = new FakeServer();
            CrashRoutes(server2, new Dictionary<string, Kept>(), new CrashWants());
            var again = await Started(server2, store, o => o.CrashDumps = dumps);
            try { Assert.That(again.CrashedLastTime?.ReportId, Is.Not.Null); }
            finally { await again.ShutdownAsync(); }
        }

        [Test]
        public async Task ALaunchBeatsEveryFewSecondsAndPastItsFirstSecondsClearsTheLoopRecord_ControlNeitherBeforeThat()
        {
            var store = new MemoryStore();
            var opts = Resolved.From(new FakeServer().Options());
            long clock = 1_000_000;
            var watch = new CrashLaunchWatch(opts, store, () => "pw_aaaaaaaaaaaa", () => null, () => clock);
            await watch.StartAsync(null);
            var key = Key("launch:" + watch.Id);
            Assert.That(JObject.Parse((await store.GetAsync(key))!)["beatAt"]!.Value<long>(), Is.EqualTo(1_000_000));
            await store.SetAsync(Key("crashLoop"), "{\"ends\":[1]}");
            clock += 4_000;
            await watch.TickAsync();
            Assert.That(JObject.Parse((await store.GetAsync(key))!)["beatAt"]!.Value<long>(), Is.EqualTo(1_000_000), "not due yet");
            Assert.That(await store.GetAsync(Key("crashLoop")), Is.Not.Null, "control: still in its first seconds");
            clock += 2_000;
            await watch.TickAsync();
            Assert.That(JObject.Parse((await store.GetAsync(key))!)["beatAt"]!.Value<long>(), Is.EqualTo(1_006_000));
            clock += 30_000;
            await watch.TickAsync();
            Assert.That(await store.GetAsync(Key("crashLoop")), Is.Null, "past its first seconds the earlier early ends no longer make a loop");
            await watch.EndAsync(() => { });
            Assert.That(await store.GetAsync(key), Is.Null, "a clean end removes the marker");
            await watch.TickAsync();
            Assert.That(await store.GetAsync(key), Is.Null, "an ended launch beats no more");
        }

        [Test]
        public void AHangIsOneAMinuteAndOnlyInFrontOfAStampedLoop_ControlsABackgroundAppAndAForbiddenModuleAreNone()
        {
            var opts = Resolved.From(new FakeServer().Options());
            long clock = 1_000_000;
            var watch = new CrashLaunchWatch(opts, new MemoryStore(), () => "pw_a", () => null, () => clock);
            Assert.That(watch.HangNow(clock + 99_000, 5_000, () => true), Is.Null, "a loop never stamped is no hang");
            watch.Stamp();
            Assert.That(watch.HangNow(clock + 2_000, 5_000, () => true), Is.Null, "a short gap");
            Assert.That(watch.HangNow(clock + 6_000, 5_000, () => false), Is.Null, "the module is off");
            Assert.That(watch.HangNow(clock + 6_000, 5_000, () => true), Is.EqualTo("The main loop stopped for 6 s"));
            Assert.That(watch.HangNow(clock + 7_000, 5_000, () => true), Is.Null, "one a minute");
            Assert.That(watch.HangNow(clock + 70_000, 5_000, () => true), Does.StartWith("The main loop stopped"));
            watch.SetForeground(false);
            Assert.That(watch.HangNow(clock + 200_000, 5_000, () => true), Is.Null, "in the background");
        }
    }

    internal static class CrashTestRoutes
    {
        /// <summary>The routes a client needs to start (config, opt-out, events) and nothing about crashes.</summary>
        internal static FakeServer WithCrashRoutes(this FakeServer server)
        {
            server.On("GET", "/v1/apps/buried/config", _ =>
            {
                var reply = FakeServer.Ok(new JObject { ["appId"] = "app_x", ["environment"] = "TEST", ["platform"] = "WINDOWS", ["version"] = "1.0", ["config"] = new JObject(), ["switches"] = new JArray(), ["serverTime"] = Clock.IsoNow() });
                reply.Headers["etag"] = "\"v1\"";
                return reply;
            });
            server.On("GET", "/v1/me/telemetry-opt-out", _ => FakeServer.Ok(new JObject { ["optedOut"] = false, ["updatedAt"] = null }));
            server.AcceptEvents(new List<JObject>());
            return server;
        }

    }
}
