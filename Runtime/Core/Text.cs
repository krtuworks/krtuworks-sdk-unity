#nullable enable
using System;
using System.Text;

namespace Krtuworks.Internal
{
    /// <summary>Text the server takes: whole characters, no NUL, cut to a limit without splitting a character in two.</summary>
    internal static class TextLimits
    {
        /// <summary>`text` with every half of a surrogate pair that has no other half replaced by U+FFFD, and no NUL: the server refuses neither kind for good, and a batch it refuses for good never goes.</summary>
        internal static string WellFormed(string text)
        {
            StringBuilder? clean = null;
            for (var i = 0; i < text.Length; i++)
            {
                var c = text[i];
                var pair = char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]);
                var fine = c != '\0' && (pair || !char.IsSurrogate(c));
                if (!fine && clean == null) clean = new StringBuilder(text.Length).Append(text, 0, i);
                if (clean == null) { if (pair) i++; continue; }
                if (pair) { clean.Append(c).Append(text[++i]); continue; }
                if (c != '\0') clean.Append(fine ? c : '�');
            }
            return clean?.ToString() ?? text;
        }

        /// <summary>The first `max` UTF-16 units of `text`, never cutting a character in two.</summary>
        internal static string Clip(string text, int max)
        {
            var clean = WellFormed(text);
            if (clean.Length <= max) return clean;
            return clean.Substring(0, max > 0 && char.IsHighSurrogate(clean[max - 1]) ? max - 1 : max);
        }

        /// <summary>The last `max` UTF-16 units of `text`, never starting inside a character.</summary>
        internal static string ClipTail(string text, int max)
        {
            var clean = WellFormed(text);
            if (clean.Length <= max) return clean;
            var from = clean.Length - max;
            return clean.Substring(char.IsLowSurrogate(clean[from]) ? from + 1 : from);
        }
    }
}
