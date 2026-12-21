#nullable enable
using System;
using System.Linq;
using System.Threading.Tasks;

namespace Krtuworks
{
    internal sealed class CrashReportStep : IValidatorStep
    {
        public string Key => "crash_report";

        public async Task<ValidationCheck?> RunAsync(ValidatorContext context)
        {
            var k = context.Client;
            if (!context.On("crashReports")) return ValidatorChecks.Check(Key, "SKIPPED", "The crashReports module is off in TEST.");
            var reportId = await k.ReportCrashAsync(new InvalidOperationException("A test crash from the Krtuworks validator"), new CrashReportInput { Handled = true });
            if (reportId == null) return ValidatorChecks.Check(Key, "FAILED", "The crash was not kept on this device.");
            var (all, left) = await ValidatorSend.AllAsync(k);
            var dropped = all.Crashes.Dropped.FirstOrDefault(d => d.ReportId == reportId && d.Part == "report");
            if (dropped != null) return ValidatorChecks.Check(Key, "FAILED", dropped.Code);
            var not = ValidatorChecks.SentOrWhy(all.Crashes.Sent, left.CrashReports, all.Crashes.StoppedBy);
            return not == null ? null : ValidatorChecks.Check(Key, "FAILED", not);
        }
    }
}
