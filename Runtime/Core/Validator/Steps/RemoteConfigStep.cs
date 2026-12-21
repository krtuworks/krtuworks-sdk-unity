#nullable enable
using System.Threading.Tasks;

namespace Krtuworks
{
    /// <summary>The read that counts for the report comes last, once the build is known there.</summary>
    internal sealed class RemoteConfigStep : IValidatorStep
    {
        public string Key => "remote_config";

        public async Task<ValidationCheck?> RunAsync(ValidatorContext context)
        {
            await context.Client.RefreshConfigAsync();
            return null;
        }
    }
}
