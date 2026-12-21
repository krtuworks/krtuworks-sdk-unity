#nullable enable
using Krtuworks.Internal;
using System;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;
using System.Threading.Tasks;

namespace Krtuworks
{
    /// <summary>
    /// What the device keeps for a player: every owner of such data is a subclass, listed once in `ClientServices.PlayerOwners`, and says what it does when
    /// the anonymous player becomes the first player, when a merged account's data comes to the player it went into, and when the account is deleted.
    /// Each does nothing until a subclass says otherwise; the player's lifecycle walks the list and names no owner.
    /// </summary>
    internal abstract class PlayerData
    {
        /// <summary>The owner name of what is made before any player plays.</summary>
        internal const string Anonymous = "anon";

        /// <summary>The first player plays: what the anonymous player left is theirs.</summary>
        internal virtual Task AnonymousStartAsync(string subject) => Task.CompletedTask;

        /// <summary>The server confirmed that <paramref name="from"/> was merged into <paramref name="to"/>.</summary>
        internal virtual Task MergeAsync(string from, string to) => Task.CompletedTask;

        /// <summary>The player's account is gone: nothing of it stays on this device.</summary>
        internal virtual Task DeleteAsync(string owner) => Task.CompletedTask;
    }

    /// <summary>
    /// How what a deleted account left is cleared: every step is tried also when an earlier one failed, and the first failure is thrown after the last
    /// step. One key the store refuses must not leave the keys and the parts behind it.
    /// </summary>
    internal static class Erasing
    {
        internal static async Task EachAsync<T>(IEnumerable<T> items, Func<T, Task> step)
        {
            ExceptionDispatchInfo? failure = null;
            foreach (var item in items)
            {
                try { await step(item); }
                catch (Exception err) { failure ??= ExceptionDispatchInfo.Capture(err); }
            }
            failure?.Throw();
        }

        internal static async Task EachAsync<T>(Task<IReadOnlyList<T>> items, Func<T, Task> step) => await EachAsync(await items, step);

        internal static Task AllAsync(params Func<Task>[] steps) => EachAsync(steps, step => step());
    }

    /// <summary>A queue the device keeps per player (events, progress, reports): it moves to the player an anonymous or merged account became, and goes with an account that is deleted.</summary>
    internal abstract class PlayerQueue : PlayerData
    {
        public abstract Task MoveAsync(string from, string to);
        public abstract Task DropAsync(string owner);

        internal override Task AnonymousStartAsync(string subject) => MoveAsync(Anonymous, subject);
        internal override Task MergeAsync(string from, string to) => MoveAsync(from, to);
        internal override Task DeleteAsync(string owner) => DropAsync(owner);
    }

    /// <summary>A queue that backs off after a failed send and tries again at once when the player changes or the network comes back.</summary>
    internal interface IBackoffQueue
    {
        void ResetBackoff();
    }
}
