#nullable enable
using System;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Krtuworks
{
    internal sealed class CloudSaveStep : IValidatorStep
    {
        /// <summary>The server takes one write per slot per 10 s; the validator sits out a wait of at most WriteWaitSeconds.</summary>
        const double WriteLimitSeconds = 10;
        const double WriteWaitSeconds = 15;
        /// <summary>How many half seconds the save sent again by the SDK is waited for.</summary>
        const int SentAgainChecks = 20;

        public string Key => "cloud_save";

        public async Task<ValidationCheck?> RunAsync(ValidatorContext context)
        {
            var k = context.Client;
            if (!context.On("cloudSave")) return ValidatorChecks.Check(Key, "SKIPPED", "The cloudSave module is off in TEST.");
            var usable = (await k.ListFilesAsync()).Slots.Where(s => !s.Retired && s.Kind != "DEVICE_SETTINGS").ToList();
            var slot = context.SaveSlot != null ? usable.FirstOrDefault(s => s.Key == context.SaveSlot) : usable.FirstOrDefault();
            if (slot == null) return context.SaveSlot != null ? ValidatorChecks.Check(Key, "FAILED", $"The app has no slot {context.SaveSlot} in TEST.") : ValidatorChecks.Check(Key, "SKIPPED", "The app has no save slot in TEST.");
            var bytes = Encoding.UTF8.GetBytes($"krtuworks-validator {DateTime.UtcNow:O}");
            var conditional = slot.Kind == "SAVE" || slot.Kind == "PROFILE";
            try
            {
                if (conditional) await k.SaveFileAsync(slot.Key, bytes, slot.File?.Id);
                else await k.SaveSettingsAsync(slot.Key, bytes);
            }
            catch (KrtuworksException err) when (err.Code == "too_many_writes" && (err.RetryAfter ?? WriteLimitSeconds) <= WriteWaitSeconds)
            {
                await WaitForTheSaveSentAgainAsync(context, slot.Key, err);
            }
            var back = await k.ReadFileAsync(slot.Key);
            return back != null && back.Bytes.SequenceEqual(bytes) ? null : ValidatorChecks.Check(Key, "FAILED", $"The save read back from {slot.Key} is not the one written.");
        }

        /// <summary>
        /// A slot takes one write per 10 seconds: a run right after another waits. The SDK sends the same save again by itself
        /// when the limit passes (same upload id, same bytes, an older save of this slot replaced); the read back tells.
        /// </summary>
        static async Task WaitForTheSaveSentAgainAsync(ValidatorContext context, string slotKey, KrtuworksException err)
        {
            var k = context.Client;
            await context.Delay(TimeSpan.FromSeconds((err.RetryAfter ?? WriteLimitSeconds) + 0.25), CancellationToken.None);
            var player = k.Player?.Subject;
            for (var i = 0; i < SentAgainChecks && player != null && (await k.WaitingSavesAsync(player)).Any(w => w.Slot == slotKey); i++)
                await context.Delay(TimeSpan.FromMilliseconds(500), CancellationToken.None);
        }
    }
}
