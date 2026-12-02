#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Krtuworks.Internal;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Krtuworks
{
    /// <summary>One line of a stack, the top one first.</summary>
    public sealed class CrashFrame
    {
        /// <summary>The method as <c>Namespace.Class.Method</c>.</summary>
        [JsonProperty("function")] public string? Function;
        [JsonProperty("file")] public string? File;
        [JsonProperty("line")] public int? Line;
        [JsonProperty("column")] public int? Column;
        /// <summary>The game's own code (not the engine's, the framework's or the SDK's).</summary>
        [JsonProperty("inApp")] public bool? InApp;
    }

    public sealed class CrashReportInput
    {
        /// <summary>True when the game caught it and played on (the default of <see cref="KrtuworksClient.ReportCrashAsync"/>); the SDK's own handlers send false.</summary>
        public bool Handled = true;
        /// <summary>The level in play when not given.</summary>
        public string? Level;
        public EventPosition? Position;
    }

    /// <summary>A crash issue as its player sees it: whether it is fixed, and in which build.</summary>
    public sealed class CrashIssueView
    {
        [JsonProperty("id")] public string Id = "";
        [JsonProperty("title")] public string Title = "";
        /// <summary>NEW, INVESTIGATING, RESOLVED or IGNORED.</summary>
        [JsonProperty("status")] public string Status = "";
        [JsonProperty("fixedIn")] public string? FixedIn;
        [JsonProperty("fixedAt")] public string? FixedAt;
        [JsonProperty("lastReportedAt")] public string LastReportedAt = "";
    }

    public sealed class CrashDropped
    {
        public string ReportId = "";
        public string Code = "";
        /// <summary>report, screenshot, replay or dump: what the server refused for good.</summary>
        public string Part = "report";
    }

    public sealed class CrashFlushResult
    {
        public int Sent;
        /// <summary>Reports or their pictures the server refused for good; they are not sent again.</summary>
        public List<CrashDropped> Dropped = new List<CrashDropped>();
        public string? StoppedBy;
    }

    /// <summary>The last launch of this app on this device ended without closing, in front of the player.</summary>
    public sealed class CrashedLastTime
    {
        /// <summary>When it was last seen alive (ISO 8601).</summary>
        public string At = "";
        public string Build = "";
        /// <summary>The report sent for it (an out-of-memory end, or a native crash with a dump), if any.</summary>
        public string? ReportId;
        /// <summary>Two launches in a row ended so within their first 30 seconds: the game may start in a safe mode.</summary>
        public bool CrashLoop;
        /// <summary>The player of that launch, or null when nobody was playing.</summary>
        public string? Subject;
        /// <summary>That launch's session, when it had one: a "What happened?" answer names it.</summary>
        public string? SessionId;
    }

    /// <summary>The engine's way to take a picture of the game now (Unity: the frame being shown, scaled down).</summary>
    public interface ICrashCapture
    {
        /// <summary>The screen as a PNG, JPEG or WebP picture of at most 1920 pixels on its longest side; null when it cannot be taken.</summary>
        Task<byte[]?> ScreenshotAsync();

        /// <summary>A small picture (at most 640 pixels on its longest side, at most 512 KB) for the frame sequence; null when it cannot be taken.</summary>
        Task<byte[]?> FrameAsync();
    }

    /// <summary>A crash folder the engine left behind: its name, when it was written and what its dump starts with.</summary>
    public sealed class CrashDump
    {
        public string Id = "";
        public DateTimeOffset At;
        public long Bytes;
        /// <summary>The first four bytes of the dump file (empty when there is none).</summary>
        public byte[] Head = Array.Empty<byte>();
    }

    /// <summary>Where a platform leaves native crash dumps for the next launch (Windows: the player's crash folders).</summary>
    public interface ICrashDumpSource
    {
        /// <summary>The crash folders that exist now, oldest first.</summary>
        Task<IReadOnlyList<CrashDump>> FindAsync();

        /// <summary>The whole dump of a folder; null when it is gone or too big.</summary>
        Task<byte[]?> ReadAsync(string id);

        /// <summary>Removes the folder.</summary>
        Task DiscardAsync(string id);
    }

    /// <summary>
    /// The crash folders of Unity's Windows player: one folder per crash, each with a <c>crash.dmp</c>, in
    /// <c>%TEMP%\Company\Product\Crashes</c>.
    /// </summary>
    public sealed class CrashFolderSource : ICrashDumpSource
    {
        internal const long MaxDumpBytes = 50L * 1024 * 1024;
        const string DumpFile = "crash.dmp";
        readonly string root;

        public CrashFolderSource(string root)
        {
            this.root = root;
        }

        /// <summary>A crash folder is named like the engine names it and lies directly under the root: nothing else is ever read or removed.</summary>
        string? FolderOf(string id) => id.StartsWith("Crash_", StringComparison.Ordinal) && Path.GetFileName(id) == id ? Path.Combine(root, id) : null;

        public Task<IReadOnlyList<CrashDump>> FindAsync() => Task.Run<IReadOnlyList<CrashDump>>(() =>
        {
            var found = new List<CrashDump>();
            if (!Directory.Exists(root)) return found;
            foreach (var folder in new DirectoryInfo(root).GetDirectories("Crash_*"))
            {
                var dump = new FileInfo(Path.Combine(folder.FullName, DumpFile));
                var head = Array.Empty<byte>();
                if (dump.Exists)
                {
                    try
                    {
                        using var stream = dump.OpenRead();
                        var read = new byte[4];
                        var n = stream.Read(read, 0, 4);
                        head = read.Take(n).ToArray();
                    }
                    catch (IOException) { /* an unreadable dump is judged by its empty head */ }
                }
                found.Add(new CrashDump
                {
                    Id = folder.Name,
                    At = new DateTimeOffset(dump.Exists ? dump.LastWriteTimeUtc : folder.CreationTimeUtc, TimeSpan.Zero),
                    Bytes = dump.Exists ? dump.Length : 0,
                    Head = head,
                });
            }
            return found.OrderBy(d => d.At).ToList();
        });

        public Task<byte[]?> ReadAsync(string id) => Task.Run<byte[]?>(() =>
        {
            var folder = FolderOf(id);
            if (folder == null) return null;
            var dump = new FileInfo(Path.Combine(folder, DumpFile));
            if (!dump.Exists || dump.Length > MaxDumpBytes) return null;
            try { return File.ReadAllBytes(dump.FullName); }
            catch (IOException) { return null; }
        });

        public Task DiscardAsync(string id) => Task.Run(() =>
        {
            var folder = FolderOf(id);
            if (folder == null || !Directory.Exists(folder)) return;
            try { Directory.Delete(folder, true); }
            catch (IOException) { /* the player's own folder may be busy; the SDK has it marked handled */ }
            catch (UnauthorizedAccessException) { /* same */ }
        });
    }
}

