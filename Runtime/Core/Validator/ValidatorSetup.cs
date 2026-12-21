#nullable enable
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Krtuworks
{
    /// <summary>What the validator checks on this machine before it asks a server anything: the config, the build label, the platform.</summary>
    internal static class ValidatorSetup
    {
        static readonly Regex AppId = new Regex("^app_[0-9a-z]{20}$");
        static readonly Regex Slug = new Regex("^[a-z0-9][a-z0-9-]{1,38}[a-z0-9]$");
        static readonly Regex BuildLabel = new Regex("^[A-Za-z0-9][A-Za-z0-9._+-]{0,63}$");
        static readonly string[] Types = { "GAME", "MOBILE_APP", "WEB_APP", "DESKTOP_APP" };

        internal static List<string> ConfigProblems(KrtuworksAppConfig? config, string platform, bool web)
        {
            if (config == null) return new List<string> { "the config is missing" };
            var problems = new List<string>();
            if (!AppId.IsMatch(config.AppId ?? "")) problems.Add("appId is not an app_ id");
            if (!Slug.IsMatch(config.Slug ?? "")) problems.Add("slug is not the app's address name");
            if (config.Type != null && !Types.Contains(config.Type)) problems.Add($"type is one of {string.Join(", ", Types)}");
            var wanted = new List<(string Field, string Kind)> { web ? ("webClientId", "web") : ("clientId", "native") };
            // A platform that signs in with a code shown on a TV has a device client in each environment.
            if (Krtuworks.Platforms.Traits(platform).SignIn == PlatformSignIn.DeviceCode) wanted.Add(("deviceClientId", "device"));
            foreach (var env in new[] { "TEST", "LIVE" })
            {
                config.Environments.TryGetValue(env, out var clients);
                foreach (var (field, kind) in wanted)
                {
                    var id = field == "webClientId" ? clients?.WebClientId : field == "deviceClientId" ? clients?.DeviceClientId : clients?.ClientId;
                    var want = $"{config.Slug}.{env.ToLowerInvariant()}.{kind}";
                    if (string.IsNullOrEmpty(id)) problems.Add($"environments.{env} has no {field}");
                    else if (id != want) problems.Add($"environments.{env}.{field} is {id}, not {want}");
                }
            }
            return problems;
        }

        internal static List<string> PlatformProblems(string platform, bool hasPlatformServices)
        {
            var problems = new List<string>();
            var known = Krtuworks.Platforms.Find(platform);
            if (known == null) problems.Add($"platform is one of {string.Join(", ", Krtuworks.Platforms.Names())}");
            else if (known.NeedsServices && !hasPlatformServices) problems.Add($"{platform} needs its platform services (PlatformServices) for its ticket and achievements");
            return problems;
        }

        /// <summary>
        /// Records the three checks that need no server. False when the config or the build is wrong: nothing that runs against the servers
        /// is tried then (a wrong platform alone does not stop the run).
        /// </summary>
        internal static bool Check(KrtuworksOptions options, bool web, string build, IDictionary<string, ValidationCheck> results)
        {
            var config = ConfigProblems(options.Config, options.Platform, web);
            results["config"] = Verdict("config", config);
            var buildOk = BuildLabel.IsMatch(build);
            results["build"] = ValidatorChecks.Check("build", buildOk ? "PASSED" : "FAILED", buildOk ? null : "Build is the app version, like 1.4.2 or 1.4.2+381 (letters, digits, . _ + -, at most 64)");
            results["platform"] = Verdict("platform", PlatformProblems(options.Platform, options.PlatformServices != null));
            return config.Count == 0 && buildOk;
        }

        static ValidationCheck Verdict(string key, List<string> problems) =>
            ValidatorChecks.Check(key, problems.Count > 0 ? "FAILED" : "PASSED", problems.Count > 0 ? string.Join("; ", problems) : null);
    }
}
