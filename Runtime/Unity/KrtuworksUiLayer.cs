#nullable enable
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UIElements;

namespace Krtuworks.Unity
{
    /// <summary>
    /// The panel the ready-made screens are drawn on: a runtime PanelSettings and a UIDocument on a hidden object that
    /// survives scene loads, above the game's own UI. Everything on it is built in code.
    /// </summary>
    internal static class KrtuworksUiLayer
    {
        const string ObjectName = "KrtuworksUi";

        static UIDocument? document;
        static PanelSettings? settings;
        static float? gameScale;

        /// <summary>The package's style sheet: the <c>--kw-*</c> properties and every screen's look.</summary>
        internal static StyleSheet? Styles => Resources.Load<StyleSheet>("Krtuworks/KrtuworksUi");

        /// <summary>The panel's scale now: the game's own, or the one that grows with the screen (see <see cref="UiScale"/>).</summary>
        static void Rescale()
        {
            if (settings != null) settings.scale = UiScale.Factor(Screen.width, Screen.height, gameScale);
        }

        /// <summary>
        /// The panel's root, made on first use; the sort order, the scale, the theme and the game's style sheets (added after ours) are
        /// applied each time. <paramref name="scale"/> is the game's own UI scale (1 = the 1280x800 design size), never taken below
        /// <see cref="UiScale.FloorScale"/>; null scales with the screen.
        /// </summary>
        internal static VisualElement Root(float sortingOrder, IReadOnlyList<StyleSheet>? extraStyles, float? scale, bool light)
        {
            if (document == null)
            {
                settings = ScriptableObject.CreateInstance<PanelSettings>();
                settings.themeStyleSheet = Resources.Load<ThemeStyleSheet>("Krtuworks/KrtuworksTheme") ?? ScriptableObject.CreateInstance<ThemeStyleSheet>();
                settings.scaleMode = PanelScaleMode.ConstantPixelSize;
                var host = new GameObject(ObjectName) { hideFlags = HideFlags.HideInHierarchy };
                host.SetActive(false);
                Object.DontDestroyOnLoad(host);
                document = host.AddComponent<UIDocument>();
                document.panelSettings = settings;
                host.SetActive(true);
                // The screen can be resized (a window, a rotation): the factor is read again while the panel lives.
                document.rootVisualElement.schedule.Execute(Rescale).Every(500);
            }
            settings!.sortingOrder = sortingOrder;
            gameScale = scale;
            Rescale();
            var root = document.rootVisualElement;
            root.EnableInClassList("kw-light", light);
            // The root fills the screen: with no screen open the game's own UI under it must still get every click.
            root.pickingMode = PickingMode.Ignore;
            root.styleSheets.Clear();
            var main = Styles;
            if (main != null) root.styleSheets.Add(main);
            if (extraStyles != null)
            {
                foreach (var sheet in extraStyles) root.styleSheets.Add(sheet);
            }
            return root;
        }
    }
}
