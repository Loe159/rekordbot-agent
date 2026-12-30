using CueGen.Sync;
using NUnit.Framework;
using System;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace CueGen.Test
{
    /// <summary>
    /// The presence of one run: periodic <c>syncing</c>, then one last state that nothing can follow.
    /// Never throws, never waits longer than its own timeout, stops after a 4xx.
    /// </summary>
    [TestFixture]
    public class SyncHeartbeatTests
    {
        private static readonly TimeSpan Fast = TimeSpan.FromMilliseconds(10);
        private static readonly TimeSpan Never = TimeSpan.FromMinutes(10);
        private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

        [Test]
        public void PeriodicSenderReportsSyncingUntilDisposal()
        {
            var server = new PresenceHandler();
            using var heartbeat = new SyncHeartbeat(SyncClientTests.Client(server), Fast);

            Assert.That(SpinWait.SpinUntil(() => server.Accepted.Length > 2, Patience), Is.True, "the sender re-reports every interval");
            heartbeat.Dispose();
            var sent = server.Accepted.Length;
            Thread.Sleep(100);
            heartbeat.SendSyncing();
            heartbeat.Complete(SyncHeartbeatState.Idle);

            Assert.That(server.Accepted.Length, Is.EqualTo(sent), "nothing is sent after disposal");
            Assert.That(server.AcceptedStates, Is.All.EqualTo("syncing"));
        }

        [Test]
        public void AnActivityIsReportedAtOnceAndClearedAtOnce()
        {
            var server = new PresenceHandler();
            using var heartbeat = new SyncHeartbeat(SyncClientTests.Client(server), Never);

            heartbeat.SetActivity(SyncActivity.DownloadingAudio("trk-a", new string('a', 40)));
            Assert.That(SpinWait.SpinUntil(() => server.Accepted.Length == 1, Patience), Is.True);
            heartbeat.SetActivity(null);
            Assert.That(SpinWait.SpinUntil(() => server.Accepted.Length == 2, Patience), Is.True);
            heartbeat.SetActivity(SyncActivity.DownloadingAudio("trk-b", new string('b', 40)));
            heartbeat.Complete(SyncHeartbeatState.Idle);

            Assert.That((string)server.Accepted[0]["activity"]["track_id"], Is.EqualTo("trk-a"));
            Assert.That(server.Accepted[1]["activity"], Is.Null);
            Assert.That(server.AcceptedStates.Last(), Is.EqualTo("idle"));
            Assert.That(server.Accepted.Last()["activity"], Is.Null, "the final state carries no activity");
        }

        [Test]
        public void HeartbeatsOfARunShareItsIdAndAreNumberedInOrder()
        {
            var server = new PresenceHandler();
            for (var run = 0; run < 2; run++)
            {
                using var heartbeat = new SyncHeartbeat(SyncClientTests.Client(server), Never);
                heartbeat.SendSyncing();
                heartbeat.SendSyncing();
                heartbeat.Complete(SyncHeartbeatState.Idle);
            }

            Assert.That(server.Accepted.Select(b => (long)b["sequence"]), Is.EqualTo(new[] { 1, 2, 3, 1, 2, 3 }));
            var ids = server.Accepted.Select(b => (string)b["run_id"]).ToList();
            Assert.That(ids, Is.All.Match("^[0-9a-f]{32}$"));
            Assert.That(ids.Take(3).Distinct().Count(), Is.EqualTo(1));
            Assert.That(ids.Distinct().Count(), Is.EqualTo(2), "each run has its own id");
        }

        [Test]
        public void ConcurrentCompletionsSendOneTerminalStateWithTheHighestNumber()
        {
            var random = new Random(32);
            var server = new PresenceHandler
            {
                Latency = (_, cancelled) =>
                {
                    int delay;
                    lock (random)
                        delay = random.Next(0, 15);
                    return Task.Delay(delay, cancelled);
                }
            };
            using var heartbeat = new SyncHeartbeat(SyncClientTests.Client(server), TimeSpan.FromMilliseconds(1));
            Assert.That(SpinWait.SpinUntil(() => server.Accepted.Length > 2, Patience), Is.True);

            using var start = new Barrier(8);
            var threads = Enumerable.Range(0, 8).Select(i => new Thread(() =>
            {
                start.SignalAndWait();
                if (i % 2 == 0)
                    heartbeat.SendSyncing();
                heartbeat.Complete(SyncHeartbeatState.Idle);
            })).ToList();
            threads.ForEach(t => t.Start());
            threads.ForEach(t => t.Join());
            Assert.That(server.WaitUntilSettled(), Is.True);

            Assert.That(server.AcceptedStates.Count(s => s == "idle"), Is.EqualTo(1));
            var idle = server.Accepted.Single(b => (string)b["state"] == "idle");
            Assert.That((long)idle["sequence"], Is.EqualTo(server.Accepted.Max(b => (long)b["sequence"])));
            Assert.That(server.Accepted.Select(b => (long)b["sequence"]), Is.Unique);
        }

        [Test]
        public void ThePeriodicSenderIsStoppedBeforeTheTerminalStateIsSent()
        {
            using var inFlight = new ManualResetEventSlim();
            int open = 0, openAtTerminal = -1;
            var server = new PresenceHandler
            {
                Latency = async (body, cancelled) =>
                {
                    if ((string)body["state"] != "syncing")
                    {
                        Volatile.Write(ref openAtTerminal, Volatile.Read(ref open));
                        return;
                    }
                    Interlocked.Increment(ref open);
                    inFlight.Set();
                    try
                    {
                        await Task.Delay(Timeout.Infinite, cancelled);
                    }
                    finally
                    {
                        Interlocked.Decrement(ref open);
                    }
                }
            };
            using var heartbeat = new SyncHeartbeat(SyncClientTests.Client(server), Fast, Patience);
            Assert.That(inFlight.Wait(Patience), Is.True);

            heartbeat.Complete(SyncHeartbeatState.Idle);

            Assert.That(Volatile.Read(ref openAtTerminal), Is.Zero, "a periodic heartbeat was still in flight");
            Assert.That(server.AcceptedStates, Is.EqualTo(new[] { "idle" }));
        }

        [Test]
        public void ASenderThatIgnoresCancellationOnlyDelaysTheTerminalStateByTheTimeout()
        {
            using var stuck = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            var server = new PresenceHandler
            {
                Latency = (body, _) =>
                {
                    if ((string)body["state"] == "syncing")
                    {
                        stuck.Set();
                        release.Wait(Patience);
                    }
                    return Task.CompletedTask;
                }
            };
            var heartbeat = new SyncHeartbeat(SyncClientTests.Client(server), Fast, TimeSpan.FromMilliseconds(200));
            Assert.That(stuck.Wait(Patience), Is.True);

            var watch = Stopwatch.StartNew();
            heartbeat.Complete(SyncHeartbeatState.Idle);
            var elapsed = watch.Elapsed;
            var states = server.AcceptedStates.ToList();
            release.Set();
            heartbeat.Dispose();
            Assert.That(server.WaitUntilSettled(), Is.True);

            Assert.That(elapsed, Is.LessThan(TimeSpan.FromSeconds(5)));
            Assert.That(states, Is.EqualTo(new[] { "idle" }));
            // The late one is then recognisable by its number.
            Assert.That(server.Accepted.Where(b => (string)b["state"] == "syncing").Select(b => (long)b["sequence"]),
                Is.All.LessThan((long)server.Accepted.Single(b => (string)b["state"] == "idle")["sequence"]));
        }

        [Test]
        public void ATimeoutIsBoundedAndLeavesPresenceOn()
        {
            var hang = true;
            var server = new PresenceHandler
            {
                Latency = (_, cancelled) => hang ? Task.Delay(Timeout.Infinite, cancelled) : Task.CompletedTask
            };
            using var heartbeat = new SyncHeartbeat(SyncClientTests.Client(server), Never, TimeSpan.FromMilliseconds(100));

            var watch = Stopwatch.StartNew();
            Assert.DoesNotThrow(() => heartbeat.SendSyncing());
            Assert.That(watch.Elapsed, Is.LessThan(TimeSpan.FromSeconds(5)));
            Assert.That(heartbeat.Enabled, Is.True);

            hang = false;
            heartbeat.Complete(SyncHeartbeatState.Idle);
            Assert.That(server.AcceptedStates, Is.EqualTo(new[] { "idle" }));
        }

        [Test]
        public void ServerRejectionStopsPresenceForTheRestOfTheRun()
        {
            var handler = new FakeHttpMessageHandler { Fallback = _ => FakeHttpMessageHandler.Envelope(HttpStatusCode.Forbidden, "agent_token_required", "no scope", "req-1") };
            using var heartbeat = new SyncHeartbeat(SyncClientTests.Client(handler), Fast);
            Assert.That(SpinWait.SpinUntil(() => !heartbeat.Enabled, Patience), Is.True, "a 403 disables presence");

            heartbeat.Complete(SyncHeartbeatState.Idle);

            Assert.That(handler.Requests.Count, Is.EqualTo(1), "nothing is sent after the rejection");
        }

        [Test]
        public void TransportFailureIsSwallowedAndNeverDisablesPresence()
        {
            var handler = new FakeHttpMessageHandler { Fallback = _ => throw new HttpRequestException("server down") };
            using var heartbeat = new SyncHeartbeat(SyncClientTests.Client(handler), Never);
            Assert.DoesNotThrow(() => heartbeat.SendSyncing());
            Assert.That(heartbeat.Enabled, Is.True, "a transient failure keeps presence on");
        }
    }
}
