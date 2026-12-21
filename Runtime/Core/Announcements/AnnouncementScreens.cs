#nullable enable
using Krtuworks.Internal;
using System.Collections.Generic;
using System.Linq;

namespace Krtuworks
{
    /// <summary>The screens open now (the window, the section), told when the module changes or the SDK stops.</summary>
    internal sealed class AnnouncementScreens
    {
        readonly object gate = new object();
        readonly List<AnnouncementScreen> open = new List<AnnouncementScreen>();

        internal void Add(AnnouncementScreen screen)
        {
            lock (gate) open.Add(screen);
        }

        internal void Remove(AnnouncementScreen screen)
        {
            lock (gate) open.Remove(screen);
        }

        internal List<AnnouncementScreen> Now()
        {
            lock (gate) return open.ToList();
        }

        /// <summary>Another player plays, or the SDK stopped: the open screens are theirs no more.</summary>
        internal void DisposeAll()
        {
            foreach (var screen in Now()) screen.Dispose();
        }

        internal void ModuleChanged(bool on)
        {
            foreach (var screen in Now()) screen.ModuleChanged(on);
        }
    }
}
