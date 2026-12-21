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
}
