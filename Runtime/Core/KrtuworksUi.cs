#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Krtuworks.Internal;

namespace Krtuworks
{
    /// <summary>What a game may set on the ready-made screens; everything has a default.</summary>
    public sealed class KrtuworksUiOptions
    {
        /// <summary>The game's own sentences (any subset, any language); the English ones fill the rest.</summary>
        public UiTexts? Texts;
        /// <summary>The device's language tag, for the date order and times. Default <c>en</c>.</summary>
        public string? Locale;
        /// <summary>Plays as a guest when nobody signs in (default true); false starts the sign-in instead.</summary>
        public bool Guests = true;
        /// <summary>Shows the "link a Krtuworks ID" prompt when the SDK says it is time (default true).</summary>
        public bool LinkReminder = true;
        /// <summary>Shows the two saves when the platform's cloud holds a copy that differs from the server's (default true).</summary>
        public bool PlatformSaveConflicts = true;
        /// <summary>After the game closed unexpectedly in front of the player, asks what they were doing (default true).</summary>
        public bool AskAfterCrash = true;
        /// <summary>How the player signs in on this platform.</summary>
        public UiSignInMode Mode = UiSignInMode.Browser;
        /// <summary>Opens an address in the system browser; null where there is none (consoles). Needed for <see cref="UiSignInMode.Browser"/>.</summary>
        public Action<string>? OpenUrl;
        /// <summary>The platform's authentication session (<c>url, scheme, cancel</c> to the address it came back to). Needed for <see cref="UiSignInMode.App"/>.</summary>
        public Func<string, string, CancellationToken, Task<string>>? Authenticate;
        /// <summary>The name the player sees for this device when approving a code (<see cref="UiSignInMode.Device"/>).</summary>
        public string? DeviceName;
        /// <summary>Reads a save's bytes into what its card shows (chapter, play time, a picture).</summary>
        public Func<string, byte[], SaveSummary?>? DescribeSave;
        /// <summary>Where the screens keep their small values; by default the SDK's own store.</summary>
        public IKrtuStore? Memory;
        public Func<DateTimeOffset>? Now;
        /// <summary>How the screens wait; by default the SDK's own wait.</summary>
        public Func<TimeSpan, CancellationToken, Task>? Delay;
    }

    /// <summary>
    /// The ready-made screens' decisions: which one to show, what it says, what the SDK does with the answer.
    /// A <see cref="IUiHost"/> draws the screens (the Unity layer's host by default). The parts in <c>Ui/</c> each own their state; this class wires them.
    /// </summary>
    public sealed class KrtuworksUi : IDisposable
    {
        readonly UiContext ctx;
        readonly UiSignIn signIn;
        readonly UiEnsurePlayer ensure;
        readonly UiSaves saves;
        readonly UiPlatformConflicts platformConflicts;
        readonly UiReminder reminder;
        readonly UiCrashQuestion crashQuestion;

        public KrtuworksUi(KrtuworksClient client, IUiHost host, KrtuworksUiOptions? options = null)
        {
            var chosen = options ?? new KrtuworksUiOptions();
            if (chosen.Mode == UiSignInMode.Browser && chosen.OpenUrl == null) throw new ArgumentException("The browser sign-in needs OpenUrl", nameof(options));
            if (chosen.Mode == UiSignInMode.App && chosen.Authenticate == null) throw new ArgumentException("The app sign-in needs Authenticate", nameof(options));
            ctx = new UiContext(client, host, chosen);
            var cards = new UiSaveCards(ctx);
            signIn = new UiSignIn(ctx);
            ensure = new UiEnsurePlayer(ctx, signIn);
            saves = new UiSaves(ctx, cards);
            platformConflicts = new UiPlatformConflicts(ctx, cards);
            reminder = new UiReminder(ctx, signIn);
            crashQuestion = new UiCrashQuestion(ctx);
            if (chosen.LinkReminder) client.LinkReminder += OnLinkReminder;
            if (chosen.PlatformSaveConflicts) client.PlatformSaveConflict += platformConflicts.Found;
        }

        public KrtuworksClient Client => ctx.Client;
        public UiTexts Texts => ctx.Texts;
        public string Locale => ctx.Locale;
        public UiSignInMode Mode => ctx.Options.Mode;
        /// <summary>False in a WebGL build: the sign-in button and the age screen's sign-in are not shown.</summary>
        public bool SignInOffered => ctx.SignInOffered;
        public string TermsUrl => ctx.TermsUrl;
        public string PrivacyUrl => ctx.PrivacyUrl;
        public string AccountUrl => ctx.Client.IdOrigin + "/";
        /// <summary>Whether an address can be opened here (not on a console).</summary>
        public bool CanOpenUrl => ctx.Options.OpenUrl != null;

        public string T(string key, params (string Name, string Value)[] vars) => ctx.Texts.Get(key, vars);

        /// <summary>Opens the account site in the system browser.</summary>
        public void OpenAccountPage() => ctx.Options.OpenUrl?.Invoke(AccountUrl);

