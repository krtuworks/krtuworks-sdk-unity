#nullable enable
using System.Linq;
using System.Threading.Tasks;

namespace Krtuworks
{
    internal sealed class ProgressStep : IValidatorStep
    {
        public string Key => "progress";

        public async Task<ValidationCheck?> RunAsync(ValidatorContext context)
        {
            var k = context.Client;
            if (!context.On("achievements")) return ValidatorChecks.Check(Key, "SKIPPED", "The achievements module is off in TEST.");
            var achievement = (await k.GetProgressAsync()).Achievements.FirstOrDefault(a => !a.Retired);
            if (achievement == null) return ValidatorChecks.Check(Key, "SKIPPED", "The app has no achievement in TEST.");
            var before = k.ProgressRefusals.Count;
            await k.UnlockAchievementAsync(achievement.Key);
            var (all, left) = await ValidatorSend.AllAsync(k);
            var refused = k.ProgressRefusals.Skip(before).FirstOrDefault(r => r.Key == achievement.Key);
            if (refused != null) return ValidatorChecks.Check(Key, "FAILED", refused.Code);
            var not = ValidatorChecks.SentOrWhy(all.Progress.Applied, left.Progress, all.Progress.StoppedBy);
            return not == null ? null : ValidatorChecks.Check(Key, "FAILED", not);
        }
    }
}
