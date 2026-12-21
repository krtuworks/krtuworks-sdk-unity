#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;
using UnityEngine.UIElements;

namespace Krtuworks.Unity
{
    /// <summary>
    /// The "Announcements" section on an open screen: the list (newest first, unread marked), then one announcement read in full
    /// with Back. An offline copy is marked as possibly out of date, its buttons off.
    /// </summary>
    internal sealed class AnnouncementInboxView
    {
        readonly IAnnouncementScreen screen;
        readonly AnnouncementContext c;
        readonly bool stale;
        readonly VisualElement backdrop = new VisualElement();
        readonly VisualElement box = new VisualElement();
        readonly UiInputMode input = new UiInputMode();
        readonly UiInputGuard guard;
        readonly AnnouncementPictures pictures;
        readonly HashSet<string> read;
        readonly TaskCompletionSource<AnnouncementAction?> done = new TaskCompletionSource<AnnouncementAction?>();
        readonly List<VisualElement> shimmer = new List<VisualElement>();
        string? open;
        string? lastRow;
        string? busy;
        bool finished;
        string drawn = "";
        bool focusList = true;
        bool focusRead = true;

        AnnouncementInboxView(AnnouncementContext context, IAnnouncementScreen screen, bool stale)
        {
            c = context;
            this.screen = screen;
            this.stale = stale;
            read = new HashSet<string>(screen.Items.OfType<InboxAnnouncement>().Where(i => i.Read).Select(i => i.Id));
            pictures = new AnnouncementPictures(Draw, c.LoadPicture);
            guard = new UiInputGuard(c.NowMs);
        }

        internal static Task<AnnouncementAction?> RunAsync(AnnouncementContext context, IAnnouncementScreen screen, bool stale)
        {
            var view = new AnnouncementInboxView(context, screen, stale);
            view.Open();
            return view.done.Task;
        }

        void Open()
        {
            backdrop.AddToClassList("kw-root");
            backdrop.AddToClassList("kw-backdrop");
            box.AddToClassList("kw-box");
            backdrop.Add(box);
            c.Layer().Add(backdrop);
            AnnouncementParts.WatchInput(backdrop, input);
            AnnouncementParts.Shimmer(backdrop, shimmer);
            backdrop.RegisterCallback<KeyDownEvent>(e =>
            {
                if (e.keyCode != KeyCode.Escape && e.keyCode != KeyCode.JoystickButton1) return;
                Later(Cancel);
                e.StopPropagation();
            }, TrickleDown.TrickleDown);
            backdrop.RegisterCallback<NavigationCancelEvent>(e =>
            {
                Later(Cancel);
                e.StopPropagation();
            });
            input.Changed += Draw;
            screen.Changed += OnChanged;
            Draw();
        }

        void OnChanged()
        {
            // A check that found nothing changed leaves the section as it is (the scroll and the focus stay).
            if (!finished && screen.IsOpen && AnnouncementViewRules.Signature(screen) != drawn) Draw();
        }

        /// <summary>Changes the screen on the next tick: a click or key handler must not be taken apart by what it triggers.</summary>
        void Later(Action work) => backdrop.schedule.Execute(work);

        void Cancel()
        {
            if (open != null) Back();
            else Close();
        }

        void Finish(AnnouncementAction? action)
        {
            if (finished) return;
            finished = true;
            screen.Changed -= OnChanged;
            pictures.Stop();
            backdrop.RemoveFromHierarchy();
            done.TrySetResult(action);
        }

        void Close()
        {
            screen.Close();
            Finish(null);
        }

        void Back()
        {
            lastRow = open;
            open = null;
            screen.Show(null);
            focusList = true;
            Draw();
        }

        void OpenItem(string id)
        {
            open = id;
            read.Add(id);
            focusRead = true;
            screen.Show(id);
            Draw();
        }

        async Task PressAsync(string id)
        {
            if (busy != null || screen.Button(id) == null || !guard.Open) return;
            busy = id;
            Draw();
            var action = await screen.PressAsync(id);
            busy = null;
            if (action != null)
            {
                AnnouncementParts.Open(action, c.OpenUrl);
                Finish(action);
                return;
            }
            if (!screen.IsOpen)
            {
                Finish(null);
                return;
            }
            if (!screen.Items.Any(i => i.Id == id))
            {
                open = null;
                c.Notice(c.Texts.Get("ann.gone"));
            }
            Draw();
        }

        string Day(AnnouncementItem item) =>
            DateTimeOffset.TryParse(item.StartsAt, CultureInfo.InvariantCulture, DateTimeStyles.None, out var at) ? at.ToLocalTime().ToString("MMM d", c.Culture) : "";

        void Draw()
        {
            if (finished) return;
            var pad = input.Controller;
            drawn = AnnouncementViewRules.Signature(screen);
            box.Clear();
            shimmer.Clear();
            var close = AnnouncementParts.IconButton("kw-box-ib", IconKind.Close, pad ? "B" : null, () => Later(Close));
            var item = open != null ? screen.Items.FirstOrDefault(i => i.Id == open) : null;
            if (item == null)
            {
                open = null;
                DrawList(close);
                return;
            }
            DrawRead(item, close);
        }

