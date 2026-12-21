#nullable enable
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Krtuworks.Internal;
using NUnit.Framework;

namespace Krtuworks.Tests
{
    public class InfrastructureTests
    {
        [Test]
        public async Task ARunThatFinishedAtOnceIsNotKept_ControlARunningOneIsShared()
        {
            var flight = new SingleFlight<int>();
            var runs = 0;
            Assert.That(await flight.Run(() => Task.FromResult(++runs)), Is.EqualTo(1));
            Assert.That(await flight.Run(() => Task.FromResult(++runs)), Is.EqualTo(2), "a run that finished before it was handed back is not reused");
            var gate = new TaskCompletionSource<int>();
            var a = flight.Run(() =>
            {
                runs++;
                return gate.Task;
            });
            var b = flight.Run(() =>
            {
                runs++;
                return gate.Task;
            });
            Assert.That(b, Is.SameAs(a), "control: a caller during a run joins it");
            gate.SetResult(9);
            Assert.That(await a, Is.EqualTo(9));
            Assert.That(runs, Is.EqualTo(3));
            Assert.That(await flight.Run(() => Task.FromResult(++runs)), Is.EqualTo(4), "after it ends the next caller starts again");
        }

        sealed class HeldHttp : IHttpTransport
        {
            internal readonly List<TaskCompletionSource<HttpAnswer>> Answers = new List<TaskCompletionSource<HttpAnswer>>();

            public Task<HttpAnswer> SendAsync(HttpCall call)
            {
                var gate = new TaskCompletionSource<HttpAnswer>();
                lock (Answers) Answers.Add(gate);
                return gate.Task;
            }
        }

        static HttpAnswer TimeAnswer(long offsetMs) => new HttpAnswer
        {
            Status = 200,
            Headers = new Dictionary<string, string> { ["content-type"] = "application/json" },
            Body = System.Text.Encoding.UTF8.GetBytes(new Newtonsoft.Json.Linq.JObject { ["serverTime"] = DateTimeOffset.UtcNow.AddMilliseconds(offsetMs).ToString("o") }.ToString()),
        };

        [Test]
        public async Task AnAnswerToAnOlderRequestNeverTakesBackWhatANewerRequestTaught_ControlTheNewerOneAndOneWithoutASendTimeAreTaken()
        {
            var clock = new Clock();
            string At(long ms) => DateTimeOffset.UtcNow.AddMilliseconds(ms).ToString("o");
            clock.NoteServerTime(At(10_000), 100);
            Assert.That(clock.ServerOffsetMs, Is.EqualTo(10_000).Within(100));
            clock.NoteServerTime(At(2_000), 50);
            Assert.That(clock.ServerOffsetMs, Is.EqualTo(10_000).Within(100), "sent before, answered after: dropped");
            clock.NoteServerTime(At(20_000), 100);
            Assert.That(clock.ServerOffsetMs, Is.EqualTo(20_000).Within(100));
            clock.NoteServerTime(At(5_000));
            Assert.That(clock.ServerOffsetMs, Is.EqualTo(5_000).Within(100));

            // Through the transport: the request sent later is answered first, the earlier one answers last.
            var http = new HeldHttp();
            var wire = new Clock();
            var first = Wire.Send(http, wire, new HttpCall { Url = "https://x.test/a" });
            await Task.Delay(30);
            var second = Wire.Send(http, wire, new HttpCall { Url = "https://x.test/b" });
            http.Answers[1].SetResult(TimeAnswer(60_000));
            await second;
            http.Answers[0].SetResult(TimeAnswer(1_000));
            await first;
            Assert.That(wire.ServerOffsetMs, Is.EqualTo(60_000).Within(200), "the older request answered last did not move the offset");
            var third = Wire.Send(http, wire, new HttpCall { Url = "https://x.test/c" });
            http.Answers[2].SetResult(TimeAnswer(2_000));
            await third;
            Assert.That(wire.ServerOffsetMs, Is.EqualTo(2_000).Within(200));
        }

        [Test]
        public void ACallIsGivenTimeForItsSize_ASmallOneKeepsTheBaseTime()
        {
            Assert.That(HttpLimits.SecondsFor(0), Is.EqualTo(HttpLimits.BaseSeconds));
            Assert.That(HttpLimits.SecondsFor(100), Is.EqualTo(HttpLimits.BaseSeconds + 1));
            Assert.That(HttpLimits.SecondsFor(32L * 1024 * 1024), Is.InRange(8 * 60, 10 * 60));
        }

        [Test]
        public void AnAnswersContentLengthIsTheSizeItIsGivenTimeFor_ControlNoneYetAndAValueThatIsNoNumberSayNothing()
        {
            Assert.That(HttpLimits.AnnouncedBytes("8388608"), Is.EqualTo(8388608));
            Assert.That(HttpLimits.AnnouncedBytes(" 42 "), Is.EqualTo(42));
            // Never more than the biggest answer there is: a wrong header does not hold the call for hours.
            Assert.That(HttpLimits.AnnouncedBytes("999999999999"), Is.EqualTo(HttpLimits.LargestAnswerBytes));
            foreach (var bad in new[] { null, "", " ", "abc", "-5", "12x", "99999999999999999999999" }) Assert.That(HttpLimits.AnnouncedBytes(bad), Is.EqualTo(0));
        }
    }
}
