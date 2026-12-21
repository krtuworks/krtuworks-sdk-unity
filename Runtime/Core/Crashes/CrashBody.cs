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

namespace Krtuworks.Internal
{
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
            var kept = TextLimits.ClipTail(log, LogChars);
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
            var level = input.StatsOn && input.Level != null ? TextLimits.Clip(input.Level.Trim(), 200) : "";
            var p = input.StatsOn ? input.Position : null;
            var exceptionType = string.IsNullOrEmpty(input.ExceptionType) ? null : TextLimits.Clip(input.ExceptionType!, 200);
            var message = string.IsNullOrEmpty(input.Message) ? null : TextLimits.Clip(input.Message!, MaxMessage);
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
}
