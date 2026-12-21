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
        /// <summary>Where the page on show was in the list: a page that is withdrawn is replaced by the one now in its place.</summary>
        int at;
        string drawn = "";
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
            SettleCurrent();
            // A check that found nothing changed leaves the window as it is (the page's scroll and the focus stay).
            if (AnnouncementViewRules.Signature(screen) != drawn) Draw();
        }

        /// <summary>The page on show was withdrawn: the one that takes its place is on show now, so it is seen, its button works and it is counted.</summary>
        void SettleCurrent()
        {
            var settled = AnnouncementViewRules.Settle(screen.Items, current, at);
            if (settled == current) return;
            current = settled;
            screen.Show(current);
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
            SettleCurrent();
            at = Index;
            drawn = AnnouncementViewRules.Signature(screen);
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
}
