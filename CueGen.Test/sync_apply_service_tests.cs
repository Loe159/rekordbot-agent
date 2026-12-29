using CueGen.Sync;
using CueGen.Workflow;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using SQLite;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;

namespace CueGen.Test
{
    /// <summary>
    /// End-to-end sync runs against a fake server and a copied fixture database. Every Run() is a fresh
    /// process: new journal, guard and service, as the CLI builds them.
    /// </summary>
    public class SyncApplyServiceTests
    {
        private const string Id = "21372204";
        private const string AbcSha256 = "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad";
        private static readonly string RA = new string('a', 40), RB = new string('b', 40), RD = new string('d', 40);

        private string dir, path, statePath;
        private Config config;
        private bool running;
        private FakeHttpMessageHandler http;
        private Func<string, HttpResponseMessage> changes;
        private Func<string, string, HttpResponseMessage> tracks;
        private Func<JObject, HttpResponseMessage> results;
        private Func<HttpRequestMessage, HttpResponseMessage> heartbeat;
        private readonly List<string> cursors = new List<string>();
        private readonly List<string> reports = new List<string>();
        public readonly List<JObject> heartbeats = new List<JObject>();

        private SQLiteConnection Open() => new(new Generator(config).ConnectionString);

        private string[] Backups() => Directory.GetFiles(dir, "*.sync-backup.*");
        private string StateDir => Path.GetDirectoryName(statePath);

