#nullable enable
using System;
using System.Threading.Tasks;
using Krtuworks.Mobile;
using NUnit.Framework;

namespace Krtuworks.Tests
{
    /// <summary>The request numbers of the iOS helpers' callback: each answer reaches the call that asked, once.</summary>
    public class ReplyTableTests
    {
        [Test]
        public async Task AnAnswerReachesTheCallThatAskedByItsNumber()
        {
            var table = new ReplyTable();
            var first = table.Open(out var one);
            var second = table.Open(out var two);
            Assert.AreNotEqual(one, two);
            Assert.IsTrue(table.Complete(two, "{\"b\":1}"));
            Assert.IsTrue(table.Complete(one, "{\"a\":1}"));
            Assert.AreEqual("{\"a\":1}", await first);
            Assert.AreEqual("{\"b\":1}", await second);
            Assert.AreEqual(0, table.Waiting);
        }

        [Test]
        public async Task AnAnswerIsDeliveredOnceAndANumberNobodyAskedIsIgnored()
        {
            var table = new ReplyTable();
            var task = table.Open(out var request);
            Assert.IsTrue(table.Complete(request, "first"));
            Assert.IsFalse(table.Complete(request, "second"));
            Assert.IsFalse(table.Complete(9999, "stray"));
            Assert.AreEqual("first", await task);
        }

        [Test]
        public async Task ACallThatCouldNotStartFailsItsTaskAndFreesTheNumber()
        {
            var table = new ReplyTable();
            var task = table.Open(out var request);
            Assert.IsTrue(table.Fail(request, new InvalidOperationException("no helper")));
            Assert.AreEqual(0, table.Waiting);
            await AsyncAssert.ThrowsAsync<InvalidOperationException>(() => task);
            Assert.IsFalse(table.Complete(request, "late"));
        }

        [Test]
        public void AnAnswerDoesNotRunItsContinuationOnTheThreadThatDeliversIt()
        {
            var table = new ReplyTable();
            var task = table.Open(out var request);
            var continuedOn = -1;
            var continued = task.ContinueWith(_ => continuedOn = System.Threading.Thread.CurrentThread.ManagedThreadId, TaskContinuationOptions.ExecuteSynchronously);
            table.Complete(request, "x");
            Assert.IsTrue(continued.Wait(2000));
            // The native callback's thread is not the game's: the game's code must not run inside the callback.
            Assert.AreNotEqual(System.Threading.Thread.CurrentThread.ManagedThreadId, continuedOn);
        }
    }
}
