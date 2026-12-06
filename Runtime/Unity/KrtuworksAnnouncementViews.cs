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
    /// <summary>What the announcement screens need from their host.</summary>
    internal sealed class AnnouncementContext
    {
        internal UiTexts Texts = new UiTexts();
        internal Action<string>? OpenUrl;
        internal Func<TimeSpan, CancellationToken, Task> Delay = (_, __) => Task.CompletedTask;
        internal Func<long> NowMs = () => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        internal Action<string> Notice = _ => { };
        internal CultureInfo Culture = CultureInfo.InvariantCulture;
        /// <summary>The screen's layer: made when the screen appears.</summary>
        internal Func<VisualElement> Layer = () => new VisualElement();
        /// <summary>Loads a picture by its address.</summary>
        internal Func<string, Task<Texture2D?>> LoadPicture = KrtuworksAvatars.LoadAsync;
    }

    /// <summary>The announcements' pictures: the first page's waits up to 3 seconds, the others load behind and the screen is drawn again when one is ready.</summary>
    internal sealed class AnnouncementPictures
    {
        internal const long FirstWaitMs = 3_000;

        internal enum State { Loading, Ready, Failed }

        readonly Dictionary<string, State> states = new Dictionary<string, State>();
        readonly Dictionary<string, Texture2D> textures = new Dictionary<string, Texture2D>();
        readonly Action redraw;
        readonly Func<string, Task<Texture2D?>> load;
        bool stopped;

        internal AnnouncementPictures(Action redraw, Func<string, Task<Texture2D?>> load)
        {
            this.redraw = redraw;
            this.load = load;
        }

        internal void Stop() => stopped = true;

        /// <summary>The picture's state, or null for an announcement with none; starts loading a picture not asked for before.</summary>
        internal State? Of(AnnouncementItem item)
        {
            if (item.Image == null) return null;
            if (states.TryGetValue(item.Id, out var known)) return known;
            states[item.Id] = State.Loading;
            _ = LoadAsync(item, true);
            return State.Loading;
        }

        internal Texture2D? Texture(AnnouncementItem item) => textures.TryGetValue(item.Id, out var texture) ? texture : null;

        async Task LoadAsync(AnnouncementItem item, bool redrawWhenDone)
        {
            Texture2D? texture = null;
            try { texture = await load(item.Image!.Url); }
            catch (Exception) { texture = null; }
            if (stopped) return;
            // The first page is decided by its wait: a picture ready later never moves a page the player is reading.
            if (!redrawWhenDone && states.TryGetValue(item.Id, out var decided) && decided != State.Loading) return;
            if (texture != null) textures[item.Id] = texture;
            states[item.Id] = texture != null ? State.Ready : State.Failed;
            if (redrawWhenDone) redraw();
        }

        /// <summary>Waits for the first page's picture at most 3 seconds; not ready in time, the page opens without it and stays so.</summary>
        internal async Task FirstAsync(AnnouncementItem? item, Func<TimeSpan, CancellationToken, Task> delay)
        {
            if (item?.Image == null) return;
            states[item.Id] = State.Loading;
            using var stop = new CancellationTokenSource();
            var load = LoadAsync(item, false);
            var timer = delay(TimeSpan.FromMilliseconds(FirstWaitMs), stop.Token);
            await Task.WhenAny(load, timer);
            stop.Cancel();
            if (states[item.Id] == State.Loading) states[item.Id] = State.Failed;
        }
    }

    /// <summary>The pieces both announcement screens are built from.</summary>
    internal static class AnnouncementParts
    {
        internal static VisualElement Box(params string[] classNames)
        {
            var box = new VisualElement();
            foreach (var className in classNames) box.AddToClassList(className);
            return box;
        }

        /// <summary>A button with a drawn icon (or, for a controller, its glyph).</summary>
        internal static Button IconButton(string className, IconKind kind, string? glyph, Action click)
        {
            var button = new Button();
            button.AddToClassList(className);
            if (glyph != null) button.Add(KrtuworksUiScreens.Text(glyph, "kw-ann-glyph"));
            else button.Add(KrtuworksIcons.Make(kind, "kw-ann-icon"));
            button.clicked += click;
            return button;
        }

        /// <summary>A picture as it is drawn: its height follows the picture's own proportions up to a third of the panel, a shimmer stands in while it loads, nothing when it failed.</summary>
        internal static VisualElement? Picture(AnnouncementItem item, AnnouncementPictures.State? state, Texture2D? texture, List<VisualElement> shimmer, Func<float> panelHeight, params string[] classNames)
        {
            if (item.Image == null || state == null || state == AnnouncementPictures.State.Failed) return null;
            var pic = Box("kw-ann-pic");
            foreach (var className in classNames) pic.AddToClassList(className);
            if (state == AnnouncementPictures.State.Loading || texture == null)
            {
                pic.AddToClassList("kw-ann-pic--loading");
                shimmer.Add(pic);
            }
            else
            {
                var image = new Image { image = texture, scaleMode = ScaleMode.ScaleAndCrop };
                image.AddToClassList("kw-ann-pic-image");
                pic.Add(image);
            }
            var ratio = item.Image.Width > 0 && item.Image.Height > 0 ? (float)item.Image.Height / item.Image.Width : 9f / 16f;
            pic.RegisterCallback<GeometryChangedEvent>(e =>
            {
                if (e.newRect.width < 1f) return;
                pic.style.height = Math.Min(e.newRect.width * ratio, panelHeight() * 0.32f);
            });
            return pic;
        }

        /// <summary>The button's body: the controller glyph, the label, the "opens a page" mark, the spinner while a press is on its way.</summary>
        internal static Button Primary(AnnouncementButton button, bool controller, bool busy, bool off, Action click)
        {
            var primary = new Button();
            primary.AddToClassList("kw-button");
            primary.AddToClassList("kw-ann-primary");
            if (controller) primary.Add(KrtuworksUiScreens.Text("A", "kw-ann-glyph"));
            var label = KrtuworksUiScreens.Text(button.Label, "kw-ann-primary-label");
            primary.Add(label);
            if (button.Kind == "url") primary.Add(KrtuworksIcons.Make(IconKind.Out, "kw-ann-primary-icon"));
            if (busy)
            {
                label.AddToClassList("kw-ann-primary-label--busy");
                var spin = Box("kw-ann-spin");
                var angle = 0f;
                spin.schedule.Execute(() =>
                {
                    angle = (angle + 24f) % 360f;
                    spin.transform.rotation = Quaternion.Euler(0f, 0f, angle);
                }).Every(30);
                primary.Add(spin);
            }
            primary.SetEnabled(!off);
            primary.clicked += click;
            return primary;
        }

        internal static void Shimmer(VisualElement owner, List<VisualElement> pictures)
        {
            var high = false;
            owner.schedule.Execute(() =>
            {
                high = !high;
                foreach (var pic in pictures) pic.EnableInClassList("kw-ann-pic--hi", high);
            }).Every(650);
        }

        /// <summary>A button press on a `url` target opens only an https address.</summary>
        internal static void Open(AnnouncementAction action, Action<string>? openUrl)
        {
            if (action.Kind == "url" && openUrl != null && action.Target.StartsWith("https://", StringComparison.Ordinal)) openUrl(action.Target);
        }

        /// <summary>Wires the input the way both screens read it: keys and the pointer take the controller glyphs away, a navigation event with neither brings them.</summary>
        internal static void WatchInput(VisualElement backdrop, UiInputMode input)
        {
            backdrop.RegisterCallback<KeyDownEvent>(e => input.NoteKey(Time.frameCount), TrickleDown.TrickleDown);
            backdrop.RegisterCallback<PointerDownEvent>(e => input.NotePointer(Time.frameCount), TrickleDown.TrickleDown);
            backdrop.RegisterCallback<PointerMoveEvent>(e => input.NotePointer(Time.frameCount), TrickleDown.TrickleDown);
            void Navigated()
            {
                var frame = Time.frameCount;
                // After the frame's other events: a key's navigation event arrives with its key event.
                backdrop.schedule.Execute(() => input.NoteNavigation(frame));
            }
            backdrop.RegisterCallback<NavigationSubmitEvent>(e => Navigated(), TrickleDown.TrickleDown);
            backdrop.RegisterCallback<NavigationCancelEvent>(e => Navigated(), TrickleDown.TrickleDown);
            backdrop.RegisterCallback<NavigationMoveEvent>(e => Navigated(), TrickleDown.TrickleDown);
        }
    }

    /// <summary>
    /// The launch window on an open screen: one window, its pages a carousel (arrows, dots, swipe, Left/Right, LB/RB), one close
    /// (the button, Escape, B), each page's one button. The window takes the height of the page on show, up to the screen; a
    /// longer text scrolls inside its page.
    /// </summary>
    internal sealed class AnnouncementWindow
    {
        readonly IAnnouncementScreen screen;
        readonly AnnouncementContext c;
        readonly VisualElement backdrop = new VisualElement();
        readonly VisualElement window = new VisualElement();
        readonly UiInputMode input = new UiInputMode();
        readonly UiInputGuard guard;
        readonly AnnouncementPictures pictures;
        readonly TaskCompletionSource<AnnouncementAction?> done = new TaskCompletionSource<AnnouncementAction?>();
        readonly List<VisualElement> shimmer = new List<VisualElement>();
        string current;
        string? busy;
        string? notice;
        string focusKey = "primary";
        bool pageChanged = true;
        bool finished;
        int swipeFrom = int.MinValue;
        int swipePointer = -1;

        AnnouncementWindow(AnnouncementContext context, IAnnouncementScreen screen)
        {
            c = context;
            this.screen = screen;
            current = screen.Items[0].Id;
            pictures = new AnnouncementPictures(Draw, c.LoadPicture);
            guard = new UiInputGuard(c.NowMs);
        }

        internal static async Task<AnnouncementAction?> RunAsync(AnnouncementContext context, IAnnouncementScreen screen)
        {
            if (screen.Items.Count == 0)
            {
                screen.Close();
                return null;
            }
            var view = new AnnouncementWindow(context, screen);
            await view.pictures.FirstAsync(screen.Items[0], context.Delay);
            if (!screen.IsOpen || screen.Items.Count == 0) return null;
            view.Open();
            return await view.done.Task;
        }

        int Index => Math.Max(0, screen.Items.FindIndex(i => i.Id == current));

        void Open()
        {
            backdrop.AddToClassList("kw-root");
            backdrop.AddToClassList("kw-backdrop");
            window.AddToClassList("kw-ann");
            backdrop.Add(window);
            c.Layer().Add(backdrop);
            AnnouncementParts.WatchInput(backdrop, input);
            AnnouncementParts.Shimmer(backdrop, shimmer);
            backdrop.RegisterCallback<KeyDownEvent>(OnKey, TrickleDown.TrickleDown);
            backdrop.RegisterCallback<NavigationCancelEvent>(e =>
            {
                Later(Close);
                e.StopPropagation();
            });
            backdrop.RegisterCallback<NavigationMoveEvent>(e =>
            {
                if (e.direction != NavigationMoveEvent.Direction.Left && e.direction != NavigationMoveEvent.Direction.Right) return;
                var step = e.direction == NavigationMoveEvent.Direction.Right ? 1 : -1;
                Later(() => Go(Index + step));
                e.StopPropagation();
            }, TrickleDown.TrickleDown);
            window.RegisterCallback<PointerDownEvent>(e =>
            {
                if (e.pointerType == UnityEngine.UIElements.PointerType.mouse) return;
                swipeFrom = (int)e.position.x;
                swipePointer = e.pointerId;
            });
            window.RegisterCallback<PointerUpEvent>(e =>
            {
                if (e.pointerId != swipePointer || swipeFrom == int.MinValue) return;
                var moved = (int)e.position.x - swipeFrom;
                swipeFrom = int.MinValue;
                swipePointer = -1;
                if (moved < -60) Later(() => Go(Index + 1));
                else if (moved > 60) Later(() => Go(Index - 1));
            });
            input.Changed += Draw;
            screen.Changed += OnChanged;
            Draw();
            // The first page is on the screen now: only now is it seen.
            screen.Show(current);
        }

        /// <summary>Changes the screen on the next tick: a click or key handler must not be taken apart by what it triggers.</summary>
        void Later(Action work) => backdrop.schedule.Execute(work);

        void OnKey(KeyDownEvent e)
        {
            switch (e.keyCode)
            {
                case KeyCode.Escape:
                case KeyCode.JoystickButton1:
                    Later(Close);
                    break;
                case KeyCode.RightArrow:
                case KeyCode.JoystickButton5:
                    Later(() => Go(Index + 1));
                    break;
                case KeyCode.LeftArrow:
                case KeyCode.JoystickButton4:
                    Later(() => Go(Index - 1));
                    break;
                default:
                    return;
            }
            e.StopPropagation();
        }

        void OnChanged()
        {
            if (finished || !screen.IsOpen) return;
            if (screen.Items.Count == 0)
            {
                Close();
                return;
            }
            Draw();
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

        void Go(int to)
        {
            var items = screen.Items;
            if (to < 0 || to >= items.Count || items[to].Id == current) return;
            current = items[to].Id;
            notice = null;
            pageChanged = true;
            focusKey = "primary";
            screen.Show(current);
            Draw();
        }

        async Task PressAsync()
        {
            var item = screen.Items.Count > 0 ? screen.Items[Index] : null;
            if (item == null || busy != null || screen.Button(item.Id) == null || !guard.Open) return;
            busy = item.Id;
            Draw();
            var action = await screen.PressAsync(item.Id);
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
            if (!screen.Items.Any(i => i.Id == item.Id))
            {
                if (screen.Items.Count == 0)
                {
                    screen.Close();
                    Finish(null);
                    c.Notice(c.Texts.Get("ann.gone"));
                    return;
                }
                notice = c.Texts.Get("ann.gone");
            }
            Draw();
        }

        void Draw()
        {
            if (finished) return;
            var items = screen.Items;
            if (items.Count == 0) return;
            if (!items.Any(i => i.Id == current)) current = items[Math.Min(items.Count - 1, Index)].Id;
            var at = Index;
            var item = items[at];
            var pad = input.Controller;
            window.Clear();
            shimmer.Clear();
            window.EnableInClassList("kw-ann--single", items.Count == 1);
            var focus = new Dictionary<string, VisualElement>();

            var page = AnnouncementParts.Box("kw-ann-page");
            var pic = AnnouncementParts.Picture(item, pictures.Of(item), pictures.Texture(item), shimmer, () => backdrop.resolvedStyle.height);
            if (pic != null) page.Add(pic);
            var scroll = new ScrollView(ScrollViewMode.Vertical);
            scroll.AddToClassList("kw-ann-scroll");
            scroll.horizontalScrollerVisibility = ScrollerVisibility.Hidden;
            var text = AnnouncementParts.Box("kw-ann-text");
            if (pic == null) text.AddToClassList("kw-ann-text--nopic");
            text.Add(KrtuworksUiScreens.Text(item.Title, "kw-ann-title"));
            text.Add(KrtuworksUiScreens.Text(item.Body, "kw-ann-body"));
            scroll.Add(text);
            page.Add(scroll);
            var button = screen.Button(item.Id) ?? (screen.Uncertain(item.Id) ? item.Button : null);
            if (button != null)
            {
                var off = screen.Uncertain(item.Id);
                var act = AnnouncementParts.Box("kw-ann-act");
                var primary = AnnouncementParts.Primary(button, pad, busy == item.Id, off, () => Later(() => _ = KrtuworksUiScreens.Quietly(PressAsync())));
                focus["primary"] = primary;
                act.Add(primary);
                if (off) act.Add(KrtuworksUiScreens.Text(c.Texts.Get("ann.stale"), "kw-ann-hint"));
                page.Add(act);
            }
            if (pageChanged)
            {
                page.AddToClassList("kw-ann-page--enter");
                page.schedule.Execute(() => page.EnableInClassList("kw-ann-page--enter", false)).ExecuteLater(16);
                pageChanged = false;
            }
            window.Add(page);

            if (notice != null)
            {
                var row = AnnouncementParts.Box("kw-ann-notice");
                row.Add(KrtuworksIcons.Make(IconKind.Gone, "kw-ann-notice-icon"));
                row.Add(KrtuworksUiScreens.Text(notice, "kw-ann-notice-text"));
                window.Add(row);
            }
            if (items.Count > 1)
            {
                var nav = AnnouncementParts.Box("kw-ann-nav");
                var previous = AnnouncementParts.IconButton("kw-ann-arrow", IconKind.Previous, pad ? "LB" : null, () => Later(() => { focusKey = "previous"; Go(Index - 1); }));
                var next = AnnouncementParts.IconButton("kw-ann-arrow", IconKind.Next, pad ? "RB" : null, () => Later(() => { focusKey = "next"; Go(Index + 1); }));
                previous.EnableInClassList("kw-ann-arrow--hidden", at == 0);
                next.EnableInClassList("kw-ann-arrow--hidden", at == items.Count - 1);
                previous.SetEnabled(at > 0);
                next.SetEnabled(at < items.Count - 1);
                var dots = AnnouncementParts.Box("kw-ann-dots");
                for (var i = 0; i < items.Count; i++) {
                    var dot = AnnouncementParts.Box("kw-ann-dot");
                    dot.EnableInClassList("kw-ann-dot--on", i == at);
                    dots.Add(dot);
                }
                nav.Add(previous);
                nav.Add(dots);
                nav.Add(next);
                window.Add(nav);
                if (at > 0) focus["previous"] = previous;
                if (at < items.Count - 1) focus["next"] = next;
            }
            var close = AnnouncementParts.IconButton("kw-ann-x", IconKind.Close, pad ? "B" : null, () => Later(Close));
            window.Add(close);
            focus["x"] = close;
            var target = focus.TryGetValue(focusKey, out var wanted) ? wanted : focus.TryGetValue("primary", out var first) ? first : close;
            backdrop.schedule.Execute(() => target.Focus());
        }
    }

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
            if (!finished && screen.IsOpen) Draw();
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
