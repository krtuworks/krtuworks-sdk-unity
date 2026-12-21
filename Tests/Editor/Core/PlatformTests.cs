#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Krtuworks.Internal;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace Krtuworks.Tests
{
    /// <summary>The platform table: a platform is a row, the core reads traits and never a name.</summary>
    public class PlatformTests
    {
        const string Terms = "TERMS:v1 PRIVACY:v2";
        const string TicketGrant = "urn:test:params:grant-type:atari-ticket";

        static PlatformDescriptor Atari(bool licences = true) => new PlatformDescriptor
        {
            Name = "ATARI",
            Kind = PlatformKind.Console,
            SignIn = PlatformSignIn.DeviceCode,
            Ticket = new PlatformTicket { GrantType = TicketGrant, ProofField = "atariTicket", UnavailableCode = "atari_unavailable", NotConfiguredCode = "atari_not_configured", Label = "Atari" },
            Licences = licences,
            NeedsServices = true,
        };

        /// <summary>The platform module of a platform invented for these tests: it names itself and gives a ticket.</summary>
        sealed class AtariServices : IPlatformServices, IPlatformNamed
        {
            internal bool GiveTicket = true;
            public string PlatformName => "ATARI";
            public Task<string?> GetWebApiTicketAsync() => Task.FromResult<string?>(GiveTicket ? "atari-ticket-1" : null);
            public Task<IReadOnlyList<string>> UnlockedAchievementsAsync() => Task.FromResult<IReadOnlyList<string>>(new List<string>());
            public Task UnlockAchievementAsync(string platformId) => Task.CompletedTask;
            public Task ClearAchievementAsync(string platformId) => Task.CompletedTask;
        }

        sealed class UnnamedServices : IPlatformServices
        {
            public Task<string?> GetWebApiTicketAsync() => Task.FromResult<string?>(null);
            public Task<IReadOnlyList<string>> UnlockedAchievementsAsync() => Task.FromResult<IReadOnlyList<string>>(new List<string>());
            public Task UnlockAchievementAsync(string platformId) => Task.CompletedTask;
            public Task ClearAchievementAsync(string platformId) => Task.CompletedTask;
        }

        static FakeServer Server(List<FakeCall> grants)
        {
            var server = new FakeServer();
            server.GuestRoutes();
            server.ConfigRoute(new JObject());
            server.On("POST", "/oidc/token", call =>
            {
                lock (grants) grants.Add(call);
                return FakeServer.Ok(FakeServer.TokenAnswer("pw_atari_aaaaaaaaaaaa"));
            });
            server.On("GET", "/v1/me/entitlements", _ => FakeServer.Ok(new JObject { ["entitlements"] = new JArray(), ["serverTime"] = Clock.IsoNow() }));
            server.On("POST", "/v1/sessions", _ => new Reply { Status = 201, Json = new JObject { ["session"] = new JObject { ["id"] = "ses_aaaaaaaaaaaaaaaaaaaa", ["startedAt"] = Clock.IsoNow() }, ["heartbeatSeconds"] = 60 } });
            return server;
        }

        static async Task<KrtuworksClient> Launch(FakeServer server, string platform, IPlatformServices? services)
        {
            var krtu = await KrtuworksClient.InitializeAsync(server.Options(new MemoryStore(), null, o =>
            {
                o.Platform = platform;
                o.Sessions = true;
                o.PlatformServices = services;
            }));
            await krtu.RefreshConfigAsync();
            await krtu.SignInAsGuestAsync("2000-01-01", Terms);
            await krtu.ReadyAsync();
            return krtu;
        }

        [Test]
        public async Task APlatformInventedHereWorksEndToEndThroughItsRowAlone_TicketSessionProofAndLicences()
        {
            using (Platforms.Register(Atari()))
            {
                var grants = new List<FakeCall>();
                var server = Server(grants);
                var krtu = await Launch(server, "ATARI", new AtariServices());
                Assert.That(krtu.Platform, Is.EqualTo("ATARI"));
                Assert.That(grants.Single().Field("grant_type"), Is.EqualTo(TicketGrant), "the row's grant, not Steam's");
                Assert.That(grants.Single().Field("ticket"), Is.EqualTo("atari-ticket-1"));
                Assert.That((string?)server.Calls.First(c => c.Path == "/v1/sessions").Json!["platformProof"]!["atariTicket"], Is.EqualTo("atari-ticket-1"));
                Assert.That((string?)server.Calls.First(c => c.Path == "/v1/sessions").Json!["platform"], Is.EqualTo("ATARI"), "reported as itself");
                Assert.That(server.Count("GET", "/v1/me/entitlements"), Is.EqualTo(1), "its licences are read");
                Assert.That(KrtuworksValidator.PlatformProblems("ATARI", true), Is.Empty);
                Assert.That(KrtuworksValidator.PlatformProblems("ATARI", false).Single(), Does.StartWith("ATARI needs its platform services"));
                Assert.That(Platforms.NameOf(new AtariServices()), Is.EqualTo("ATARI"));
                await krtu.ShutdownAsync();
            }
            Assert.That(Platforms.Find("ATARI"), Is.Null, "removing the row removes the platform");
        }

        [Test]
        public async Task ARowWithoutLicencesReadsNone_ControlTheSameRowWithThemDoes()
        {
            using (Platforms.Register(Atari(licences: false)))
            {
                var server = Server(new List<FakeCall>());
                var krtu = await Launch(server, "ATARI", new AtariServices());
                Assert.That(server.Count("GET", "/v1/me/entitlements"), Is.EqualTo(0));
                await krtu.ShutdownAsync();
            }
        }

        [Test]
        public async Task APlatformNobodyKnowsIsReportedAsItselfAndGetsNoTicketOrLicences_TheValidatorRefusesIt()
        {
            var grants = new List<FakeCall>();
            var server = Server(grants);
            var krtu = await Launch(server, "NOPE", new AtariServices());
            Assert.That(krtu.Platform, Is.EqualTo("NOPE"));
            Assert.That(grants.Single().Field("grant_type"), Is.EqualTo(Identity.DeviceKeyGrant), "an unknown platform gets no platform ticket");
            Assert.That(grants.Single().Field("ticket"), Is.Null);
            Assert.That((string?)server.Calls.First(c => c.Path == "/v1/sessions").Json!["platform"], Is.EqualTo("NOPE"));
            Assert.That(server.Calls.First(c => c.Path == "/v1/sessions").Json!["platformProof"], Is.Null);
            Assert.That(server.Count("GET", "/v1/me/entitlements"), Is.EqualTo(0));
            Assert.That(KrtuworksValidator.PlatformProblems("NOPE", true).Single(), Does.StartWith("platform is one of"));
            await krtu.ShutdownAsync();
        }

        [Test]
        public void AnAdapterThatDoesNotNameItselfIsTheOnlyOneThereWasBefore_ControlANamedOneIsNamed()
        {
            Assert.That(Platforms.NameOf(new UnnamedServices()), Is.EqualTo("STEAM"));
            Assert.That(Platforms.NameOf(new AtariServices()), Is.EqualTo("ATARI"));
        }

        [Test]
        public void EveryShippedPlatformHasItsRowWithItsTraits()
        {
            var names = new[] { "STEAM", "EPIC", "XBOX", "PLAYSTATION", "NINTENDO", "IOS", "ANDROID", "WEB", "WINDOWS", "MACOS", "LINUX" };
            CollectionAssert.IsSubsetOf(names, Platforms.Names().ToList());
            Assert.That(Platforms.Find("STEAM")!.Ticket, Is.Not.Null);
            Assert.That(Platforms.Find("STEAM")!.Sale, Is.EqualTo(PlatformSale.Overlay));
            Assert.That(new[] { "XBOX", "PLAYSTATION", "NINTENDO" }.Select(n => Platforms.Find(n)!.SignIn), Is.All.EqualTo(PlatformSignIn.DeviceCode));
            Assert.That(new[] { "IOS", "ANDROID" }.Select(n => Platforms.Find(n)!.Kind), Is.All.EqualTo(PlatformKind.Phone));
            Assert.That(Platforms.Find("WEB")!.SignIn, Is.EqualTo(PlatformSignIn.Page));
            Assert.That(Platforms.Find("WINDOWS")!.Ticket, Is.Null, "control: a desktop with no platform ticket has none");
        }

        [Test]
        public void ARowReplacesOneOfTheSameName_AndRegisteringNothingIsRefused()
        {
            using (Platforms.Register(new PlatformDescriptor { Name = "ATARI", Kind = PlatformKind.Desktop }))
            using (Platforms.Register(new PlatformDescriptor { Name = "ATARI", Kind = PlatformKind.Console }))
                Assert.That(Platforms.Find("ATARI")!.Kind, Is.EqualTo(PlatformKind.Console));
            Assert.Throws<ArgumentException>(() => Platforms.Register(new PlatformDescriptor()));
        }

        // ── No core code compares a platform, store or network name ──────────────

        static readonly string[] Names =
        {
            "STEAM", "EPIC", "XBOX", "PLAYSTATION", "NINTENDO", "IOS", "ANDROID", "WEB", "WINDOWS", "MACOS", "LINUX",
            "APP_STORE", "GOOGLE_PLAY", "ADMOB", "GAME_CENTER", "PLAY_GAMES",
        };

        static readonly Regex Comparison = new Regex(
            "(?:(?:==|!=)\\s*\"(?:" + string.Join("|", Names) + ")\"|\"(?:" + string.Join("|", Names) + ")\"\\s*(?:==|!=)|case\\s+\"(?:" + string.Join("|", Names) + ")\"|Equals\\(\\s*\"(?:" + string.Join("|", Names) + ")\")");

        static string PackageRoot([CallerFilePath] string here = "") => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "..", "..", ".."));

        [Test]
        public void NoCoreOrEngineLayerFileComparesAPlatformStoreOrNetworkName()
        {
            var root = PackageRoot();
            // The tables name the platforms (the one place a name belongs), and the module classes speak for their own store or network.
            var tables = new[] { "Platforms.cs", "UnityPlatforms.cs" };
            var found = new List<string>();
            foreach (var folder in new[] { "Runtime/Core", "Runtime/Unity" })
                foreach (var file in Directory.GetFiles(Path.Combine(root, folder), "*.cs"))
                {
                    if (tables.Contains(Path.GetFileName(file))) continue;
                    var lines = File.ReadAllLines(file);
                    for (var i = 0; i < lines.Length; i++)
                        if (Comparison.IsMatch(lines[i])) found.Add($"{Path.GetFileName(file)}:{i + 1}: {lines[i].Trim()}");
                }
            Assert.That(found, Is.Empty, "a core file must ask a trait of the row, never a name");
        }

        [Test]
        public void TheScanFindsTheComparisonsItIsAimedAt_AndLeavesTraitsAndTextAlone()
        {
            foreach (var bad in new[]
            {
                "if (options.Platform == \"STEAM\") go();", "if (\"IOS\" != platform) go();", "case \"ADMOB\":", "x.Store == \"GOOGLE_PLAY\"", "return network.Equals(\"ADMOB\");",
            })
                Assert.That(Comparison.IsMatch(bad), Is.True, bad);
            foreach (var fine in new[]
            {
                "if (options.Traits.Ticket != null) go();", "/// <summary>The store (`APP_STORE`).</summary>", "var name = \"WINDOWS\";",
            })
                Assert.That(Comparison.IsMatch(fine), Is.False, fine);
        }
    }
}
