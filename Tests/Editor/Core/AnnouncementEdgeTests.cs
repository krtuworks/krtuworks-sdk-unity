#nullable enable
using System;
using NUnit.Framework;

namespace Krtuworks.Tests
{
    /// <summary>The small decisions of the announcement types.</summary>
    public class AnnouncementEdgeTests
    {
        static readonly long End = new DateTimeOffset(2026, 12, 20, 0, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();

        static AnnouncementItem Item(AnnouncementButton? button, string? until) => new AnnouncementItem { Id = "a", Button = button, ButtonUntil = until };

        [Test]
        public void AButtonIsGoneAtItsEnd_NotBefore_AnUnreadableEndOrNoEndLeavesItAlone_NoButtonStaysNone()
        {
            var button = new AnnouncementButton { Label = "Open", Kind = "url", Target = "https://krtuworks.com" };
            var until = "2026-12-20T00:00:00Z";
            Assert.That(Announcements.ButtonAt(Item(button, until), End - 1), Is.SameAs(button), "control: before its end it is shown");
            Assert.That(Announcements.ButtonAt(Item(button, until), End), Is.Null, "at its end it is gone");
            Assert.That(Announcements.ButtonAt(Item(button, until), End + 1), Is.Null);
            Assert.That(Announcements.ButtonAt(Item(button, null), long.MaxValue), Is.SameAs(button), "no end: always");
            Assert.That(Announcements.ButtonAt(Item(button, "not a time"), long.MaxValue), Is.SameAs(button), "an end that cannot be read is no end");
            Assert.That(Announcements.ButtonAt(Item(null, until), 0), Is.Null);
        }

        sealed class StubScreen : IAnnouncementScreen
        {
            public string Surface => "popup";
            public System.Collections.Generic.List<AnnouncementItem> Items { get; } = new System.Collections.Generic.List<AnnouncementItem>();
            public bool IsOpen => true;
            public event Action? Changed { add { } remove { } }
            public bool Uncertain(string id) => false;
            public AnnouncementButton? Button(string id) => Items.Find(i => i.Id == id)?.Button;
            public void Show(string? id) { }
            public System.Threading.Tasks.Task<AnnouncementAction?> PressAsync(string id) => System.Threading.Tasks.Task.FromResult<AnnouncementAction?>(null);
            public void Close() { }
        }

        static AnnouncementItem Page(string id, string ticket) => new AnnouncementItem { Id = id, Title = $"Title {id}", Body = "body", Ticket = ticket, Button = new AnnouncementButton { Label = "Go", Kind = "url", Target = "https://krtuworks.com" } };

        [Test]
        public void ACheckThatChangedNothingNeedsNoRedraw_ControlAChangedTextDoes()
        {
            var screen = new StubScreen();
            screen.Items.AddRange(new[] { Page("a", "t1"), Page("b", "t1") });
            var first = AnnouncementViewRules.Signature(screen);
            foreach (var item in screen.Items) item.Ticket = "t2";
            Assert.That(AnnouncementViewRules.Signature(screen), Is.EqualTo(first), "a new ticket is not drawn");
            screen.Items[0].Title = "Changed";
            Assert.That(AnnouncementViewRules.Signature(screen), Is.Not.EqualTo(first));
        }

        [Test]
        public void AWithdrawnPageIsReplacedByTheOneNowInItsPlace_NeverThePageOneForAll()
        {
            var items = new[] { Page("a", "t"), Page("b", "t"), Page("c", "t") };
            Assert.That(AnnouncementViewRules.Settle(items, "b", 1), Is.EqualTo("b"), "control: a page that is still there stays");
            Assert.That(AnnouncementViewRules.Settle(new[] { items[0], items[2] }, "b", 1), Is.EqualTo("c"), "a middle page: its follower");
            Assert.That(AnnouncementViewRules.Settle(new[] { items[0], items[1] }, "c", 2), Is.EqualTo("b"), "the last page: the one before it");
            Assert.That(AnnouncementViewRules.Settle(new[] { items[1], items[2] }, "a", 0), Is.EqualTo("b"), "the first page: its follower");
        }
    }
}
