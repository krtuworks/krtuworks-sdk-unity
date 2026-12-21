#nullable enable
using Krtuworks.Internal;
using System;
using Newtonsoft.Json.Linq;

namespace Krtuworks
{
    /// <summary>How the server's announcement JSON is read: one announcement, a time, a button's end.</summary>
    internal static class AnnouncementParse
    {
        internal static int Int(JToken? token, int fallback) => token?.Type == JTokenType.Integer ? (int)token : token?.Type == JTokenType.Float ? (int)(double)token : fallback;
        internal static string Text(JToken? token) => token?.Type == JTokenType.String ? (string)token! : "";
        internal static string? TextOrNull(JToken? token) => token?.Type == JTokenType.String ? (string?)token : null;

        /// <summary>Reads one announcement as the server sent it; one without an id or ticket is no announcement.</summary>
        internal static AnnouncementItem? ItemOf(JToken? token, bool inbox = false)
        {
            if (!(token is JObject raw)) return null;
            var id = Text(raw["id"]);
            var ticket = Text(raw["ticket"]);
            if (id.Length == 0 || ticket.Length == 0) return null;
            AnnouncementItem item = inbox
                ? new InboxAnnouncement { Read = raw["read"]?.Type == JTokenType.Boolean && (bool)raw["read"]!, Closed = raw["closed"]?.Type == JTokenType.Boolean && (bool)raw["closed"]!, PopupEnded = raw["popupEnded"]?.Type == JTokenType.Boolean && (bool)raw["popupEnded"]! }
                : new AnnouncementItem();
            item.Id = id;
            item.Ticket = ticket;
            item.Title = Text(raw["title"]);
            item.Body = Text(raw["body"]);
            item.Locale = Text(raw["locale"]);
            if (raw["image"] is JObject image && Text(image["url"]).Length > 0) item.Image = new AnnouncementImage { Url = Text(image["url"]), Width = Int(image["width"], 0), Height = Int(image["height"], 0) };
            if (raw["button"] is JObject button)
            {
                var kind = Text(button["kind"]);
                if ((kind == "url" || kind == "deeplink") && Text(button["target"]).Length > 0) item.Button = new AnnouncementButton { Label = Text(button["label"]), Kind = kind, Target = Text(button["target"]) };
            }
            item.Priority = Int(raw["priority"], 0);
            item.StartsAt = Text(raw["startsAt"]);
            item.EndsAt = Text(raw["endsAt"]);
            item.InboxUntil = Text(raw["inboxUntil"]);
            item.ButtonUntil = TextOrNull(raw["buttonUntil"]);
            item.RepeatHours = Int(raw["repeatHours"], 24);
            return item;
        }

        internal static long? TimeOf(string? iso) =>
            !string.IsNullOrEmpty(iso) && DateTimeOffset.TryParse(iso, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var at)
                ? at.ToUnixTimeMilliseconds() : (long?)null;

        /// <summary>The button as it stands at <paramref name="nowMs"/> (server time): none after its end.</summary>
        internal static AnnouncementButton? ButtonAt(AnnouncementItem item, long nowMs)
        {
            if (item.Button == null) return null;
            var until = TimeOf(item.ButtonUntil);
            return until.HasValue && nowMs >= until.Value ? null : item.Button;
        }
    }
}
