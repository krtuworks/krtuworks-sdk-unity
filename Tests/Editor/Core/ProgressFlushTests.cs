#nullable enable
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace Krtuworks.Tests
{
    /// <summary>How an answer to the progress ops settles them: the ones it names, the ones it leaves open, the ones it parks.</summary>
    public class ProgressFlushTests
    {
        static async Task<(KrtuworksClient krtu, FakeServer server)> Start()
        {
            var server = new FakeServer();
            server.GuestRoutes();
            server.ConfigRoute(new JObject());
            server.AcceptEvents(new List<JObject>());
            var krtu = await KrtuworksClient.InitializeAsync(server.Options(extra: FakeServer.NoTicks));
            await krtu.RefreshConfigAsync();
            await krtu.SignInAsGuestAsync("2000-01-01", "TERMS:v1 PRIVACY:v2");
            await krtu.ReadyAsync();
            return (krtu, server);
        }

        [Test]
        public async Task AnAnswerThatSettlesNoneOfTheOpsKeepsThemFrozenAndTheSameOnesGoAgain_ControlAnAnswerThatNamesThemAppliesThem()
        {
            var (krtu, server) = await Start();
            var sentOps = new List<string>();
            server.On("POST", "/v1/me/progress", call =>
            {
                sentOps.AddRange(((JArray)call.Json!["ops"]!).Select(o => (string)o["opId"]!));
                return FakeServer.Ok(new JObject { ["results"] = new JArray() });
            });
            await krtu.SetStatAsync("best", 5);
            var silent = await krtu.FlushAsync();
            Assert.That(silent.Progress.StoppedBy, Is.EqualTo("unanswered"));
            Assert.That(silent.Progress.Applied, Is.Zero);
            Assert.That((await krtu.WaitingAsync()).Progress, Is.GreaterThan(0), "nothing was dropped");

            var applied = new List<JObject>();
            server.ApplyProgress(applied);
            var again = await krtu.FlushAsync();
            Assert.That(again.Progress.Applied, Is.EqualTo(1));
            Assert.That(again.Progress.StoppedBy, Is.Null);
            Assert.That(applied.Select(o => (string)o["opId"]!), Is.EqualTo(sentOps), "the same op, not a new one");
            Assert.That((await krtu.WaitingAsync()).Progress, Is.Zero);
            await krtu.ShutdownAsync();
        }

        [Test]
        public async Task AnOpTheServerParksForAWaitStaysAndIsNotSentAgainInThatFlush_ControlItGoesOnceTheWaitIsOver()
        {
            var (krtu, server) = await Start();
            var parked = true;
            var sends = 0;
            server.On("POST", "/v1/me/progress", call =>
            {
                sends++;
                var ops = ((JArray)call.Json!["ops"]!).Cast<JObject>().ToList();
                return FakeServer.Ok(new JObject
                {
                    ["results"] = new JArray(ops.Select(o => parked
                        ? new JObject { ["opId"] = o["opId"], ["status"] = "rejected", ["code"] = "app_suspended" }
                        : new JObject { ["opId"] = o["opId"], ["status"] = "applied", ["type"] = o["type"], ["key"] = o["key"], ["value"] = o["value"] })),
                });
            });
            await krtu.SetStatAsync("best", 5);
            var held = await krtu.FlushAsync();
            Assert.That((held.Progress.StoppedBy, held.Progress.Applied, sends), Is.EqualTo(("app_suspended", 0, 1)), "parked ops are not sent again in the same flush");
            Assert.That((await krtu.WaitingAsync()).Progress, Is.GreaterThan(0));
            parked = false;
            var later = await krtu.FlushAsync();
            Assert.That(later.Progress.Applied, Is.EqualTo(1));
            await krtu.ShutdownAsync();
        }
    }
}
