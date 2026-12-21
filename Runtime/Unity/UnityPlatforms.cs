#nullable enable
using UnityEngine;

namespace Krtuworks.Unity
{
    /// <summary>
    /// The engine's own names for the platforms the SDK knows: which Unity runtime platforms are one SDK platform (its name in
    /// <see cref="Platforms"/>) and what the operating system is called in a device description. A new platform is one row; a runtime
    /// platform with no row is reported as itself and the validator refuses it.
    /// </summary>
    static class UnityPlatforms
    {
        sealed class Row
        {
            internal readonly RuntimePlatform[] Runtime;
            internal readonly string Platform;
            internal readonly string? Os;

            internal Row(string platform, string? os, params RuntimePlatform[] runtime)
            {
                Runtime = runtime;
                Platform = platform;
                Os = os;
            }
        }

        static readonly Row[] Rows =
        {
            new Row("WINDOWS", null, RuntimePlatform.WindowsPlayer, RuntimePlatform.WindowsEditor),
            new Row("MACOS", null, RuntimePlatform.OSXPlayer, RuntimePlatform.OSXEditor),
            new Row("LINUX", null, RuntimePlatform.LinuxPlayer, RuntimePlatform.LinuxEditor),
            new Row("IOS", "iOS", RuntimePlatform.IPhonePlayer),
            new Row("ANDROID", "Android", RuntimePlatform.Android),
            new Row("WEB", "Web", RuntimePlatform.WebGLPlayer),
            new Row("PLAYSTATION", "PlayStation", RuntimePlatform.PS4, RuntimePlatform.PS5),
            new Row("XBOX", "Xbox", RuntimePlatform.XboxOne, RuntimePlatform.GameCoreXboxOne, RuntimePlatform.GameCoreXboxSeries),
            new Row("NINTENDO", "Nintendo Switch", RuntimePlatform.Switch),
        };

        static Row? Of(RuntimePlatform platform) => System.Array.Find(Rows, r => System.Array.IndexOf(r.Runtime, platform) >= 0);

        /// <summary>The SDK platform the runtime platform is; a runtime platform with no row is named as itself.</summary>
        internal static string NameOf(RuntimePlatform platform) => Of(platform)?.Platform ?? platform.ToString().ToUpperInvariant();

        /// <summary>The operating system's name for a device description; null for the desktop platforms, which the system's own family names.</summary>
        internal static string? OsOf(RuntimePlatform platform) => Of(platform)?.Os;
    }
}
