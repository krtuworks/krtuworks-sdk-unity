#nullable enable
using Krtuworks.Internal;
using System.Threading.Tasks;

namespace Krtuworks
{
    /// <summary>A bug report from the player.</summary>
    internal sealed class BugApi
    {
        readonly RemoteConfig config;
        readonly BugReports bugs;
        readonly System.Func<string?> levelLabel;
        readonly System.Action scheduleFlush;

        internal BugApi(RemoteConfig config, BugReports bugs, System.Func<string?> levelLabel, System.Action scheduleFlush)
        {
            this.config = config;
            this.bugs = bugs;
            this.levelLabel = levelLabel;
            this.scheduleFlush = scheduleFlush;
        }

        internal async Task<string> ReportAsync(BugReportInput input)
        {
            if (!config.ModuleOn("bugReports")) throw new KrtuworksException("module_disabled", "Bug reports are off in this app.", 403);
            var reportId = await bugs.ReportAsync(input, levelLabel());
            scheduleFlush();
            return reportId;
        }
    }
}
