#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;
using UnityEngine.UIElements;

namespace Krtuworks.Unity
{
    /// <summary>
    /// The ready-made screens drawn with UI Toolkit on a panel of their own (see <see cref="KrtuworksUiLayer"/>): one modal at a
    /// time, every control reachable with a gamepad, a keyboard or a pointer. Cancel / Escape / the gamepad's B gives the screen's
    /// back answer (Keep playing, Cancel, Play offline); screens with no back action ignore it.
    /// </summary>
    public sealed class KrtuworksUiHost : IUiHost, IUiCrashHost, IUiAnnouncementHost
    {
        readonly UiTexts texts;
        readonly bool hints;
        readonly Action<string>? openUrl;
        readonly IReadOnlyList<StyleSheet>? styles;
        readonly float sortingOrder;
        readonly bool platformKeyboard;
        readonly float? scale;
        readonly bool light;
        readonly CultureInfo culture;
        readonly Func<TimeSpan, CancellationToken, Task> delay;

        /// <summary>How the announcements' pictures are loaded; the engine check swaps it for pictures made in code.</summary>
        internal Func<string, Task<Texture2D?>> LoadPicture = KrtuworksAvatars.LoadAsync;

        /// <param name="hints">Draws the controller hints row ("A Select  B Back").</param>
        /// <param name="openUrl">Opens an address in the system browser (the age screen's links); null where there is none.</param>
        /// <param name="styles">The game's style sheets, added after the package's.</param>
        /// <param name="platformKeyboard">Text is typed on the platform's own keyboard, opened by the field (consoles).</param>
        /// <param name="scale">The game's own UI scale (1 = the 1280x800 design size), never taken below <see cref="UiScale.FloorScale"/>; null scales with the screen.</param>
        /// <param name="light">The light theme (dark by default).</param>
        /// <param name="locale">The language tag the announcements' dates are written in.</param>
        public KrtuworksUiHost(UiTexts texts, bool hints, Action<string>? openUrl, IReadOnlyList<StyleSheet>? styles, float sortingOrder, bool platformKeyboard = false, float? scale = null, bool light = false, string? locale = null)
        {
            this.scale = scale;
            this.light = light;
            delay = KrtuworksRunner.Delay;
            try { culture = locale == null ? CultureInfo.InvariantCulture : CultureInfo.GetCultureInfo(locale); }
            catch (CultureNotFoundException) { culture = CultureInfo.InvariantCulture; }
            this.platformKeyboard = platformKeyboard;
            this.texts = texts;
            this.hints = hints;
            this.openUrl = openUrl;
            this.styles = styles;
            this.sortingOrder = sortingOrder;
        }

        VisualElement Root() => KrtuworksUiLayer.Root(sortingOrder, styles, scale, light);

        public Task<AnnouncementAction?> ShowAnnouncementsAsync(IAnnouncementScreen screen) => AnnouncementWindow.RunAsync(AnnouncementContext(), screen);

        public Task<AnnouncementAction?> ShowAnnouncementInboxAsync(IAnnouncementScreen screen, bool stale) => AnnouncementInboxView.RunAsync(AnnouncementContext(), screen, stale);

        AnnouncementContext AnnouncementContext() => new AnnouncementContext { Texts = texts, OpenUrl = openUrl, Delay = delay, Notice = Notice, Culture = culture, Layer = Root, LoadPicture = LoadPicture };

        public IUiDialog Show(UiScreen screen) => new Dialog(Root(), texts, hints, openUrl, platformKeyboard, screen);

        public IUiReminder Remind() => new Reminder(Root(), texts);

        public IUiCrashPrompt AskCrash() => new CrashPrompt(Root(), texts);

        /// <summary>A line in the corner that goes by itself after 4 seconds and takes no input.</summary>
        public void Notice(string text)
        {
            var layer = new VisualElement();
            layer.AddToClassList("kw-root");
            layer.AddToClassList("kw-corner");
            layer.pickingMode = PickingMode.Ignore;
            var toast = new VisualElement();
            toast.AddToClassList("kw-toast");
            toast.AddToClassList("kw-toast--brief");
            toast.pickingMode = PickingMode.Ignore;
            toast.Add(KrtuworksUiScreens.Text(text, "kw-toast-title"));
            layer.Add(toast);
            Root().Add(layer);
            layer.schedule.Execute(() => layer.RemoveFromHierarchy()).ExecuteLater(4000);
        }

        sealed class Dialog : IUiDialog
        {
            readonly UiAnswerQueue answers = new UiAnswerQueue();
            readonly VisualElement backdrop = new VisualElement();
            readonly DrawContext context;
            readonly bool hints;
            DrawnScreen? drawn;

