using CueGen.Sync;
using CueGen.Workflow;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using SQLite;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Xml.Linq;

namespace CueGen.Test
{
    /// <summary>
    /// --audio-dir runs against a fake server, a copied fixture database and a temporary audio folder.
    /// Every Run() is a fresh process, as in <see cref="SyncApplyServiceTests"/>.
    /// </summary>
    public class SyncAudioDirTests
    {
        private const string Id = "21372204";
        private const string Isrc = "USABC1234567";
        private const string AbcSha256 = "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad";
        private const string FileName = "Some Artist - Some Title [ba7816bf8f01].mp3";
        private static readonly string RA = new string('a', 40), RB = new string('b', 40);
        private static readonly byte[] Abc = Encoding.ASCII.GetBytes("abc");

        private string dir, path, statePath, audioDir;
        private Config config;
        private FakeHttpMessageHandler http;
        private Dictionary<string, string> feed;
        private int cursor;
        private JObject track;
        private JObject audioInfo;
        private Func<HttpRequestMessage, HttpResponseMessage> audio;
        private Func<HttpResponseMessage> manifest;
        private Func<string, long?> freeSpace;
        private readonly List<JObject> reports = new List<JObject>();
        private readonly List<JObject> heartbeats = new List<JObject>();
        // The open retry of track x at revision RA, if any.
        private long? retry;
        private int claims;
        private bool reportsDown;

        private string FilePath => Path.Combine(audioDir, FileName);
        private SQLiteConnection Open() => new(new Generator(config).ConnectionString);
        private string[] Backups() => Directory.GetFiles(dir, "*.sync-backup.*");
        private string[] AudioRequests() => http.Requests.Where(r => r.Uri.AbsolutePath.StartsWith("/api/v1/audio/"))
            .Select(r => r.Uri.AbsolutePath).ToArray();

