#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Krtuworks.Internal;
using Newtonsoft.Json.Linq;

namespace Krtuworks.Internal
{
    /// <summary>
    /// The durable note "these owners are to be erased": one list under one key, changed under one lock that holds across the processes that share the store (two processes erasing two accounts never lose an entry). The device keeps either this note or the
    /// identity of the deleted account until the erasure is done, so a launch that finds either one goes on.
    /// </summary>
    internal sealed class ErasureNote
    {
        readonly IKrtuStore store;
        readonly string key;
        readonly ProcessScope scope;

        internal ErasureNote(IKrtuStore store, string clientId, ProcessScope scope)
        {
            this.store = store;
            this.scope = scope;
            key = $"krtu:{clientId}:erasing";
        }

        /// <summary>Every subject the note names; throws when the store cannot be read.</summary>
        internal async Task<IReadOnlyList<string>> NamedAsync()
        {
            var array = Json.Read<JArray>(await store.GetAsync(key));
            if (array == null) return new List<string>();
            return array.Where(t => t.Type == JTokenType.String && ((string?)t)!.Length > 0).Select(t => (string)t!).ToList();
        }

        /// <summary>Puts <paramref name="subject"/> on the note (or takes it off): true when the store took the change, false when it refused and the note is as it was.</summary>
        internal async Task<bool> SettleAsync(string subject, bool wanted)
        {
            try
            {
                using (await Locks.Take($"{key}:lock", scope))
                {
                    var next = (await NamedAsync()).Where(s => s != subject).ToList();
                    if (wanted) next.Add(subject);
                    if (next.Count > 0) await store.SetAsync(key, new JArray(next).ToString(Newtonsoft.Json.Formatting.None));
                    else await store.DeleteAsync(key);
                }
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }
    }
}
