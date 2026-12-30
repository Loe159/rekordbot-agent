using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace CueGen.Test
{
    /// <summary>
    /// Thread-safe fake server for concurrent heartbeats: <see cref="Latency"/> delays each of them, and
    /// <see cref="Accepted"/> lists the bodies in the order the server finished handling them.
    /// </summary>
    internal sealed class PresenceHandler : HttpMessageHandler
    {
        private readonly object gate = new object();
        private readonly List<JObject> received = new List<JObject>();
        private readonly List<JObject> accepted = new List<JObject>();
        private int inFlight;

        /// <summary>Awaited before a heartbeat is accepted; a cancellation or an exception drops it.</summary>
        public Func<JObject, CancellationToken, Task> Latency { get; set; } = (_, __) => Task.CompletedTask;
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
        /// <summary>Answers everything that is not a heartbeat.</summary>
        public Func<HttpRequestMessage, HttpResponseMessage> Other { get; set; }

        public JObject[] Received { get { lock (gate) return received.ToArray(); } }
        public JObject[] Accepted { get { lock (gate) return accepted.ToArray(); } }
        public string[] AcceptedStates => Accepted.Select(b => (string)b["state"]).ToArray();

        public bool WaitUntilSettled() => SpinWait.SpinUntil(() => Volatile.Read(ref inFlight) == 0, TimeSpan.FromSeconds(10));

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri.AbsolutePath != "/api/v1/sync/heartbeat")
                return Other(request);

            Interlocked.Increment(ref inFlight);
            try
            {
                var body = JObject.Parse(await request.Content.ReadAsStringAsync());
                lock (gate)
                    received.Add(body);
                await Latency(body, cancellationToken).ConfigureAwait(false);
                lock (gate)
                    accepted.Add(body);
                return Status == HttpStatusCode.OK
                    ? FakeHttpMessageHandler.Json(HttpStatusCode.OK, "{\"agent\":{}}")
                    : FakeHttpMessageHandler.Envelope(Status, "refused", "refused", "req-1");
            }
            finally
            {
                Interlocked.Decrement(ref inFlight);
            }
        }
    }
}
