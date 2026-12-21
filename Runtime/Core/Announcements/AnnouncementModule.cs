#nullable enable
using Krtuworks.Internal;
using System;

namespace Krtuworks
{
    /// <summary>The module's state when a request was sent: an answer is applied only when the state still agrees with it.</summary>
    internal readonly struct ModuleTicket
    {
        internal readonly int Generation;
        internal readonly bool Verified;

        internal ModuleTicket(int generation, bool verified)
        {
            Generation = generation;
            Verified = verified;
        }
    }

    /// <summary>What a config read did to the module's state.</summary>
    internal enum ModuleRead
    {
        /// <summary>It named the state this run already held.</summary>
        Unchanged,
        /// <summary>It was this run's first read: it confirms the state and changes nothing.</summary>
        Confirmed,
        /// <summary>The module went on or off.</summary>
        Changed,
    }

    /// <summary>The announcements module's switch in this run: the kept config only says what an offline launch shows.</summary>
    internal sealed class AnnouncementModule
    {
        /// <summary>The error code of a read the server refuses while the module is off.</summary>
        internal const string DisabledCode = "module_disabled";

        readonly object gate = new object();
        readonly Action forgetBadges;
        readonly Action readOff;
        bool verified;
        bool onByConfig = true;
        bool offByRead;
        int generation;

        /// <param name="forgetBadges">Called under the switch's lock when the module goes off.</param>
        /// <param name="readOff">Called after a read answered `module_disabled` was taken.</param>
        internal AnnouncementModule(Action forgetBadges, Action readOff)
        {
            this.forgetBadges = forgetBadges;
            this.readOff = readOff;
        }

        /// <summary>Off: the reads answered `module_disabled` since the last config read, or the config read in this run says off.</summary>
        internal bool IsOff
        {
            get { lock (gate) return offByRead || (verified && !onByConfig); }
        }

        internal ModuleTicket Ticket()
        {
            lock (gate) return new ModuleTicket(generation, verified);
        }

        /// <summary>
        /// Whether an answer sent under <paramref name="ticket"/> may be applied: none from before a real change of the module's
        /// state; one sent before this run's first config read only when it agrees with what that read said.
        /// </summary>
        internal bool Applies(ModuleTicket ticket, bool sawOn)
        {
            lock (gate)
            {
                if (ticket.Generation != generation) return false;
                if (!ticket.Verified && verified) return sawOn == onByConfig;
                return true;
            }
        }

        /// <summary>A config read named the module's state (<c>ModuleOn("announcements")</c>).</summary>
        internal ModuleRead ConfigRead(bool on)
        {
            lock (gate)
            {
                offByRead = false;
                if (!verified)
                {
                    verified = true;
                    onByConfig = on;
                    return ModuleRead.Confirmed;
                }
                if (on == onByConfig) return ModuleRead.Unchanged;
                onByConfig = on;
                generation++;
                if (!on) forgetBadges();
                return ModuleRead.Changed;
            }
        }

        /// <summary>A read answered `module_disabled` and its ticket still applies: the module is off until the next config read.</summary>
        internal void TakeDisabledAnswer(ModuleTicket ticket)
        {
            if (!Applies(ticket, false)) return;
            lock (gate)
            {
                offByRead = true;
                forgetBadges();
            }
            readOff();
        }
    }
}
