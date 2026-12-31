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
using System.Threading;
using System.Threading.Tasks;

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
        // Open retries on the server, oldest first; null for a server without the route.
        private List<(long Id, string Track, string Revision)> retries;
        private Func<long, HttpResponseMessage> claim;
        private readonly List<long> claims = new List<long>();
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
            retries = new List<(long, string, string)>();
            claim = _ => FakeHttpMessageHandler.Json(HttpStatusCode.OK, "{}");
            claims.Clear();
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
                var response = results(JObject.Parse(body));
                if (response.IsSuccessStatusCode)
                    retries?.RemoveAll(r => r.Id == (long?)JObject.Parse(body)["retry_id"]);
                return response;
            }
            if (route == "/api/v1/sync/retries" && request.Method == HttpMethod.Get)
            {
                if (retries == null)
                    return Error(HttpStatusCode.NotFound, "not_found");
                var after = query.TryGetValue("after", out var id) ? long.Parse(id) : 0;
                return FakeHttpMessageHandler.Json(HttpStatusCode.OK, new JObject
                {
                    ["retries"] = new JArray(retries.Where(r => r.Id > after).Take(int.Parse(query["limit"]))
                        .Select(r => new JObject { ["id"] = r.Id, ["track_id"] = r.Track, ["revision"] = r.Revision, ["state"] = "queued" }))
                }.ToString());
            }
            if (route.StartsWith("/api/v1/sync/retries/") && route.EndsWith("/claim") && request.Method == HttpMethod.Post)
            {
                claims.Add(long.Parse(route.Split('/')[5]));
                return claim(claims.Last());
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

        private SyncRunSummary Run(string mappingVersion = null, Func<SyncChange, Func<SyncChange, SyncTrackOutcome>, SyncTrackOutcome> wrap = null, int pageSize = 100)
        {
            var client = SyncClientTests.Client(http);
            var serverUrl = SyncClientTests.Options().ServerUrl;
            var guard = new SyncWriteGuard(path, isRunning: () => running, dryRun: config.DryRun);
            var applier = new SyncTrackApplier(new WorkflowImportService(config), guard);
            SyncTrackOutcome Apply(SyncChange change, Action beforeFetch) => applier.Apply(change, () =>
            {
                beforeFetch();
                return client.GetTrack(change.TrackId, change.Revision);
            });
            using var journal = new SyncJournal(statePath, path, serverUrl, config.DryRun);
            Func<SyncChange, Action, SyncTrackOutcome> effective = Apply;
            if (wrap != null)
                effective = (change, beforeFetch) => wrap(change, c => Apply(c, beforeFetch));
            return new SyncApplyService(client, new SyncStateStore(statePath, serverUrl), journal, (c, beforeFetch, _) => effective(c, beforeFetch), pageSize, mappingVersion: mappingVersion).Run();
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
        public void TheCurrentMappingReconsidersATrackLeftPartialByVersionOne()
        {
            tracks = (_, revision) =>
            {
                var body = JObject.Parse(Track(revision).Content.ReadAsStringAsync().GetAwaiter().GetResult());
                body["track"]["tags"] = new JArray("acid", "vocal");
                return FakeHttpMessageHandler.Json(HttpStatusCode.OK, body.ToString());
            };
            changes = cursor => cursor == null ? Page("c1", Change("x", RA)) : Page("c1");
            var partial = new SyncTrackOutcome { Status = SyncResultStatus.Skipped, Reason = "Partially applied. Not written: tags \"acid\", tags \"vocal\"" };
            Run("1", (_, _) => partial);
            Assert.That(Status(reports.Single()), Is.EqualTo("skipped"));
            Assert.That(Run("1").Processed, Is.Empty, "the same mapping leaves the track alone");

            reports.Clear();
            var summary = Run(SyncTagMapping.LoadDefault().Version);
            Assert.That(summary.Snapshot, Is.True);
            Assert.That(Status(reports.Single()), Is.EqualTo("applied"));
            Assert.That(Revision(reports.Single()), Is.EqualTo(RA));
            using var db = Open();
            Assert.That(new RekordboxWorkflowRepository(db).GetAssignedTagNames(Id, "Genre"), Is.EquivalentTo(new[] { "House", "Acid" }));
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

        [Test]
        public void ALatePeriodicHeartbeatNeverFollowsTheTerminalState()
        {
            var options = SyncClientTests.Options().WithStatePath(statePath);
            using var tickInFlight = new ManualResetEventSlim();
            var terminalAccepted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var working = false;
            changes = _ =>
            {
                // The run lasts until a periodic heartbeat is stuck in the network.
                Volatile.Write(ref working, true);
                Assert.That(tickInFlight.Wait(TimeSpan.FromSeconds(10)), Is.True, "no periodic heartbeat");
                return Page("c1");
            };
            var server = new PresenceHandler { Other = Route };
            server.Latency = async (body, cancelled) =>
            {
                if ((string)body["state"] != "syncing")
                    terminalAccepted.TrySetResult(true);
                else if (Volatile.Read(ref working))
                {
                    tickInFlight.Set();
                    await Task.WhenAny(terminalAccepted.Task, Task.Delay(Timeout.Infinite, cancelled));
                    cancelled.ThrowIfCancellationRequested();
                    await Task.Delay(50, cancelled);
                }
            };

            SyncApply.Run(config, options, 1, null, new HttpClient(server), () => false,
                heartbeatInterval: TimeSpan.FromMilliseconds(20));

            Assert.That(server.WaitUntilSettled(), Is.True);
            Assert.That(server.AcceptedStates.Last(), Is.EqualTo("idle"), string.Join(", ", server.AcceptedStates));
        }

        [Test]
        public void AHungHeartbeatDoesNotHoldTheRun()
        {
            var options = SyncClientTests.Options().WithStatePath(statePath);
            changes = _ => Page("c1", Change("x", RA));
            var server = new PresenceHandler { Other = Route, Latency = (_, cancelled) => Task.Delay(Timeout.Infinite, cancelled) };

            var run = Task.Run(() => SyncApply.Run(config, options, 1, null, new HttpClient(server), () => false,
                heartbeatTimeout: TimeSpan.FromMilliseconds(200)));

            Assert.That(run.Wait(TimeSpan.FromSeconds(20)), Is.True, "the run waits for a server that never answers");
            Assert.That(run.Result.Summary.Pending, Is.Zero);
            Assert.That(Status(reports.Single()), Is.EqualTo("applied"));
        }

        private void Sql(string sql, params object[] args)
        {
            using var db = Open();
            db.Execute(sql, args);
        }

        private void RefuseCues() => Sql("CREATE TRIGGER refuse BEFORE INSERT ON djmdCue BEGIN SELECT RAISE(ABORT, 'no'); END");
        private void AcceptCues() => Sql("DROP TRIGGER refuse");

        private int WrittenCues()
        {
            using var db = Open();
            return db.ExecuteScalar<int>("SELECT count(*) FROM djmdCue WHERE ContentID=? AND Kind=1 AND InMsec=1000", Id);
        }

        private int Fetches() => http.Requests.Count(r => r.Uri.AbsolutePath.StartsWith("/api/v1/sync/tracks/"));
        private JObject Report(int index) => JObject.Parse(reports[index]);

        // Revision RA failed once and was acknowledged: nothing is pending, the feed is empty.
        private void FailOnce()
        {
            RefuseCues();
            changes = cursor => cursor == null ? Page("c1", Change("x", RA)) : Page("c1");
            Assert.That(Run().Processed.Single().Outcome.Status, Is.EqualTo(SyncResultStatus.Failed));
            Assert.That(Run().Processed, Is.Empty, "a failure is not replayed by itself");
            Assert.That(reports, Has.Count.EqualTo(1));
            Assert.That(Report(0).ContainsKey("retry_id"), Is.False);
        }

        [Test]
        public void RetryAppliesTheSameRevisionOnAnEmptyFeed()
        {
            FailOnce();
            AcceptCues();
            retries.Add((7, "x", RA));

            var summary = Run();
            Assert.That(summary.Processed.Single().RetryId, Is.EqualTo(7));
            Assert.That(summary.Processed.Single().Revision, Is.EqualTo(RA));
            Assert.That(summary.Pending, Is.Zero);
            Assert.That(claims, Is.EqualTo(new[] { 7L }));
            Assert.That(WrittenCues(), Is.EqualTo(1));
            Assert.That(reports, Has.Count.EqualTo(2));
            Assert.That((string)Report(1)["status"], Is.EqualTo("applied"));
            Assert.That((string)Report(1)["revision"], Is.EqualTo(RA));
            Assert.That((long)Report(1)["retry_id"], Is.EqualTo(7));

            Assert.That(Run().Processed, Is.Empty, "a closed retry is not processed again");
            Assert.That(reports, Has.Count.EqualTo(2));
        }

        [Test]
        public void RepeatedRetriesWithTheSameFailureAreDistinctOperations()
        {
            FailOnce();
            // The server refuses an operation id it already stored with another body.
            var stored = new Dictionary<string, string> { [(string)Report(0)["operation_id"]] = reports[0] };
            results = body =>
            {
                var id = (string)body["operation_id"];
                if (stored.TryGetValue(id, out var known) && !JToken.DeepEquals(JObject.Parse(known), body))
                    return Error(HttpStatusCode.Conflict, SyncApiException.OperationConflict);
                stored[id] = body.ToString();
                return FakeHttpMessageHandler.Json(HttpStatusCode.Created, "{}");
            };
            foreach (var id in new long[] { 7, 8 })
            {
                retries.Add((id, "x", RA));
                Assert.That(Run().Processed.Single().Outcome.Status, Is.EqualTo(SyncResultStatus.Failed));
            }
            Assert.That(reports.Select(r => (string)JObject.Parse(r)["reason"]).Distinct().Count(), Is.EqualTo(1));
            Assert.That(stored, Has.Count.EqualTo(3));
        }

        [Test]
        public void RetryWithALostAcknowledgementIsOnlyResent()
        {
            FailOnce();
            AcceptCues();
            retries.Add((7, "x", RA));
            results = _ => Error(HttpStatusCode.ServiceUnavailable, "down");
            Assert.That(Run().Unacknowledged, Is.EqualTo(1));
            var fetches = Fetches();

            Assert.That(Run().Processed, Is.Empty, "still listed, but already processed");
            results = _ => FakeHttpMessageHandler.Json(HttpStatusCode.OK, "{}");
            var summary = Run();
            Assert.That(summary.Processed, Is.Empty);
            Assert.That(summary.Unacknowledged, Is.Zero);
            Assert.That(claims, Is.EqualTo(new[] { 7L }));
            Assert.That(Fetches(), Is.EqualTo(fetches));
            Assert.That(reports.Skip(1).Distinct().Count(), Is.EqualTo(1), "the same body every time");
        }

        [Test]
        public void RestartBetweenTheRetryCommitAndItsJournalSaveWritesOnce()
        {
            FailOnce();
            AcceptCues();
            retries.Add((7, "x", RA));
            Assert.Throws<OperationCanceledException>(() => Run(wrap: (c, apply) =>
            {
                Assert.That(apply(c).Changed, Is.True);
                throw new OperationCanceledException("killed");
            }));
            Assert.That(reports, Has.Count.EqualTo(1));
            var bytes = File.ReadAllBytes(path);
            var backups = Backups();

            var outcome = Run().Processed.Single().Outcome;
            Assert.That(outcome.Status, Is.EqualTo(SyncResultStatus.Applied));
            Assert.That(outcome.Changed, Is.False);
            Assert.That(claims, Is.EqualTo(new[] { 7L, 7L }), "the same token claims again");
            Assert.That(File.ReadAllBytes(path), Is.EqualTo(bytes));
            Assert.That(Backups(), Is.EquivalentTo(backups));
            Assert.That((long)JObject.Parse(reports.Skip(1).Single())["retry_id"], Is.EqualTo(7));
        }

        [Test]
        public void RetryOfAPendingRevisionIsProcessedOnce()
        {
            changes = _ => Page("c1", Change("x", RA));
            retries.Add((7, "x", RA));
            Assert.That(Run().Processed.Single().RetryId, Is.EqualTo(7));
            Assert.That(claims, Is.EqualTo(new[] { 7L }));
            Assert.That((long)JObject.Parse(reports.Single())["retry_id"], Is.EqualTo(7));
        }

        [Test]
        public void ANewerPendingRevisionWinsOverARetry()
        {
            FailOnce();
            AcceptCues();
            changes = _ => Page("c2", Change("x", RB));
            retries.Add((7, "x", RA));
            var summary = Run();
            Assert.That(summary.Processed.Single().Revision, Is.EqualTo(RB));
            Assert.That(summary.Processed.Single().RetryId, Is.Null);
            Assert.That(claims, Is.Empty);
            Assert.That((string)Report(1)["revision"], Is.EqualTo(RB));
            Assert.That(Report(1).ContainsKey("retry_id"), Is.False);
        }

        [Test]
        public void AnEditDuringARetryIsAppliedByTheNextRun()
        {
            FailOnce();
            AcceptCues();
            retries.Add((7, "x", RA));
            claim = _ =>
            {
                changes = _ => Page("c2", Change("x", RB));
                return FakeHttpMessageHandler.Json(HttpStatusCode.OK, "{}");
            };
            Run();
            Assert.That((string)Report(1)["revision"], Is.EqualTo(RA), "the result names the revision really applied");
            Assert.That(Run().Processed.Single().Revision, Is.EqualTo(RB));
            Assert.That((string)Report(2)["revision"], Is.EqualTo(RB));
        }

        [TestCase(HttpStatusCode.Conflict, "retry_claimed")]
        [TestCase(HttpStatusCode.Conflict, "retry_superseded")]
        [TestCase(HttpStatusCode.Conflict, "retry_closed")]
        [TestCase(HttpStatusCode.NotFound, "retry_not_found")]
        public void ARefusedClaimLeavesTheTrackAlone(HttpStatusCode status, string code)
        {
            FailOnce();
            AcceptCues();
            var fetches = Fetches();
            var bytes = File.ReadAllBytes(path);
            retries.Add((7, "x", RA));
            claim = _ => Error(status, code);

            var summary = Run();
            Assert.That(summary.Processed, Is.Empty);
            Assert.That(summary.Pending, Is.Zero);
            Assert.That(claims, Is.EqualTo(new[] { 7L }));
            Assert.That(Fetches(), Is.EqualTo(fetches));
            Assert.That(File.ReadAllBytes(path), Is.EqualTo(bytes));
            Assert.That(reports, Has.Count.EqualTo(1));

            // The feed asks for the same revision: it goes on as an ordinary change.
            changes = _ => Page("c2", Change("x", RA));
            Assert.That(Run().Processed.Single().RetryId, Is.Null);
            Assert.That((string)Report(1)["status"], Is.EqualTo("applied"));
            Assert.That(Report(1).ContainsKey("retry_id"), Is.False);
        }

        [Test]
        public void AnUnclaimableServerErrorStopsBeforeAnyWrite()
        {
            FailOnce();
            AcceptCues();
            retries.Add((7, "x", RA));
            claim = _ => Error(HttpStatusCode.Forbidden, "agent_token_required");
            Assert.That(() => Run(), Throws.TypeOf<SyncApiException>());
            Assert.That(WrittenCues(), Is.Zero);
            Assert.That(reports, Has.Count.EqualTo(1));
        }

        [Test]
        public void RekordboxOpenLeavesTheRetryUnclaimed()
        {
            FailOnce();
            AcceptCues();
            retries.Add((7, "x", RA));
            running = true;
            var summary = Run();
            Assert.That(summary.Deferred, Is.True);
            Assert.That(summary.Pending, Is.EqualTo(1));
            Assert.That(claims, Is.Empty);
            Assert.That(reports, Has.Count.EqualTo(1));

            running = false;
            Assert.That(Run().Pending, Is.Zero);
            Assert.That(claims, Is.EqualTo(new[] { 7L }));
            Assert.That((string)Report(1)["status"], Is.EqualTo("applied"));
        }

        [Test]
        public void AFailedRetryRollsBackAndKeepsUserData()
        {
            Sql("CREATE TABLE IF NOT EXISTS djmdSongPlaylist (ID VARCHAR PRIMARY KEY, PlaylistID VARCHAR, ContentID VARCHAR, TrackNo INTEGER)");
            Sql("INSERT INTO djmdSongPlaylist (ID, PlaylistID, ContentID, TrackNo) VALUES ('mine', 'p', ?, 1)", Id);
            using (var db = Open())
                db.Insert(new Cue { ID = "manual", ContentID = Id, Kind = 2, InMsec = 40000, Comment = "mine" });
            bool HasHouse()
            {
                using var db = Open();
                return new RekordboxWorkflowRepository(db).GetAssignedTagNames(Id, WorkflowTaxonomy.LoadDefault().Categories.Genres).Contains("House");
            }
            void UserDataIsKept()
            {
                using var db = Open();
                Assert.That(db.ExecuteScalar<int>("SELECT count(*) FROM djmdSongPlaylist WHERE ID='mine' AND ContentID=?", Id), Is.EqualTo(1));
                Assert.That(db.Get<Cue>("manual").InMsec, Is.EqualTo(40000));
                Assert.That(db.Get<Cue>("manual").Comment, Is.EqualTo("mine"));
            }
            FailOnce();
            retries.Add((7, "x", RA));
            Assert.That(Run().Processed.Single().Outcome.Reason, Is.EqualTo(SyncReasons.DatabaseWriteFailed));
            Assert.That(HasHouse(), Is.False, "genres of the same track are rolled back");
            UserDataIsKept();

            AcceptCues();
            retries.Add((8, "x", RA));
            Assert.That(Run().Processed.Single().Outcome.Status, Is.EqualTo(SyncResultStatus.Applied));
            Assert.That(HasHouse(), Is.True);
            Assert.That(WrittenCues(), Is.EqualTo(1));
            UserDataIsKept();
        }

        [Test]
        public void ARetryBlockedByAManualCueStaysQueuedLocally()
        {
            FailOnce();
            AcceptCues();
            using (var db = Open())
                db.Insert(new Cue { ID = "manual", ContentID = Id, Kind = 1, InMsec = 40000 });
            retries.Add((7, "x", RA));
            var summary = Run();
            Assert.That(summary.Incomplete, Is.EqualTo(1));
            Assert.That(summary.Pending, Is.Zero);
            Assert.That((string)Report(1)["status"], Is.EqualTo("failed"));
            Assert.That((long)Report(1)["retry_id"], Is.EqualTo(7));

            // The report closed the retry; the journal alone finishes the track once the slot is free.
            Sql("DELETE FROM djmdCue WHERE ID='manual'");
            Assert.That(Run().Processed.Single().Outcome.Status, Is.EqualTo(SyncResultStatus.Applied));
            Assert.That(claims, Is.EqualTo(new[] { 7L }));
            Assert.That(WrittenCues(), Is.EqualTo(1));
        }

        [Test]
        public void DryRunPlansARetryWithoutClaimingOrWriting()
        {
            FailOnce();
            AcceptCues();
            retries.Add((7, "x", RA));
            var bytes = File.ReadAllBytes(path);
            var backups = Backups();
            var files = Directory.GetFiles(StateDir).ToDictionary(f => f, File.ReadAllText);
            var posts = http.Requests.Count(r => r.Method == HttpMethod.Post);
            config.DryRun = true;

            var planned = Run().Processed.Single();
            Assert.That(planned.RetryId, Is.EqualTo(7));
            Assert.That(planned.Outcome.Changed, Is.True);
            Assert.That(http.Requests.Count(r => r.Method == HttpMethod.Post), Is.EqualTo(posts));
            Assert.That(File.ReadAllBytes(path), Is.EqualTo(bytes));
            Assert.That(Backups(), Is.EquivalentTo(backups));
            Assert.That(Directory.GetFiles(StateDir).ToDictionary(f => f, File.ReadAllText), Is.EquivalentTo(files));
        }

        [TestCase(true)]
        [TestCase(false)]
        public void WithoutARetryListNormalChangesStillApply(bool olderServer)
        {
            changes = _ => Page("c1", Change("x", RA));
            retries = null;
            if (!olderServer)
                http.Fallback = request => request.RequestUri.AbsolutePath == "/api/v1/sync/retries"
                    ? Error(HttpStatusCode.ServiceUnavailable, "down") : Route(request);
            Assert.That(Run().Processed.Single().Outcome.Status, Is.EqualTo(SyncResultStatus.Applied));
            Assert.That(reports, Has.Count.EqualTo(1));
        }

        [TestCase(HttpStatusCode.NotFound, "retry_not_found")]
        [TestCase((HttpStatusCode)422, "retry_mismatch")]
        public void AResultWhoseRetryIsUnknownIsSentWithoutIt(HttpStatusCode status, string code)
        {
            FailOnce();
            AcceptCues();
            retries.Add((7, "x", RA));
            results = body => body.ContainsKey("retry_id")
                ? Error(status, code) : FakeHttpMessageHandler.Json(HttpStatusCode.Created, "{}");
            Assert.That(Run().Unacknowledged, Is.Zero);
            Assert.That(reports, Has.Count.EqualTo(3));
            Assert.That((string)Report(2)["status"], Is.EqualTo("applied"));
            Assert.That(Report(2).ContainsKey("retry_id"), Is.False);
        }

        [Test]
        public void EveryPageOfRetriesIsRead()
        {
            retries.AddRange(new[] { (3L, "a", RA), (5L, "b", RA), (9L, "x", RA) });
            tracks = (id, revision) => id == "x" ? Track(revision) : Error(HttpStatusCode.NotFound, "track_not_found");
            var summary = Run(pageSize: 2);
            Assert.That(claims, Is.EqualTo(new[] { 3L, 5L, 9L }));
            Assert.That(summary.Processed.Single().RetryId, Is.EqualTo(9));
            Assert.That(summary.Pending, Is.EqualTo(2), "retries that could not be processed stay open");
        }
    }
}
