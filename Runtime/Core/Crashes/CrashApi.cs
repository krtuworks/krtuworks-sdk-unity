#nullable enable
using Krtuworks.Internal;
using System;
using System.Threading.Tasks;

namespace Krtuworks
{
    /// <summary>A crash report the app asked for, and the errors nobody caught.</summary>
    internal sealed class CrashApi
    {
        readonly CrashReports crashes;
        readonly Action scheduleFlush;

        internal CrashApi(CrashReports crashes, Action scheduleFlush)
        {
            this.crashes = crashes;
            this.scheduleFlush = scheduleFlush;
        }

        internal async Task<string?> ReportAsync(Exception error, CrashReportInput input)
        {
            var made = await crashes.CaptureAsync(CrashStacks.Describe(error), input);
            if (made != null) scheduleFlush();
            return made;
        }

        internal async Task<string?> CaptureUnhandledAsync(CrashThrown thrown, bool fatal, bool pictures)
        {
            var made = await crashes.CaptureAsync(thrown, new CrashReportInput { Handled = false }, fatal, "EXCEPTION", pictures);
            if (made != null) scheduleFlush();
            return made;
        }
    }
}
