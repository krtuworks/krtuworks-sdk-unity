#nullable enable
using System;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace Krtuworks.Internal
{
    /// <summary>
    /// Makes sure someone is playing: the signed-in player, the guest on this device, or a new guest after the age screen. Never throws:
    /// without an online player the result says so and the game keeps going offline.
    /// </summary>
    internal sealed class UiEnsurePlayer
    {
        /// <summary>Where an under-13 answer is remembered until the 13th birthday.</summary>
        const string UnderageKey = "krtu:ui:underageUntil";

        readonly UiContext ctx;
        readonly UiSignIn signIn;

        internal UiEnsurePlayer(UiContext ctx, UiSignIn signIn)
        {
            this.ctx = ctx;
            this.signIn = signIn;
        }

        internal async Task<UiResult> EnsureAsync()
        {
            var client = ctx.Client;
            if (client.Player != null) return UiResult.SignedIn(client.Player);
            // An app that needs the server on the very first launch: the player connects first, or the game stays out.
            while (client.State == KrtuworksClient.StateFirstLaunchOffline)
            {
                var connect = await ctx.Once(new ErrorScreen { Message = ctx.Texts.Get("error.firstLaunch"), Retry = true });
                if (connect.Kind != UiAnswerKind.Retry) return UiResult.Offline(OfflineReason.Unavailable);
                try { await client.RefreshConfigAsync(); }
                catch (KrtuworksException) { /* still no connection: the screen asks again */ }
            }
            var blocked = GateProblem();
            if (blocked != null) return await signIn.FailOfflineAsync(blocked);
            var until = Json.Read<string>(await ctx.Memory.GetAsync(UnderageKey));
            if (until != null && string.CompareOrdinal(ctx.Today(0), until) < 0) return UiResult.Offline(OfflineReason.Underage);
            if (!ctx.Options.Guests) return Settled(await signIn.RunAsync(default));
            return await GuestAsync();
        }

        /// <summary>A sign-in that was cancelled leaves nobody playing online here: the game goes on offline.</summary>
        static UiResult Settled(UiResult result) => result.Outcome == UiOutcome.Cancelled ? UiResult.Offline(OfflineReason.Unavailable) : result;

        /// <summary>The guest of this device: asks the age screen, the new terms or the error screen as the server's answers call for.</summary>
        async Task<UiResult> GuestAsync()
        {
            string? birthDate = null;
            string? acceptedTerms = null;
            for (;;)
            {
                try
                {
                    return UiResult.SignedIn(await ctx.Client.SignInAsGuestAsync(birthDate, acceptedTerms));
                }
                catch (Exception err)
                {
                    var failure = err as KrtuworksException;
                    var code = failure?.Code ?? "";
                    if (code == "birth_date_required" || code == "invalid_birth_date")
                    {
                        var age = await AskAgeAsync(code == "invalid_birth_date" ? AgeProblem.Invalid : AgeProblem.None);
                        if (age.SignIn)
                        {
                            var signedIn = await signIn.RunAsync(default);
                            if (signedIn.Outcome != UiOutcome.Cancelled) return signedIn;
                            continue;
                        }
                        if (age.BirthDate == null) return UiResult.Offline(OfflineReason.Underage);
                        birthDate = age.BirthDate;
                        acceptedTerms = KrtuworksClient.CurrentTerms;
                        continue;
                    }
                    if (code == "too_young")
                    {
                        if (birthDate != null) await RememberUnderageAsync(birthDate);
                        await ctx.Once(new UnderageScreen());
                        return UiResult.Offline(OfflineReason.Underage);
                    }
                    var asked = failure != null && failure.Details["terms"]?.Type == JTokenType.String ? (string?)failure.Details["terms"] : null;
                    if (code == "terms_required" && asked != null && asked != acceptedTerms)
                    {
                        // Only an explicit accept sends the new terms; any other answer (also a dialog the game closed) leaves the game offline with nothing granted.
                        var termsAnswer = await ctx.Once(new TermsScreen { TermsUrl = ctx.TermsUrl, PrivacyUrl = ctx.PrivacyUrl });
                        if (termsAnswer.Kind != UiAnswerKind.Accept) return UiResult.Offline(OfflineReason.Unavailable);
                        acceptedTerms = asked;
                        continue;
                    }
                    var screen = ErrorScreen.From(err, ctx.Texts, ctx.Locale);
                    // A guest key the server would not open: besides trying again, the player can sign in with a Krtuworks ID or start over as a new guest.
                    var refused = code == "device_key_refused";
                    if (refused)
                    {
                        screen.SignIn = true;
                        screen.StartOver = true;
                    }
                    var answer = await ctx.Once(screen);
                    if (refused && answer.Kind == UiAnswerKind.SignIn)
                    {
                        var signedIn = await signIn.RunAsync(default);
                        if (signedIn.Outcome != UiOutcome.Cancelled) return signedIn;
                        continue;
                    }
                    if (refused && answer.Kind == UiAnswerKind.StartOver)
                    {
                        // The key the screen was shown for: a screen that stood open while another client moved on changes nothing.
                        try { await ctx.Client.StartNewGuestAsync(failure!.Details["keyThumbprint"]?.Type == JTokenType.String ? (string?)failure.Details["keyThumbprint"] : null, failure.Details["keyAttempt"]?.Type == JTokenType.Integer ? (long?)failure.Details["keyAttempt"] : null); }
                        catch (Exception startErr)
                        {
                            // A store that refuses to drop the key ends in a screen, never in a throw.
                            return await signIn.FailOfflineAsync(ErrorScreen.From(startErr, ctx.Texts, ctx.Locale));
                        }
                        birthDate = null;
                        acceptedTerms = null;
                        continue;
                    }
                    if (answer.Kind != UiAnswerKind.Retry) return UiResult.Offline(OfflineReason.Unavailable);
                }
            }
        }

        ErrorScreen? GateProblem()
        {
            var gate = ctx.Client.GetGate();
            if (gate.Maintenance) return new ErrorScreen { Message = string.IsNullOrEmpty(gate.MaintenanceMessage) ? ctx.Texts.Get("error.maintenance") : gate.MaintenanceMessage! };
            if (gate.UpdateRequired) return new ErrorScreen { Message = ctx.Texts.Get("error.update") };
            return null;
        }

        sealed class AgeAnswer
        {
            internal bool SignIn;
            /// <summary>The birth date to send; null when the player is under 13.</summary>
            internal string? BirthDate;
        }

        /// <summary>The age screen until it has a real answer: a birth date, the sign-in, or "under 13" (remembered).</summary>
        async Task<AgeAnswer> AskAgeAsync(AgeProblem first)
        {
            var problem = first;
            for (;;)
            {
                var moment = ctx.Now();
                var answer = await ctx.Once(new AgeScreen
                {
                    Order = UiFormat.DateOrderFor(ctx.Locale),
                    Years = UiFormat.BirthYears(moment),
                    TermsUrl = ctx.TermsUrl,
                    PrivacyUrl = ctx.PrivacyUrl,
                    SignIn = ctx.SignInOffered,
                    Problem = problem,
                });
                if (answer.Kind == UiAnswerKind.SignIn) return new AgeAnswer { SignIn = true };
                if (answer.Kind != UiAnswerKind.Birth) continue;
                var check = UiFormat.CheckBirth(answer.Year, answer.Month, answer.Day, moment);
                if (check == BirthCheck.Invalid)
                {
                    problem = AgeProblem.Invalid;
                    continue;
                }
                var birthDate = UiFormat.IsoDate(answer.Year, answer.Month, answer.Day);
                if (check == BirthCheck.Underage)
                {
                    await RememberUnderageAsync(birthDate);
                    await ctx.Once(new UnderageScreen());
                    return new AgeAnswer();
                }
                if (!answer.Accepted)
                {
                    problem = AgeProblem.Accept;
                    continue;
                }
                return new AgeAnswer { BirthDate = birthDate };
            }
        }

        /// <summary>Until the 13th birthday the age screen is not shown again; at least until tomorrow when the server and this device's clock disagree.</summary>
        async Task RememberUnderageAsync(string birthDate)
        {
            var until = UiFormat.TurnsThirteen(birthDate);
            await Json.Put(ctx.Memory, UnderageKey, string.CompareOrdinal(until, ctx.Today(0)) > 0 ? until : ctx.Today(1));
        }
    }
}
