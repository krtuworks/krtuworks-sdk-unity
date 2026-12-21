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
}