        [SetUp]
        public void Setup()
        {
            dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString())).FullName;
            path = Path.Combine(dir, "master.db");
            File.Copy(Path.Combine(TestContext.CurrentContext.TestDirectory, "test.db"), path);
            LocalUsnFixture.AddCounter(path);
            var audio = Path.Combine(dir, "audio.mp3");
            File.WriteAllText(audio, "abc");
            statePath = Path.Combine(dir, "state", "sync-state.json");
            config = new Config { DatabasePath = path, UseSqlCipher = false };
            using (var db = Open())
            {
                db.CreateTable<Genre>();
                db.CreateTable<Artist>();
                db.Execute("UPDATE djmdContent SET FolderPath=?, ISRC='USABC1234567', GenreID=NULL WHERE ID=?", audio, Id);
            }
            running = false;
            cursors.Clear();
            reports.Clear();
            changes = _ => Page("c1");
            tracks = (_, revision) => Track(revision);
            results = _ => FakeHttpMessageHandler.Json(HttpStatusCode.Created, "{}");
            heartbeat = null;
            heartbeats.Clear();
            http = new FakeHttpMessageHandler { Fallback = Route };
        }

        [TearDown]
        public void Cleanup() => Directory.Delete(dir, true);

        private HttpResponseMessage Route(HttpRequestMessage request)
        {
            var route = request.RequestUri.AbsolutePath;
            var query = request.RequestUri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
                .Select(p => p.Split('=')).ToDictionary(p => p[0], p => Uri.UnescapeDataString(p[1]));
            if (route == "/api/v1/sync/changes")
            {
                query.TryGetValue("cursor", out var cursor);
                cursors.Add(cursor);
                return changes(cursor);
            }
            if (route.StartsWith("/api/v1/sync/tracks/"))
                return tracks(route.Substring("/api/v1/sync/tracks/".Length), query["revision"]);
            if (route == "/api/v1/sync/results" && request.Method == HttpMethod.Post)
            {
                var body = request.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                reports.Add(body);
                return results(JObject.Parse(body));
            }
            if (route == "/api/v1/sync/heartbeat" && request.Method == HttpMethod.Post)
            {
                var body = request.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                if (heartbeat != null)
                    return heartbeat(request);
                heartbeats.Add(JObject.Parse(body));
                return FakeHttpMessageHandler.Json(HttpStatusCode.OK, "{\"agent\":{\"online\":true}}");
            }
            throw new InvalidOperationException("Unexpected request " + request.RequestUri);
        }

        private static string Change(string id, string revision, string kind = SyncChangeKind.Upsert) =>
            "{\"track_id\":\"" + id + "\",\"change\":\"" + kind + "\",\"revision\":\"" + revision + "\"}";

        private static HttpResponseMessage Page(string next, params string[] items) => FakeHttpMessageHandler.Json(HttpStatusCode.OK,
            "{\"changes\":[" + string.Join(",", items) + "],\"since\":null,\"until\":\"u\",\"has_more\":false,\"next_cursor\":\"" + next + "\"}");

        private static HttpResponseMessage Track(string revision, string genres = "['House']") => FakeHttpMessageHandler.Json(HttpStatusCode.OK,
            new JObject
            {
                ["revision"] = revision,
                ["track"] = JObject.Parse("{schema_version:2,id:'x',isrc:'USABC1234567',audio:{sha256:'" + AbcSha256 + "'},genres:" + genres
                    + ",hot_cues:[{slot:'A',position_ms:1000}],phrases:[{id:'p1',type:'intro',start_ms:1000,end_ms:9000}]}"),
                ["audio"] = new JObject { ["sha256"] = AbcSha256, ["size_bytes"] = 3, ["content_type"] = "audio/mpeg", ["available"] = true }
            }.ToString());

        private static HttpResponseMessage Error(HttpStatusCode status, string code) =>
            FakeHttpMessageHandler.Envelope(status, code, "error", "req-1");

        private SyncRunSummary Run(string mappingVersion = null, Func<SyncChange, Func<SyncChange, SyncTrackOutcome>, SyncTrackOutcome> wrap = null)
        {
            var client = SyncClientTests.Client(http);
            var serverUrl = SyncClientTests.Options().ServerUrl;
            var guard = new SyncWriteGuard(path, isRunning: () => running, dryRun: config.DryRun);
            var applier = new SyncTrackApplier(new WorkflowImportService(config), guard);
            Func<SyncChange, SyncTrackOutcome> apply = c => applier.Apply(c, () => client.GetTrack(c.TrackId, c.Revision));
            using var journal = new SyncJournal(statePath, path, serverUrl, config.DryRun);
            var effective = wrap == null ? apply : c => wrap(c, apply);
            return new SyncApplyService(client, new SyncStateStore(statePath, serverUrl), journal, effective, mappingVersion: mappingVersion).Run();
        }

        [Test]
        public void UnreadableDatabaseAbortsWithoutReportingTracksAsFailed()
        {
            changes = _ => Page("c1", Change("x", RA));
            config.UseSqlCipher = true; // plaintext fixture opened with the Rekordbox key: "file is not a database"
            var bytes = File.ReadAllBytes(path);

            Assert.That(() => Run(), Throws.TypeOf<SQLiteException>());
            Assert.That(reports, Is.Empty, "a database problem is not the track's fault");
            Assert.That(Backups(), Is.Empty);
            Assert.That(File.ReadAllBytes(path), Is.EqualTo(bytes));

            config.UseSqlCipher = false;
            changes = _ => Page("c2");
            var summary = Run();
            Assert.That(summary.Pending, Is.Zero);
            Assert.That(reports.Single(), Does.Contain(SyncClient.OperationId("x", RA, SyncResultStatus.Applied, null)));
            Assert.That(TrackHasHouse(), Is.True);
        }

        [TestCase("DROP TABLE agentRegistry")]
        [TestCase("DELETE FROM agentRegistry WHERE registry_id = 'localUpdateCount'")]
        [TestCase("UPDATE agentRegistry SET int_1 = NULL WHERE registry_id = 'localUpdateCount'")]
        public void MissingUpdateCounterStopsTheRunAndKeepsTheRevisionPending(string breakCounter)
        {
            using (var db = Open())
                db.Execute(breakCounter);
            changes = _ => Page("c1", Change("x", RA));
            var bytes = File.ReadAllBytes(path);

            Assert.That(() => Run(), Throws.TypeOf<LocalUsnUnavailableException>());
            Assert.That(reports, Is.Empty, "a database problem is not the track's fault");
            Assert.That(Backups(), Is.Empty);
            Assert.That(File.ReadAllBytes(path), Is.EqualTo(bytes));

            using (var db = Open())
            {
                db.Execute("DROP TABLE IF EXISTS agentRegistry");
            }
            LocalUsnFixture.AddCounter(path);
            changes = _ => Page("c2");
            Assert.That(Run().Pending, Is.Zero);
            Assert.That(Status(reports.Single()), Is.EqualTo("applied"));
            Assert.That(TrackHasHouse(), Is.True);
        }

        private bool TrackHasHouse()
        {
            using var db = Open();
            return new RekordboxWorkflowRepository(db).GetAssignedTagNames(Id, WorkflowTaxonomy.LoadDefault().Categories.Genres).Contains("House");
        }

        private static string Status(string report) => (string)JObject.Parse(report)["status"];
        private static string Revision(string report) => (string)JObject.Parse(report)["revision"];

        [Test]
        public void AppliesOnceSavesCursorAndReplaysOnlyAcknowledgedWork()
        {
            changes = _ => Page("c1", Change("x", RA));
            var summary = Run();

            Assert.That(summary.Pending, Is.Zero);
            Assert.That(summary.Unacknowledged, Is.Zero);
            Assert.That(TrackHasHouse(), Is.True);
            Assert.That(Backups().Length, Is.EqualTo(1));
            Assert.That(reports.Single(), Does.Contain(SyncClient.OperationId("x", RA, SyncResultStatus.Applied, null)));
            Assert.That(new SyncStateStore(statePath, SyncClientTests.Options().ServerUrl).LoadCursor(), Is.EqualTo("c1"));

            changes = _ => Page("c2");
            var bytes = File.ReadAllBytes(path);
            Run();
            Assert.That(cursors, Is.EqualTo(new[] { null, "c1" }), "second run is incremental");
            Assert.That(reports.Count, Is.EqualTo(1));
            Assert.That(File.ReadAllBytes(path), Is.EqualTo(bytes));
            Assert.That(Backups().Length, Is.EqualTo(1));
        }

        [Test]
        public void CrashBeforeJournalSaveKeepsTheCursorAndReplaysThePass()
        {
            changes = _ => Page("c1", Change("x", RA));
            // Block the atomic replace: a directory where the journal file goes.
            var blocked = JournalPath();
            Directory.CreateDirectory(blocked);
            Assert.That(() => Run(), Throws.Exception);
            Assert.That(File.Exists(statePath), Is.False, "cursor not saved");
            Assert.That(reports, Is.Empty);

            Directory.Delete(blocked);
            Run();
            Assert.That(cursors, Is.EqualTo(new string[] { null, null }));
            Assert.That(Status(reports.Single()), Is.EqualTo("applied"));
        }

        private string JournalPath()
        {
            using var journal = new SyncJournal(statePath, path, SyncClientTests.Options().ServerUrl, true);
            return journal.Path;
        }

        [Test]
        public void CrashAfterCommitBeforeResultSaveReportsAppliedOnRerun()
        {
            changes = _ => Page("c1", Change("x", RA));
            Assert.That(() => Run(wrap: (c, apply) => { apply(c); throw new IOException("power cut"); }), Throws.TypeOf<IOException>());
            Assert.That(TrackHasHouse(), Is.True);
            Assert.That(reports, Is.Empty);

            changes = _ => Page("c2");
            var summary = Run();
            Assert.That(summary.Processed.Single().Outcome.Changed, Is.False, "replay re-diffs and finds nothing left to write");
            Assert.That(reports.Single(), Does.Contain(SyncClient.OperationId("x", RA, SyncResultStatus.Applied, null)));
            Assert.That(summary.Pending + summary.Unacknowledged, Is.Zero);
        }

        [Test]
        public void LostAcknowledgementIsRetriedWithTheSameBody()
        {
            changes = _ => Page("c1", Change("x", RA));
            results = _ => Error(HttpStatusCode.ServiceUnavailable, "unavailable");
            var first = Run();
            Assert.That(first.Unacknowledged, Is.EqualTo(1));
            Assert.That(TrackHasHouse(), Is.True);

            results = _ => FakeHttpMessageHandler.Json(HttpStatusCode.OK, "{}");
            changes = _ => Page("c2");
            var second = Run();
            Assert.That(second.Unacknowledged, Is.Zero);
            Assert.That(reports.Count, Is.EqualTo(2));
            Assert.That(reports[1], Is.EqualTo(reports[0]));
            Assert.That(cursors, Is.EqualTo(new[] { null, "c1" }), "the 503 did not stop the feed or the cursor");
        }

        [Test]
        public void DeferredWhileRekordboxRunsThenNewerRevisionAppliesOnAnEmptyFeed()
        {
            var before = File.ReadAllBytes(path);
            running = true;
            changes = _ => Page("c1", Change("x", RA));
            var deferred = Run();
            Assert.That(deferred.Deferred, Is.True);
            Assert.That(deferred.Pending, Is.EqualTo(1));
            Assert.That(reports, Is.Empty, "a deferred write is not reported");
            Assert.That(File.ReadAllBytes(path), Is.EqualTo(before));
            Assert.That(Backups(), Is.Empty);
            Assert.That(http.Requests.Any(r => r.Uri.AbsolutePath.Contains("/tracks/")), Is.False, "no track fetch while deferred");

            changes = _ => Page("c2", Change("x", RB));
            Assert.That(Run().Pending, Is.EqualTo(1), "still running");

            running = false;
            changes = _ => Page("c3");
            var applied = Run();
            Assert.That(applied.Pending + applied.Unacknowledged, Is.Zero);
            Assert.That(reports.Select(Revision), Is.EqualTo(new[] { RB }), "the newer revision superseded the pending one");
            Assert.That(TrackHasHouse(), Is.True);
            Assert.That(Backups().Length, Is.EqualTo(1));
            Assert.That(File.ReadAllBytes(Backups().Single()), Is.EqualTo(before));
        }

        [Test]
        public void LockedDatabaseDefersWithoutReporting()
        {
            changes = _ => Page("c1", Change("x", RA));
            using (var other = Open())
            {
                other.Execute("BEGIN EXCLUSIVE");
                var deferred = Run();
                Assert.That(deferred.Deferred, Is.True);
                Assert.That(deferred.DeferralReason, Is.EqualTo("database_unavailable"));
                Assert.That(deferred.Pending, Is.EqualTo(1));
                other.Execute("ROLLBACK");
            }
            Assert.That(reports, Is.Empty);
            Assert.That(Backups(), Is.Empty);
        }

        [Test]
        public void StaleReportsRecoverThroughAnExpiredCursorSnapshot()
        {
            // Run 1: x applies, the old deleted track y is skipped; the server is down for both reports.
            changes = _ => Page("c1", Change("x", RA), Change("y", RD, SyncChangeKind.Deleted));
            results = _ => Error(HttpStatusCode.ServiceUnavailable, "unavailable");
            Assert.That(Run().Unacknowledged, Is.EqualTo(2));
            Assert.That(reports.Distinct().Count(), Is.EqualTo(1), "the flush stops at the first 503, y is never sent");
            var stale = reports[0];

            // Run 2: history was rewritten. Both stored reports are 404; the cursor expired; the snapshot has x at RB.
            results = body => (string)body["revision"] == RA ? Error(HttpStatusCode.NotFound, "revision_not_found")
                : (string)body["track_id"] == "y" ? Error(HttpStatusCode.NotFound, "track_not_found")
                : FakeHttpMessageHandler.Json(HttpStatusCode.Created, "{}");
            changes = cursor => cursor == "c1" ? Error(HttpStatusCode.Gone, SyncApiException.CursorExpired) : Page("s1", Change("x", RB));
            reports.Clear();
            var summary = Run();

            Assert.That(cursors, Is.EqualTo(new[] { null, "c1", null }));
            Assert.That(summary.Restarted, Is.True);
            Assert.That(summary.Pending + summary.Unacknowledged, Is.Zero);
            Assert.That(reports[0], Is.EqualTo(stale), "the stale report is retried byte-identically first");
            Assert.That((string)JObject.Parse(reports[1])["track_id"], Is.EqualTo("y"));
            Assert.That(reports.Count, Is.EqualTo(3));
            Assert.That(Revision(reports.Last()), Is.EqualTo(RB));
            Assert.That(new SyncStateStore(statePath, SyncClientTests.Options().ServerUrl).LoadCursor(), Is.EqualTo("s1"));
            using var db = Open();
            Assert.That(db.ExecuteScalar<int>("SELECT COUNT(*) FROM djmdContent WHERE ID=?", Id), Is.EqualTo(1), "sync never deletes");
        }

        [Test]
        public void AChangedMappingVersionRestartsFromASnapshot()
        {
            changes = _ => Page("c1", Change("x", RA));
            Assert.That(Run("1").Snapshot, Is.True, "the first run reads the library from a snapshot");

            cursors.Clear();
            var resumed = Run("1");
            Assert.That(cursors.Single(), Is.EqualTo("c1"), "the same mapping resumes from its cursor");
            Assert.That(resumed.Snapshot, Is.False);
            Assert.That(resumed.Processed.Single().Outcome.Changed, Is.False, "a track the feed lists again is not written again");

            cursors.Clear();
            var remapped = Run("2");
            Assert.That(cursors.Single(), Is.Null, "a new mapping does not trust the stored cursor");
            Assert.That(remapped.Snapshot, Is.True, "the feed is read again for the new mapping");
            Assert.That(remapped.Processed.Single().Outcome.Changed, Is.False, "re-reading changes nothing");
        }

        [Test]
        public void UnconfirmedMissingReportStaysQueuedWithoutBlockingNewWork()
        {
            changes = _ => Page("c1", Change("x", RA));
            results = _ => Error(HttpStatusCode.ServiceUnavailable, "unavailable");
            Run();

            results = body => (string)body["revision"] == RA ? Error(HttpStatusCode.NotFound, "revision_not_found")
                : FakeHttpMessageHandler.Json(HttpStatusCode.Created, "{}");
            changes = _ => Page("c2", Change("z", RB, SyncChangeKind.Deleted));
            var summary = Run();
            Assert.That(summary.Unacknowledged, Is.EqualTo(1), "a 404 alone does not prove the report obsolete");
            Assert.That(summary.Pending, Is.Zero);
            Assert.That(reports.Count(r => (string)JObject.Parse(r)["track_id"] == "z"), Is.EqualTo(1), "later work still ran and reported");
            Assert.That(new SyncStateStore(statePath, SyncClientTests.Options().ServerUrl).LoadCursor(), Is.EqualTo("c2"));
        }

        [Test]
        public void OperationConflictIsFatal()
        {
            changes = _ => Page("c1", Change("x", RA));
            results = _ => Error(HttpStatusCode.Conflict, SyncApiException.OperationConflict);
            Assert.That(() => Run(), Throws.TypeOf<SyncApiException>());

            results = _ => FakeHttpMessageHandler.Json(HttpStatusCode.OK, "{}");
            changes = _ => Page("c2");
            Assert.That(Run().Unacknowledged, Is.Zero, "the stored result survived the failure");
        }

        [Test]
        public void JournalFailsClosedOnContentionAndCorruption()
        {
            var server = SyncClientTests.Options().ServerUrl;
            var journalPath = JournalPath();
            using (new SyncJournal(statePath, path, server, false))
                Assert.That(() => new SyncJournal(statePath, path, server, false), Throws.TypeOf<InvalidOperationException>());

            File.WriteAllText(journalPath, "{not json");
            Assert.That(() => new SyncJournal(statePath, path, server, false), Throws.TypeOf<InvalidDataException>());
            Assert.That(() => new SyncJournal(statePath, path, server, true), Throws.TypeOf<InvalidDataException>());

            File.WriteAllText(journalPath, "{\"version\":1,\"database\":\"elsewhere\",\"server_url\":\"" + server + "\",\"pending\":[],\"results\":[]}");
            Assert.That(() => new SyncJournal(statePath, path, server, false), Throws.TypeOf<InvalidDataException>());
        }

        [Test]
        public void DryRunPlansWithoutAnyWrite()
        {
            config.DryRun = true;
            changes = _ => Page("c1", Change("x", RA), Change("y", RD, SyncChangeKind.Deleted));
            var before = File.ReadAllBytes(path);
            var summary = Run();

            Assert.That(summary.Processed.Select(p => p.TrackId), Is.EqualTo(new[] { "x", "y" }));
            Assert.That(summary.Processed[0].Outcome.Changed, Is.True);
            Assert.That(summary.Processed[1].Outcome.Status, Is.EqualTo(SyncResultStatus.Skipped));
            Assert.That(http.Requests.Any(r => r.Method == HttpMethod.Post), Is.False);
            Assert.That(Directory.Exists(StateDir), Is.False, "no state, journal or lock file");
            Assert.That(Backups(), Is.Empty);
            Assert.That(File.ReadAllBytes(path), Is.EqualTo(before));
            Assert.That(Directory.GetFiles(dir).Select(Path.GetFileName), Is.EquivalentTo(new[] { "master.db", "audio.mp3" }));
        }

        [Test]
        public void CliEntryPointPlansThenAppliesWithOneBackupAndRetention()
        {
            var options = SyncClientTests.Options().WithStatePath(statePath);
            changes = _ => Page("c1", Change("x", RA));
            config.DryRun = true;
            var planned = SyncApply.Run(config, options, 1, null, new HttpClient(http), () => false);
            Assert.That(planned.Summary.Processed.Single().Outcome.Changed, Is.True);
            Assert.That(planned.BackupPath, Is.Null);
            Assert.That(Directory.Exists(StateDir), Is.False);
            Assert.That(reports, Is.Empty);
            Assert.That(heartbeats, Is.Empty, "a dry run sends no heartbeat");

            var deferred = SyncApply.Run(new Config { DatabasePath = path, UseSqlCipher = false }, options, 1, null, new HttpClient(http), () => true);
            Assert.That(deferred.Summary.Deferred, Is.True);
            Assert.That(deferred.Summary.DeferralReason, Is.EqualTo("rekordbox_running"));
            Assert.That(deferred.Summary.Pending, Is.EqualTo(1));
            Assert.That(reports, Is.Empty);
            Assert.That(Backups(), Is.Empty);
            Assert.That(heartbeats.Select(h => (string)h["state"]),
                Is.EqualTo(new[] { "syncing", "waiting_rekordbox" }), "the wait is reported as presence");
            Assert.That((string)heartbeats.Last()["message"], Does.Not.Contain(dir));
            heartbeats.Clear();

            changes = _ => Page("c2");
            var applied = SyncApply.Run(new Config { DatabasePath = path, UseSqlCipher = false }, options, 1, null, new HttpClient(http), () => false);
            Assert.That(applied.Summary.Pending, Is.Zero);
            Assert.That(applied.Summary.Unacknowledged, Is.Zero);
            Assert.That(applied.BackupPath, Is.Not.Null.And.Matches<string>(File.Exists));
            Assert.That(Status(reports.Single()), Is.EqualTo("applied"));
            Assert.That(TrackHasHouse(), Is.True);
            Assert.That(heartbeats.Select(h => (string)h["state"]), Is.EqualTo(new[] { "syncing", "idle" }));
            heartbeats.Clear();

            tracks = (_, revision) => Track(revision, "['Techno']");
            changes = _ => Page("c3", Change("x", RB));
            var second = SyncApply.Run(new Config { DatabasePath = path, UseSqlCipher = false }, options, 1, null, new HttpClient(http), () => false);
            Assert.That(second.BackupPath, Is.Not.EqualTo(applied.BackupPath));
            Assert.That(Backups(), Is.EqualTo(new[] { second.BackupPath }), "retention 1 keeps only the newest backup");
        }

        [Test]
        public void HeartbeatFailuresNeverFailTheRun()
        {
            var options = SyncClientTests.Options().WithStatePath(statePath);
            heartbeat = _ => Error(HttpStatusCode.Forbidden, "agent_token_required");
            changes = _ => Page("c1", Change("x", RA));

            var applied = SyncApply.Run(config, options, 1, null, new HttpClient(http), () => false);

            Assert.That(applied.Summary.Pending + applied.Summary.Unacknowledged, Is.Zero);
            Assert.That(Status(reports.Single()), Is.EqualTo("applied"));
        }

        [Test]
        public void DatabaseUnavailableDeferralReportsErrorPresence()
        {
            var options = SyncClientTests.Options().WithStatePath(statePath);
            changes = _ => Page("c1", Change("x", RA));
            using (var other = Open())
            {
                other.Execute("BEGIN EXCLUSIVE");
                var deferred = SyncApply.Run(config, options, 1, null, new HttpClient(http), () => false);
                other.Execute("ROLLBACK");
                Assert.That(deferred.Summary.Deferred, Is.True);
                Assert.That(deferred.Summary.DeferralReason, Is.EqualTo("database_unavailable"));
            }
            Assert.That(heartbeats.Select(h => (string)h["state"]), Is.EqualTo(new[] { "syncing", "error" }),
                "a stalled run reports an error, not idle");
            Assert.That((string)heartbeats.Last()["message"], Is.Not.Null.And.Not.Empty);
            Assert.That((string)heartbeats.Last()["message"], Does.Not.Contain(dir));
        }

        [Test]
        public void AFailingRunStillReportsErrorPresence()
        {
            var options = SyncClientTests.Options().WithStatePath(statePath);
            changes = _ => Page("c1", Change("x", RA));
            results = _ => Error(HttpStatusCode.Conflict, SyncApiException.OperationConflict);

            Assert.That(() => SyncApply.Run(config, options, 1, null, new HttpClient(http), () => false),
                Throws.TypeOf<SyncApiException>(), "the run failure is not swallowed");
            Assert.That(heartbeats.Select(h => (string)h["state"]), Is.EqualTo(new[] { "syncing", "error" }));
            Assert.That((string)heartbeats.Last()["message"], Is.Not.Null.And.Not.Empty);
        }
    }
}
