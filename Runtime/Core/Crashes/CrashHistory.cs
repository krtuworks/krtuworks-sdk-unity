#nullable enable
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Krtuworks.Internal
{
    /// <summary>What the next report says of the moment before it: the events the SDK kept and the game's log lines, each tagged with the player it happened for.</summary>
    internal sealed class CrashHistory
    {
        sealed class Noted<T>
        {
            internal string Owner = "";
            internal T Item = default!;
        }

        readonly List<Noted<JObject>> breadcrumbs = new List<Noted<JObject>>();
        readonly List<Noted<string>> logLines = new List<Noted<string>>();
        int logChars;

        internal void NoteEvent(string who, WireEvent e)
        {
            var entry = new JObject { ["at"] = e.CreatedAt, ["type"] = e.Type };
            if (e.Data != null && e.Data.ToString(Formatting.None).Length <= CrashBody.BreadcrumbDataChars) entry["data"] = e.Data.DeepClone();
            lock (breadcrumbs)
            {
                breadcrumbs.Add(new Noted<JObject> { Owner = who, Item = entry });
                if (breadcrumbs.Count > CrashBody.Breadcrumbs) breadcrumbs.RemoveAt(0);
            }
        }

        internal void Log(string who, string message)
        {
            var text = message ?? "";
            var line = $"{Clock.IsoNow()} {TextLimits.Clip(text, 1000)}";
            lock (logLines)
            {
                logLines.Add(new Noted<string> { Owner = who, Item = line });
                logChars += line.Length + 1;
                while (logChars > CrashBody.LogChars && logLines.Count > 0)
                {
                    logChars -= logLines[0].Item.Length + 1;
                    logLines.RemoveAt(0);
                }
            }
        }

        /// <summary>The breadcrumbs and the log of <paramref name="who"/>: another player's history never goes into their report.</summary>
        internal (List<JObject> Crumbs, string Log) Of(string who)
        {
            List<JObject> crumbs;
            string log;
            lock (breadcrumbs) crumbs = breadcrumbs.Where(b => b.Owner == who).Select(b => b.Item).ToList();
            lock (logLines) log = string.Join("\n", logLines.Where(l => l.Owner == who).Select(l => l.Item));
            return (crumbs, log);
        }

        internal void Move(string from, string to)
        {
            lock (breadcrumbs)
                foreach (var b in breadcrumbs.Where(b => b.Owner == from)) b.Owner = to;
            lock (logLines)
                foreach (var l in logLines.Where(l => l.Owner == from)) l.Owner = to;
        }

        internal void Drop(string who)
        {
            lock (breadcrumbs) breadcrumbs.RemoveAll(b => b.Owner == who);
            lock (logLines)
            {
                logLines.RemoveAll(l => l.Owner == who);
                logChars = logLines.Sum(l => l.Item.Length + 1);
            }
        }
    }
}