namespace Krtuworks.Internal
{
    /// <summary>The studio's crash settings, from the remote config.</summary>
    internal sealed class CrashSettings
    {
        internal bool Media = true;
        internal int FramesPerSecond = 1;
        internal int HangSeconds = 5;

        internal static CrashSettings From(JObject? config)
        {
            var c = config?["crash"] as JObject;
            var hang = c?["hangSeconds"];
            return new CrashSettings
            {
                Media = !(c?["media"]?.Type == JTokenType.Boolean && !(bool)c["media"]!),
                FramesPerSecond = c?["framesPerSecond"]?.Type == JTokenType.Integer && (int)c["framesPerSecond"]! == 2 ? 2 : 1,
                HangSeconds = hang != null && (hang.Type == JTokenType.Integer || hang.Type == JTokenType.Float) && (double)hang >= 2 && (double)hang <= 30 ? (int)(double)hang : 5,
            };
        }
    }

    /// <summary>What a thrown value says about itself: its type, message and frames.</summary>
    internal sealed class CrashThrown
    {
        internal string? ExceptionType;
        internal string? Message;
        internal List<CrashFrame> Frames = new List<CrashFrame>();
    }

    /// <summary>Reads the stacks Unity and .NET print.</summary>
    internal static class CrashStacks
    {
        internal const int MaxFrames = 100;
        const int MaxMessage = 2000;

        /// <summary>.NET and Mono: <c>at Namespace.Class.Method (args) [0x00000] in /path/File.cs:12</c>, <c>... in File.cs:line 12</c>, <c>at X.Y.Z()</c>.</summary>
        static readonly Regex Dotnet = new Regex(@"^\s*at\s+(?<fn>.+?)\s*\((?<args>.*?)\)(?:\s*\[0x[0-9a-fA-F]+\])?(?:\s+in\s+(?<where>.+?))?\s*$", RegexOptions.CultureInvariant);

