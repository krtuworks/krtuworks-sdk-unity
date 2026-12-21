#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace Krtuworks.Internal
{
    /// <summary>Saves that meet another device's save: both are shown and the player picks; after a merge every slot holding two versions asks.</summary>
    internal sealed class UiSaves
    {
        readonly UiContext ctx;
        readonly UiSaveCards cards;

        internal UiSaves(UiContext ctx, UiSaveCards cards)
        {
            this.ctx = ctx;
            this.cards = cards;
        }

        internal async Task<SaveChoice> SaveAsync(string slot, byte[] bytes, string? baseVersion, string? name)
        {
            try
            {
                var saved = baseVersion == null ? await ctx.Client.SaveFileAsync(slot, bytes) : await ctx.Client.SaveFileAsync(slot, bytes, baseVersion);
                return new SaveChoice(SaveKept.Here, saved);
            }
            catch (KrtuworksException err) when (err.Code == "file_conflict" && CurrentOf(err) != null)
            {
                return await ChooseAsync(slot, bytes, CurrentOf(err)!, name);
            }
        }

        static FileVersion? CurrentOf(KrtuworksException err) => (err.Details["current"] as JObject)?.ToObject<FileVersion>();

        /// <summary>The player who opened a save screen is the one who answers it; otherwise their bytes or choice would reach another account.</summary>
        void AssertSamePlayer(string? owner)
        {
            if (ctx.Client.Player?.Subject != owner) throw new KrtuworksException("context_changed", "The player changed while the save screen was open; nothing was saved.");
        }

        /// <summary>Two saves of <paramref name="slot"/>: this device's <paramref name="bytes"/> and the server's <paramref name="current"/>.</summary>
        internal async Task<SaveChoice> ChooseAsync(string slot, byte[] bytes, FileVersion current, string? name)
        {
            var owner = ctx.Client.Player?.Subject;
            for (;;)
            {
                var read = await cards.ReadSlotAsync(slot);
                AssertSamePlayer(owner);
                if (read?.VersionId == null) return new SaveChoice(SaveKept.Here, await ctx.Client.SaveFileAsync(slot, bytes, null));
                var there = new FileVersion
                {
                    Id = read.VersionId,
                    Slot = current.Slot,
                    Device = current.Device,
                    Generation = read.Generation,
                    SizeBytes = read.Bytes.Length,
                    Sha256 = current.Sha256,
                    Platform = current.Platform,
                    Build = current.Build,
                    SavedAt = read.SavedAt.Length > 0 ? read.SavedAt : current.SavedAt,
                    FromMerge = current.FromMerge,
                    PlatformCloud = current.PlatformCloud,
                };
                var moment = ctx.Now();
                var hereCard = cards.Card(ctx.Texts.Get("conflict.here"), moment.ToString("o", CultureInfo.InvariantCulture), bytes.Length, slot, bytes);
                var thereLabel = there.Platform != null ? $"{ctx.Texts.Get("conflict.there")} · {ctx.PlatformName(there.Platform)}" : ctx.Texts.Get("conflict.there");
                var thereCard = cards.Card(thereLabel, there.SavedAt, there.SizeBytes, slot, read.Bytes);
                hereCard.Newer = UiSaveCards.IsNewer(moment, there.SavedAt, true);
                thereCard.Newer = !hereCard.Newer;
                var answer = await ctx.Once(new ConflictScreen { Slot = name ?? slot, Cards = new[] { hereCard, thereCard } });
                AssertSamePlayer(owner);
                if (answer.Kind == UiAnswerKind.Keep && answer.Card == 1) return new SaveChoice(SaveKept.There, there, read.Bytes);
                try
                {
                    return new SaveChoice(SaveKept.Here, await ctx.Client.SaveFileAsync(slot, bytes, there.Id));
                }
                catch (KrtuworksException err) when (err.Code == "file_conflict" && CurrentOf(err) != null)
                {
                    current = CurrentOf(err)!;
                }
            }
        }

        /// <summary>After two accounts were merged: every slot holding two versions asks the player which to keep.</summary>
        internal async Task<List<ResolvedSave>> ResolveMergedAsync()
        {
            var owner = ctx.Client.Player?.Subject;
            var list = await ctx.Client.ListFilesAsync();
            AssertSamePlayer(owner);
            var resolved = new List<ResolvedSave>();
            foreach (var slot in list.Slots)
            {
                // The platform cloud's waiting copy has its own prompt (PlatformSaveConflict).
                if (slot.Conflict == null || slot.File == null || slot.Conflict.PlatformCloud != null) continue;
                var read = await cards.ReadSlotAsync(slot.Key);
                AssertSamePlayer(owner);
                var currentCard = cards.Card(ctx.Texts.Get("conflict.current"), slot.File.SavedAt, slot.File.SizeBytes, slot.Key, read?.Bytes);
                var mergedCard = cards.Card(ctx.Texts.Get("conflict.merged"), slot.Conflict.SavedAt, slot.Conflict.SizeBytes, slot.Key, null);
                mergedCard.Newer = UiSaveCards.IsNewer(slot.Conflict.SavedAt, slot.File.SavedAt);
                currentCard.Newer = !mergedCard.Newer;
                var answer = await ctx.Once(new ConflictScreen { Slot = string.IsNullOrEmpty(slot.Name) ? slot.Key : slot.Name, Cards = new[] { currentCard, mergedCard } });
                AssertSamePlayer(owner);
                var keep = answer.Kind == UiAnswerKind.Keep && answer.Card == 1 ? slot.Conflict : slot.File;
                resolved.Add(new ResolvedSave { Slot = slot.Key, Kept = await ctx.Client.ResolveFileAsync(slot.Key, keep.Id, slot.File.Id) });
            }
            return resolved;
        }
    }
}
