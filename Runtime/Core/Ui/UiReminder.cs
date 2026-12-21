#nullable enable
using System.Threading;
using System.Threading.Tasks;

namespace Krtuworks.Internal
{
    /// <summary>The "link a Krtuworks ID" prompt: shown for 20 seconds to a guest, one at a time; Link starts the sign-in.</summary>
    internal sealed class UiReminder
    {
        readonly UiContext ctx;
        readonly UiSignIn signIn;
        bool reminding;

        internal UiReminder(UiContext ctx, UiSignIn signIn)
        {
            this.ctx = ctx;
            this.signIn = signIn;
        }

        internal async Task RemindAsync()
        {
            if (reminding || !ctx.SignInOffered || ctx.Client.Player?.Kind != PlayerKind.Guest) return;
            reminding = true;
            var prompt = ctx.Host.Remind();
            using var shown = new CancellationTokenSource();
            try
            {
                var answer = prompt.Answer;
                var timeout = ctx.Delay(UiContext.ReminderShows, shown.Token);
                var first = await Task.WhenAny(answer, timeout);
                if (first == answer && await answer == UiReminderAnswer.Link) await signIn.RunAsync(default);
            }
            finally
            {
                shown.Cancel();
                prompt.Close();
                reminding = false;
            }
        }
    }
}
