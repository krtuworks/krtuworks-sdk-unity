#nullable enable
using System;
using System.Linq;
using System.Threading.Tasks;

namespace Krtuworks
{
    internal sealed class EventsStep : IValidatorStep
    {
        /// <summary>The event the validator sends: the first family whose module is on.</summary>
        static readonly (string Module, string Type, object Data)[] Probes =
        {
            ("ui", "screen_view", new { screen = "krtuworks-validator" }),
            ("performance", "performance", new { fps = 60 }),
            ("settings", "settings", new { language = "en" }),
            ("errors", "error", new { kind = "other", message = "Krtuworks validator", handled = true }),
            ("economy", "balance", new { currency = "validator", amount = 0 }),
            ("items", "interaction", new { kind = "other", name = "krtuworks-validator" }),
            ("progression", "progression", new { action = "checkpoint", level = "krtuworks-validator", checkpoint = "validator" }),
            ("combat", "damage", new { amount = 0 }),
        };

        public string Key => "events";

        public async Task<ValidationCheck?> RunAsync(ValidatorContext context)
        {
            var index = Array.FindIndex(Probes, p => context.On(p.Module));
            if (index < 0) return ValidatorChecks.Check(Key, "SKIPPED", "Every telemetry module the validator can use is off in TEST.");
            var k = context.Client;
            if (!k.Track(Probes[index].Type, Probes[index].Data)) return ValidatorChecks.Check(Key, "FAILED", "The event was not kept: statistics are off for this player, or the owner switched this build off.");
            var (all, left) = await ValidatorSend.AllAsync(k);
            var sent = all.Events;
            if (sent.Rejected.Count > 0) return ValidatorChecks.Check(Key, "FAILED", string.Join(", ", sent.Rejected.Select(r => r.Code)));
            var not = ValidatorChecks.SentOrWhy(sent.Sent, left.Events, sent.StoppedBy);
            return not == null ? null : ValidatorChecks.Check(Key, "FAILED", not);
        }
    }
}
