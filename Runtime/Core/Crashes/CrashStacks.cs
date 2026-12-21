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
                    if (name.Length > 0 && !name.StartsWith("<", StringComparison.Ordinal)) file = TextLimits.Clip(name, 500);
                    if (file != null && w.Groups["line"].Success && int.TryParse(w.Groups["line"].Value, out var n) && n > 0) line = n;
                }
            }
            return new CrashFrame { Function = TextLimits.Clip(fn, 500), File = file, Line = line, InApp = IsApp(fn, file) };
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
                ExceptionType = TextLimits.Clip(e.GetType().FullName ?? e.GetType().Name, 200),
                Message = string.IsNullOrEmpty(e.Message) ? null : TextLimits.Clip(e.Message, MaxMessage),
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
                thrown.ExceptionType = TextLimits.Clip(m.Groups["type"].Value, 200);
                var message = m.Groups["message"].Value.Trim();
                thrown.Message = message.Length > 0 ? TextLimits.Clip(message, MaxMessage) : null;
            }
            else thrown.Message = text.Trim().Length > 0 ? TextLimits.Clip(text.Trim(), MaxMessage) : null;
            return thrown;
        }
    }
}
