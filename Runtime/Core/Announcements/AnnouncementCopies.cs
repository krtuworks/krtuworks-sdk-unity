#nullable enable
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Krtuworks.Internal;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Krtuworks
{
    internal sealed class PopupCopy
    {
        [JsonProperty("revision")] public string Revision = "";
        [JsonProperty("pages")] public JArray Pages = new JArray();
        [JsonProperty("more")] public bool More;
    }

    internal sealed class InboxCopy
    {
        [JsonProperty("etag")] public string Etag = "";
        [JsonProperty("items")] public JArray Items = new JArray();
        [JsonProperty("validatedAt")] public long ValidatedAt;
    }

    internal sealed class AnnouncementCopy
    {
        [JsonProperty("popup")] public PopupCopy? Popup;
        [JsonProperty("inbox")] public InboxCopy? Inbox;
        [JsonProperty("unreadCount")] public int UnreadCount;
        [JsonProperty("nextChangeAt")] public string? NextChangeAt;
        /// <summary>This device's record of when each announcement was last a page here (unix seconds): `recent` of every read.</summary>
        [JsonProperty("offered")] public Dictionary<string, long> Offered = new Dictionary<string, long>();
        /// <summary>
        /// Request order on this device: each read takes the next number when it is sent, and an answer replaces a part of
        /// the copy only when its number is above the one that part last took. A late older answer changes nothing.
        /// </summary>
        [JsonProperty("seq")] public long Seq;
        [JsonProperty("popupSeq")] public long PopupSeq;
        [JsonProperty("inboxSeq")] public long InboxSeq;
        [JsonProperty("unreadSeq")] public long UnreadSeq;
    }

    internal sealed class SharedSettings
    {
        [JsonProperty("openRefreshSeconds")] public int OpenRefreshSeconds = 50;
        [JsonProperty("offlineDays")] public int OfflineDays = 7;
        [JsonProperty("settingsVersion")] public long SettingsVersion;
        [JsonProperty("eventsMax")] public int EventsMax = 30;
        [JsonProperty("recentMax")] public int RecentMax = 1000;
    }

    /// <summary>What the device keeps of the announcements: a copy per player (the last answers, the record of what was a page) and the settings every player shares.</summary>
    internal sealed class AnnouncementCopies
    {
        readonly IKrtuStore store;
        readonly string clientId;
        SharedSettings shared = new SharedSettings();
        bool sharedLoaded;

        internal AnnouncementCopies(IKrtuStore store, string clientId)
        {
            this.store = store;
            this.clientId = clientId;
        }

        internal string CopyKey(string owner) => $"krtu:{clientId}:announcements:{owner}";
        internal string QueuePrefix(string owner) => $"{CopyKey(owner)}:q:";
        string SharedKey => $"krtu:{clientId}:announcements-settings";

        internal async Task<AnnouncementCopy> LoadAsync(string owner) => await Json.Get<AnnouncementCopy>(store, CopyKey(owner)) ?? new AnnouncementCopy();

        /// <summary>One read-modify-write of the copy at a time.</summary>
        internal async Task<T> EditAsync<T>(string owner, Func<AnnouncementCopy, T> edit)
        {
            using (await Locks.Take($"{CopyKey(owner)}:lock", store))
            {
                var copy = await LoadAsync(owner);
                var result = edit(copy);
                await Json.Put(store, CopyKey(owner), copy);
                return result;
            }
        }

        /// <summary>The next request number of <paramref name="owner"/>'s reads on this device (see AnnouncementCopy.Seq).</summary>
        internal Task<long> NextSeq(string owner) => EditAsync(owner, copy => ++copy.Seq);

        internal async Task LoadSharedAsync()
        {
            if (sharedLoaded) return;
            sharedLoaded = true;
            var kept = await Json.Get<SharedSettings>(store, SharedKey);
            if (kept != null && kept.SettingsVersion >= shared.SettingsVersion) shared = kept;
        }

        /// <summary>The shared settings in force: a larger `settingsVersion` only (answers may arrive out of order).</summary>
        internal AnnouncementSettings Settings => new AnnouncementSettings { OpenRefreshSeconds = shared.OpenRefreshSeconds, OfflineDays = shared.OfflineDays, SettingsVersion = shared.SettingsVersion };

        internal int RefreshSeconds => shared.OpenRefreshSeconds;
        internal int OfflineDays => shared.OfflineDays;
        internal int EventsMax => shared.EventsMax;
        internal int RecentMax => shared.RecentMax;

        internal async Task TakeSettingsAsync(JObject json)
        {
            await LoadSharedAsync();
            long? version = json["settingsVersion"]?.Type == JTokenType.Integer ? (long)json["settingsVersion"]! : (long?)null;
            var eventsMax = AnnouncementParse.Int(json["eventsMax"], 0);
            var recentMax = AnnouncementParse.Int(json["recentMax"], 0);
            var news = (version.HasValue && version.Value > shared.SettingsVersion) || (eventsMax >= 1 && eventsMax != shared.EventsMax) || (recentMax >= 1 && recentMax != shared.RecentMax);
            if (!news) return;
            await SaveSharedAsync(stored =>
            {
                if (version.HasValue && version.Value > stored.SettingsVersion)
                {
                    stored.SettingsVersion = version.Value;
                    stored.OpenRefreshSeconds = Math.Min(50, Math.Max(10, AnnouncementParse.Int(json["openRefreshSeconds"], 50)));
                    stored.OfflineDays = Math.Max(1, AnnouncementParse.Int(json["offlineDays"], 7));
                }
                if (eventsMax >= 1) stored.EventsMax = eventsMax;
                if (recentMax >= 1) stored.RecentMax = recentMax;
            });
        }

        /// <summary>Only the piece size moves: the settings' version and values stay what the stored record holds.</summary>
        internal Task SetEventsMaxAsync(int size) => SaveSharedAsync(stored => stored.EventsMax = size);

        /// <summary>
        /// One change of the shared settings at a time: the stored record is read again under the lock and changed there, so
        /// the values only ever move to a larger version, whatever this instance held.
        /// </summary>
        async Task SaveSharedAsync(Action<SharedSettings> change)
        {
            using (await Locks.Take($"{SharedKey}:lock", store))
            {
                var stored = await Json.Get<SharedSettings>(store, SharedKey) ?? new SharedSettings();
                if (stored.SettingsVersion < shared.SettingsVersion)
                {
                    stored.SettingsVersion = shared.SettingsVersion;
                    stored.OpenRefreshSeconds = shared.OpenRefreshSeconds;
                    stored.OfflineDays = shared.OfflineDays;
                }
                change(stored);
                await Json.Put(store, SharedKey, stored);
                shared = stored;
            }
        }

        /// <summary>
        /// A merged account's record moves to the player it was merged into: this device's record is the device's, so the
        /// merged account's entries hold pages back for the player too. The old copy goes last.
        /// </summary>
        internal async Task MergeRecordAsync(string from, string to)
        {
            var old = await Json.Get<AnnouncementCopy>(store, CopyKey(from));
            if (old == null) return;
            await EditAsync(to, copy =>
            {
                foreach (var e in old.Offered) copy.Offered[e.Key] = Math.Max(copy.Offered.TryGetValue(e.Key, out var at) ? at : 0, e.Value);
                return true;
            });
            await store.DeleteAsync(CopyKey(from));
        }

        internal Task RemoveAsync(string owner) => store.DeleteAsync(CopyKey(owner));
    }
}
