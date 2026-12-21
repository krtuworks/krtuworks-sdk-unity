#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;

namespace Krtuworks.Internal
{
    /// <summary>
    /// The one list of the key families that belong to one owner. The key is <c>krtu:&lt;clientId&gt;:&lt;family&gt;&lt;owner&gt;</c> and the owner ends at the next <c>:</c> (a queue's
    /// records follow it). A new queue of what the device keeps for a player is a line here, and a test fails while it is missing: the fence of an erasure and the
    /// sweep of what a deleted account left know an owner's data only by this list.
    /// </summary>
    internal static class OwnerKeys
    {
        /// <summary>The families whose key names the owner; where one is the start of another (<c>economy:</c>, <c>economy:pending:</c>) the longer one is read first.</summary>
        internal static readonly IReadOnlyList<string> ByKey = new[]
        {
            "announcements:", "bugs:", "bugsFixed:", "cloudAgreed:", "crashes:", "crashesFixed:", "economy:", "economy:pending:", "entitlements:", "events:", "lbImported:",
            "levels:", "linkReminder:", "optout:", "presence:", "progress:", "store:pending:",
        }.OrderByDescending(f => f.Length).ToArray();

        /// <summary>The families whose key does not name the owner: the record carries it as <c>"owner":"..."</c>.</summary>
        internal static readonly IReadOnlyList<string> ByRecord = new[] { "upload:" };

        /// <summary>The family of a lane's save counter: <c>uploadOrder:&lt;JSON list: owner, slot, device&gt;</c>.</summary>
        internal const string UploadOrderFamily = "uploadOrder:";

        /// <summary>The families whose key carries the owner inside a JSON text after the prefix, each with the way to read it out.</summary>
        internal static readonly IReadOnlyList<(string Family, Func<string, string?> OwnerOf)> InJsonKey = new (string, Func<string, string?>)[] { (UploadOrderFamily, HeadOfJsonList) };

        /// <summary>The owner at the head of a JSON list in a key (<c>["owner", ...]</c>), or null for anything else.</summary>
        static string? HeadOfJsonList(string rest)
        {
            var list = Json.Read<Newtonsoft.Json.Linq.JArray>(rest);
            return list != null && list.Count > 0 && list[0].Type == Newtonsoft.Json.Linq.JTokenType.String ? (string?)list[0] : null;
        }

        /// <summary>The records that hold the lines of several owners under one key; the module that keeps one declares how an owner's lines come out of it.</summary>
        internal static readonly IReadOnlyList<SharedOwnerRecord> Shared = new[] { AdsBannerLedger.Lines };

        /// <summary>What every key of one SDK instance starts with.</summary>
        internal static string ClientPrefix(string clientId) => $"krtu:{clientId}:";

        /// <summary>Where the permanent mark "this account is erased" of an owner is kept: named by a hash, so the store keeps no id of the deleted account.</summary>
        internal static string ErasedPrefix(string clientId) => ClientPrefix(clientId) + "erased:";

        internal static IEnumerable<string> KeyPrefixes(string clientId) => ByKey.Select(f => ClientPrefix(clientId) + f);

        internal static IEnumerable<string> JsonKeyPrefixes(string clientId) => InJsonKey.Select(f => ClientPrefix(clientId) + f.Family);

        internal static IEnumerable<string> RecordPrefixes(string clientId) => ByRecord.Select(f => ClientPrefix(clientId) + f);

        /// <summary>The owner a key names (in a plain family, or inside the JSON of a family that holds it so), or null when it is not of an owner's family (or the owner is the anonymous one: it is never erased).</summary>
        internal static string? OwnerOfKey(string clientId, string key)
        {
            var prefix = ClientPrefix(clientId);
            if (!key.StartsWith(prefix, StringComparison.Ordinal)) return null;
            var rest = key.Substring(prefix.Length);
            var family = ByKey.FirstOrDefault(f => rest.StartsWith(f, StringComparison.Ordinal));
            string? owner = null;
            if (family != null) owner = rest.Substring(family.Length).Split(':')[0];
            else
            {
                foreach (var (jsonFamily, ownerOf) in InJsonKey)
                    if (rest.StartsWith(jsonFamily, StringComparison.Ordinal)) owner = ownerOf(rest.Substring(jsonFamily.Length));
            }
            return string.IsNullOrEmpty(owner) || owner == PlayerData.Anonymous ? null : owner;
        }

        /// <summary>Whether the owner of the record under <paramref name="key"/> is only in the record.</summary>
        internal static bool OwnedByRecord(string clientId, string key) => RecordPrefixes(clientId).Any(p => key.StartsWith(p, StringComparison.Ordinal));

        /// <summary>The owner a record names, for a family whose key does not.</summary>
        static string? OwnerOfRecord(string clientId, string key, string value)
        {
            if (!OwnedByRecord(clientId, key)) return null;
            const string Marker = "\"owner\":\"";
            var at = value.IndexOf(Marker, StringComparison.Ordinal);
            if (at < 0) return null;
            var start = at + Marker.Length;
            var end = value.IndexOf('"', start);
            var owner = end < 0 ? "" : value.Substring(start, end - start);
            return owner.Length == 0 || owner == PlayerData.Anonymous ? null : owner;
        }

        /// <summary>The owner a write is made for, or null when it names none (a write that names no owner costs no look at the store).</summary>
        internal static string? OwnerOfWrite(string clientId, string key, string value) => OwnerOfKey(clientId, key) ?? OwnerOfRecord(clientId, key, value);
    }
}
