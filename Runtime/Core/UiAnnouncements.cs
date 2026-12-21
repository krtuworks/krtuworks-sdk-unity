#nullable enable
using System;
using System.Threading.Tasks;

namespace Krtuworks
{
    /// <summary>What a drawing of the announcement window or section needs from an open screen (<see cref="AnnouncementScreen"/> is one).</summary>
    public interface IAnnouncementScreen
    {
        /// <summary>`popup` (the window) or `inbox` (the "Announcements" section).</summary>
        string Surface { get; }
        System.Collections.Generic.List<AnnouncementItem> Items { get; }
        bool IsOpen { get; }
        /// <summary>The screen's announcements changed (one left, a text or button changed, one became uncertain).</summary>
        event Action? Changed;
        bool Uncertain(string id);
        AnnouncementButton? Button(string id);
        /// <summary>The player is on this page or opened this announcement; null: the player left it (back to the list).</summary>
        void Show(string? id);
        Task<AnnouncementAction?> PressAsync(string id);
        void Close();
    }

    /// <summary>
    /// What a host adds to draw the announcements; a host that does not implement it shows none. Each call resolves with the
    /// action of the button the player pressed (an https address is already open in the browser; a deep link is the game's to
    /// follow), or null when the player closed the screen or its announcements left.
    /// </summary>
    public interface IUiAnnouncementHost
    {
        /// <summary>The launch window: one window, its pages a carousel.</summary>
        Task<AnnouncementAction?> ShowAnnouncementsAsync(IAnnouncementScreen screen);
        /// <summary>The "Announcements" section: the list, one announcement read in full; <paramref name="stale"/> marks a kept copy.</summary>
        Task<AnnouncementAction?> ShowAnnouncementInboxAsync(IAnnouncementScreen screen, bool stale);
    }

    /// <summary>A press of A or Enter this soon after the window appears is ignored (a player still going through a splash).</summary>
    public sealed class UiInputGuard
    {
        public const long Ms = 500;
        readonly Func<long> nowMs;
        readonly long shownAt;

        public UiInputGuard(Func<long> nowMs)
        {
            this.nowMs = nowMs;
            shownAt = nowMs();
        }

        public bool Open => nowMs() - shownAt >= Ms;
    }

    /// <summary>
    /// Whether the buttons show controller glyphs: only after controller input, and mouse, key or touch input takes them away.
    /// The engine cannot say where a navigation event came from, so it is taken as the controller's when no key or pointer
    /// event came in the same frame.
    /// </summary>
    public sealed class UiInputMode
    {
        int keyFrame = -1;
        int pointerFrame = -1;

        public bool Controller { get; private set; }

        /// <summary>The mode changed (draw again).</summary>
        public event Action? Changed;

        public void NoteKey(int frame)
        {
            keyFrame = frame;
            Set(false);
        }

        public void NotePointer(int frame)
        {
            pointerFrame = frame;
            Set(false);
        }

        /// <summary>A navigation event (submit, cancel, move) of <paramref name="frame"/>; call it after the frame's other events were seen.</summary>
        public void NoteNavigation(int frame)
        {
            if (keyFrame != frame && pointerFrame != frame) Set(true);
        }

        void Set(bool controller)
        {
            if (Controller == controller) return;
            Controller = controller;
            Listeners.Tell(Changed);
        }
    }

    /// <summary>
    /// The size of the ready-made screens on the panel. The style sheet is written at the 1280x800 design size (factor 1), where
    /// its smallest text is <see cref="SmallestTextPx"/>. Valve's Steam Deck rule: at 1280x800 no on-screen character under 9 px
    /// tall, which is no text under <see cref="DeckMinTextPx"/> here; so a game's scale is never taken below
    /// <see cref="FloorScale"/>, whatever it passes.
    /// </summary>
    public static class UiScale
    {
        public const float DesignWidth = 1280f;
        public const float DesignHeight = 800f;
        /// <summary>The width a portrait screen (a phone, a tall tablet) is designed for.</summary>
        public const float DesignPortraitWidth = 750f;
        /// <summary>A phone's factor never falls under this (one design unit is 1 px there).</summary>
        public const float PhoneMinFactor = 0.8f;
        public const float DeckMinTextPx = 17f;
        /// <summary>The smallest font size in the package's style sheets at factor 1.</summary>
        public const float SmallestTextPx = 17.5f;

        public static float FloorScale => DeckMinTextPx / SmallestTextPx;

        /// <summary>
        /// The panel's scale for a screen of <paramref name="width"/> x <paramref name="height"/> pixels. With no game scale it grows
        /// with the screen like a game's interface (1 at 1280x800, the same proportions at 1920x1080); with one it is that scale
        /// (1 = the 1280x800 design size), never under <see cref="FloorScale"/>.
        /// </summary>
        public static float Factor(int width, int height, float? scale)
        {
            if (scale.HasValue && scale.Value > 0f) return Math.Max(scale.Value, FloorScale);
            if (width <= 0 || height <= 0) return 1f;
            var across = height > width ? DesignPortraitWidth : DesignWidth;
            return Math.Max(PhoneMinFactor, Math.Min(height / DesignHeight, width / across));
        }
    }

    /// <summary>What the announcement window and section decide from their screen, apart from the engine's drawing.</summary>
    public static class AnnouncementViewRules
    {
        /// <summary>What a screen shows, as text: two reads that are equal need no redraw (the check ticket changes with every read and is not drawn).</summary>
        public static string Signature(IAnnouncementScreen screen)
        {
            var parts = new System.Collections.Generic.List<string>();
            foreach (var item in screen.Items)
            {
                var button = screen.Button(item.Id);
                parts.Add(string.Join("\u001f", new[]
                {
                    item.Id, item.Title, item.Body, item.Locale, item.Image?.Url ?? "", item.Button?.Label ?? "", item.Button?.Kind ?? "", item.Button?.Target ?? "",
                    button == null ? "-" : $"{button.Label}|{button.Kind}|{button.Target}", screen.Uncertain(item.Id) ? "uncertain" : "sure", (item as InboxAnnouncement)?.Read == true ? "read" : "unread",
                }));
            }
            return string.Join("\u001e", parts);
        }

        /// <summary>The page on show once the pages changed: the same page while it is still there, else the one now in its place (never the first for all). `at` is where the page was.</summary>
        public static string Settle(System.Collections.Generic.IReadOnlyList<AnnouncementItem> items, string current, int at)
        {
            foreach (var item in items) if (item.Id == current) return current;
            return items[Math.Min(items.Count - 1, Math.Max(0, at))].Id;
        }
    }
}
