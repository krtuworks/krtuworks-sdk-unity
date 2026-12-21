#nullable enable
using System;
using System.Globalization;
using System.Threading.Tasks;

namespace Krtuworks.Internal
{
    /// <summary>The two saves of a conflict as the player sees them: a card each (when, how big, what the game says is in it), and which is newer.</summary>
    internal sealed class UiSaveCards
    {
        readonly UiContext ctx;

        internal UiSaveCards(UiContext ctx)
        {
            this.ctx = ctx;
        }

        /// <summary>The slot as the server has it; null when it has no version.</summary>
        internal async Task<FileRead?> ReadSlotAsync(string slot)
        {
            try
            {
                return await ctx.Client.ReadFileAsync(slot);
            }
            catch (KrtuworksException err) when (err.Status == 404)
            {
                return null;
            }
        }

        internal static bool IsNewer(string later, string earlier) =>
            DateTimeOffset.TryParse(later, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var a)
            && DateTimeOffset.TryParse(earlier, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var b)
            && a > b;

        /// <summary>Whether <paramref name="moment"/> is no earlier than <paramref name="other"/> when <paramref name="orEqual"/>, else later.</summary>
        internal static bool IsNewer(DateTimeOffset moment, string other, bool orEqual) =>
            DateTimeOffset.TryParse(other, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed) && (orEqual ? moment >= parsed : moment > parsed);

        internal SaveCard Card(string label, string savedAt, long sizeBytes, string slot, byte[]? bytes)
        {
            SaveSummary? summary = null;
            if (bytes != null && ctx.Options.DescribeSave != null)
            {
                try { summary = ctx.Options.DescribeSave(slot, bytes); }
                catch (Exception) { summary = null; }
            }
            return new SaveCard { Label = label, When = UiFormat.SavedWhen(savedAt, ctx.Now(), ctx.Locale, ctx.Texts), Size = UiFormat.FileSize(sizeBytes), Summary = summary };
        }
    }
}