        VisualElement? StaleBanner()
        {
            if (!stale || (screen is AnnouncementScreen kept && !kept.Stale)) return null;
            var banner = AnnouncementParts.Box("kw-box-stale");
            banner.Add(KrtuworksIcons.Make(IconKind.Offline, "kw-box-stale-icon"));
            banner.Add(KrtuworksUiScreens.Text(c.Texts.Get("ann.stale"), "kw-box-stale-text"));
            return banner;
        }

        void DrawList(Button close)
        {
            var items = screen.Items;
            box.EnableInClassList("kw-box--bare", items.Count == 0);
            var head = AnnouncementParts.Box("kw-box-head");
            head.Add(KrtuworksUiScreens.Text(c.Texts.Get("ann.title"), "kw-box-title"));
            head.Add(close);
            box.Add(head);
            var banner = StaleBanner();
            if (banner != null) box.Add(banner);
            if (items.Count == 0)
            {
                box.Add(KrtuworksUiScreens.Text(c.Texts.Get("ann.empty"), "kw-box-empty"));
                backdrop.schedule.Execute(() => close.Focus());
                return;
            }
            var list = new ScrollView(ScrollViewMode.Vertical);
            list.AddToClassList("kw-box-list");
            list.horizontalScrollerVisibility = ScrollerVisibility.Hidden;
            Button? first = null;
            Button? again = null;
            foreach (var it in items)
            {
                var id = it.Id;
                var unread = !read.Contains(id);
                var row = new Button();
                row.AddToClassList("kw-box-row");
                if (unread) row.AddToClassList("kw-box-row--unread");
                var thumb = AnnouncementParts.Box("kw-box-thumb");
                var texture = it.Image != null ? pictures.Of(it) == AnnouncementPictures.State.Ready ? pictures.Texture(it) : null : null;
                if (texture != null) thumb.Add(new Image { image = texture, scaleMode = ScaleMode.ScaleAndCrop, pickingMode = PickingMode.Ignore });
                else thumb.Add(KrtuworksIcons.Make(IconKind.Megaphone, "kw-box-thumb-icon"));
                row.Add(thumb);
                var text = AnnouncementParts.Box("kw-box-row-text");
                text.Add(KrtuworksUiScreens.Text(it.Title, "kw-box-row-title"));
                text.Add(KrtuworksUiScreens.Text(Day(it), "kw-box-date"));
                row.Add(text);
                var dot = AnnouncementParts.Box("kw-box-udot");
                dot.EnableInClassList("kw-box-udot--read", !unread);
                row.Add(dot);
                row.clicked += () => Later(() => OpenItem(id));
                list.Add(row);
                first ??= row;
                if (id == lastRow) again = row;
            }
            box.Add(list);
            if (focusList)
            {
                focusList = false;
                var target = again ?? first;
                backdrop.schedule.Execute(() => target?.Focus());
            }
        }

        void DrawRead(AnnouncementItem item, Button close)
        {
            box.EnableInClassList("kw-box--bare", false);
            var head = AnnouncementParts.Box("kw-box-head", "kw-box-head--sub");
            var back = AnnouncementParts.IconButton("kw-box-ib", IconKind.Back, null, () => Later(Back));
            head.Add(back);
            head.Add(KrtuworksUiScreens.Text(c.Texts.Get("ann.title"), "kw-box-title"));
            head.Add(close);
            box.Add(head);
            var banner = StaleBanner();
            if (banner != null) box.Add(banner);
            var body = new ScrollView(ScrollViewMode.Vertical);
            body.AddToClassList("kw-box-read");
            body.horizontalScrollerVisibility = ScrollerVisibility.Hidden;
            var content = AnnouncementParts.Box("kw-box-read-content");
            var pic = AnnouncementParts.Picture(item, pictures.Of(item), pictures.Texture(item), shimmer, () => backdrop.resolvedStyle.height, "kw-box-read-pic");
            if (pic != null) content.Add(pic);
            var title = KrtuworksUiScreens.Text(item.Title, "kw-ann-title");
            title.EnableInClassList("kw-box-read-title", pic == null);
            content.Add(title);
            content.Add(KrtuworksUiScreens.Text(Day(item), "kw-box-read-date"));
            content.Add(KrtuworksUiScreens.Text(item.Body, "kw-ann-body"));
            body.Add(content);
            box.Add(body);
            var button = screen.Button(item.Id) ?? (screen.Uncertain(item.Id) ? item.Button : null);
            Button? primary = null;
            if (button != null)
            {
                var off = screen.Uncertain(item.Id);
                var id = item.Id;
                var foot = AnnouncementParts.Box("kw-box-foot");
                primary = AnnouncementParts.Primary(button, input.Controller, busy == id, off, () => Later(() => _ = KrtuworksUiScreens.Quietly(PressAsync(id))));
                foot.Add(primary);
                if (off) foot.Add(KrtuworksUiScreens.Text(c.Texts.Get("ann.stale"), "kw-ann-hint"));
                box.Add(foot);
            }
            var wanted = primary != null && screen.Button(item.Id) != null ? primary : back;
            if (focusRead)
            {
                focusRead = false;
                backdrop.schedule.Execute(() => wanted.Focus());
            }
        }
    }
}
