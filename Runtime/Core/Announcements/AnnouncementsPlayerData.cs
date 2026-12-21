#nullable enable
using System.Threading.Tasks;

namespace Krtuworks
{
    /// <summary>What the announcements keep for a player: a merged account's queue and record move to the player it went into, and an account that is deleted takes its queue and copy.</summary>
    internal sealed class AnnouncementsPlayerData : PlayerData
    {
        readonly Announcements announcements;

        internal AnnouncementsPlayerData(Announcements announcements) => this.announcements = announcements;

        internal override Task MergeAsync(string from, string to) => announcements.MoveAsync(from, to);

        internal override Task DeleteAsync(string owner) => announcements.DropAsync(owner);
    }
}
