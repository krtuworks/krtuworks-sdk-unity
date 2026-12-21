#nullable enable
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Krtuworks
{
    /// <summary>What a step has to work with: the SDK of the run, the modules the owner left on in TEST, the slot the app named.</summary>
    internal sealed class ValidatorContext
    {
        internal KrtuworksClient Client = null!;
        internal Func<string, bool> On = _ => false;
        internal string? SaveSlot;
        internal Func<TimeSpan, CancellationToken, Task> Delay = Task.Delay;
    }

    /// <summary>One check against the servers. It returns its own verdict (skipped, failed) or null when it passed; one that throws failed.</summary>
    internal interface IValidatorStep
    {
        string Key { get; }

        Task<ValidationCheck?> RunAsync(ValidatorContext context);
    }

    /// <summary>The checks that run against the servers after the sign-in, in the order they run: one entry for each (its title is in <see cref="ValidatorChecks.Titles"/>).</summary>
    internal static class ValidatorSteps
    {
        internal static readonly IReadOnlyList<IValidatorStep> All = new IValidatorStep[]
        {
            new SessionStep(),
            new EventsStep(),
            new CloudSaveStep(),
            new ProgressStep(),
            new BugReportStep(),
            new CrashReportStep(),
            new RemoteConfigStep(),
        };
    }
}