        [SetUp]
        public void Setup()
        {
            dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString())).FullName;
            path = Path.Combine(dir, "master.db");
            statePath = Path.Combine(dir, "state", "sync-state.json");
            audioDir = Path.Combine(dir, "music");
            File.Copy(Path.Combine(TestContext.CurrentContext.TestDirectory, "test.db"), path);
            LocalUsnFixture.AddCounter(path);
            config = new Config { DatabasePath = path, UseSqlCipher = false };
            using (var db = Open())
            {
                db.CreateTable<Genre>();
                db.CreateTable<Artist>();
                db.Execute("UPDATE djmdContent SET GenreID=NULL WHERE ID=?", Id);
            }
            cursor = 0;
            reports.Clear();
            heartbeats.Clear();
            retry = null;
            claims = 0;
            reportsDown = false;
            feed = new Dictionary<string, string> { ["x"] = RA };
            track = JObject.Parse("{schema_version:2,id:'x',isrc:'" + Isrc + "',metadata:{title:'Some Title',artist:'Some Artist'},audio:{sha256:'"
                + AbcSha256 + "'},genres:['House'],hot_cues:[{slot:'A',position_ms:1000}],"
                + "phrases:[{id:'p1',type:'intro',start_ms:1000,end_ms:9000}]}");
            audioInfo = JObject.Parse("{sha256:'" + AbcSha256 + "',size_bytes:3,content_type:'audio/mpeg',available:true}");
            audio = FakeHttpMessageHandler.RangedFile(Abc, AbcSha256);
            manifest = () => FakeHttpMessageHandler.Json(HttpStatusCode.OK, "{\"sha256\":\"" + AbcSha256
                + "\",\"size_bytes\":3,\"content_type\":\"audio/mpeg\",\"url\":\"/api/v1/audio/" + AbcSha256 + "\"}");
            freeSpace = _ => null;
            http = new FakeHttpMessageHandler { Fallback = Route };
        }

        [TearDown]
        public void Cleanup() => Directory.Delete(dir, true);

        // The feed is consumed by one pass: a run with a cursor sees nothing new.
        private HttpResponseMessage Route(HttpRequestMessage request)
        {
            var route = request.RequestUri.AbsolutePath;
            if (route == "/api/v1/sync/changes")
            {
                var items = request.RequestUri.Query.Contains("cursor=") ? new Dictionary<string, string>() : feed;
                return FakeHttpMessageHandler.Json(HttpStatusCode.OK, new JObject
                {
                    ["changes"] = new JArray(items.Select(i => new JObject { ["track_id"] = i.Key, ["change"] = "upsert", ["revision"] = i.Value })),
                    ["since"] = null,
                    ["until"] = "u",
                    ["has_more"] = false,
                    ["next_cursor"] = "c" + ++cursor
                }.ToString());
            }
            if (route.StartsWith("/api/v1/sync/tracks/"))
            {
                var id = route.Substring("/api/v1/sync/tracks/".Length);
                return FakeHttpMessageHandler.Json(HttpStatusCode.OK,
                    new JObject { ["revision"] = feed.TryGetValue(id, out var revision) ? revision : RA, ["track"] = track, ["audio"] = audioInfo }.ToString());
            }
            if (route == "/api/v1/sync/heartbeat")
            {
                lock (heartbeats)
                    heartbeats.Add(JObject.Parse(request.Content.ReadAsStringAsync().GetAwaiter().GetResult()));
                return FakeHttpMessageHandler.Json(HttpStatusCode.OK, "{\"agent\":{\"online\":true}}");
            }
            if (route == "/api/v1/sync/results")
            {
                if (reportsDown)
                    return FakeHttpMessageHandler.Json(HttpStatusCode.ServiceUnavailable, "{}");
                reports.Add(JObject.Parse(request.Content.ReadAsStringAsync().GetAwaiter().GetResult()));
                if ((long?)reports.Last()["retry_id"] == retry)
                    retry = null;
                return FakeHttpMessageHandler.Json(HttpStatusCode.Created, "{}");
            }
            if (route == "/api/v1/sync/retries")
                return FakeHttpMessageHandler.Json(HttpStatusCode.OK, new JObject
                {
                    ["retries"] = retry == null ? new JArray() : new JArray(new JObject { ["id"] = retry, ["track_id"] = "x", ["revision"] = RA, ["state"] = "queued" })
                }.ToString());
            if (route == "/api/v1/sync/retries/" + retry + "/claim")
            {
                claims++;
                return FakeHttpMessageHandler.Json(HttpStatusCode.OK, "{}");
            }
            if (route == "/api/v1/audio/" + AbcSha256 + "/manifest")
                return manifest();
            if (route == "/api/v1/audio/" + AbcSha256)
                return audio(request);
            throw new InvalidOperationException("Unexpected request " + request.RequestUri);
        }

        private SyncRunSummary Run(bool download = true)
        {
            var client = SyncClientTests.Client(http);
            client.FreeSpace = freeSpace;
            var serverUrl = SyncClientTests.Options().ServerUrl;
            var guard = new SyncWriteGuard(path, isRunning: () => false, dryRun: config.DryRun);
            var store = download ? new SyncAudioStore(client, audioDir, config.DryRun) : null;
            var applier = new SyncTrackApplier(new WorkflowImportService(config), guard, store,
                waiting: store == null ? null : new SyncWaitingCheck(config, null, audioDir, null));
            using var journal = new SyncJournal(statePath, path, serverUrl, config.DryRun);
            return new SyncApplyService(client, new SyncStateStore(statePath, serverUrl), journal,
                (c, beforeFetch, known) => applier.Apply(c, () =>
                {
                    beforeFetch();
                    return client.GetTrack(c.TrackId, c.Revision);
                }, known), audioDir: store?.Directory).Run();
        }

        private string XmlPath => Path.Combine(audioDir, SyncImportXml.FileName);
        private int Tracks() => XDocument.Load(XmlPath).Descendants("TRACK").Count();

        private SyncApplyReport RunCommand(bool rekordboxRunning = false, WorkflowTaxonomy taxonomy = null)
        {
            var options = SyncClientOptions.Load(name => name switch
            {
                SyncClientOptions.ServerUrlVariable => "http://server.test:8000",
                SyncClientOptions.TokenVariable => "rbt_test",
                SyncClientOptions.StatePathVariable => statePath,
                _ => null
            });
            return SyncApply.Run(config, options, 5, taxonomy,
                new HttpClient(http), () => rekordboxRunning, audioDir);
        }

        [Test]
        [Platform("Linux")]
        public void ARunThatFailsBuildingItsReportNeverClaimsToBeIdle()
        {
            // A NUL in the mapping target makes the import list throw, after every track was handled.
            config.PathMap = WorkflowPathMap.Parse("Z:=/\0", "test");

            Assert.That(() => RunCommand(), Throws.ArgumentException);

            Assert.That(States().First(), Is.EqualTo("syncing"));
            Assert.That(States().Last(), Is.EqualTo("error"));
            Assert.That(States(), Has.None.EqualTo("idle"));
        }

        private string[] States()
        {
            lock (heartbeats)
                return heartbeats.Select(h => (string)h["state"]).ToArray();
        }

        private bool WaitForHeartbeat(Func<JObject, bool> match) => SpinWait.SpinUntil(() =>
        {
            lock (heartbeats)
                return heartbeats.Any(match);
        }, TimeSpan.FromSeconds(10));

        [Test]
        [Platform("Linux")]
        public void TheRunSaysWhichTrackItIsDownloadingWhileItDoes()
        {
            config.PathMap = WorkflowPathMap.Parse("Z:=/", "test");
            var transfer = audio;
            var seen = false;
            audio = request =>
            {
                seen = WaitForHeartbeat(h => h["activity"] != null);
                return transfer(request);
            };

            RunCommand();

            Assert.That(seen, Is.True, "reported during the transfer, not after it");
            var activity = heartbeats.First(h => h["activity"] != null)["activity"];
            Assert.That(activity.ToString(Newtonsoft.Json.Formatting.None),
                Is.EqualTo("{\"step\":\"downloading_audio\",\"track_id\":\"x\",\"revision\":\"" + RA + "\"}"));
            Assert.That(States().Last(), Is.EqualTo("idle"));
            Assert.That(heartbeats.Last()["activity"], Is.Null, "a finished run downloads nothing");

            heartbeats.Clear();
            File.Delete(statePath);
            RunCommand();
            Assert.That(heartbeats.Select(h => h["activity"]), Is.All.Null, "a file already in the folder is not downloaded again");
        }

        [Test]
        public void AFailedDownloadEndsItsActivity()
        {
            var reported = new List<string>();
            var client = SyncClientTests.Client(http);
            audio = _ => throw new IOException("disk");
            var outcome = new SyncAudioStore(client, audioDir, false, a => reported.Add(a?.Step))
                .Obtain("x", RA, client.GetTrack("x", RA));

            Assert.That(outcome.Status, Is.EqualTo(SyncResultStatus.Failed));
            Assert.That(reported, Is.EqualTo(new[] { "downloading_audio", null }));
        }

        [Test]
        [Platform("Linux")]
        public void ListsTheTrackForRekordboxUntilItIsImported()
        {
            config.PathMap = WorkflowPathMap.Parse("Z:=/", "test");
            var database = File.ReadAllBytes(path);
            Assert.That(RunCommand().ImportXmlPath, Is.EqualTo(XmlPath));
            var entry = XDocument.Load(XmlPath).Descendants("TRACK").Single();
            Assert.That((string)entry.Attribute("Name"), Is.EqualTo("Some Title"));
            Assert.That((string)entry.Attribute("Artist"), Is.EqualTo("Some Artist"));
            Assert.That(File.ReadAllBytes(path), Is.EqualTo(database), "offering a track never writes to Rekordbox");

            int Rows()
            {
                using var db = Open();
                return db.ExecuteScalar<int>("SELECT count(*) FROM djmdContent");
            }
            var rows = Rows();
            // Rekordbox stores the drive path of the Location it was given.
            Import(Uri.UnescapeDataString(((string)entry.Attribute("Location")).Substring("file://localhost/".Length)), null);

            var applied = RunCommand();
            Assert.That(Outcome(applied.Summary).Status, Is.EqualTo(SyncResultStatus.Applied));
            Assert.That(HasHouse(), Is.True);
            Assert.That(HotCues(), Is.EqualTo(1));
            Assert.That(Rows(), Is.EqualTo(rows));
            Assert.That(Tracks(), Is.Zero, "an imported track is no longer offered");
        }

        [Test]
        [Platform("Linux")]
        public void DeferredAndDryRunsKeepTheList()
        {
            config.PathMap = WorkflowPathMap.Parse("Z:=/", "test");
            RunCommand();
            var listed = File.ReadAllBytes(XmlPath);

            var deferred = RunCommand(rekordboxRunning: true);
            Assert.That(deferred.Summary.Deferred, Is.True);
            Assert.That(deferred.ImportXmlPath, Is.Null);
            Assert.That(File.ReadAllBytes(XmlPath), Is.EqualTo(listed));

            Import(FilePath, Isrc);
            config.DryRun = true;
            Assert.That(RunCommand().ImportXmlPath, Is.Null);
            Assert.That(File.ReadAllBytes(XmlPath), Is.EqualTo(listed));
        }

        [Test]
        [Platform("Linux")]
        public void UnwritableListDoesNotFailTheRun()
        {
            config.PathMap = WorkflowPathMap.Parse("Z:=/", "test");
            Directory.CreateDirectory(XmlPath);
            var report = RunCommand();
            Assert.That(report.Summary.ReadyToImport, Is.EqualTo(1));
            Assert.That(report.Summary.Unacknowledged, Is.Zero);
            Assert.That(report.ImportXmlPath, Is.Null);
            Assert.That(Directory.GetFiles(audioDir), Is.EqualTo(new[] { FilePath }), "no temporary file is left");
        }

        [Test]
        public void AFailedDownloadClosesTheRequestedRetryAndTheJournalFinishesIt()
        {
            feed.Clear();
            retry = 7;
            var works = audio;
            audio = _ => FakeHttpMessageHandler.Json(HttpStatusCode.ServiceUnavailable, "{}");
            var unfinished = Run();
            Assert.That(unfinished.Retry, Is.EqualTo(1));
            Assert.That(unfinished.Pending, Is.EqualTo(1));
            Assert.That((long)reports.Single()["retry_id"], Is.EqualTo(7));
            Assert.That((string)reports.Single()["status"], Is.EqualTo("failed"));
            Assert.That(retry, Is.Null);

            audio = works;
            var ready = Run();
            Assert.That(ready.ReadyToImport, Is.EqualTo(1));
            Assert.That(ready.Pending, Is.Zero);
            Assert.That((string)reports.Last()["status"], Is.EqualTo("skipped"));
            Assert.That((long?)reports.Last()["retry_id"], Is.Null);
            Assert.That(claims, Is.EqualTo(1));

            // The report closed the retry; the journal alone applies the track after its manual import.
            Import(FilePath, Isrc);
            Assert.That(Outcome(Run()).Status, Is.EqualTo(SyncResultStatus.Applied));
            Assert.That(HasHouse(), Is.True);
            Assert.That(claims, Is.EqualTo(1));
        }

        [Test]
        public void AnUnsentFailureIsReportedBeforeTheLaterSuccess()
        {
            var works = audio;
            audio = _ => FakeHttpMessageHandler.Json(HttpStatusCode.ServiceUnavailable, "{}");
            reportsDown = true;
            Assert.That(Run().Unacknowledged, Is.EqualTo(1));

            audio = works;
            reportsDown = false;
            Assert.That(Run().ReadyToImport, Is.EqualTo(1));
            Assert.That(reports.Select(r => (string)r["reason"]), Is.EqualTo(new[] { SyncReasons.AudioDownloadFailed, SyncReasons.AudioReady }));
        }

        [Test]
        public void TheSameFailureOnTwoRunsKeepsItsOperationId()
        {
            audio = _ => FakeHttpMessageHandler.Json(HttpStatusCode.ServiceUnavailable, "{}");
            AssertRetry(Run(), SyncReasons.AudioDownloadFailed);
            AssertRetry(Run(), SyncReasons.AudioDownloadFailed);
            Assert.That(reports.Count, Is.EqualTo(2));
            Assert.That((string)reports[1]["operation_id"], Is.EqualTo((string)reports[0]["operation_id"]));
        }

        [Test]
        public void AnUnwritableAudioFolderIsNotReportedAsADownloadFailure()
        {
            // A directory where the partial file belongs makes the local write fail, whatever the user's rights.
            Directory.CreateDirectory(FilePath + ".part");
            AssertRetry(Run(), SyncReasons.AudioFolderUnavailable);
            Assert.That(AudioRequests().Count(r => r.EndsWith(AbcSha256)), Is.LessThanOrEqualTo(1), "a local error is not retried");
        }

        // What Rekordbox does when the user drops the file in it.
        private void Import(string folderPath, string isrc)
        {
            using var db = Open();
            db.Execute("UPDATE djmdContent SET FolderPath=?, ISRC=? WHERE ID=?", folderPath, isrc, Id);
        }

        private bool HasHouse()
        {
            using var db = Open();
            return new RekordboxWorkflowRepository(db).GetAssignedTagNames(Id, WorkflowTaxonomy.LoadDefault().Categories.Genres).Contains("House");
        }

        private int HotCues()
        {
            using var db = Open();
            return db.ExecuteScalar<int>("SELECT count(*) FROM djmdCue WHERE ContentID=? AND Kind=1 AND InMsec=1000", Id);
        }

        private static SyncTrackOutcome Outcome(SyncRunSummary summary) => summary.Processed.Single().Outcome;

        private void AssertRetry(SyncRunSummary summary, string reason)
        {
            Assert.That(Outcome(summary).Audio, Is.EqualTo(SyncAudioState.Retry));
            Assert.That(Outcome(summary).Reason, Is.EqualTo(reason));
            Assert.That(summary.Retry, Is.EqualTo(1));
            Assert.That(summary.Pending, Is.EqualTo(1));
            Assert.That((string)reports.Last()["status"], Is.EqualTo("failed"));
            Assert.That((string)reports.Last()["reason"], Is.EqualTo(reason), "fixed text, without any path or exception detail");
        }

        private int[] RequestCounts() => new[] { "heartbeat", "changes", "retries", "tracks/", "results" }
            .Select(route => http.Requests.Count(r => r.Uri.AbsolutePath.StartsWith("/api/v1/sync/" + route))).ToArray();

        // Same size and time, other bytes: whoever still reads the file notices.
        private static void ScrambleUnnoticed(string file)
        {
            var time = File.GetLastWriteTimeUtc(file);
            File.WriteAllBytes(file, new byte[new FileInfo(file).Length]);
            File.SetLastWriteTimeUtc(file, time);
        }

        [Platform("Linux,Win")]
        [TestCase(1)]
        [TestCase(4)]
        public void AnUnchangedPassCostsTheSameWhateverWaits(int waiting)
        {
            foreach (var id in new[] { "y", "z", "w" }.Take(waiting - 1))
                feed[id] = RB;
            Assert.That(RunCommand().Summary.ReadyToImport, Is.EqualTo(waiting));

            http.Requests.Clear();
            var second = RunCommand().Summary;
            Assert.That(second.ReadyToImport, Is.EqualTo(waiting));
            Assert.That(second.Pending, Is.Zero);
            Assert.That(RequestCounts(), Is.EqualTo(new[] { 2, 1, 1, 0, 0 }), "heartbeats, changes, retries, tracks, results");
            Assert.That(http.Requests.Count, Is.EqualTo(4));

            ScrambleUnnoticed(FilePath);
            Assert.That(RunCommand().Summary.ReadyToImport, Is.EqualTo(waiting), "audio contents are not read");
        }

        [Test]
        public void DownloadsThenAppliesAfterTheManualImportWithoutANewRevision()
        {
            var database = File.ReadAllBytes(path);
            var ready = Run();

            Assert.That(File.ReadAllBytes(FilePath), Is.EqualTo(Abc));
            Assert.That(Directory.GetFileSystemEntries(audioDir), Is.EqualTo(new[] { FilePath }));
            Assert.That(Outcome(ready).Audio, Is.EqualTo(SyncAudioState.Ready));
            Assert.That(Outcome(ready).AudioPath, Is.EqualTo(FilePath));
            Assert.That(ready.ReadyToImport, Is.EqualTo(1));
            Assert.That(ready.Pending, Is.Zero);
            Assert.That((string)reports.Single()["status"], Is.EqualTo("skipped"));
            Assert.That((string)reports.Single()["reason"], Is.EqualTo(SyncReasons.AudioReady));
            Assert.That(File.ReadAllBytes(path), Is.EqualTo(database), "a download never writes to Rekordbox");
            Assert.That(Backups(), Is.Empty);

            // Still waiting: no second report, no second download.
            Assert.That(Run().ReadyToImport, Is.EqualTo(1));
            Assert.That(AudioRequests().Length, Is.EqualTo(2), "one manifest and one file");
            Assert.That(reports.Count, Is.EqualTo(1));

            Import(FilePath, Isrc);
            var applied = Run();
            Assert.That(Outcome(applied).Status, Is.EqualTo(SyncResultStatus.Applied));
            Assert.That(Outcome(applied).Changed, Is.True);
            Assert.That(HasHouse(), Is.True);
            Assert.That(HotCues(), Is.EqualTo(1));
            Assert.That((string)reports.Last()["status"], Is.EqualTo("applied"));

            Assert.That(Run().Processed, Is.Empty);
            Assert.That(Backups().Length, Is.EqualTo(1));
            Assert.That(HotCues(), Is.EqualTo(1));
        }

        private string JournalPath => Directory.GetFiles(dir, "*.journal.json", SearchOption.AllDirectories).Single();

        private void EditJournal(Action<JObject> edit)
        {
            var journal = JsonConvert.DeserializeObject<JObject>(File.ReadAllText(JournalPath),
                new JsonSerializerSettings { DateParseHandling = DateParseHandling.None });
            edit(journal);
            File.WriteAllText(JournalPath, journal.ToString());
        }

        private int TrackRequests() => http.Requests.Count(r => r.Uri.AbsolutePath.StartsWith("/api/v1/sync/tracks/"));

        [Test]
        public void ARekordboxImportBetweenUnchangedPassesIsAppliedByTheNextOne()
        {
            RunCommand();
            if (OperatingSystem.IsLinux() || OperatingSystem.IsWindows())
                Assert.That(RunCommand().Summary.Unchanged, Is.EqualTo(1));

            Import(FilePath, Isrc);

            Assert.That(Outcome(RunCommand().Summary).Status, Is.EqualTo(SyncResultStatus.Applied));
            Assert.That(HasHouse(), Is.True);
            Assert.That(File.ReadAllText(JournalPath), Does.Not.Contain("waiting"));
        }

        [Test]
        public void ReplacementDatabaseWithMatchingSizeAndMtimeIsRechecked()
        {
            Assert.That(RunCommand().Summary.ReadyToImport, Is.EqualTo(1));
            var original = new FileInfo(path);
            var replacement = path + ".replacement";
            File.Copy(path, replacement);
            using (var db = new SQLiteConnection(new Generator(new Config
            {
                DatabasePath = replacement, UseSqlCipher = false
            }).ConnectionString))
                db.Execute("UPDATE djmdContent SET FolderPath=?, ISRC=? WHERE ID=?", FilePath, Isrc, Id);
            File.SetLastWriteTimeUtc(replacement, original.LastWriteTimeUtc);
            Assert.That(new FileInfo(replacement).Length, Is.EqualTo(original.Length));
            Assert.That(File.GetLastWriteTimeUtc(replacement), Is.EqualTo(original.LastWriteTimeUtc));
            File.Move(replacement, path, overwrite: true);

            var summary = RunCommand().Summary;
            Assert.That(summary.ReadyToImport, Is.Zero);
            Assert.That(Outcome(summary).Status, Is.EqualTo(SyncResultStatus.Applied));
            Assert.That(HasHouse(), Is.True);
        }

        [Test]
        public void AnImportMadeWhileRekordboxWasOpenIsAppliedOnceItCloses()
        {
            RunCommand();
            Import(FilePath, Isrc);

            var open = RunCommand(rekordboxRunning: true);
            Assert.That(open.Summary.Deferred, Is.True, "an unchanged track must not hide an open Rekordbox");
            Assert.That(open.NothingNew, Is.False);
            Assert.That((string)heartbeats.Last()["state"], Is.EqualTo("waiting_rekordbox"));

            Assert.That(Outcome(RunCommand().Summary).Status, Is.EqualTo(SyncResultStatus.Applied));
        }

        [Test]
        public void ANewRevisionIsProcessedAtOnce()
        {
            RunCommand();
            feed["x"] = new string('b', RA.Length);
            EditJournal(j => j["cursor"] = "elsewhere"); // the fake feed only answers a snapshot

            Assert.That(RunCommand().Summary.Unchanged, Is.Zero);
            Assert.That(TrackRequests(), Is.EqualTo(2));
            Assert.That((string)reports.Last()["revision"], Is.EqualTo(feed["x"]));
        }

        [Test]
        public void ARequestedRetryOfAnUnchangedTrackIsClaimedAndReported()
        {
            RunCommand();
            retry = 7;

            Assert.That(RunCommand().Summary.Unchanged, Is.Zero);
            Assert.That(claims, Is.EqualTo(1));
            Assert.That((long)reports.Last()["retry_id"], Is.EqualTo(7));

            // The next full check does not report the ready track again.
            var sent = reports.Count;
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(-5));
            Assert.That(RunCommand().Summary.Unchanged, Is.Zero);
            Assert.That(reports.Count, Is.EqualTo(sent));
        }

        [Platform("Linux,Win")]
        [TestCase("database")]
        [TestCase("audio time")]
        [TestCase("path map")]
        [TestCase("genre option")]
        [TestCase("taxonomy")]
        [TestCase("old check")]
        [TestCase("check in the future")]
        [TestCase("no saved check")]
        public void AnythingTheAnswerDependsOnCausesOneFullCheck(string cause)
        {
            WorkflowTaxonomy taxonomy = null;
            RunCommand();
            Assert.That(RunCommand().Summary.Unchanged, Is.EqualTo(1));
            switch (cause)
            {
                case "database": File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(-5)); break;
                case "audio time": File.SetLastWriteTimeUtc(FilePath, DateTime.UtcNow.AddMinutes(-5)); break;
                case "path map": config.PathMap = WorkflowPathMap.Parse("Y:=/;Z:=" + dir, "test"); break;
                case "genre option": config.WriteGenreColumn = !config.WriteGenreColumn; break;
                case "taxonomy": taxonomy = WorkflowTaxonomy.LoadDefault(); break;
                case "old check": EditJournal(j => j["waiting"][0]["checked_at"] = DateTime.UtcNow.AddMinutes(-61).ToString("o")); break;
                case "check in the future": EditJournal(j => j["waiting"][0]["checked_at"] = DateTime.UtcNow.AddDays(1).ToString("o")); break;
                case "no saved check": EditJournal(j => j.Remove("waiting")); break;
            }

            Assert.That(RunCommand(taxonomy: taxonomy).Summary.Unchanged, Is.Zero, cause);
            Assert.That(TrackRequests(), Is.EqualTo(2), cause);
            Assert.That(RunCommand(taxonomy: taxonomy).Summary.Unchanged, Is.EqualTo(1), "back to cheap passes");
        }

        [Test]
        public void ADeletedAudioFileIsDownloadedAgain()
        {
            RunCommand();
            File.Delete(FilePath);

            Assert.That(RunCommand().Summary.ReadyToImport, Is.EqualTo(1));
            Assert.That(File.ReadAllBytes(FilePath), Is.EqualTo(Abc));
        }

        [Test]
        [Platform("Linux")]
        public void ALinkedDatabaseIsAlwaysCheckedInFull()
        {
            // A link keeps its own time when Rekordbox writes to its target.
            var target = path + ".target";
            File.Move(path, target);
            File.CreateSymbolicLink(path, target);
            Run();
            Assert.That(Run().Unchanged, Is.Zero);
            Assert.That(TrackRequests(), Is.EqualTo(2));
            Assert.That(reports, Has.Count.EqualTo(1), "a full check does not duplicate the confirmed report");
        }

        [Test]
        public void AnUnacknowledgedReportIsSentAgainByAnUnchangedPass()
        {
            reportsDown = true;
            Assert.That(RunCommand().Summary.Unacknowledged, Is.EqualTo(1));
            var waiting = RunCommand();
            Assert.That(waiting.Summary.Unchanged, Is.EqualTo(OperatingSystem.IsLinux() || OperatingSystem.IsWindows() ? 1 : 0));
            Assert.That(waiting.Summary.Unacknowledged, Is.EqualTo(1));
            Assert.That(waiting.NothingNew, Is.False);

            reportsDown = false;
            Assert.That(RunCommand().Summary.Unacknowledged, Is.Zero);
            Assert.That((string)reports.Single()["reason"], Is.EqualTo(SyncReasons.AudioReady));
        }

        [Test]
        public void AnUnchangedPassStillWritesTheImportList()
        {
            config.PathMap = WorkflowPathMap.Parse("Z:=/", "test");
            RunCommand();
            var listed = File.ReadAllBytes(XmlPath);
            File.Delete(XmlPath);

            var report = RunCommand();
            Assert.That(report.NothingNew, Is.EqualTo(OperatingSystem.IsLinux() || OperatingSystem.IsWindows()));
            Assert.That(report.ImportXmlPath, Is.EqualTo(XmlPath));
            Assert.That(File.ReadAllBytes(XmlPath), Is.EqualTo(listed));
        }

        [Test]
        public void ADryRunChecksAWaitingTrackInFull()
        {
            RunCommand();
            var journal = File.ReadAllBytes(JournalPath);
            config.DryRun = true;

            var planned = RunCommand();
            Assert.That(planned.Summary.Unchanged, Is.Zero);
            Assert.That(TrackRequests(), Is.EqualTo(2));
            Assert.That(File.ReadAllBytes(JournalPath), Is.EqualTo(journal));
        }

        [Test]
        public void UntaggedImportIsRecognisedByItsMappedPath()
        {
            Run();
            config.PathMap = WorkflowPathMap.Parse("Z:=" + dir, "test");
            Import("Z:/music/" + FileName, null);

            Assert.That(Outcome(Run()).Status, Is.EqualTo(SyncResultStatus.Applied));
            Assert.That(HasHouse(), Is.True);
        }

        [Test]
        public void WithoutTheOptionNothingIsDownloadedAndTurningItOnLaterReconsidersTheTrack()
        {
            var off = Run(download: false);
            Assert.That(Outcome(off).Reason, Is.EqualTo(SyncReasons.NoUniqueLocalTrack));
            Assert.That(AudioRequests(), Is.Empty);
            Assert.That(Directory.Exists(audioDir), Is.False);
            var journal = Directory.GetFiles(Path.GetDirectoryName(statePath), "*.journal.json").Single();
            Assert.That(File.ReadAllText(journal), Does.Not.Contain("audio_dir"), "same journal as before the option existed");

            Assert.That(Run().ReadyToImport, Is.EqualTo(1));
            Assert.That(File.Exists(FilePath), Is.True);
        }

        [Test]
        public void InterruptedDownloadResumesUnderItsFirstNameEvenWhenTheTitleChanges()
        {
            Directory.CreateDirectory(audioDir);
            File.WriteAllText(FilePath + ".part", "ab");
            track["metadata"]["title"] = "Renamed";

            Assert.That(Outcome(Run()).AudioPath, Is.EqualTo(FilePath));
            Assert.That(http.Requests.Single(r => r.Uri.AbsolutePath.EndsWith(AbcSha256)).Range, Is.EqualTo("bytes=2-"));
            Assert.That(Directory.GetFiles(audioDir), Is.EqualTo(new[] { FilePath }));

            track["metadata"]["title"] = "Renamed again";
            Assert.That(Outcome(Run()).AudioPath, Is.EqualTo(FilePath));
            Assert.That(AudioRequests().Length, Is.EqualTo(2));
        }

        [Test]
        public void DifferentExistingFileIsNeverOverwritten()
        {
            Directory.CreateDirectory(audioDir);
            File.WriteAllText(FilePath, "mine");

            AssertRetry(Run(), SyncReasons.AudioConflict);
            Assert.That(File.ReadAllText(FilePath), Is.EqualTo("mine"));
            Assert.That(Directory.GetFiles(audioDir), Is.EqualTo(new[] { FilePath }));
            Assert.That(AudioRequests(), Is.Empty);
        }

        [Test]
        public void FullDiskKeepsTheTrackForTheNextRun()
        {
            freeSpace = _ => SyncClient.DiskSpaceMargin + 2;
            AssertRetry(Run(), SyncReasons.AudioInsufficientSpace);
            Assert.That(Directory.GetFiles(audioDir), Is.Empty);
            Assert.That(AudioRequests().Any(r => r.EndsWith(AbcSha256)), Is.False);

            freeSpace = _ => SyncClient.DiskSpaceMargin + 3;
            Assert.That(Run().ReadyToImport, Is.EqualTo(1));
        }

        [Test]
        public void ServerFailuresAreRetriedButARefusedTokenAbortsTheRun()
        {
            audio = _ => FakeHttpMessageHandler.Envelope(HttpStatusCode.InternalServerError, "oops", "error", "r");
            AssertRetry(Run(), SyncReasons.AudioDownloadFailed);
            audio = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("xyz") };
            AssertRetry(Run(), SyncReasons.AudioIntegrity);
            Assert.That(Directory.GetFiles(audioDir), Is.Empty);
            manifest = () => FakeHttpMessageHandler.Envelope(HttpStatusCode.NotFound, "audio_not_found", "error", "r");
            AssertRetry(Run(), SyncReasons.AudioUnavailable);
            manifest = () => FakeHttpMessageHandler.Envelope(HttpStatusCode.Forbidden, "forbidden", "error", "r");
            Assert.Throws<SyncApiException>(() => Run());
            Assert.That(reports.Count, Is.EqualTo(3), "a refused token is not the track's failure");
        }

        [Test]
        public void OneFailedDownloadDoesNotStopTheOtherTracks()
        {
            feed["y"] = RB;
            var calls = 0;
            var working = manifest;
            manifest = () => ++calls == 1 ? FakeHttpMessageHandler.Envelope(HttpStatusCode.InternalServerError, "oops", "error", "r") : working();

            var summary = Run();
            Assert.That(summary.Retry, Is.EqualTo(1));
            Assert.That(summary.ReadyToImport, Is.EqualTo(1));
            Assert.That(summary.Pending, Is.EqualTo(1));
            Assert.That(reports.Select(r => (string)r["status"]), Is.EqualTo(new[] { "failed", "skipped" }));
        }

        [Test]
        public void DryRunPlansTheDownloadWithoutRequestingOrWritingIt()
        {
            config.DryRun = true;
            var summary = Run();
            Assert.That(Outcome(summary).Audio, Is.EqualTo(SyncAudioState.WouldDownload));
            Assert.That(Outcome(summary).AudioPath, Is.EqualTo(FilePath));
            Assert.That(AudioRequests(), Is.Empty);
            Assert.That(reports, Is.Empty);
            Assert.That(Directory.GetFileSystemEntries(dir), Is.EqualTo(new[] { path }));
        }

        [Test]
        public void TrackInRekordboxWithOtherAudioIsNotDownloaded()
        {
            var local = Path.Combine(dir, "local.mp3");
            File.WriteAllText(local, "other");
            Import(local, Isrc);
            Assert.That(Outcome(Run()).Reason, Is.EqualTo(SyncReasons.LocalAudioMismatch));
            Assert.That(AudioRequests(), Is.Empty);
            Assert.That(File.ReadAllText(local), Is.EqualTo("other"));
        }

        [Test]
        public void TrackWithoutManagedFieldsIsStillDownloaded()
        {
            track["genres"] = new JArray();
            track["hot_cues"] = new JArray();
            Assert.That(Run().ReadyToImport, Is.EqualTo(1));
            Import(FilePath, Isrc);
            Assert.That(Outcome(Run()).Reason, Is.EqualTo(SyncReasons.NoManagedFields));
        }

        [Test]
        public void FailedTransactionRollsBackAndKeepsTheAudio()
        {
            Run();
            Import(FilePath, Isrc);
            using (var db = Open())
                db.Execute("CREATE TRIGGER refuse BEFORE INSERT ON djmdCue BEGIN SELECT RAISE(ABORT, 'no'); END");
            Assert.That(Outcome(Run()).Reason, Is.EqualTo(SyncReasons.DatabaseWriteFailed));
            Assert.That(HasHouse(), Is.False, "genres of the same track are rolled back");
            Assert.That(File.ReadAllBytes(FilePath), Is.EqualTo(Abc));
        }

        [TestCase("AC/DC", "What?: \"<Live>\"", "AC_DC - What__ __Live__")]
        [TestCase("a", "../../etc/passwd", "a - _.._etc_passwd")]
        [TestCase("..", "Title", "x")]
        [TestCase("", "Title", "x")]
        [TestCase("con.x", "a", "_con.x - a")]
        [TestCase("Bj\u00f6rk", "J\u00f3ga\n", "Bj\u00f6rk - J\u00f3ga_")]
        public void NamesAreSafeOnEveryPlatform(string artist, string title, string expected)
        {
            track["metadata"]["artist"] = artist;
            track["metadata"]["title"] = title;
            Assert.That(SyncAudioStore.FileName("x", track, AbcSha256, ".mp3"), Is.EqualTo(expected + " [ba7816bf8f01].mp3"));
        }

        [Test]
        public void LongNamesFitTheFileSystem()
        {
            track["metadata"]["title"] = string.Concat(Enumerable.Repeat("\U0001F3B5", 300));
            var name = SyncAudioStore.FileName("x", track, AbcSha256, ".flac");
            Assert.That(Encoding.UTF8.GetByteCount(name + ".part"), Is.LessThan(255));
            Assert.That(name, Does.Not.Contain("\uFFFD"));
            Assert.That(Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(name)), Is.EqualTo(name), "no split surrogate");
        }
    }
}
