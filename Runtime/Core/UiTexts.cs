#nullable enable
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace Krtuworks
{
    /// <summary>One piece of a sentence: plain text, or the place of a <c>{name}</c> mark.</summary>
    public sealed class UiSegment
    {
        /// <summary>The text, or null at a mark.</summary>
        public string? Text { get; }
        /// <summary>The mark's name (`terms`), or null in plain text.</summary>
        public string? Mark { get; }

        public UiSegment(string? text, string? mark)
        {
            Text = text;
            Mark = mark;
        }
    }

    /// <summary>
    /// Every sentence the ready-made screens show, in English. A game passes its own (any subset, any language)
    /// as the overrides; <c>{name}</c> marks a value filled in at show time.
    /// </summary>
    public sealed class UiTexts
    {
        static readonly Regex Mark = new Regex("\\{([a-zA-Z]+)\\}");

        public static readonly IReadOnlyDictionary<string, string> Defaults = ContractData.UiTexts;

        readonly IReadOnlyDictionary<string, string>? overrides;

        public UiTexts(IReadOnlyDictionary<string, string>? overrides = null)
        {
            this.overrides = overrides;
        }

        /// <summary>Whether the screens have a sentence for <paramref name="key"/> (the game's own or the English one).</summary>
        public bool Has(string key) => (overrides != null && overrides.ContainsKey(key)) || Defaults.ContainsKey(key);

        string Template(string key)
        {
            if (overrides != null && overrides.TryGetValue(key, out var own)) return own;
            return Defaults.TryGetValue(key, out var text) ? text : key;
        }

        /// <summary>The game's sentence for <paramref name="key"/>, else the English one, with each <c>{name}</c> filled from <paramref name="vars"/>.</summary>
        public string Get(string key, params (string Name, string Value)[] vars) =>
            Mark.Replace(Template(key), found =>
            {
                foreach (var v in vars)
                {
                    if (v.Name == found.Groups[1].Value) return v.Value;
                }
                return found.Value;
            });

        /// <summary>
        /// The sentence split around its <c>{name}</c> marks, for a screen that puts something other than text there
        /// (the terms sentence's two links).
        /// </summary>
        public IReadOnlyList<UiSegment> Segments(string key)
        {
            var template = Template(key);
            var parts = new List<UiSegment>();
            var at = 0;
            foreach (Match found in Mark.Matches(template))
            {
                if (found.Index > at) parts.Add(new UiSegment(template.Substring(at, found.Index - at), null));
                parts.Add(new UiSegment(null, found.Groups[1].Value));
                at = found.Index + found.Length;
            }
            if (at < template.Length) parts.Add(new UiSegment(template.Substring(at), null));
            return parts;
        }
    }
}
