#nullable enable
using System.Collections.Generic;

namespace Krtuworks
{
    public sealed class MergeSettlement
    {
        public string PreviousSubject = "";
        /// <summary>Saves the merged account left waiting on this device: the player chooses (AdoptWaitingSaveAsync / DiscardWaitingSaveAsync).</summary>
        public List<WaitingSave> WaitingSaves = new List<WaitingSave>();
    }
}
