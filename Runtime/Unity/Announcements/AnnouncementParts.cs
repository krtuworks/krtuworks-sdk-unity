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
}
