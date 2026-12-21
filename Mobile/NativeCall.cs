#nullable enable
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Krtuworks.Mobile
{
    /// <summary>
    /// The seam to a phone's native code: a method name and text arguments in, JSON text out. The Android helpers
    /// (Java) and the iOS ones (Swift, Objective-C) speak it; the bridges of this package are written over it, so
    /// they run (and are tested) without a phone.
    /// </summary>
    public interface INativeCall
    {
        Task<string> InvokeAsync(string method, params string[] args);
    }

    /// <summary>The JSON object a native helper answers.</summary>
    public static class NativeReply
    {
        /// <summary>The answer as an object. A helper that could not do its job answers `{"error": "code"}`, which is thrown as that code.</summary>
        public static JObject Parse(string text)
        {
            JObject json;
            try
            {
                json = JObject.Parse(text);
            }
            catch (JsonException inner)
            {
                throw new KrtuworksException("bridge_failed", "The native helper's answer is not a JSON object.", inner: inner);
            }
            var error = (string?)json["error"];
            if (!string.IsNullOrEmpty(error)) throw new KrtuworksException(error!, "The native helper could not do it.");
            return json;
        }

        /// <summary>The text of a member, or null when it is missing or not text.</summary>
        public static string? Text(JToken? json, string name) =>
            json is JObject members && members.TryGetValue(name, out var member) && member.Type == JTokenType.String ? (string?)member : null;
    }
}
