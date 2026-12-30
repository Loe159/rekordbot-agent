using CueGen.Sync;
using NUnit.Framework;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;

namespace CueGen.Test
{
    [TestFixture]
    public class SyncClientTests
    {
        internal const string Token = "rbt_test_secret_value";
        internal const string Revision = "0123456789abcdef0123456789abcdef01234567";

        internal static SyncClientOptions Options(string token = Token, string url = "http://server.test:8000")
        {
            var values = new Dictionary<string, string>
            {
                [SyncClientOptions.ServerUrlVariable] = url,
                [SyncClientOptions.TokenVariable] = token
            };
            return SyncClientOptions.Load(name => values.TryGetValue(name, out var value) ? value : null);
        }

        internal static SyncClient Client(HttpMessageHandler handler, string token = Token) =>
            new SyncClient(Options(token), new HttpClient(handler)) { Wait = _ => { } };

        [Test]
        public void OptionsLoadFromEnvironmentAndCliOverridesWin()
        {
            var options = Options();
            Assert.That(options.ServerUrl.ToString(), Is.EqualTo("http://server.test:8000/"));
            Assert.That(options.Token, Is.EqualTo(Token));
            Assert.That(options.StatePath, Is.EqualTo(SyncClientOptions.DefaultStatePath));

            var dir = Path.Combine(Path.GetTempPath(), "rb-sync-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                var tokenFile = Path.Combine(dir, "token");
                File.WriteAllText(tokenFile, "  rbt_from_file\n");
                var overridden = options
                    .WithServerUrl("https://other.test/base")
                    .WithTokenFromFile(tokenFile)
                    .WithStatePath(Path.Combine(dir, "state.json"));

                Assert.That(overridden.ServerUrl.ToString(), Is.EqualTo("https://other.test/base/"));
                Assert.That(overridden.Token, Is.EqualTo("rbt_from_file"));
                Assert.That(overridden.StatePath, Is.EqualTo(Path.Combine(dir, "state.json")));
                Assert.That(options.Token, Is.EqualTo(Token), "overrides return a copy");
            }
            finally
            {
                Directory.Delete(dir, true);
            }
        }

        [Test]
        public void OptionsRejectMissingOrRelativeUrl()
        {
            var missing = Options(url: null);
            var error = Assert.Throws<InvalidOperationException>(() => missing.Validate());
            Assert.That(error.Message, Does.Contain(SyncClientOptions.ServerUrlVariable));
            Assert.Throws<InvalidOperationException>(() => new SyncClient(missing));

            Assert.Throws<InvalidOperationException>(() => Options(url: "server.test/api"));
            Assert.Throws<InvalidOperationException>(() => Options(url: "ftp://server.test"));
            Assert.Throws<InvalidOperationException>(() => Options().WithServerUrl("/relative"));
        }

        [Test]
        public void TokenNeverAppearsInToStringOrErrors()
        {
            var options = Options();
            Assert.That(options.ToString(), Does.Contain("token=set"));
            Assert.That(options.ToString(), Does.Not.Contain(Token));
            Assert.That(Options(token: null).ToString(), Does.Contain("token=unset"));

            var handler = new FakeHttpMessageHandler().EnqueueError(HttpStatusCode.Forbidden, "forbidden", "missing scope library:read");
            var error = Assert.Throws<SyncApiException>(() => Client(handler).GetChanges(null));
            Assert.That(error.ToString(), Does.Not.Contain(Token));
            Assert.That(error.Message, Does.Not.Contain(Token));
        }

        [Test]
        public void BearerHeaderSentOnlyWhenTokenIsSet()
        {
            var handler = new FakeHttpMessageHandler()
                .EnqueueJson(HttpStatusCode.OK, EmptyPage)
                .EnqueueJson(HttpStatusCode.OK, EmptyPage);

            Client(handler).GetChanges(null);
            Client(handler, token: null).GetChanges(null);

            Assert.That(handler.Requests[0].Authorization, Is.EqualTo("Bearer " + Token));
            Assert.That(handler.Requests[1].Authorization, Is.Null);
        }