            internal Dialog(VisualElement root, UiTexts texts, bool hints, Action<string>? openUrl, bool platformKeyboard, UiScreen screen)
            {
                this.hints = hints;
                backdrop.AddToClassList("kw-root");
                backdrop.AddToClassList("kw-backdrop");
                // The answers go out on the next tick: a click handler must not be taken apart by the code its answer wakes.
                context = new DrawContext { Texts = texts, OpenUrl = openUrl, PlatformKeyboard = platformKeyboard, Answer = answer => backdrop.schedule.Execute(() => answers.Post(answer)) };
                backdrop.RegisterCallback<NavigationCancelEvent>(e =>
                {
                    if (drawn?.Back == null) return;
                    context.Answer(drawn.Back);
                    e.StopPropagation();
                });
                root.Add(backdrop);
                Draw(screen);
            }

            void Draw(UiScreen screen)
            {
                Release();
                backdrop.Clear();
                drawn = KrtuworksUiScreens.Draw(screen, context);
                backdrop.Add(drawn.Card);
                if (hints) drawn.Card.Add(KrtuworksUiScreens.Hints(context, drawn.Back != null));
                var first = drawn.Focus;
                if (first != null) backdrop.schedule.Execute(() => first.Focus());
            }

            void Release()
            {
                drawn?.Ticker?.Pause();
                if (drawn == null) return;
                drawn.Dispose?.Invoke();
                foreach (var texture in drawn.Textures) UnityEngine.Object.Destroy(texture);
                drawn = null;
            }

            public Task<UiAnswer> NextAnswerAsync() => answers.NextAsync();

            public void Update(UiScreen screen) => Draw(screen);

            public void Close()
            {
                Release();
                backdrop.RemoveFromHierarchy();
                answers.Close();
            }
        }

        /// <summary>A corner prompt that never takes input from the game: only its own buttons are hit by the pointer.</summary>
        sealed class Reminder : IUiReminder
        {
            readonly TaskCompletionSource<UiReminderAnswer> answer = new TaskCompletionSource<UiReminderAnswer>();
            readonly VisualElement layer = new VisualElement();

            internal Reminder(VisualElement root, UiTexts texts)
            {
                layer.AddToClassList("kw-root");
                layer.AddToClassList("kw-corner");
                layer.pickingMode = PickingMode.Ignore;
                var toast = new VisualElement();
                toast.AddToClassList("kw-toast");
                var text = new VisualElement();
                text.AddToClassList("kw-toast-text");
                text.Add(KrtuworksUiScreens.Text(texts.Get("reminder.title"), "kw-toast-title"));
                text.Add(KrtuworksUiScreens.Text(texts.Get("reminder.body"), "kw-toast-body"));
                toast.Add(text);
                toast.Add(KrtuworksUiScreens.MakeButton(texts.Get("reminder.later"), () => Answered(UiReminderAnswer.Later), ghost: true));
                toast.Add(KrtuworksUiScreens.MakeButton(texts.Get("reminder.link"), () => Answered(UiReminderAnswer.Link)));
                layer.Add(toast);
                root.Add(layer);
            }

            void Answered(UiReminderAnswer given) => layer.schedule.Execute(() => answer.TrySetResult(given));

            public Task<UiReminderAnswer> Answer => answer.Task;

            public void Close()
            {
                layer.RemoveFromHierarchy();
                answer.TrySetResult(UiReminderAnswer.Later);
            }
        }

        /// <summary>The crash question in a corner, like the link reminder: it takes no focus and none of the game's input.</summary>
        sealed class CrashPrompt : IUiCrashPrompt
        {
            readonly TaskCompletionSource<UiCrashAnswer> answer = new TaskCompletionSource<UiCrashAnswer>();
            readonly VisualElement layer = new VisualElement();

            internal CrashPrompt(VisualElement root, UiTexts texts)
            {
                layer.AddToClassList("kw-root");
                layer.AddToClassList("kw-corner");
                layer.pickingMode = PickingMode.Ignore;
                var toast = new VisualElement();
                toast.AddToClassList("kw-toast");
                var text = new VisualElement();
                text.AddToClassList("kw-toast-text");
                text.Add(KrtuworksUiScreens.Text(texts.Get("crashPrompt.title"), "kw-toast-title"));
                text.Add(KrtuworksUiScreens.Text(texts.Get("crashPrompt.body"), "kw-toast-body"));
                toast.Add(text);
                toast.Add(KrtuworksUiScreens.MakeButton(texts.Get("crashPrompt.later"), () => Answered(UiCrashAnswer.Later), ghost: true));
                toast.Add(KrtuworksUiScreens.MakeButton(texts.Get("crashPrompt.tell"), () => Answered(UiCrashAnswer.Tell)));
                layer.Add(toast);
                root.Add(layer);
            }

            void Answered(UiCrashAnswer given) => layer.schedule.Execute(() => answer.TrySetResult(given));

            public Task<UiCrashAnswer> Answer => answer.Task;

            public void Close()
            {
                layer.RemoveFromHierarchy();
                answer.TrySetResult(UiCrashAnswer.Later);
            }
        }
    }
}
