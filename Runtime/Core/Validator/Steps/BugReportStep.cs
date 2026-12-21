#nullable enable
using System.Linq;
using System.Threading.Tasks;

namespace Krtuworks
{
    internal sealed class BugReportStep : IValidatorStep
    {
        public string Key => "bug_report";

        public async Task<ValidationCheck?> RunAsync(ValidatorContext context)
        {
            var k = context.Client;
            if (!context.On("bugReports")) return ValidatorChecks.Check(Key, "SKIPPED", "The bugReports module is off in TEST.");
            var reportId = await k.ReportBugAsync(new BugReportInput { Category = "OTHER", Description = "A test report from the Krtuworks validator." });
            var (all, left) = await ValidatorSend.AllAsync(k);
            var dropped = all.Bugs.Dropped.FirstOrDefault(d => d.ReportId == reportId);
            if (dropped != null) return ValidatorChecks.Check(Key, "FAILED", dropped.Code);
            var not = ValidatorChecks.SentOrWhy(all.Bugs.Sent, left.BugReports, all.Bugs.StoppedBy);
            return not == null ? null : ValidatorChecks.Check(Key, "FAILED", not);
        }
    }
}
