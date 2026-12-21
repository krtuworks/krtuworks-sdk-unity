#nullable enable
using Krtuworks.Internal;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace Krtuworks
{
    /// <summary>The ticket of every announcement this run has seen, per player: an event or a check names an announcement by it. The kept copy answers for one this run has not seen.</summary>
    internal sealed class AnnouncementTickets
    {
        readonly AnnouncementCopies copies;
        readonly object gate = new object();
        readonly Dictionary<string, Dictionary<string, string>> tickets = new Dictionary<string, Dictionary<string, string>>();

        internal AnnouncementTickets(AnnouncementCopies copies) => this.copies = copies;

        internal void Remember(string owner, IEnumerable<AnnouncementItem> items)
        {
            lock (gate)
            {
                if (!tickets.TryGetValue(owner, out var map)) tickets[owner] = map = new Dictionary<string, string>();
                foreach (var item in items) map[item.Id] = item.Ticket;
            }
        }

        internal async Task<string?> TicketOf(string owner, string id)
        {
            lock (gate)
            {
                if (tickets.TryGetValue(owner, out var map) && map.TryGetValue(id, out var known)) return known;
            }
            var copy = await copies.LoadAsync(owner);
            var raw = (copy.Popup?.Pages ?? new JArray()).Concat(copy.Inbox?.Items ?? new JArray()).OfType<JObject>().FirstOrDefault(r => AnnouncementParse.Text(r["id"]) == id);
            var ticket = raw == null ? "" : AnnouncementParse.Text(raw["ticket"]);
            return ticket.Length > 0 ? ticket : null;
        }
    }
}
