#nullable enable
using System.Collections.Generic;

namespace Krtuworks
{
    /// <summary>Where an announcement shows: the window (`popup`) or the "Announcements" section (`inbox`).</summary>
    public static class AnnouncementSurfaces
    {
        public const string Popup = "popup";
        public const string Inbox = "inbox";
    }

    /// <summary>
    /// What <see cref="Announcements.CheckAsync"/> says about an announcement on screen. Visible: its current form.
    /// Hidden, withdrawn, scheduled (that surface's time has not begun), ended (that surface's time is over), unknown:
    /// take it off the screen. Deferred: keep it, its button off, ask again. A state this SDK does not know is taken off too.
    /// </summary>
    public static class AnnouncementStates
    {
        public const string Visible = "visible";
        public const string Hidden = "hidden";
        public const string Withdrawn = "withdrawn";
        public const string Scheduled = "scheduled";
        public const string Ended = "ended";
        public const string Unknown = "unknown";
        public const string Deferred = "deferred";
    }

    public sealed class AnnouncementImage
    {
        public string Url = "";
        public int Width;
        public int Height;
    }

    public sealed class AnnouncementButton
    {
        public string Label = "";
        /// <summary>`url`: an https address, opened only on a press, in the system browser. `deeplink`: the game's own text, opened by nothing.</summary>
        public string Kind = "";
        public string Target = "";
    }

    /// <summary>One announcement in the player's language. Body text is plain: keep its line breaks, add no markup.</summary>
    public class AnnouncementItem
    {
        public string Id = "";
        public string Title = "";
        public string Body = "";
        /// <summary>The language given: the exact tag asked for, else the language alone, else the announcement's default.</summary>
        public string Locale = "";
        public AnnouncementImage? Image;
        public AnnouncementButton? Button;
        public int Priority;
        public string StartsAt = "";
        /// <summary>The popup's end.</summary>
        public string EndsAt = "";
        public string InboxUntil = "";
        public string? ButtonUntil;
        public int RepeatHours = 24;
        /// <summary>The server's proof it gave this announcement to this player; the SDK sends it back with every event.</summary>
        public string Ticket = "";
    }

    public sealed class InboxAnnouncement : AnnouncementItem
    {
        public bool Read;
        public bool Closed;
        /// <summary>The popup's time is over; the announcement stays in the inbox until <see cref="AnnouncementItem.InboxUntil"/>.</summary>
        public bool PopupEnded;
    }

    public sealed class AnnouncementPopup
    {
        /// <summary>The window's pages, in order. None: no window.</summary>
        public List<AnnouncementItem> Pages = new List<AnnouncementItem>();
        /// <summary>More announcements wait for a later launch.</summary>
        public bool More;
        public int UnreadCount;
    }

    public sealed class AnnouncementInbox
    {
        public List<InboxAnnouncement> Items = new List<InboxAnnouncement>();
        public int UnreadCount;
        /// <summary>True for the copy kept on this device (no server answer now): it may not be current, and its buttons do not work.</summary>
        public bool Stale;
    }

    public sealed class AnnouncementCheck
    {
        public string Id = "";
        public string Surface = "";
        /// <summary>One of <see cref="AnnouncementStates"/>.</summary>
        public string State = "";
        public AnnouncementItem? Item;
    }

    /// <summary>What a button press may open; the game opens it (a URL in the system browser, a deeplink in its own way).</summary>
    public sealed class AnnouncementAction
    {
        public string Id = "";
        public string Kind = "";
        public string Target = "";
    }

    public sealed class AnnouncementSettings
    {
        public int OpenRefreshSeconds;
        public int OfflineDays;
        public long SettingsVersion;
    }

    public sealed class AnnouncementsFlushResult
    {
        public int Sent;
        public string? StoppedBy;
    }
}
