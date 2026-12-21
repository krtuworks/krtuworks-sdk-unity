#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace Krtuworks.Tests
{
    /// <summary>The client's own calls one by one: each reaches the module and the route it names, and the app's listener never breaks the SDK.</summary>
    public class ClientForwardTests
    {
        const string Terms = "TERMS:v1 PRIVACY:v2";

        static async Task<(KrtuworksClient krtu, FakeServer server, List<JObject> sent, List<JObject> ops)> Start(Action<KrtuworksOptions>? extra = null)
        {
            var server = new FakeServer();
            server.GuestRoutes();
            server.ConfigRoute(new JObject { ["speed"] = 3 });
            var sent = new List<JObject>();
            server.AcceptEvents(sent);
            var ops = new List<JObject>();
            server.ApplyProgress(ops);
            var krtu = await KrtuworksClient.InitializeAsync(server.Options(extra: extra));
            await krtu.RefreshConfigAsync();
            await krtu.SignInAsGuestAsync("2000-01-01", Terms);
            await krtu.ReadyAsync();
            return (krtu, server, sent, ops);
        }

        [Test]
        public async Task ALevelCanBeQuitCheckpointedAndRestarted_EachIsItsOwnProgressionEvent()
        {
            var (krtu, _, sent, _) = await Start();
            await krtu.LevelStartAsync(new LevelRef("caves", "act1"));
            krtu.LevelCheckpoint("bridge");
            await krtu.LevelRestartAsync();
            krtu.LevelQuit();
            await krtu.FlushAsync();
            var progression = sent.Where(e => (string?)e["type"] == "progression").Select(e => (JObject)e["data"]!).ToList();
            Assert.That(progression.Select(d => (string?)d["action"]), Is.EqualTo(new[] { "start", "checkpoint", "restart", "start", "quit" }));
            Assert.That((string?)progression[1]["checkpoint"], Is.EqualTo("bridge"));
            Assert.That(progression.Select(d => (int)d["attempt"]!), Is.EqualTo(new[] { 1, 1, 1, 2, 2 }), "a restart ends the attempt and starts the next");
            krtu.LevelCheckpoint("none-in-play");
            await krtu.LevelRestartAsync();
            await krtu.FlushAsync();
            Assert.That(sent.Count(e => (string?)e["type"] == "progression"), Is.EqualTo(5), "control: with no level in play nothing is told");
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task AnAppThatIsNoGameHasNoLevels()
        {
            var config = FakeServer.App;
            config.Type = "APP";
            var (krtu, _, sent, _) = await Start(o => o.Config = config);
            await krtu.LevelStartAsync(new LevelRef("caves"));
            krtu.LevelCheckpoint("bridge");
            await krtu.LevelRestartAsync();
            krtu.LevelQuit();
            await krtu.FlushAsync();
            Assert.That(sent.Where(e => (string?)e["type"] == "progression"), Is.Empty);
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task AStatIsReportedAsASet_TheProfileIsReadAndWritten_TheConfigValueIsReadByKey()
        {
            var (krtu, server, _, ops) = await Start();
            await krtu.SetStatAsync("best", 12.5);
            await krtu.FlushAsync();
            Assert.That(ops.Select(o => ((string?)o["type"], (string?)o["key"], (double?)o["value"])), Is.EqualTo(new[] { ("stat", (string?)"best", (double?)12.5) }));

            server.On("GET", "/v1/me/profile", _ => FakeServer.Ok(new JObject { ["fields"] = new JObject { ["motto"] = "go" }, ["updatedAt"] = "2026-12-10T00:00:00Z" }));
            server.On("PUT", "/v1/me/profile", call => FakeServer.Ok(new JObject { ["fields"] = call.Json!["fields"], ["updatedAt"] = "2026-12-11T00:00:00Z" }));
            var read = await krtu.GetProfileAsync();
            Assert.That(((string?)read.Fields["motto"], read.UpdatedAt), Is.EqualTo(("go", (string?)"2026-12-10T00:00:00Z")));
            var written = await krtu.UpdateProfileAsync(new Dictionary<string, object?> { ["motto"] = "stay", ["gone"] = null });
            var body = server.Calls.Single(c => c.Method == "PUT" && c.Path == "/v1/me/profile").Json!;
            Assert.That(((string?)body["fields"]!["motto"], body["fields"]!["gone"]!.Type, (string?)body["platform"]), Is.EqualTo(("stay", JTokenType.Null, "WINDOWS")));
            Assert.That((string?)written.Fields["motto"], Is.EqualTo("stay"));
            Assert.That((int?)krtu.Value("speed"), Is.EqualTo(3));
            Assert.That(krtu.Value("missing"), Is.Null);
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task TheGuestsDeletionCancelAndDataCopyGoToTheirRoutesWithTheirOwnProofs()
        {
            var (krtu, server, _, _) = await Start();
            server.On("POST", "/v1/guest/deletion", _ => FakeServer.Ok(new JObject { ["deletionDate"] = "2027-03-10" }));
            server.On("POST", "/v1/guest/deletion/cancel", _ => FakeServer.Ok(new JObject { ["status"] = "ACTIVE" }));
            server.On("POST", "/v1/guest/data-export", _ => FakeServer.Ok(new JObject { ["status"] = "READY" }));
            Assert.That(await krtu.GuestDataExportAsync(true), Is.Not.Null);
            Assert.That(server.Calls.Last(c => c.Path == "/v1/guest/data-export").Field("request"), Is.EqualTo("true"));
            await krtu.GuestDataExportAsync();
            Assert.That(server.Calls.Last(c => c.Path == "/v1/guest/data-export").Field("request"), Is.Null, "a plain read asks for no new copy");
            Assert.That(await krtu.CancelGuestDeletionAsync(), Is.EqualTo("ACTIVE"));
            Assert.That(await krtu.RequestGuestDeletionAsync(), Is.EqualTo("2027-03-10"));
            Assert.That(server.Calls.Last(c => c.Path == "/v1/guest/deletion").Field("confirm"), Is.EqualTo("true"));
            foreach (var (path, purpose) in new[] { ("/v1/guest/data-export", "export_download"), ("/v1/guest/deletion/cancel", "cancel_deletion"), ("/v1/guest/deletion", "delete") })
                Assert.That((string?)FakeServer.VerifyProof(server.Calls.Last(c => c.Path == path).Field("assertion")!).payload["purpose"], Is.EqualTo(purpose), path);
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task ThePhoneSchemeAndTheBugCategoriesAreTheSDKs_AListenerThatThrowsNeverBreaksASignIn()
        {
            var (krtu, server, _, _) = await Start();
            Assert.That(krtu.AppScheme, Is.EqualTo("com.krtuworks.buried"));
            Assert.That(KrtuworksClient.BugCategories, Is.EqualTo(new[] { "CRASH", "GAMEPLAY", "GRAPHICS", "AUDIO", "PERFORMANCE", "CONTROLS", "TEXT", "OTHER" }));
            var told = new List<string>();
            krtu.IdentityChanged += c => told.Add(c.Type);
            krtu.IdentityChanged += _ => throw new InvalidOperationException("the app's listener broke");
            await krtu.SignOutAsync();
            await krtu.SignInAsGuestAsync("2000-01-01", Terms);
            Assert.That(krtu.Player!.Subject, Is.EqualTo("pw_guest_aaaaaaaaaaaa"));
            Assert.That(told, Is.EqualTo(new[] { "signed_out", "guest" }));
            await AsyncAssert.ThrowsAsync<KrtuworksException>(() => krtu.CompleteSignInAsync("http://127.0.0.1:5555/callback?code=c"));
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task TheNetworkComingBackAsksForTheConfigWhileItIsNotReady_ControlItDoesNotOnceItIs()
        {
            var server = new FakeServer();
            server.GuestRoutes();
            server.AcceptEvents(new List<JObject>());
            server.Offline.Add("/v1/apps/buried/config");
            var krtu = await KrtuworksClient.InitializeAsync(server.Options(extra: o => o.Config = KrtuworksAppConfig.FromJson(
                "{\"appId\":\"app_aaaaaaaaaaaaaaaaaaaa\",\"slug\":\"buried\",\"firstLaunch\":\"online\",\"environments\":{\"TEST\":{\"clientId\":\"buried.test.native\"}}}")));
            Assert.That(krtu.State, Is.EqualTo(KrtuworksClient.StateFirstLaunchOffline), "no config yet and no way to ask");
            server.Offline.Clear();
            server.ConfigRoute(new JObject());
            krtu.Online();
            for (var i = 0; i < 200 && krtu.State != KrtuworksClient.StateReady; i++) await Task.Delay(10);
            Assert.That(krtu.State, Is.EqualTo(KrtuworksClient.StateReady), "coming back online asked for the config");
            var asked = server.Count("GET", "/v1/apps/buried/config");
            krtu.Online();
            await Task.Delay(100);
            Assert.That(server.Count("GET", "/v1/apps/buried/config"), Is.EqualTo(asked), "control: a ready config is not asked again");
            await krtu.ShutdownAsync();
        }
    }
}
