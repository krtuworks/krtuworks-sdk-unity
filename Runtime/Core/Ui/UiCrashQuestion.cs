#nullable enable
using System;
using System.Threading;
using System.Threading.Tasks;

namespace Krtuworks.Internal
{
    /// <summary>
    /// After a launch that ended in front of its player: asks in a corner what they were doing and sends the answer as a CRASH bug report,
    /// which the crash's issue lists. Once per crash; not in a crash loop, not for another player than the one who was playing, not while bug
    /// reports are off, and only with a host that can draw the corner.
    /// </summary>
    internal sealed class UiCrashQuestion
    {
        /// <summary>The crashed launch the question was last asked about: once per crash.</summary>
        const string AskedKey = "krtu:ui:crashAsked";
        const int TextMax = 4000;

        readonly UiContext ctx;
        bool asking;

        internal UiCrashQuestion(UiContext ctx)
        {
            this.ctx = ctx;
        }

        internal async Task<UiCrashResult> AskAsync()
        {
            var client = ctx.Client;
            var last = client.CrashedLastTime;
            var player = client.Player;
            if (!ctx.Options.AskAfterCrash || !(ctx.Host is IUiCrashHost crashHost) || last == null || last.Late || last.CrashLoop || player == null) return UiCrashResult.Skipped;
            if (last.Subject != null && last.Subject != player.Subject) return UiCrashResult.Skipped;
            if (client.ModuleStates().TryGetValue("bugReports", out var on) && !on) return UiCrashResult.Skipped;
            if (asking || Json.Read<string>(await ctx.Memory.GetAsync(AskedKey)) == last.At) return UiCrashResult.Skipped;
            asking = true;
            try
            {
                await Json.Put(ctx.Memory, AskedKey, last.At);
                // The question is about this player's crash: whoever plays when the corner or the form is answered,
                // the words are this player's, never shown to or sent for another.
                if (!await TellsAsync(crashHost)) return UiCrashResult.Cancelled;
                return await FormAsync(crashHost, player.Subject, last.SessionId);
            }
            finally
            {
                asking = false;
            }
        }

        /// <summary>The form until the words are sent, the player backs out, or another player is playing.</summary>
        async Task<UiCrashResult> FormAsync(IUiCrashHost crashHost, string owner, string? crashSessionId)
        {
            string? problem = null;
            var written = "";
            for (;;)
            {
                if (ctx.Client.Player?.Subject != owner) return UiCrashResult.Cancelled;
                var answer = await ctx.Once(new CrashScreen { Problem = problem, Text = written });
                if (answer.Kind != UiAnswerKind.Send || ctx.Client.Player?.Subject != owner) return UiCrashResult.Cancelled;
                var text = answer.Text.Trim();
                text = TextLimits.Clip(text, TextMax);
                if (text.Length == 0) continue;
                written = answer.Text;
                try
                {
                    await ctx.Client.ReportBugAsync(new BugReportInput { Category = "CRASH", Description = text, CrashSessionId = crashSessionId });
                    crashHost.Notice(ctx.Texts.Get("crash.sent"));
                    return UiCrashResult.Sent;
                }
                catch (Exception err)
                {
                    var code = (err as KrtuworksException)?.Code ?? "";
                    if (code == "module_disabled") return UiCrashResult.Cancelled;
                    problem = ctx.Texts.Get(code == "too_many_reports" ? "crash.waiting" : "error.generic");
                }
            }
        }

        /// <summary>The corner for 20 seconds; Tell them opens the form, Not now or the time running out lets it go.</summary>
        async Task<bool> TellsAsync(IUiCrashHost crashHost)
        {
            var prompt = crashHost.AskCrash();
            using var shown = new CancellationTokenSource();
            try
            {
                var answer = prompt.Answer;
                var first = await Task.WhenAny(answer, ctx.Delay(UiContext.ReminderShows, shown.Token));
                return first == answer && await answer == UiCrashAnswer.Tell;
            }
            finally
            {
                shown.Cancel();
                prompt.Close();
            }
        }
    }
}
