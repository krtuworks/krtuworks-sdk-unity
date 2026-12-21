#nullable enable
using System;
using System.Threading.Tasks;

namespace Krtuworks.Internal
{
    /// <summary>Work nobody waits for: its failure is for the next tick to retry, never for the caller.</summary>
    internal static class Background
    {
        internal static async Task Quietly(Task work)
        {
            try { await work; }
            catch (Exception) { /* background work: the next tick tries again */ }
        }
    }
}
