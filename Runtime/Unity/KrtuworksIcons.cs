#nullable enable
using System;
using UnityEngine;
using UnityEngine.UIElements;

namespace Krtuworks.Unity
{
    internal enum IconKind { Close, Previous, Next, Back, Out, Offline, Gone, Megaphone }

    /// <summary>Small line icons drawn with the vector painter in the colour the element's style gives its text.</summary>
    internal static class KrtuworksIcons
    {
        const float Box = 24f;

        /// <summary>An element that draws <paramref name="kind"/> to fill its content box (its size and colour come from the style sheet).</summary>
        internal static VisualElement Make(IconKind kind, params string[] classNames)
        {
            var icon = new VisualElement { pickingMode = PickingMode.Ignore };
            foreach (var className in classNames) icon.AddToClassList(className);
            icon.generateVisualContent = context => Draw(context.painter2D, icon, kind);
            return icon;
        }

        static void Draw(Painter2D p, VisualElement icon, IconKind kind)
        {
            var rect = icon.contentRect;
            var side = Math.Min(rect.width, rect.height);
            if (side <= 0f) return;
            var k = side / Box;
            Vector2 At(float x, float y) => new Vector2(x * k, y * k);
            p.strokeColor = icon.resolvedStyle.color;
            p.lineCap = LineCap.Round;
            p.lineJoin = LineJoin.Round;
            p.lineWidth = (kind == IconKind.Out || kind == IconKind.Offline || kind == IconKind.Gone ? 2f : 2.2f) * k;
            void Line(params float[] points)
            {
                p.BeginPath();
                p.MoveTo(At(points[0], points[1]));
                for (var i = 2; i < points.Length; i += 2) p.LineTo(At(points[i], points[i + 1]));
                p.Stroke();
            }
            void Arc(float x, float y, float radius, float from, float to)
            {
                p.BeginPath();
                p.Arc(At(x, y), radius * k, Angle.Degrees(from), Angle.Degrees(to));
                p.Stroke();
            }
            switch (kind)
            {
                case IconKind.Close:
                    Line(6, 6, 18, 18);
                    Line(18, 6, 6, 18);
                    break;
                case IconKind.Previous:
                case IconKind.Back:
                    Line(15, 5, 8, 12, 15, 19);
                    break;
                case IconKind.Next:
                    Line(9, 5, 16, 12, 9, 19);
                    break;
                case IconKind.Out:
                    Line(14, 5, 19, 5, 19, 10);
                    Line(19, 5, 11, 13);
                    Line(17, 14, 17, 18, 16, 19, 6, 19, 5, 18, 5, 8, 6, 7, 10, 7);
                    break;
                case IconKind.Offline:
                    Line(3, 3, 21, 21);
                    Line(7.5f, 19, 16.5f, 19);
                    Arc(7.5f, 15, 4, 90, 270);
                    Arc(12, 11, 4, 200, 340);
                    Arc(16.5f, 15, 4, 270, 450);
                    break;
                case IconKind.Gone:
                    Arc(12, 12, 9, 0, 360);
                    Line(12, 7.5f, 12, 13);
                    Line(12, 16.4f, 12, 16.5f);
                    break;
                case IconKind.Megaphone:
                    p.lineWidth = 1.8f * k;
                    Line(4, 10, 4, 14, 7, 14, 14, 18, 14, 6, 7, 10, 4, 10);
                    Arc(17, 12, 4, -55, 55);
                    break;
            }
        }
    }
}