        /// <summary>Unity's <c>StackTraceUtility</c>: <c>Namespace.Class:Method (args) (at Assets/Scripts/Foo.cs:12)</c>.</summary>
        static readonly Regex UnityLine = new Regex(@"^\s*(?<fn>[^\s(][^\s(]*:[^\s(]+)\s*\((?<args>.*?)\)(?:\s*\(at\s+(?<where>.+?)\))?\s*$", RegexOptions.CultureInvariant);

        static readonly Regex Where = new Regex(@"^(?<file>.+?)(?::(?:line\s+)?(?<line>\d+))?$", RegexOptions.CultureInvariant);

        /// <summary>Code that is not the game's: the engine, the framework and this SDK.</summary>
        static readonly string[] NotTheGames =
        {
            "UnityEngine.", "UnityEditor.", "System.", "Mono.", "Microsoft.", "Unity.", "Krtuworks.Sdk", "Krtuworks.Internal.", "Krtuworks.Unity.", "Krtuworks.Krtuworks",
        };

        internal static bool IsApp(string? function, string? file)
        {
            if (file != null && file.Replace('\\', '/').Contains("com.krtuworks.sdk")) return false;
            if (function == null) return true;
            return !NotTheGames.Any(p => function.StartsWith(p, StringComparison.Ordinal));
        }

        static string Clip(string text, int max) => text.Length > max ? text.Substring(0, max) : text;

        static CrashFrame? FrameOf(string raw)
        {
            string fn;
            string? where;
            var m = Dotnet.Match(raw);
            if (m.Success)
            {
                fn = m.Groups["fn"].Value;
                where = m.Groups["where"].Success ? m.Groups["where"].Value : null;
            }
            else
            {
                m = UnityLine.Match(raw);
                if (!m.Success) return null;
                // Unity writes Class:Method; the same method in a .NET trace is Class.Method.
                var colon = m.Groups["fn"].Value.IndexOf(':');
                fn = m.Groups["fn"].Value.Remove(colon, 1).Insert(colon, ".");
                where = m.Groups["where"].Success ? m.Groups["where"].Value : null;
            }
            string? file = null;
            int? line = null;
            if (where != null)
            {
                var w = Where.Match(where.Trim());
                if (w.Success)
                {
                    var name = w.Groups["file"].Value.Trim();
                    // `<filename unknown>` and `<hash>` name no place.
                    if (name.Length > 0 && !name.StartsWith("<", StringComparison.Ordinal)) file = Clip(name, 500);
                    if (file != null && w.Groups["line"].Success && int.TryParse(w.Groups["line"].Value, out var n) && n > 0) line = n;
                }
            }
            return new CrashFrame { Function = Clip(fn, 500), File = file, Line = line, InApp = IsApp(fn, file) };
        }

        /// <summary>A stack, top first, from either format; lines that are neither are left out.</summary>
        internal static List<CrashFrame> Parse(string? stack)
        {
            var frames = new List<CrashFrame>();
            if (string.IsNullOrEmpty(stack)) return frames;
            foreach (var raw in stack!.Split('\n'))
            {
                var frame = FrameOf(raw.TrimEnd('\r'));
                if (frame == null) continue;
                frames.Add(frame);
                if (frames.Count >= MaxFrames) break;
            }
            return frames;
        }

        internal static CrashThrown Describe(Exception e)
        {
            var frames = Parse(e.StackTrace);
            if (frames.Count == 0 && e.InnerException != null) frames = Parse(e.InnerException.StackTrace);
            return new CrashThrown
            {
                ExceptionType = Clip(e.GetType().FullName ?? e.GetType().Name, 200),
                Message = string.IsNullOrEmpty(e.Message) ? null : Clip(e.Message, MaxMessage),
                Frames = frames,
            };
        }

        static readonly Regex LoggedException = new Regex(@"^(?<type>[A-Za-z_][\w.`+<>]*)\s*:\s*(?<message>.*)$", RegexOptions.Singleline | RegexOptions.CultureInvariant);

        /// <summary>An exception as Unity logs it: <c>Type: message</c> with a Unity stack.</summary>
        internal static CrashThrown FromLog(string? condition, string? stackTrace)
        {
            var text = condition ?? "";
            var m = LoggedException.Match(text);
            var thrown = new CrashThrown { Frames = Parse(stackTrace) };
            if (m.Success)
            {
                thrown.ExceptionType = Clip(m.Groups["type"].Value, 200);
                var message = m.Groups["message"].Value.Trim();
                thrown.Message = message.Length > 0 ? Clip(message, MaxMessage) : null;
            }
            else thrown.Message = text.Trim().Length > 0 ? Clip(text.Trim(), MaxMessage) : null;
            return thrown;
        }
    }

