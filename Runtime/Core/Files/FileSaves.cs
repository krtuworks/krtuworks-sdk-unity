#nullable enable
using Krtuworks.Internal;
using System;
using System.Threading.Tasks;

namespace Krtuworks
{
    /// <summary>The player's cloud saves as the app calls them: saved over a version or not, settings slots, a choice between two versions; a mirrored slot also goes to the platform's cloud.</summary>
    internal sealed class FileSaves
    {
        readonly Files files;
        readonly PlatformMirror mirror;

        internal FileSaves(Files files, PlatformMirror mirror)
        {
            this.files = files;
            this.mirror = mirror;
        }

        /// <summary>Saves a new version of a SAVE or PROFILE slot over <paramref name="baseVersion"/>.</summary>
        internal async Task<FileVersion> SaveAsync(string slot, byte[] data, string? baseVersion)
        {
            var saved = await files.SaveAsync(slot, data, true, baseVersion, null);
            _ = mirror.MirrorFilesAsync(slot);
            return saved;
        }

        /// <summary>Saves a version of a SAVE or PROFILE slot with no check against the slot's current version (the new save wins).</summary>
        internal async Task<FileVersion> SaveUncheckedAsync(string slot, byte[] data)
        {
            var saved = await files.SaveAsync(slot, data, false, null, null);
            _ = mirror.MirrorFilesAsync(slot);
            return saved;
        }

        internal async Task<FileVersion> SaveSettingsAsync(string slot, byte[] data, SaveDevice? device)
        {
            var saved = await files.SaveAsync(slot, data, false, null, device, null, true);
            if (device == null) _ = mirror.MirrorFilesAsync(slot);
            return saved;
        }

        internal async Task<FileVersion> ResolveAsync(string slot, string keep, string current)
        {
            var kept = await files.ResolveAsync(slot, keep, current);
            await mirror.AfterChoiceAsync(slot);
            return kept;
        }
    }
}
