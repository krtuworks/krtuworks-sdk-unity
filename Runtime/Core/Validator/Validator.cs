#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Krtuworks.Internal;

namespace Krtuworks
{
    /// <summary>PASSED, FAILED or SKIPPED.</summary>
    public sealed class ValidationCheck
    {
        public string Key = "";
        public string Title = "";
        public string Status = "";
        /// <summary>Why it failed or was skipped.</summary>
        public string? Detail;
    }

    public sealed class ValidationReport
    {
        /// <summary>No check failed.</summary>
        public bool Ok;
        public string Build = "";
        public List<ValidationCheck> Checks = new List<ValidationCheck>();
    }

    /// <summary>
    /// The Krtuworks validator, the rules of krtuworks-sdk-js/src/validator.ts: one call
    /// checks the app's setup on this machine, then runs a TEST round against the servers the way the build's
    /// release report counts it (the server's release report): a guest signs in, a session opens, sends
    /// a heartbeat and ends, an event batch, a save written and read back, a progress operation, a test bug
    /// report, the remote config read. Every call names the build, so this run turns its report green.
    ///
    /// The run uses the options' own stores: on this machine the same TEST guest comes back run after run (new
    /// guests are limited per address and day). A new guest is an adult that accepts the current terms. The
    /// save goes to the app's first save slot in TEST (`saveSlot` names another) as a new version; a run right
    /// after another waits out the slot's write limit (one write per 10 seconds) and saves again.
    /// </summary>
    public static class KrtuworksValidator
    {
        /// <summary>What is wrong with krtuworks-config.json for this platform (a web build reads the web client), if anything.</summary>
        public static List<string> ConfigProblems(KrtuworksAppConfig? config, string platform, bool web) => ValidatorSetup.ConfigProblems(config, platform, web);

        /// <summary>What is wrong with the platform, if anything: a known one, and a platform that needs its module's services with them.</summary>
        public static List<string> PlatformProblems(string platform, bool hasPlatformServices) => ValidatorSetup.PlatformProblems(platform, hasPlatformServices);

        /// <summary>
        /// Checks this app's setup and runs a TEST round against the servers; never throws. `options` are the
        /// game's own (its config, platform, build, stores, transport); the run is always in TEST. `web` is a
        /// WebGL build (it signs in with the web client).
        /// </summary>
        public static async Task<ValidationReport> ValidateAsync(KrtuworksOptions options, bool web = false, string? saveSlot = null, string? birthDate = null, string? acceptedTerms = null)
        {
            var build = options.Build ?? "";
            var results = new Dictionary<string, ValidationCheck>();
            if (!ValidatorSetup.Check(options, web, build, results))
            {
                foreach (var key in ValidatorChecks.Run) results[key] = ValidatorChecks.Check(key, "SKIPPED", "Fix the config and the build first.");
                return Report(build, results);
            }
            KrtuworksClient? krtu = null;
            try
            {
                krtu = await KrtuworksClient.InitializeAsync(TestRunOptions(options, build, web));
                if (await SignInAsync(krtu, results, birthDate, acceptedTerms)) await RunStepsAsync(krtu, options, saveSlot, results);
            }
            catch (Exception err)
            {
                foreach (var key in ValidatorChecks.Run) if (!results.ContainsKey(key)) results[key] = ValidatorChecks.Check(key, "FAILED", ValidatorChecks.Why(err));
            }
            finally
            {
                if (krtu != null)
                {
                    try { await krtu.ShutdownAsync(); }
                    catch (Exception) { /* the report is what matters */ }
                }
            }
            return Report(build, results);
        }

        static ValidationReport Report(string build, IReadOnlyDictionary<string, ValidationCheck> results)
        {
            var checks = ValidatorChecks.Titles.Select(t => results.TryGetValue(t.Key, out var c) ? c : ValidatorChecks.Check(t.Key, "SKIPPED", "Not reached.")).ToList();
            return new ValidationReport { Ok = checks.All(c => c.Status != "FAILED"), Build = build, Checks = checks };
        }

        /// <summary>The run's own SDK: the game's stores and transport, always TEST, never a session of its own.</summary>
        static KrtuworksOptions TestRunOptions(KrtuworksOptions options, string build, bool web) => new KrtuworksOptions
        {
            Config = options.Config,
            Environment = "TEST",
            Platform = options.Platform,
            Build = build,
            ClientId = web ? options.Config.Environments["TEST"].WebClientId : options.ClientId,
            Store = options.Store,
            Secrets = options.Secrets,
            Http = options.Http,
            PlatformServices = options.PlatformServices,
            Device = options.Device,
            Locale = options.Locale,
            Sessions = false,
            IdOrigin = options.IdOrigin,
            DevOrigin = options.DevOrigin,
            Delay = options.Delay,
        };

        /// <summary>The TEST guest signs in; false (and every later check skipped) when none could.</summary>
        static async Task<bool> SignInAsync(KrtuworksClient krtu, IDictionary<string, ValidationCheck> results, string? birthDate, string? acceptedTerms)
        {
            try
            {
                if (krtu.Player == null) await krtu.SignInAsGuestAsync(birthDate ?? "2000-01-01", acceptedTerms ?? KrtuworksClient.CurrentTerms);
                await krtu.ReadyAsync();
                results[ValidatorChecks.SignIn] = ValidatorChecks.Check(ValidatorChecks.SignIn, "PASSED");
                return true;
            }
            catch (Exception err)
            {
                results[ValidatorChecks.SignIn] = ValidatorChecks.Check(ValidatorChecks.SignIn, "FAILED", ValidatorChecks.Why(err));
                foreach (var step in ValidatorSteps.All) results[step.Key] = ValidatorChecks.Check(step.Key, "SKIPPED", "No TEST player could sign in.");
                return false;
            }
        }

        static async Task RunStepsAsync(KrtuworksClient krtu, KrtuworksOptions options, string? saveSlot, IDictionary<string, ValidationCheck> results)
        {
            // The modules the owner left on in TEST.
            try { await krtu.RefreshConfigAsync(); }
            catch (KrtuworksException) { /* the kept copy tells the modules */ }
            var modules = krtu.ModuleStates();
            var context = new ValidatorContext
            {
                Client = krtu,
                On = module => modules.TryGetValue(module, out var on) && on,
                SaveSlot = saveSlot,
                Delay = options.Delay ?? Task.Delay,
            };
            foreach (var step in ValidatorSteps.All)
            {
                try { results[step.Key] = await step.RunAsync(context) ?? ValidatorChecks.Check(step.Key, "PASSED"); }
                catch (Exception err) { results[step.Key] = ValidatorChecks.Check(step.Key, "FAILED", ValidatorChecks.Why(err)); }
            }
        }
    }
}
