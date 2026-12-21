#nullable enable
using UnityEngine;

namespace Krtuworks.Mobile
{
    /// <summary>The game's `Resources/krtuworks-mobile.json` (see <see cref="MobileSettings"/>).</summary>
    public static class MobileSettingsFile
    {
        /// <summary>The settings, or empty ones when the game has no such file.</summary>
        public static MobileSettings Load()
        {
            var asset = Resources.Load<TextAsset>("krtuworks-mobile");
            return asset == null ? new MobileSettings() : MobileSettings.FromJson(asset.text);
        }
    }
}
