#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;

namespace Krtuworks
{
    /// <summary>The checks the validator's report lists, their titles, and the small verdict helpers every check uses.</summary>
    internal static class ValidatorChecks
    {
        /// <summary>Every check of the report, in the order the report lists them.</summary>
        internal static readonly (string Key, string Title)[] Titles =
        {
            ("config", "krtuworks-config.json names the app and its sign-in clients"),
            ("build", "The build is a version label the servers take"),
            ("platform", "The platform and its services are set"),
            ("sign_in", "Signed in as a TEST player"),
            ("session", "Opened a session, sent a heartbeat and ended it"),
            ("events", "An event batch was accepted"),
            ("remote_config", "Read the remote config"),
            ("cloud_save", "Wrote a save and read it back"),
            ("progress", "Sent a progress operation"),
            ("bug_report", "Sent a test bug report"),
            ("crash_report", "Sent a test crash report"),
        };

        internal const string SignIn = "sign_in";

        /// <summary>The checks that run against the servers: the sign-in, then every step.</summary>
        internal static IEnumerable<string> Run => new[] { SignIn }.Concat(ValidatorSteps.All.Select(s => s.Key));

        internal static ValidationCheck Check(string key, string status, string? detail = null) =>
            new ValidationCheck { Key = key, Title = Titles.First(t => t.Key == key).Title, Status = status, Detail = detail };

        internal static string Why(Exception err) => err is KrtuworksException k ? $"{k.Code}: {k.Message}" : err.Message;

        /// <summary>A send's verdict: sent, or left this device with no refusal (null); otherwise why it was not.</summary>
        internal static string? SentOrWhy(int sent, int waiting, string? stoppedBy) =>
            sent > 0 || (waiting == 0 && stoppedBy == null) ? null : stoppedBy ?? "not sent";
    }
}
