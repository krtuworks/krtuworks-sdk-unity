#nullable enable
using System;

namespace Krtuworks
{
    /// <summary>Tells the app's listeners of an event one by one: a listener that throws is the app's own failure and does not stop the ones after it.</summary>
    internal static class Listeners
    {
        internal static void Tell(Action? listeners) => Each(listeners, one => one());

        internal static void Tell<T>(Action<T>? listeners, T value) => Each(listeners, one => one(value));

        /// <summary>Calls <paramref name="call"/> with each listener of any handler type, a throwing one reported to nobody.</summary>
        internal static void Each<THandler>(THandler? listeners, Action<THandler> call) where THandler : Delegate
        {
            if (listeners == null) return;
            foreach (var one in listeners.GetInvocationList())
            {
                try { call((THandler)(object)one); }
                catch (Exception) { /* the app's listener */ }
            }
        }
    }
}
