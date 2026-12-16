using CueGen.Sync;
using NUnit.Framework;
using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;

namespace CueGen.Test
{
    [TestFixture]
    public class SyncChangeFeedTests
    {
        private static readonly Uri Server = new Uri("http://server.test:8000/");
        private const string R = SyncClientTests.Revision;

        private string dir;
        private string statePath;

        [SetUp]
        public void SetUp()
        {
            dir = Path.Combine(Path.GetTempPath(), "rb-feed-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            statePath = Path.Combine(dir, "state", "sync-state.json");
        }

        [TearDown]
        public void TearDown() => Directory.Delete(dir, true);

        private static string Page(bool hasMore, string nextCursor, params string[] trackIds) =>
            "{\"changes\":[" + string.Join(",", trackIds.Select(id => "{\"track_id\":\"" + id + "\",\"change\":\"upsert\",\"revision\":\"" + R + "\"}"))
            + "],\"since\":null,\"until\":\"u-final\",\"has_more\":" + (hasMore ? "true" : "false") + ",\"next_cursor\":\"" + nextCursor + "\"}";

        private SyncChangeFeed Feed(FakeHttpMessageHandler handler, out SyncStateStore store)
        {
            store = new SyncStateStore(statePath, Server);
            return new SyncChangeFeed(SyncClientTests.Client(handler), store, 2);
        }

        private static string CursorOf(RecordedRequest request)
        {
            var query = request.Uri.Query.TrimStart('?').Split('&').FirstOrDefault(p => p.StartsWith("cursor="));
            return query == null ? null : Uri.UnescapeDataString(query.Substring("cursor=".Length));
        }

        private static FakeHttpMessageHandler ThreePages() => new FakeHttpMessageHandler()
            .EnqueueJson(HttpStatusCode.OK, Page(true, "p2", "a", "b"))
            .EnqueueJson(HttpStatusCode.OK, Page(true, "p3", "c", "d"))
            .EnqueueJson(HttpStatusCode.OK, Page(false, "next", "e"));

        private sealed class ThrowingHandler : ISyncChangeHandler
        {
            private readonly string failOn;
            public ThrowingHandler(string failOn) => this.failOn = failOn;

            public void Handle(SyncChange change)
            {
                if (change.TrackId == failOn)
                    throw new InvalidOperationException("apply failed");
            }
        }

        [Test]
        public void PagesReachHandlerInOrderWithPreviousCursor()
        {
            var handler = ThreePages();
            var collector = new SyncChangeCollector();

            var result = Feed(handler, out _).Run(collector, persistCursor: true);

            Assert.That(collector.Changes.Select(c => c.TrackId), Is.EqualTo(new[] { "a", "b", "c", "d", "e" }));
            Assert.That(result.Changes.Select(c => c.TrackId), Is.EqualTo(new[] { "a", "b", "c", "d", "e" }));
            Assert.That(handler.Requests.Select(CursorOf), Is.EqualTo(new[] { null, "p2", "p3" }));
            Assert.That(result.Until, Is.EqualTo("u-final"));
            Assert.That(result.Restarted, Is.False);
        }

        [Test]
        public void CursorIsSavedOnlyAfterTheWholePass()
        {
            var result = Feed(ThreePages(), out var store).Run(new SyncChangeCollector(), persistCursor: true);

            Assert.That(result.CursorSaved, Is.True);
            Assert.That(result.NextCursor, Is.EqualTo("next"));
            Assert.That(store.LoadCursor(), Is.EqualTo("next"));
            Assert.That(File.Exists(statePath + ".tmp"), Is.False);
        }

        [Test]
        public void FailedPassKeepsPreviousCursorAndNextRunReplays()
        {
            new SyncStateStore(statePath, Server).SaveCursor("previous");
            var before = File.ReadAllBytes(statePath);

            var failing = ThreePages();
            Assert.Throws<InvalidOperationException>(() => Feed(failing, out _).Run(new ThrowingHandler("c"), persistCursor: true));
            Assert.That(File.ReadAllBytes(statePath), Is.EqualTo(before));
            Assert.That(CursorOf(failing.Requests[0]), Is.EqualTo("previous"));

            var replay = ThreePages();
            Feed(replay, out var store).Run(new SyncChangeCollector(), persistCursor: true);
            Assert.That(CursorOf(replay.Requests[0]), Is.EqualTo("previous"));
            Assert.That(store.LoadCursor(), Is.EqualTo("next"));
        }

        [Test]
        public void DryRunNeverWritesStateOrCallsAnythingButChanges()
        {
            var handler = ThreePages();

            var result = Feed(handler, out _).Run(new SyncChangeCollector(), persistCursor: false);

            Assert.That(result.CursorSaved, Is.False);
            Assert.That(File.Exists(statePath), Is.False);
            Assert.That(Directory.Exists(Path.GetDirectoryName(statePath)), Is.False);
            Assert.That(handler.Requests.All(r => r.Method == HttpMethod.Get && r.Uri.AbsolutePath == "/api/v1/sync/changes"), Is.True);

            new SyncStateStore(statePath, Server).SaveCursor("previous");
            var before = File.ReadAllBytes(statePath);
            Feed(ThreePages(), out _).Run(new SyncChangeCollector(), persistCursor: false);
            Assert.That(File.ReadAllBytes(statePath), Is.EqualTo(before));
        }

        [Test]
        public void ExpiredStoredCursorRestartsFromSnapshot()
        {
            new SyncStateStore(statePath, Server).SaveCursor("stale");
            var handler = new FakeHttpMessageHandler()
                .EnqueueError(HttpStatusCode.Gone, SyncApiException.CursorExpired)
                .EnqueueJson(HttpStatusCode.OK, Page(false, "fresh", "a"));

            var result = Feed(handler, out var store).Run(new SyncChangeCollector(), persistCursor: true);

            Assert.That(handler.Requests.Select(CursorOf), Is.EqualTo(new[] { "stale", null }));
            Assert.That(result.Restarted, Is.True);
            Assert.That(result.Changes.Select(c => c.TrackId), Is.EqualTo(new[] { "a" }));
            Assert.That(store.LoadCursor(), Is.EqualTo("fresh"));
        }

        [Test]
        public void ExpiredCursorOnLaterPageRestartsFromScratch()
        {
            var handler = new FakeHttpMessageHandler()
                .EnqueueJson(HttpStatusCode.OK, Page(true, "p2", "a", "b"))
                .EnqueueError(HttpStatusCode.Gone, SyncApiException.CursorExpired)
                .EnqueueJson(HttpStatusCode.OK, Page(false, "fresh", "a", "b"));

            var result = Feed(handler, out var store).Run(new SyncChangeCollector(), persistCursor: true);

            Assert.That(handler.Requests.Select(CursorOf), Is.EqualTo(new[] { null, "p2", null }));
            Assert.That(result.Restarted, Is.True);
            Assert.That(result.Changes.Select(c => c.TrackId), Is.EqualTo(new[] { "a", "b" }));
            Assert.That(store.LoadCursor(), Is.EqualTo("fresh"));
        }

        [Test]
        public void SecondExpiryIsRethrownAndStateIsUnchanged()
        {
            new SyncStateStore(statePath, Server).SaveCursor("stale");
            var before = File.ReadAllBytes(statePath);
            var handler = new FakeHttpMessageHandler()
                .EnqueueError(HttpStatusCode.Gone, SyncApiException.CursorExpired)
                .EnqueueError(HttpStatusCode.Gone, SyncApiException.CursorExpired);

            var error = Assert.Throws<SyncApiException>(() => Feed(handler, out _).Run(new SyncChangeCollector(), persistCursor: true));

            Assert.That(error.Code, Is.EqualTo(SyncApiException.CursorExpired));
            Assert.That(File.ReadAllBytes(statePath), Is.EqualTo(before));
        }

        [Test]
        public void StateFromAnotherServerIsIgnored()
        {
            new SyncStateStore(statePath, new Uri("http://other.test/")).SaveCursor("foreign");

            Assert.That(new SyncStateStore(statePath, Server).LoadCursor(), Is.Null);
        }

        [Test]
        public void CorruptStateFileThrowsWithPath()
        {
            Directory.CreateDirectory(Path.GetDirectoryName(statePath));
            File.WriteAllText(statePath, "{not json");

            var error = Assert.Throws<InvalidOperationException>(() => new SyncStateStore(statePath, Server).LoadCursor());

            Assert.That(error.Message, Does.Contain(statePath));
        }
    }
}
