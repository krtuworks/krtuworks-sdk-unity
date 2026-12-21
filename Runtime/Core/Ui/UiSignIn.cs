#nullable enable
using System;
using System.Threading;
using System.Threading.Tasks;

namespace Krtuworks.Internal
{
    /// <summary>
    /// Signs the player in the way this platform does and shows what the player needs meanwhile: the waiting screen (browser), nothing
    /// (the system's own sheet on a phone), the code (console). One sign-in at a time.
    /// </summary>
    internal sealed class UiSignIn
    {
        readonly UiContext ctx;
        readonly SingleFlight<UiResult> signingIn = new SingleFlight<UiResult>();

        internal UiSignIn(UiContext ctx)
        {
            this.ctx = ctx;
        }

        internal Task<UiResult> RunAsync(CancellationToken cancel) => signingIn.Run(() => SignInAsync(cancel));

        async Task<UiResult> SignInAsync(CancellationToken cancel)
        {
            if (ctx.Options.Mode == UiSignInMode.None) return UiResult.Offline(OfflineReason.Unavailable);
            try
            {
                Player player;
                switch (ctx.Options.Mode)
                {
                    case UiSignInMode.Browser:
                        player = await BrowserAsync(cancel);
                        break;
                    case UiSignInMode.App:
                        player = await ctx.Client.SignInWithAppAsync(ctx.Options.Authenticate!, cancel);
                        break;
                    default:
                        player = await DeviceAsync(cancel);
                        break;
                }
                return UiResult.SignedIn(player);
            }
            catch (OperationCanceledException)
            {
                return UiResult.Cancelled;
            }
            catch (Exception err)
            {
                return await FailOfflineAsync(ErrorScreen.From(err, ctx.Texts, ctx.Locale));
            }
        }

        /// <summary>The error is shown with no way to retry, and the game goes on offline.</summary>
        internal async Task<UiResult> FailOfflineAsync(ErrorScreen screen)
        {
            await ctx.Once(new ErrorScreen { Message = screen.Message, Retry = false });
            return UiResult.Offline(OfflineReason.Unavailable);
        }

        async Task<Player> BrowserAsync(CancellationToken cancel)
        {
            using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            IUiDialog? waiting = null;
            try
            {
                return await ctx.Client.SignInWithBrowserAsync(address =>
                {
                    ctx.Options.OpenUrl!(address);
                    waiting = ctx.Host.Show(new WaitingScreen { Url = address });
                    _ = Pump(waiting, address, cancelled);
                }, cancelled.Token);
            }
            finally
            {
                waiting?.Close();
            }
        }

        /// <summary>The waiting screen's answers: Open the page again opens the same address and keeps waiting, Cancel stops the sign-in.</summary>
        async Task Pump(IUiDialog waiting, string address, CancellationTokenSource cancelled)
        {
            for (;;)
            {
                var answer = await waiting.NextAnswerAsync();
                if (answer.Kind == UiAnswerKind.Reopen) ctx.Options.OpenUrl!(address);
                else if (answer.Kind == UiAnswerKind.Cancel)
                {
                    try { cancelled.Cancel(); }
                    catch (ObjectDisposedException) { /* the sign-in already ended */ }
                    return;
                }
                else if (answer.Kind == UiAnswerKind.Closed) return;
            }
        }

        /// <summary>
        /// The code screen: one screen for as many codes as it takes. A new code (asked for, after one expired) updates the
        /// same screen; the SDK's wait for approval runs beside it and ends it.
        /// </summary>
        async Task<Player> DeviceAsync(CancellationToken cancel)
        {
            IUiDialog? dialog = null;
            try
            {
                for (;;)
                {
                    var link = await ctx.Client.StartDeviceLinkAsync(ctx.Options.DeviceName);
                    var screen = new DeviceScreen
                    {
                        Code = link.UserCode,
                        Uri = link.VerificationUri,
                        UriComplete = link.VerificationUriComplete,
                        Qr = QrCode.Modules(link.VerificationUriComplete),
                        ExpiresAtMs = ctx.Now().ToUnixTimeMilliseconds() + link.ExpiresIn * 1000L,
                    };
                    if (dialog == null) dialog = ctx.Host.Show(screen);
                    else dialog.Update(screen);
                    var approved = await WaitForCodeAsync(dialog, screen, link, cancel);
                    if (approved != null) return approved;
                }
            }
            finally
            {
                dialog?.Close();
            }
        }

        /// <summary>One code's wait: the approved player, or null when the player asked for a new code (a cancel throws).</summary>
        async Task<Player?> WaitForCodeAsync(IUiDialog dialog, DeviceScreen screen, DeviceLink link, CancellationToken cancel)
        {
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            Task<Player>? finish = ctx.Client.FinishDeviceLinkAsync(link, attempt.Token);
            var answerTask = dialog.NextAnswerAsync();
            for (;;)
            {
                Task first = finish == null ? answerTask : await Task.WhenAny(finish, answerTask);
                if (finish != null && first == finish)
                {
                    try
                    {
                        return await finish;
                    }
                    catch (KrtuworksException err) when (err.Code == "expired_token")
                    {
                        screen = screen.AsExpired();
                        dialog.Update(screen);
                        finish = null;
                        continue;
                    }
                }
                var answer = await answerTask;
                if (answer.Kind != UiAnswerKind.NewCode && answer.Kind != UiAnswerKind.Cancel && answer.Kind != UiAnswerKind.Closed)
                {
                    answerTask = dialog.NextAnswerAsync();
                    continue;
                }
                attempt.Cancel();
                if (finish != null)
                {
                    // The approval may have arrived at this very moment: that sign-in stands.
                    try { return await finish; }
                    catch (Exception) { /* cancelled, or the code ended: nothing was signed in */ }
                }
                if (answer.Kind != UiAnswerKind.NewCode) throw new OperationCanceledException(cancel);
                return null;
            }
        }
    }
}