    internal sealed class CrashBodyInput
    {
        internal string ReportId = "";
        internal string Kind = "EXCEPTION";
        internal bool Handled;
        internal bool Fatal;
        internal string? ExceptionType;
        internal string? Message;
        internal IReadOnlyList<CrashFrame> Frames = new List<CrashFrame>();
        internal Resolved Opts = null!;
        internal string? Build;
        internal string? SessionId;
        internal string OccurredAt = "";
        internal int? UsedMb;
        internal int? AvailableMb;
        internal bool? LowMemory;
        internal bool StatsOn;
        internal string? Level;
        internal EventPosition? Position;
        internal IReadOnlyList<JObject> Breadcrumbs = new List<JObject>();
        internal string Log = "";
    }

    /// <summary>The body of a crash report, and what keeps it inside the server's limits.</summary>
    internal static class CrashBody
    {
        internal const int Breadcrumbs = 100;
        internal const int BreadcrumbDataChars = 1000;
        internal const int BreadcrumbsBytes = 60_000;
        internal const int FramesBytes = 80_000;
        internal const int LogChars = 65_536;
        internal const int LogBytes = 60_000;
        internal const int MaxMessage = 2000;

        static int Bytes(JToken value) => Encoding.UTF8.GetByteCount(value.ToString(Formatting.None));

        static string Clip(string text, int max) => text.Length > max ? text.Substring(0, max) : text;

        static bool Finite(double n) => !double.IsNaN(n) && !double.IsInfinity(n);

        /// <summary>The newest that fit: drops from the front until under <paramref name="bytes"/>.</summary>
        static JArray FitNewest(IEnumerable<JObject> items, int bytes)
        {
            var kept = new JArray(items.Select(i => i.DeepClone()));
            while (kept.Count > 0 && Bytes(kept) > bytes) kept.RemoveAt(0);
            return kept;
        }

        /// <summary>The top frames that fit: drops from the bottom.</summary>
        static JArray FitTop(IReadOnlyList<CrashFrame> frames)
        {
            var serializer = JsonSerializer.Create(Json.Settings);
            var kept = new JArray(frames.Take(CrashStacks.MaxFrames).Select(f => (JToken)JObject.FromObject(f, serializer)));
            while (kept.Count > 0 && Bytes(kept) > FramesBytes) kept.RemoveAt(kept.Count - 1);
            return kept;
        }

        static string FitLog(string log)
        {
            var kept = log.Length > LogChars ? log.Substring(log.Length - LogChars) : log;
            // Measured as the body carries it: escapes (a NUL is six bytes) count.
            while (kept.Length > 0 && Bytes(new JValue(kept)) > LogBytes)
            {
                var cut = kept.IndexOf('\n');
                kept = cut < 0 ? "" : kept.Substring(cut + 1);
            }
            return kept;
        }

