#nullable enable
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Krtuworks.Internal;
using NUnit.Framework;

namespace Krtuworks.Tests
{
    public partial class BugTests
    {
        [Test]
        public async Task AScreenshotThatCannotBeReadBackIsLeftOut_TheReportGoesAndTheDropIsToldForTheScreenshotOnly_ControlAnIntactOneIsSent()
        {
            var server = new FakeServer();
            var reports = new Dictionary<string, Kept>();
            var store = new MemoryStore();
            var krtu = await Started(server, store);
            BugRoutes(server, reports);
            await krtu.SignInAsGuestAsync("2000-01-01", "TERMS:v1 PRIVACY:v2");
            await krtu.ReadyAsync();
            server.Offline.Add("/v1/me/bug-reports");
            var damaged = await krtu.ReportBugAsync(new BugReportInput { Category = "GAMEPLAY", Description = "The cave door does not open", Screenshot = Png });
            await krtu.ReportBugAsync(new BugReportInput { Category = "GAMEPLAY", Description = "The window flickers", Screenshot = Png });
            string? key = null;
            foreach (var candidate in await store.KeysAsync("krtu:buried.test.native:bugs:"))
                if ((await store.GetAsync(candidate))!.Contains(damaged)) key = candidate;
            Assert.That(key, Is.Not.Null);
            var waiting = (await Json.Get<WaitingBug>(store, key!))!;
            waiting.Screenshot!.Bytes = "***not base64***";
            await Json.Put(store, key!, waiting);
            server.Offline.Remove("/v1/me/bug-reports");
            var sent = await krtu.FlushAsync();
            Assert.That(sent.Bugs.Sent, Is.EqualTo(2));
            Assert.That(sent.Bugs.Dropped.Select(d => (d.ReportId, d.Code, d.ScreenshotOnly)), Is.EqualTo(new[] { (damaged, "invalid_screenshot", true) }));
            Assert.That(server.Calls.Count(c => c.Method == "PUT" && c.Path.EndsWith("/screenshot")), Is.EqualTo(1), "only the intact picture was sent");
            Assert.That((await krtu.WaitingAsync()).BugReports, Is.Zero);
            await krtu.ShutdownAsync();
        }
    }
}
