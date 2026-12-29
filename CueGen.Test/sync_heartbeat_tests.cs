using CueGen.Sync;
using NUnit.Framework;
using System;
using System.Linq;
using System.Net;
using System.Net.Http;

namespace CueGen.Test
{
    /// <summary>
    /// The periodic presence sender: short injected interval, never throws, stops after a 4xx.
    /// </summary>
    [TestFixture]
    public class SyncHeartbeatTests
    {
        [Test]
        public void PeriodicSenderReportsSyncingUntilDisposal()
        {
            var handler = new FakeHttpMessageHandler { Fallback = _ => FakeHttpMessageHandler.Json(HttpStatusCode.OK, "{\"agent\":{}}") };
            using var heartbeat = new SyncHeartbeat(SyncClientTests.Client(handler), TimeSpan.FromMilliseconds(20));
            heartbeat.Send(SyncHeartbeatState.Syncing);

            System.Threading.Thread.Sleep(120);
            heartbeat.Dispose();

            Assert.That(handler.Requests.Count, Is.GreaterThan(2), "the sender re-reports every interval");
            Assert.That(handler.Requests.Select(r => r.Body),
                Is.All.EqualTo("{\"state\":\"syncing\"}"));
        }

        [Test]
        public void ServerRejectionStopsPresenceForTheRestOfTheRun()
        {
            var handler = new FakeHttpMessageHandler { Fallback = _ => FakeHttpMessageHandler.Envelope(HttpStatusCode.Forbidden, "agent_token_required", "no scope", "req-1") };
            var heartbeat = new SyncHeartbeat(SyncClientTests.Client(handler), TimeSpan.FromMilliseconds(20));
            System.Threading.Thread.Sleep(80);
            heartbeat.Dispose();

            Assert.That(handler.Requests.Count, Is.EqualTo(1), "the first tick is rejected and presence stops there");
            Assert.That(heartbeat.Enabled, Is.False, "a 403 disables presence");
            var sent = handler.Requests.Count;
            heartbeat.Send(SyncHeartbeatState.Idle);
            Assert.That(handler.Requests.Count, Is.EqualTo(sent), "nothing is sent after the rejection");
        }

        [Test]
        public void TransportFailureIsSwallowedAndNeverDisablesPresence()
        {
            var handler = new FakeHttpMessageHandler { Fallback = _ => throw new HttpRequestException("server down") };
            using var heartbeat = new SyncHeartbeat(SyncClientTests.Client(handler), TimeSpan.FromMinutes(1));
            Assert.DoesNotThrow(() => heartbeat.Send(SyncHeartbeatState.Syncing));
            Assert.That(heartbeat.Enabled, Is.True, "a transient failure keeps presence on");
        }
    }
}