        /// <summary>
        /// Makes sure someone is playing: the signed-in player, the guest on this device, or a new guest after the age
        /// screen. Never throws: without an online player the result says so and the game keeps going offline.
        /// </summary>
        public async Task<UiResult> EnsurePlayerAsync()
        {
            var result = await ensure.EnsureAsync();
            if (result.Outcome == UiOutcome.SignedIn) _ = ctx.Background(AskAfterCrashAsync, "ui_crash_question");
            return result;
        }

        /// <summary>
        /// Signs the player in the way this platform does and shows what the player needs meanwhile: the waiting
        /// screen (browser), nothing (the system's own sheet on a phone), the code (console). Backing out is
        /// <see cref="UiOutcome.Cancelled"/> (no error screen); a failure shows the error screen and the game goes on offline.
        /// </summary>
        public Task<UiResult> SignInAsync(CancellationToken cancel = default) => signIn.RunAsync(cancel);

        public Task SignOutAsync() => ctx.Client.SignOutAsync();

        // ── Saves ─────────────────────────────────────────────────────────────

        /// <summary>
        /// Saves <paramref name="bytes"/> to <paramref name="slot"/> over <paramref name="baseVersion"/> (none named: no check, the new save wins); when
        /// another device saved first, shows both saves and does what the player picks. <see cref="SaveKept.There"/> hands back the other save's bytes for the game to load.
        /// </summary>
        public Task<SaveChoice> SaveAsync(string slot, byte[] bytes, string? baseVersion = null, string? name = null) => saves.SaveAsync(slot, bytes, baseVersion, name);

        /// <summary>Two saves of <paramref name="slot"/>: this device's <paramref name="bytes"/> and the server's <paramref name="current"/>.</summary>
        public Task<SaveChoice> ChooseSaveAsync(string slot, byte[] bytes, FileVersion current, string? name = null) => saves.ChooseAsync(slot, bytes, current, name);

        /// <summary>After two accounts were merged: every slot holding two versions asks the player which to keep.</summary>
        public Task<List<ResolvedSave>> ResolveMergedSavesAsync() => saves.ResolveMergedAsync();

        public string PlatformName(string platform) => ctx.PlatformName(platform);

        internal Task ResolvePlatformConflictAsync(PlatformSaveConflict conflict, string? owner) => platformConflicts.ResolveAsync(conflict, owner);

        // ── Announcements ────────────────────────────────────────────────────

        /// <summary>
        /// The launch window, at the main menu of a cold launch or at a natural pause: nothing when there is no page (gate screens,
        /// offline, the module off, a launch read slower than 3 seconds, every page already offered in this launch) or the host
        /// draws none. Resolves with the action of the button the player pressed (an https address is already open in the browser;
        /// a deep link is the game's to follow), or null.
        /// </summary>
        public async Task<AnnouncementAction?> ShowAnnouncementsAsync()
        {
            if (!(ctx.Host is IUiAnnouncementHost drawing)) return null;
            AnnouncementPopup popup;
            try { popup = await ctx.Client.Announcements.GetPopupAsync(); }
            catch (KrtuworksException) { return null; }
            if (popup.Pages.Count == 0 || ctx.Client.Player == null) return null;
            return await drawing.ShowAnnouncementsAsync(ctx.Client.Announcements.OpenWindow(popup.Pages, false));
        }

        /// <summary>The "Announcements" section from the game's menu (offline: the kept copy, marked as possibly out of date).</summary>
        public async Task<AnnouncementAction?> ShowAnnouncementInboxAsync()
        {
            if (!(ctx.Host is IUiAnnouncementHost drawing) || ctx.Client.Player == null) return null;
            var inbox = await ctx.Client.Announcements.GetInboxAsync();
            return await drawing.ShowAnnouncementInboxAsync(ctx.Client.Announcements.OpenInbox(inbox.Items.Cast<AnnouncementItem>().ToList(), inbox.Stale), inbox.Stale);
        }

        // ── The link reminder and the crash question ─────────────────────────

        void OnLinkReminder(string reason) => _ = ctx.Background(RemindAsync, "ui_link_reminder");

        /// <summary>Shows the "link a Krtuworks ID" prompt for 20 seconds; Link starts the sign-in. One at a time, and only for a guest.</summary>
        public Task RemindAsync() => reminder.RemindAsync();

        /// <summary>
        /// After a launch that ended in front of its player: asks in a corner what they were doing and sends the answer as a CRASH
        /// bug report, which the crash's issue lists. Once per crash; not in a crash loop, not for another player than the one who
        /// was playing, not while bug reports are off, and only with a host that can draw the corner.
        /// </summary>
        public Task<UiCrashResult> AskAfterCrashAsync() => crashQuestion.AskAsync();

        public void Dispose()
        {
            if (ctx.Options.LinkReminder) ctx.Client.LinkReminder -= OnLinkReminder;
            if (ctx.Options.PlatformSaveConflicts) ctx.Client.PlatformSaveConflict -= platformConflicts.Found;
        }
    }
}