        [Test]
        public void GetChangesBuildsQueryAndParsesPage()
        {
            var handler = new FakeHttpMessageHandler()
                .EnqueueJson(HttpStatusCode.OK, "{\"changes\":[{\"track_id\":\"a1\",\"change\":\"upsert\",\"revision\":\"" + Revision + "\"},"
                    + "{\"track_id\":\"b2\",\"change\":\"deleted\",\"revision\":\"" + Revision + "\"}],"
                    + "\"since\":null,\"until\":\"u1\",\"has_more\":true,\"next_cursor\":\"c/1+=\"}")
                .EnqueueJson(HttpStatusCode.OK, EmptyPage);
            var client = Client(handler);

            var page = client.GetChanges(null, 2);
            client.GetChanges("c/1+=", 2);

            Assert.That(handler.Requests[0].Uri.PathAndQuery, Is.EqualTo("/api/v1/sync/changes?limit=2"));
            Assert.That(handler.Requests[1].Uri.Query, Is.EqualTo("?cursor=c%2F1%2B%3D&limit=2"));
            Assert.That(page.Changes.Select(c => c.TrackId), Is.EqualTo(new[] { "a1", "b2" }));
            Assert.That(page.Changes[1].Change, Is.EqualTo(SyncChangeKind.Deleted));
            Assert.That(page.HasMore, Is.True);
            Assert.That(page.NextCursor, Is.EqualTo("c/1+="));
            Assert.That(page.Until, Is.EqualTo("u1"));
            Assert.That(page.Since, Is.Null);
            Assert.Throws<ArgumentOutOfRangeException>(() => client.GetChanges(null, 501));
        }

