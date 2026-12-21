#nullable enable
using System.Threading.Tasks;

namespace Krtuworks
{
    /// <summary>
    /// Sends until nothing waits (another send may be running when this starts) and adds up what came back, with what still waits at
    /// the end: the game's own SDK on the same store may have sent the validator's item first, so "left this device unrefused" counts as sent.
    /// </summary>
    internal static class ValidatorSend
    {
        const int Sends = 5;

        internal static async Task<(SendResult Sent, (int Events, int Progress, int BugReports, int CrashReports) Left)> AllAsync(KrtuworksClient krtu)
        {
            var total = new SendResult();
            var left = (Events: 0, Progress: 0, BugReports: 0, CrashReports: 0);
            for (var round = 0; round < Sends; round += 1)
            {
                var r = await krtu.FlushAsync();
                total.Progress.Applied += r.Progress.Applied;
                total.Progress.StoppedBy = r.Progress.StoppedBy;
                total.Crashes.Sent += r.Crashes.Sent;
                total.Crashes.Dropped.AddRange(r.Crashes.Dropped);
                total.Crashes.StoppedBy = r.Crashes.StoppedBy;
                total.Bugs.Sent += r.Bugs.Sent;
                total.Bugs.Dropped.AddRange(r.Bugs.Dropped);
                total.Bugs.StoppedBy = r.Bugs.StoppedBy;
                total.Events.Sent += r.Events.Sent;
                total.Events.Rejected.AddRange(r.Events.Rejected);
                total.Events.StoppedBy = r.Events.StoppedBy;
                left = await krtu.WaitingAsync();
                if (left.Events == 0 && left.Progress == 0 && left.BugReports == 0 && left.CrashReports == 0) break;
                if (r.Progress.StoppedBy != null || r.Crashes.StoppedBy != null || r.Bugs.StoppedBy != null || r.Events.StoppedBy != null) break;
            }
            return (total, left);
        }
    }
}
