#nullable enable
using Krtuworks.Internal;
using System;
using System.Collections.Generic;
using System.Linq;

namespace Krtuworks
{
    /// <summary>The unread badge of the "Announcements" section, per player, and the app's listener for it.</summary>
    internal sealed class AnnouncementBadges
    {
        readonly Func<string?> subject;
        readonly Func<bool> moduleOff;
        readonly object gate = new object();
        readonly Dictionary<string, int> unread = new Dictionary<string, int>();
        int? lastTold;

        internal AnnouncementBadges(Func<string?> subject, Func<bool> moduleOff)
        {
            this.subject = subject;
            this.moduleOff = moduleOff;
        }

        /// <summary>The badge changed.</summary>
        internal event Action<int>? Changed;

        /// <summary>The unread announcements of the "Announcements" section (0 while the module is off or nobody plays).</summary>
        internal int Count
        {
            get
            {
                var owner = subject();
                if (owner == null || moduleOff()) return 0;
                lock (gate) return unread.TryGetValue(owner, out var n) ? n : 0;
            }
        }

        internal bool Knows(string owner)
        {
            lock (gate) return unread.ContainsKey(owner);
        }

        /// <summary>Sets the badge of a player whose badge is not known yet.</summary>
        internal void Seed(string owner, int value)
        {
            lock (gate)
            {
                if (!unread.ContainsKey(owner)) unread[owner] = value;
            }
        }

        /// <summary>What this run holds for the player, <paramref name="fallback"/> when nothing.</summary>
        internal int Held(string owner, int fallback)
        {
            lock (gate) return unread.TryGetValue(owner, out var n) ? n : fallback;
        }

        internal void Tell()
        {
            var value = Count;
            lock (gate)
            {
                if (lastTold == value) return;
                lastTold = value;
            }
            Listeners.Tell(Changed, value);
        }

        internal void Set(string owner, int value)
        {
            lock (gate) unread[owner] = Math.Max(0, value);
            if (owner == subject()) Tell();
        }

        internal void ForgetAll()
        {
            lock (gate)
            {
                foreach (var owner in unread.Keys.ToList()) unread[owner] = 0;
            }
        }

        internal void Remove(string owner)
        {
            lock (gate) unread.Remove(owner);
        }
    }
}