        [Test]
        public void GetTrackSendsRevisionAndParsesAudio()
        {
            var handler = new FakeHttpMessageHandler()
                .EnqueueJson(HttpStatusCode.OK, "{\"revision\":\"" + Revision + "\",\"track\":{\"schema_version\":2,\"id\":\"a1\"},"
                    + "\"audio\":{\"sha256\":\"" + new string('a', 64) + "\",\"size_bytes\":null,\"content_type\":null,\"available\":false}}")
                .EnqueueError(HttpStatusCode.NotFound, "revision_not_found", "no such revision", "req-404");
            var client = Client(handler);

            var track = client.GetTrack("a1", Revision);

            Assert.That(handler.Requests[0].Uri.PathAndQuery, Is.EqualTo("/api/v1/sync/tracks/a1?revision=" + Revision));
            Assert.That(track.Revision, Is.EqualTo(Revision));
            Assert.That(track.Track.Value<string>("id"), Is.EqualTo("a1"));
            Assert.That(track.Audio.Available, Is.False);
            Assert.That(track.Audio.SizeBytes, Is.Null);

            var error = Assert.Throws<SyncApiException>(() => client.GetTrack("a1", Revision));
            Assert.That(error.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
            Assert.That(error.Code, Is.EqualTo("revision_not_found"));
            Assert.That(error.RequestId, Is.EqualTo("req-404"));
            Assert.Throws<ArgumentException>(() => client.GetTrack("../etc", null));
            Assert.Throws<ArgumentException>(() => client.GetTrack("a1", "NOTHEX"));
        }

        [Test]
        public void ErrorEnvelopeParsesAllFields()
        {
            var handler = new FakeHttpMessageHandler().Enqueue(_ => FakeHttpMessageHandler.Json((HttpStatusCode)422,
                "{\"error\":{\"code\":\"invalid_cursor\",\"message\":\"cursor is not valid\",\"request_id\":\"req-9\",\"details\":{\"cursor\":\"bad\"}}}"));

            var error = Assert.Throws<SyncApiException>(() => Client(handler).GetChanges("bad"));

            Assert.That((int)error.StatusCode, Is.EqualTo(422));
            Assert.That(error.Code, Is.EqualTo("invalid_cursor"));
            Assert.That(error.Message, Is.EqualTo("cursor is not valid"));
            Assert.That(error.RequestId, Is.EqualTo("req-9"));
            Assert.That(error.Details.Value<string>("cursor"), Is.EqualTo("bad"));
        }

        [Test]
        public void NonJsonErrorFallsBackToHttpStatusCode()
        {
            var handler = new FakeHttpMessageHandler().Enqueue(_ => new HttpResponseMessage(HttpStatusCode.BadGateway)
            {
                Content = new StringContent("<html>bad gateway</html>")
            });

            var error = Assert.Throws<SyncApiException>(() => Client(handler).GetStatus());

            Assert.That(error.Code, Is.EqualTo("http_502"));
            Assert.That(error.RequestId, Is.Null);
            Assert.That(error.Message, Does.Contain("bad gateway"));
        }

        [Test]
        public void GetStatusBuildsQueryAndParsesResponse()
        {
            var handler = new FakeHttpMessageHandler().EnqueueJson(HttpStatusCode.OK,
                "{\"counts\":{\"pending\":1,\"synced\":2,\"skipped\":0,\"failed\":3},\"last_report_at\":1765900000,"
                + "\"tracks\":[{\"track_id\":\"a1\",\"revision\":\"" + Revision + "\",\"state\":\"failed\","
                + "\"last_result\":{\"operation_id\":\"op_12345678\",\"track_id\":\"a1\",\"revision\":\"" + Revision + "\","
                + "\"status\":\"failed\",\"reason\":\"no file\",\"token_id\":4,\"created_at\":1765900000.5}}]}");

            var status = Client(handler).GetStatus(new SyncStatusQuery { State = "failed", After = "a0", Limit = 10 });

            Assert.That(handler.Requests[0].Uri.PathAndQuery, Is.EqualTo("/api/v1/sync/status?state=failed&after=a0&limit=10"));
            Assert.That(status.Counts.Synced, Is.EqualTo(2));
            Assert.That(status.Counts.Failed, Is.EqualTo(3));
            Assert.That(status.LastReportAt, Is.EqualTo(1765900000));
            Assert.That(status.Tracks.Single().LastResult.Status, Is.EqualTo(SyncResultStatus.Failed));
            Assert.That(status.Tracks.Single().LastResult.Reason, Is.EqualTo("no file"));
            Assert.That(status.Tracks.Single().LastResult.TokenId, Is.EqualTo(4));
        }

        [Test]
        public void ReportResultDistinguishesCreatedReplayedAndConflict()
        {
            var record = "{\"operation_id\":\"op_12345678\",\"track_id\":\"a1\",\"revision\":\"" + Revision + "\",\"status\":\"skipped\",\"reason\":\"dup\",\"token_id\":null,\"created_at\":1.0}";
            var handler = new FakeHttpMessageHandler()
                .EnqueueJson(HttpStatusCode.Created, record)
                .EnqueueJson(HttpStatusCode.OK, record)
                .EnqueueError(HttpStatusCode.Conflict, SyncApiException.OperationConflict);
            var client = Client(handler);
            var request = new SyncResultRequest { OperationId = "op_12345678", TrackId = "a1", Revision = Revision, Status = SyncResultStatus.Skipped, Reason = "dup" };

            Assert.That(client.ReportResult(request).Outcome, Is.EqualTo(SyncReportOutcome.Created));
            Assert.That(client.ReportResult(request).Outcome, Is.EqualTo(SyncReportOutcome.Replayed));
            var conflict = Assert.Throws<SyncApiException>(() => client.ReportResult(request));
            Assert.That(conflict.Code, Is.EqualTo(SyncApiException.OperationConflict));

            Assert.That(handler.Requests[0].Method, Is.EqualTo(HttpMethod.Post));
            Assert.That(handler.Requests[0].Uri.AbsolutePath, Is.EqualTo("/api/v1/sync/results"));
            Assert.That(handler.Requests[0].Body, Is.EqualTo(
                "{\"operation_id\":\"op_12345678\",\"track_id\":\"a1\",\"revision\":\"" + Revision + "\",\"status\":\"skipped\",\"reason\":\"dup\"}"));
        }

        [Test]
        public void ReportResultValidatesReasonBeforeSending()
        {
            var handler = new FakeHttpMessageHandler();
            var client = Client(handler);

            Assert.Throws<ArgumentException>(() => client.ReportResult(new SyncResultRequest
            { OperationId = "op_12345678", TrackId = "a1", Revision = Revision, Status = SyncResultStatus.Failed }));
            Assert.Throws<ArgumentException>(() => client.ReportResult(new SyncResultRequest
            { OperationId = "op_12345678", TrackId = "a1", Revision = Revision, Status = SyncResultStatus.Skipped, Reason = new string('x', 1001) }));
            Assert.Throws<ArgumentException>(() => client.ReportResult(new SyncResultRequest
            { OperationId = "short", TrackId = "a1", Revision = Revision, Status = SyncResultStatus.Applied }));
            Assert.That(handler.Requests, Is.Empty);
        }

        [Test]
        public void OperationIdIsStableAndValid()
        {
            var first = SyncClient.OperationId("a1", Revision, SyncResultStatus.Failed, "no file");
            var again = SyncClient.OperationId("a1", Revision, SyncResultStatus.Failed, "no file");
            var other = SyncClient.OperationId("a1", Revision, SyncResultStatus.Failed, "other reason");

            Assert.That(first, Is.EqualTo(again));
            Assert.That(first, Is.Not.EqualTo(other));
            Assert.That(first, Does.Match("^op_[0-9a-f]{40}$"));
        }

        [Test]
        public void OperationIdOnlyChangesForARetry()
        {
            var revision = new string('a', 40);
            var plain = SyncClient.OperationId("a1", revision, SyncResultStatus.Failed, "no file");
            var seventh = SyncClient.OperationId("a1", revision, SyncResultStatus.Failed, "no file", 7);
            var eighth = SyncClient.OperationId("a1", revision, SyncResultStatus.Failed, "no file", 8);

            Assert.That(plain, Is.EqualTo("op_1430ee199c31544ed9508b93676c07bb390b0c11"), "journals written before retries existed must replay");
            Assert.That(new[] { plain, seventh, eighth }, Is.Unique);
            Assert.That(seventh, Does.Match("^op_[0-9a-f]{40}$"));
        }

        [Test]
        public void RetriesAreListedClaimedAndReported()
        {
            var handler = new FakeHttpMessageHandler()
                .EnqueueJson(HttpStatusCode.OK, "{\"retries\":[{\"id\":7,\"track_id\":\"a1\",\"revision\":\"" + Revision + "\",\"state\":\"queued\",\"future\":1}]}")
                .EnqueueJson(HttpStatusCode.OK, "{}")
                .EnqueueError(HttpStatusCode.Conflict, "retry_claimed")
                .EnqueueJson(HttpStatusCode.Created, "{}");
            var client = Client(handler);

            var retry = client.GetRetries(6, 50).Retries.Single();
            Assert.That((retry.Id, retry.TrackId, retry.Revision, retry.State), Is.EqualTo((7L, "a1", Revision, "queued")));
            client.ClaimRetry(7);
            Assert.That(Assert.Throws<SyncApiException>(() => client.ClaimRetry(7)).Code, Is.EqualTo("retry_claimed"));
            client.ReportResult(new SyncResultRequest { OperationId = "op_12345678", TrackId = "a1", Revision = Revision, Status = SyncResultStatus.Applied, RetryId = 7 });

            Assert.That(handler.Requests.Select(r => r.Method + " " + r.Uri.PathAndQuery), Is.EqualTo(new[]
            {
                "GET /api/v1/sync/retries?after=6&limit=50",
                "POST /api/v1/sync/retries/7/claim",
                "POST /api/v1/sync/retries/7/claim",
                "POST /api/v1/sync/results"
            }));
            Assert.That(handler.Requests.Select(r => r.Authorization), Is.All.EqualTo("Bearer " + Token));
            Assert.That(handler.Requests[3].Body, Does.EndWith(",\"retry_id\":7}"));

            Assert.Throws<ArgumentOutOfRangeException>(() => client.GetRetries(0));
            Assert.Throws<ArgumentOutOfRangeException>(() => client.GetRetries(limit: 0));
            Assert.Throws<ArgumentOutOfRangeException>(() => client.ClaimRetry(0));
            Assert.Throws<ArgumentException>(() => client.ReportResult(new SyncResultRequest
            { OperationId = "op_12345678", TrackId = "a1", Revision = Revision, Status = SyncResultStatus.Applied, RetryId = 0 }));
            Assert.That(handler.Requests, Has.Count.EqualTo(4));
        }

        [Test]
        public void HeartbeatPostsTheStateAndOnlyTheContractFields()
        {
            var handler = new FakeHttpMessageHandler { Fallback = _ => FakeHttpMessageHandler.Json(HttpStatusCode.OK, "{\"agent\":{}}") };
            var client = Client(handler);

            client.Heartbeat(SyncHeartbeatState.Idle);
            client.Heartbeat(SyncHeartbeatState.WaitingRekordbox, "Rekordbox is open");

            client.Heartbeat(SyncHeartbeatState.Syncing, null, "0123456789abcdef0123456789abcdef", 7);

            Assert.That(handler.Requests.Select(r => r.Method), Is.All.EqualTo(HttpMethod.Post));
            Assert.That(handler.Requests.Select(r => r.Uri.AbsolutePath), Is.All.EqualTo("/api/v1/sync/heartbeat"));
            Assert.That(handler.Requests.Select(r => r.Authorization), Is.All.EqualTo("Bearer " + Token));
            Assert.That(handler.Requests[0].Body, Is.EqualTo("{\"state\":\"idle\"}"), "no null message in the body");
            Assert.That(handler.Requests[1].Body, Is.EqualTo("{\"state\":\"waiting_rekordbox\",\"message\":\"Rekordbox is open\"}"));
            Assert.That(handler.Requests[2].Body,
                Is.EqualTo("{\"state\":\"syncing\",\"run_id\":\"0123456789abcdef0123456789abcdef\",\"sequence\":7}"));
        }

        [Test]
        public void HeartbeatValidatesStateAndMessageBeforeSending()
        {
            var handler = new FakeHttpMessageHandler();
            var client = Client(handler);

            Assert.Throws<ArgumentException>(() => client.Heartbeat(SyncHeartbeatState.WaitingRekordbox));
            Assert.Throws<ArgumentException>(() => client.Heartbeat(SyncHeartbeatState.Error, new string('x', 1001)));
            Assert.Throws<ArgumentException>(() => client.Heartbeat(SyncHeartbeatState.Idle, new string('x', 1001)));
            Assert.That(handler.Requests, Is.Empty);
        }

        [Test]
        public void HeartbeatSurfacesServerErrorAsSyncApiException()
        {
            var handler = new FakeHttpMessageHandler().EnqueueError(HttpStatusCode.Forbidden, "agent_token_required");

            var error = Assert.Throws<SyncApiException>(() => Client(handler).Heartbeat(SyncHeartbeatState.Syncing));

            Assert.That(error.Code, Is.EqualTo("agent_token_required"));
        }

        private const string EmptyPage = "{\"changes\":[],\"since\":null,\"until\":null,\"has_more\":false,\"next_cursor\":\"c0\"}";
    }
}
