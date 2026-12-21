#nullable enable
using System;
using System.Threading;
using System.Threading.Tasks;

namespace Krtuworks.Internal
{
    /// <summary>What every part of the ready-made screens shares and none changes: the client, the host that draws, the game's options, its texts, and the clocks.</summary>
    internal sealed class UiContext
    {
        internal static readonly TimeSpan ReminderShows = TimeSpan.FromSeconds(20);

        internal readonly KrtuworksClient Client;
        internal readonly IUiHost Host;
        internal readonly KrtuworksUiOptions Options;
        internal readonly UiTexts Texts;
        internal readonly string Locale;
        internal readonly IKrtuStore Memory;
        internal readonly Func<DateTimeOffset> Now;
        internal readonly Func<TimeSpan, CancellationToken, Task> Delay;

        internal UiContext(KrtuworksClient client, IUiHost host, KrtuworksUiOptions options)
        {
            Client = client;
            Host = host;
            Options = options;
            Texts = options.Texts ?? new UiTexts();
            Locale = options.Locale ?? "en";
            Memory = options.Memory ?? client.Store;
            Now = options.Now ?? (() => client.ServerNow.ToLocalTime());
            Delay = options.Delay ?? client.Delay;
        }

        internal string TermsUrl => Client.IdOrigin + "/legal/terms/latest";
        internal string PrivacyUrl => Client.IdOrigin + "/legal/privacy/latest";
        internal bool SignInOffered => Options.Mode != UiSignInMode.None;

        internal string PlatformName(string platform) => Texts.Has($"platform.{platform}") ? Texts.Get($"platform.{platform}") : platform;

        /// <summary>The day <paramref name="plusDays"/> from today on this device's clock, as an ISO date.</summary>
        internal string Today(int plusDays)
        {
            var day = Now().UtcDateTime.AddDays(plusDays);
            return UiFormat.IsoDate(day.Year, day.Month, day.Day);
        }

        /// <summary>Shows one screen and waits for its answer; the screen closes after it.</summary>
        internal async Task<UiAnswer> Once(UiScreen screen)
        {
            var dialog = Host.Show(screen);
            try
            {
                return await dialog.NextAnswerAsync();
            }
            finally
            {
                dialog.Close();
            }
        }

        /// <summary>Runs work nobody waits on; its failure is reported to the studio, never thrown.</summary>
        internal async Task Background(Func<Task> work, string fingerprint)
        {
            try { await work(); }
            catch (Exception err) { Client.Error(err, "exception", $"sdk.{fingerprint}"); }
        }
    }
}
