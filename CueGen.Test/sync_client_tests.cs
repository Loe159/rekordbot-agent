using NUnit.Framework;
using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace CueGen.Test
{
    internal class FakeServer : HttpMessageHandler
    {
        public Func<HttpRequestMessage, (int, string)> Respond;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var (code, body) = Respond(request);
            return Task.FromResult(new HttpResponseMessage((HttpStatusCode)code) { Content = new StringContent(body) });
        }
    }

    public class SyncClientTests
    {
        private const string Page = "{changes:[{track_id:'x',change:'upsert',revision:'a+b'}],has_more:false,next_cursor:'end'}";
        private readonly FakeServer server = new();
        private SyncClient Client() => new(new HttpClient(server), new Uri("https://sync.invalid"), "synthetic");

        [Test]
        public void ExpiryDiscardsPartialPagesAndEscapesOpaqueValues()
        {
            int i = 0;
            server.Respond = r =>
            {
                Assert.That(r.RequestUri.Host, Is.EqualTo("sync.invalid"));
                Assert.That(r.Headers.Authorization.Parameter, Is.EqualTo("synthetic"));
                Assert.That(r.RequestUri.Query, Is.EqualTo(new[] { "?cursor=a%26b", "?cursor=end", "", "?revision=a%2Bb" }[i]));
                return i++ switch
                {
                    0 => (200, Page.Replace("false", "true")),
                    1 => (410, "{error:{code:'cursor_expired'}}"),
                    2 => (200, Page),
                    _ => (200, "{revision:'a+b',track:{id:'x'}}")
                };
            };
            var client = Client();
            var pass = client.Changes("a&b");
            Assert.That(pass.Reset);
            Assert.That(client.Track(pass.Changes.Single())["id"].ToString(), Is.EqualTo("x"));
        }

        [TestCase(410, "{error:{code:'other'}}")]
        [TestCase(302, "synthetic")]
        [TestCase(200, "{}")]
        [TestCase(200, "not-json")]
        public void InvalidResponsesDoNotLeakCredentials(int code, string body)
        {
            server.Respond = r => (code, body);
            Assert.That(Assert.Throws<InvalidDataException>(() => Client().Changes(null)).ToString(), Does.Not.Contain("synthetic"));
        }

        [Test]
        public void RejectsWrongTrackAndRetriesIdenticalReport()
        {
            server.Respond = r => (200, "{revision:'r',track:{id:'other'}}");
            Assert.Throws<InvalidDataException>(() => Client().Track(new SyncChange("x", "r")));
            var result = new SyncResult { Id = "x", Revision = "r", OperationId = "operation", Status = "applied" };
            string previous = null;
            server.Respond = r =>
            {
                var body = r.Content.ReadAsStringAsync().Result;
                if (previous != null) { Assert.That(body, Is.EqualTo(previous)); return (200, body); }
                previous = body;
                return (500, "{}");
            };
            Assert.Throws<InvalidDataException>(() => Client().Report(result));
            Client().Report(result);
        }
    }
}
