#nullable enable
using System.Threading.Tasks;

namespace Krtuworks
{
    internal sealed class SessionStep : IValidatorStep
    {
        public string Key => "session";

        public async Task<ValidationCheck?> RunAsync(ValidatorContext context)
        {
            if (!context.On("sessions")) return ValidatorChecks.Check(Key, "SKIPPED", "The sessions module is off in TEST.");
            await context.Client.SessionRoundAsync();
            return null;
        }
    }
}
