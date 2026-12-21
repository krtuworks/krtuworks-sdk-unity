#nullable enable
using Krtuworks.Internal;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace Krtuworks
{
    /// <summary>The server's word on announcements on screen: asked by id, each on its own surface's rule, in the pieces the server allows.</summary>
    internal sealed class AnnouncementChecks
    {
        /// <summary>How long a button press waits for the server's word before it does nothing.</summary>
        internal const int PressCheckMs = 2_000;

        readonly AnnouncementWire wire;
        readonly Api api;
        readonly AnnouncementCopies copies;
        readonly AnnouncementModule module;
        readonly AnnouncementTickets tickets;
        readonly AnnouncementTiming timing;
        readonly object gate = new object();
        int maxItems = int.MaxValue;

        internal AnnouncementChecks(AnnouncementWire wire, Api api, AnnouncementCopies copies, AnnouncementModule module, AnnouncementTickets tickets, AnnouncementTiming timing)
        {
            this.wire = wire;
            this.api = api;
            this.copies = copies;
            this.module = module;
            this.tickets = tickets;
            this.timing = timing;
        }

        /// <summary>
        /// Asks the server about announcements on screen, by id, each on its own surface's rule (a list read is no proof of a
        /// withdrawal). Sent in pieces the server allows (`too_many_items` splits the rest in the same call). What was not
        /// answered within <paramref name="timeoutMs"/> (null: no limit) is left out of the result.
        /// </summary>
        internal async Task<List<AnnouncementCheck>> CheckAsync(string owner, IEnumerable<(string Id, string Surface)> items, int? timeoutMs)
        {
            var asked = new List<(string Id, string Ticket, string Surface)>();
            foreach (var (id, surface) in items)
            {
                var ticket = await tickets.TicketOf(owner, id);
                if (ticket != null) asked.Add((id, ticket, surface));
            }
            return await CheckTicketsAsync(owner, asked, timeoutMs, _ => { });
        }

        internal async Task<List<AnnouncementCheck>> CheckTicketsAsync(string owner, IReadOnlyList<(string Id, string Ticket, string Surface)> items, long? budgetMs, Action<List<AnnouncementCheck>> take)
        {
            var started = timing.ElapsedMs;
            var output = new List<AnnouncementCheck>();
            var rest = items.ToList();
            var ticket = module.Ticket();
            while (rest.Count > 0)
            {
                if (module.IsOff) break;
                long? left = budgetMs.HasValue ? budgetMs.Value - (timing.ElapsedMs - started) : (long?)null;
                if (left.HasValue && left.Value <= 0) break;
                int size;
                lock (gate) size = Math.Min(maxItems, rest.Count);
                var piece = rest.Take(size).ToList();
                var body = new JObject
                {
                    ["platform"] = wire.Platform,
                    ["items"] = new JArray(piece.Select(p => new JObject { ["id"] = p.Id, ["ticket"] = p.Ticket, ["surface"] = p.Surface })),
                };
                wire.AddContext(body);
                var call = api.PlayerAsync("/v1/me/announcements/check", new PlayerCall { Method = "POST", Owner = owner, Json = body });
                JObject json;
                try
                {
                    if (left.HasValue && !await timing.EndsWithin(call, left.Value))
                    {
                        _ = Background.Quietly(call);
                        break;
                    }
                    json = (await call).Json ?? new JObject();
                }
                catch (KrtuworksException err)
                {
                    if (err.Code == "too_many_items" && err.Details["maxItems"]?.Type == JTokenType.Integer && (int)err.Details["maxItems"]! >= 1)
                    {
                        // The limit fell: the rest goes in smaller pieces, in this same round.
                        lock (gate) maxItems = (int)err.Details["maxItems"]!;
                        continue;
                    }
                    if (err.Code == AnnouncementModule.DisabledCode) module.TakeDisabledAnswer(ticket);
                    break;
                }
                if (!module.Applies(ticket, true)) break;
                await copies.TakeSettingsAsync(json);
                var results = ResultsOf(json);
                tickets.Remember(owner, results.Where(r => r.Item != null).Select(r => r.Item!));
                output.AddRange(results);
                take(results);
                rest = rest.Skip(piece.Count).ToList();
            }
            return output;
        }

        static List<AnnouncementCheck> ResultsOf(JObject json) => (json["items"] as JArray ?? new JArray()).OfType<JObject>().Select(r =>
        {
            var state = AnnouncementParse.Text(r["state"]);
            return new AnnouncementCheck
            {
                Id = AnnouncementParse.Text(r["id"]),
                Surface = AnnouncementParse.Text(r["surface"]) == AnnouncementSurfaces.Inbox ? AnnouncementSurfaces.Inbox : AnnouncementSurfaces.Popup,
                State = state,
                Item = state == AnnouncementStates.Visible ? AnnouncementParse.ItemOf(r["item"]) : null,
            };
        }).ToList();
    }
}
