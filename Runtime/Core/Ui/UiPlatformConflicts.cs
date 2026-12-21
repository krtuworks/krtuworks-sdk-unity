#nullable enable
using System.Threading.Tasks;

namespace Krtuworks.Internal
{
    /// <summary>The copy the platform's cloud holds when it differs from the server's: one question at a time, each for the player it was found for.</summary>
    internal sealed class UiPlatformConflicts
    {
        readonly UiContext ctx;
        readonly UiSaveCards cards;
        readonly object gate = new object();
        Task queue = Task.CompletedTask;

        internal UiPlatformConflicts(UiContext ctx, UiSaveCards cards)
        {
            this.ctx = ctx;
            this.cards = cards;
        }

        /// <summary>The SDK found a differing cloud copy: it is asked about after the ones found before it.</summary>
        internal void Found(PlatformSaveConflict conflict)
        {
            var owner = ctx.Client.Player?.Subject;
            lock (gate) queue = QueueAsync(queue, conflict, owner);
        }

        /// <summary>One at a time: the next waits for the player's choice on the one before.</summary>
        async Task QueueAsync(Task previous, PlatformSaveConflict conflict, string? owner)
        {
            await previous;
            await ctx.Background(() => ResolveAsync(conflict, owner), "ui_platform_conflict");
        }

        /// <summary>The copy belongs to the player it was found for: another player never sees it nor answers it (the copy keeps waiting on the server for its player).</summary>
        internal async Task ResolveAsync(PlatformSaveConflict conflict, string? owner)
        {
            if (ctx.Client.Player?.Subject != owner) return;
            var read = await cards.ReadSlotAsync(conflict.Slot);
            if (ctx.Client.Player?.Subject != owner) return;
            var platform = conflict.Platform.PlatformCloud ?? conflict.Platform.Platform ?? "";
            var currentCard = cards.Card(ctx.Texts.Get("conflict.current"), conflict.Server.SavedAt, conflict.Server.SizeBytes, conflict.Slot, read?.Bytes);
            var cloudCard = cards.Card(ctx.Texts.Get("conflict.cloud", ("platform", ctx.PlatformName(platform))), conflict.Platform.SavedAt, conflict.PlatformData?.Length ?? conflict.Platform.SizeBytes, conflict.Slot, conflict.PlatformData);
            cloudCard.Newer = UiSaveCards.IsNewer(conflict.Platform.SavedAt, conflict.Server.SavedAt);
            currentCard.Newer = !cloudCard.Newer;
            var answer = await ctx.Once(new ConflictScreen { Slot = conflict.Slot, Cards = new[] { currentCard, cloudCard } });
            if (ctx.Client.Player?.Subject != owner) return;
            var keep = answer.Kind == UiAnswerKind.Keep && answer.Card == 1 ? conflict.Platform : conflict.Server;
            await ctx.Client.ResolveFileAsync(conflict.Slot, keep.Id, conflict.Server.Id);
        }
    }
}