        /// <summary>
        /// The crash itself (kind, type, message, frames, device, memory, build) always goes; what the player did
        /// and where (level, position, the last events and log lines) only while their statistics are on.
        /// </summary>
        internal static JObject Make(CrashBodyInput input)
        {
            var frames = FitTop(input.Frames);
            var crumbs = input.StatsOn ? FitNewest(input.Breadcrumbs.Skip(Math.Max(0, input.Breadcrumbs.Count - Breadcrumbs)), BreadcrumbsBytes) : new JArray();
            var log = input.StatsOn ? FitLog(input.Log) : "";
            var level = input.StatsOn && input.Level != null ? Clip(input.Level.Trim(), 200) : "";
            var p = input.StatsOn ? input.Position : null;
            var exceptionType = string.IsNullOrEmpty(input.ExceptionType) ? null : Clip(input.ExceptionType!, 200);
            var message = string.IsNullOrEmpty(input.Message) ? null : Clip(input.Message!, MaxMessage);
            var body = new JObject
            {
                ["reportId"] = input.ReportId,
                ["kind"] = input.Kind,
                ["handled"] = input.Handled,
                ["fatal"] = input.Fatal,
            };
            if (exceptionType != null) body["exceptionType"] = exceptionType;
            // An exception that names nothing at all is still a crash: the server needs one of them.
            if (message != null) body["message"] = message;
            else if (exceptionType == null && frames.Count == 0 && input.Kind == "EXCEPTION") body["message"] = "Unknown error";
            if (frames.Count > 0) body["frames"] = frames;
            body["platform"] = input.Opts.Platform;
            body["build"] = input.Build ?? input.Opts.Build;
            if (!string.IsNullOrEmpty(input.SessionId)) body["sessionId"] = input.SessionId;
            body["occurredAt"] = input.OccurredAt;
            if (input.Opts.Device != null)
            {
                var device = JObject.FromObject(input.Opts.Device, JsonSerializer.Create(Json.Settings));
                if (device.Count > 0) body["device"] = device;
            }
            var memory = new JObject();
            if (input.UsedMb.HasValue) memory["usedMb"] = input.UsedMb.Value;
            if (input.AvailableMb.HasValue) memory["availableMb"] = input.AvailableMb.Value;
            if (input.LowMemory.HasValue) memory["lowMemory"] = input.LowMemory.Value;
            if (memory.Count > 0) body["memory"] = memory;
            if (!string.IsNullOrEmpty(input.Opts.Locale)) body["locale"] = input.Opts.Locale;
            if (level.Length > 0) body["level"] = level;
            if (p != null && !string.IsNullOrEmpty(p.Area) && p.Area.Length <= 100 && Finite(p.X) && Finite(p.Y))
            {
                var position = new JObject { ["area"] = p.Area, ["x"] = p.X, ["y"] = p.Y };
                if (p.Z.HasValue && Finite(p.Z.Value)) position["z"] = p.Z.Value;
                body["position"] = position;
            }
            if (crumbs.Count > 0) body["breadcrumbs"] = crumbs;
            if (log.Length > 0) body["log"] = log;
            return body;
        }
    }

    /// <summary>One launch of the app on this device, kept while it runs: the next launch reads how it ended.</summary>
    internal sealed class Launch
    {
        [JsonProperty("id")] public string Id = "";
        [JsonProperty("owner")] public string Owner = "";
        [JsonProperty("build")] public string Build = "";
        [JsonProperty("sessionId")] public string? SessionId;
        [JsonProperty("startedAt")] public long StartedAt;
        [JsonProperty("beatAt")] public long BeatAt;
        /// <summary>In front of the player at the last beat (an app in the background may be closed by the system).</summary>
        [JsonProperty("foreground")] public bool Foreground;
        /// <summary>The system warned about low memory shortly before the last beat.</summary>
        [JsonProperty("lowMemory")] public bool LowMemory;
        [JsonProperty("usedMb")] public int? UsedMb;
        [JsonProperty("availableMb")] public int? AvailableMb;
    }

    internal sealed class LaunchJudgement
    {
        internal List<Launch> Dead = new List<Launch>();
        internal List<Launch> Crashed = new List<Launch>();
        internal List<Launch> Oom = new List<Launch>();
        internal List<long> Ends = new List<long>();
        internal bool CrashLoop;
    }

    internal sealed class CrashLoopState
    {
        [JsonProperty("ends")] public List<long> Ends = new List<long>();
    }

    internal static class CrashLaunches
    {
        /// <summary>A launch not seen for this long is over.</summary>
        internal const long DeadAfterMs = 30_000;
        /// <summary>A launch that ends within this is an early end; two in a row are a crash loop.</summary>
        internal const long EarlyMs = 30_000;
        internal const long LoopWindowMs = 10 * 60_000;

        /// <summary>
        /// Launches of earlier runs that are over (not seen for 30 s): which ended in front of the player without
        /// closing, which of those had a low-memory warning just before (the only evidence of an out-of-memory end),
        /// and whether the last two such ends came within their first seconds (a crash loop).
        /// </summary>
        internal static LaunchJudgement Judge(IEnumerable<Launch> launches, long now, IEnumerable<long> earlierEnds)
        {
            var dead = launches.Where(l => now - l.BeatAt > DeadAfterMs).OrderBy(l => l.BeatAt).ToList();
            var crashed = dead.Where(l => l.Foreground).ToList();
            var oom = crashed.Where(l => l.LowMemory).ToList();
            var ends = earlierEnds.Where(t => now - t < LoopWindowMs).ToList();
            foreach (var l in crashed)
            {
                if (l.BeatAt - l.StartedAt < EarlyMs) ends.Add(l.BeatAt);
                else ends.Clear();
            }
            if (ends.Count > 5) ends = ends.Skip(ends.Count - 5).ToList();
            return new LaunchJudgement { Dead = dead, Crashed = crashed, Oom = oom, Ends = ends, CrashLoop = ends.Count >= 2 };
        }
    }
}
