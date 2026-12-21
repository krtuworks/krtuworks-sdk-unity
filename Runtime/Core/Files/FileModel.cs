#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Krtuworks
{
    public sealed class FileVersion
    {
        [JsonProperty("id")] public string Id = "";
        [JsonProperty("slot")] public string Slot = "";
        [JsonProperty("device")] public string? Device;
        [JsonProperty("generation")] public long Generation;
        [JsonProperty("sizeBytes")] public long SizeBytes;
        [JsonProperty("sha256")] public string Sha256 = "";
        [JsonProperty("platform")] public string? Platform;
        [JsonProperty("build")] public string? Build;
        [JsonProperty("savedAt")] public string SavedAt = "";
        [JsonProperty("fromMerge")] public bool FromMerge;
        /// <summary>The platform whose cloud this copy came from (STEAM): it waits as a slot's `Conflict` for the player's choice.</summary>
        [JsonProperty("platformCloud")] public string? PlatformCloud;
    }

    public sealed class SlotView
    {
        [JsonProperty("key")] public string Key = "";
        /// <summary>SAVE, PROFILE, SETTINGS or DEVICE_SETTINGS.</summary>
        [JsonProperty("kind")] public string Kind = "";
        [JsonProperty("name")] public string Name = "";
        [JsonProperty("retired")] public bool Retired;
        /// <summary>The SDK copies the slot to the platform's cloud (Steam Cloud) where the game runs on one; never DEVICE_SETTINGS.</summary>
        [JsonProperty("platformMirror")] public bool PlatformMirror;
        [JsonProperty("file")] public FileVersion? File;
        /// <summary>A merged account's version or the platform cloud's copy (`PlatformCloud`), waiting for the player's choice.</summary>
        [JsonProperty("conflict")] public FileVersion? Conflict;
        [JsonProperty("devices")] public List<FileVersion> Devices = new List<FileVersion>();
    }

    public sealed class SlotList
    {
        [JsonProperty("slots")] public List<SlotView> Slots = new List<SlotView>();
        [JsonProperty("limits")] public Dictionary<string, long> Limits = new Dictionary<string, long>();
    }

    public sealed class FileRead
    {
        public byte[] Bytes = Array.Empty<byte>();
        /// <summary>A save of this slot started on this device while the read ran: the read is older than what the player has here.</summary>
        public bool NewerLocalSave;
        /// <summary>The version read: its id is the base of the next save (null when it is a similar device's file).</summary>
        public string? VersionId;
        public long Generation;
        public string Sha256 = "";
        public string SavedAt = "";
        /// <summary>A similar device's DEVICE_SETTINGS: a starting point, not this device's own.</summary>
        public bool SimilarDevice;
    }

    /// <summary>DEVICE_SETTINGS: this device's id and description, so a new device starts from the closest one's.</summary>
    public sealed class SaveDevice
    {
        public string Id = "";
        public Dictionary<string, string> Info = new Dictionary<string, string>();
    }

    public sealed class ResumedUpload
    {
        public string UploadId = "";
        public string Slot = "";
        /// <summary>saved, refused, waiting or replaced (a newer save of the slot took its place).</summary>
        public string Outcome = "";
        public string? Code;
    }

    public sealed class WaitingSave
    {
        public string UploadId = "";
        public string Slot = "";
        public long SavedAt;
    }

}

namespace Krtuworks.Internal
{
    /// <summary>An upload written to the store before it is sent, so a relaunch finishes it with the same id.</summary>
    internal sealed class PendingUpload
    {
        [JsonProperty("uploadId")] public string UploadId = "";
        [JsonProperty("owner")] public string Owner = "";
        [JsonProperty("slot")] public string Slot = "";
        [JsonProperty("device")] public string? Device;
        [JsonProperty("base")] public string? Base;
        /// <summary>Whether the save named a base (If-Match / If-None-Match: *); a resend sends exactly the same.</summary>
        [JsonProperty("conditional")] public bool Conditional;
        [JsonProperty("sha256")] public string Sha256 = "";
        [JsonProperty("bytes")] public byte[] Bytes = Array.Empty<byte>();
        [JsonProperty("deviceInfo")] public Dictionary<string, string>? DeviceInfo;
        [JsonProperty("savedAt")] public long SavedAt;
        /// <summary>The save's place among its lane's saves on this device: a persistent counter, never the clock. None: saved before saves were numbered.</summary>
        [JsonProperty("order")] public long? Order;
        /// <summary>Saved before saves were numbered: orders the saves made in the same millisecond.</summary>
        [JsonProperty("seq")] public int Seq;
        /// <summary>2: when it was last sent is in its own key (none = never sent). An older record (0) was sent when it was made.</summary>
        [JsonProperty("v")] public int V;
    }
}
