using CueGen.Workflow;
using NUnit.Framework;
using SQLite;
using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;

namespace CueGen.Test
{
    public class SyncApplyTests
    {
        private string dir, path;
        private Config config;
        private WorkflowImportService importer;
        private bool running;
        private SyncWriteGuard guard;
        private SQLiteConnection Open() => new(new Generator(config).ConnectionString);

        [SetUp]
        public void Setup()
        {
            dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString())).FullName;
            path = Path.Combine(dir, "master.db");
            File.Copy(Path.Combine(TestContext.CurrentContext.TestDirectory, "test.db"), path);
            config = new Config { DatabasePath = path, UseSqlCipher = false };
            importer = new WorkflowImportService(config);
            running = false;
            guard = new SyncWriteGuard(path, isRunning: () => running);
        }

        [TearDown]
        public void Cleanup() => Directory.Delete(dir, true);

        private void Run(Func<SyncChange, string> apply, Action<SyncResult> report, params SyncChange[] changes)
        {
            using var journal = new SyncJournal(path, "server", false);
            new SyncApplyService(journal).Run(cursor => new SyncPass("next", changes), apply, report);
        }

        [Test]
        public void RestartSupersedesFailedWorkAndDeduplicates()
        {
            var a = new SyncChange("x", "z");
            var b = new SyncChange("x", "a");
            var ids = new HashSet<string>();
            void Report(SyncResult r) => Assert.That(ids.Add(r.OperationId));
            Run(c => "deferred", r => Assert.Fail(), a, a);
            Run(c => "failed", Report);
            Run(c => "failed", Report);
            Run(c => { Assert.That(c.Revision, Is.EqualTo("a")); return "applied"; }, Report, b, b);
            Run(c => throw new Exception(), Report, a, b);
            Run(c => throw new Exception(), Report, new SyncChange("x", "c", true));
            Assert.That(ids.Count, Is.EqualTo(4));
        }

        [TestCase(true)]
        [TestCase(false)]
        public void InterruptedAttemptRediffsAndLostAckOnlyResends(bool committed)
        {
            Assert.Throws<Exception>(() => Run(c => throw new Exception(), null, new SyncChange("x", "1")));
            string id = null;
            Assert.Throws<IOException>(() => Run(c => committed ? "skipped" : "applied", r =>
            {
                id = r.OperationId;
                throw new IOException();
            }));
            Assert.That(id, Is.Not.Null);
            Run(c => throw new Exception(), r => Assert.That(r.OperationId, Is.EqualTo(id)));
            using var journal = new SyncJournal(path, "server", false);
            Assert.That(journal.State.Cursor, Is.EqualTo("next"));
            Assert.That(journal.State.Result, Is.Null);
        }

        [Test]
        public void JournalFailsClosedOnContentionCorruptionOrSaveFailure()
        {
            string file;
            using (var journal = new SyncJournal(path, "server", false))
            {
                file = journal.FileName;
                Assert.Throws<IOException>(() => Run(null, null));
                Directory.CreateDirectory(file);
                journal.State.Cursor = "next";
                Assert.Catch<IOException>(() => journal.Save());
            }
            Directory.Delete(file);
            File.WriteAllText(file, "{}");
            Assert.Throws<InvalidDataException>(() => Run(null, null));
        }

        [TestCase("deleted", "revision_not_found")]
        [TestCase("upsert", "track_not_found")]
        public void MissingReportTargetAfterResetDoesNotBlockSnapshot(string kind, string code)
        {
            var audio = Path.Combine(dir, "audio");
            File.WriteAllText(audio, "abc");
            using (var db = Open())
            {
                db.CreateTable<Genre>();
                db.CreateTable<Artist>();
                db.Execute("UPDATE djmdContent SET FolderPath=?, ISRC='USABC1234567', GenreID=NULL WHERE ID='21372204'", audio);
            }
            var reports = new List<string>();
            var queries = new List<string>();
            // The snapshot supersedes the deletion but omits the failed upsert entirely.
            var oldId = kind == "deleted" ? "x" : "missing";
            var server = new FakeServer();
            server.Respond = request =>
            {
                if (request.Content != null)
                {
                    var body = request.Content.ReadAsStringAsync().Result;
                    reports.Add(body);
                    return reports.Count switch
                    {
                        1 => (503, "{error:{code:'" + code + "'}}"),
                        2 => (404, "{error:{code:'" + code + "'}}"),
                        _ => (201, body)
                    };
                }
                if (request.RequestUri.AbsolutePath.EndsWith("changes"))
                {
                    queries.Add(request.RequestUri.Query);
                    return queries.Count switch
                    {
                        1 => (200, "{next_cursor:'old',has_more:false,changes:[{track_id:'" + oldId + "',change:'" + kind + "',revision:'one'}]}"),
                        2 => (410, "{error:{code:'cursor_expired'}}"),
                        3 => (200, "{next_cursor:'fresh',has_more:false,changes:[{track_id:'x',change:'upsert',revision:'two'}]}"),
                        _ => (200, "{next_cursor:'fresh',has_more:false,changes:[]}")
                    };
                }
                if (request.RequestUri.Query == "?revision=one") return (404, "{error:{code:'track_not_found'}}");
                return (200, "{revision:'two',track:{schema_version:2,id:'x',isrc:'USABC1234567',audio:{sha256:'ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad'},genres:['House']}}");
            };
            using var http = new System.Net.Http.HttpClient(server);
            bool Dispatch() => SyncApply.Run(config, new Uri("https://sync.invalid"), "synthetic", 5, http, () => false, null);
            Assert.Throws<InvalidDataException>(() => Dispatch());
            Assert.That(Dispatch());
            Assert.That(Dispatch());
            Assert.That(queries, Is.EqualTo(new[] { "", "?cursor=old", "", "?cursor=fresh" }));
            Assert.That(reports.Count, Is.EqualTo(3));
            Assert.That(reports[1], Is.EqualTo(reports[0]));
            Assert.That((string)Newtonsoft.Json.Linq.JObject.Parse(reports[2])["status"], Is.EqualTo("applied"));
            using var final = Open();
            Assert.That(new RekordboxWorkflowRepository(final).GetAssignedTagNames("21372204", WorkflowTaxonomy.LoadDefault().Categories.Genres), Does.Contain("House"));
        }

        [Test]
        public void DeletedTrackReportDoesNotBlockNextUpsertAfterRestart()
        {
            var audio = Path.Combine(dir, "audio");
            File.WriteAllText(audio, "abc");
            using (var db = Open())
            {
                db.CreateTable<Genre>();
                db.CreateTable<Artist>();
                db.Execute("UPDATE djmdContent SET FolderPath=?, ISRC='USABC1234567', GenreID=NULL WHERE ID='21372204'", audio);
            }
            var before = File.ReadAllBytes(path);
            var reports = new List<string>();
            int pages = 0;
            var server = new FakeServer();
            server.Respond = request =>
            {
                if (request.Content != null)
                {
                    var body = request.Content.ReadAsStringAsync().Result;
                    reports.Add(body);
                    return reports.Count switch
                    {
                        1 => (503, "{error:{code:'track_not_found'}}"),
                        2 => (404, "{error:{code:'revision_not_found'}}"),
                        3 or 4 => (404, "{error:{code:'track_not_found'}}"),
                        _ => (201, body)
                    };
                }
                if (request.RequestUri.AbsolutePath.EndsWith("changes"))
                    return pages++ switch
                    {
                        0 => (200, "{next_cursor:'a',has_more:false,changes:[{track_id:'x',change:'deleted',revision:'one'}]}"),
                        1 => (200, "{next_cursor:'a',has_more:false,changes:[]}"),
                        2 => (200, "{next_cursor:'b',has_more:false,changes:[{track_id:'x',change:'upsert',revision:'two'}]}"),
                        _ => (200, "{next_cursor:'b',has_more:false,changes:[]}")
                    };
                return (200, "{revision:'two',track:{schema_version:2,id:'x',isrc:'USABC1234567',audio:{sha256:'ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad'},genres:['House']}}");
            };
            using var http = new System.Net.Http.HttpClient(server);
            bool Dispatch() => SyncApply.Run(config, new Uri("https://sync.invalid"), "synthetic", 5, http, () => false, null);
            Assert.Throws<InvalidDataException>(() => Dispatch());
            Assert.Throws<InvalidDataException>(() => Dispatch());
            Assert.That(pages, Is.EqualTo(2));
            Assert.That(File.ReadAllBytes(path), Is.EqualTo(before));
            // An empty incremental feed didn't confirm the missing revision. The upsert must retry too.
            Assert.Throws<MissingReportTargetException>(() => Dispatch());
            Assert.That(pages, Is.EqualTo(3));
            Assert.That(Dispatch());
            Assert.That(reports.Count, Is.EqualTo(5));
            Assert.That(reports.Take(3).Distinct().Count(), Is.EqualTo(1));
            Assert.That(reports[3], Is.EqualTo(reports[4]));
            Assert.That((string)Newtonsoft.Json.Linq.JObject.Parse(reports[3])["status"], Is.EqualTo("applied"));
            using var final = Open();
            Assert.That(new RekordboxWorkflowRepository(final).GetAssignedTagNames("21372204", WorkflowTaxonomy.LoadDefault().Categories.Genres), Does.Contain("House"));
        }

        [Test]
        public void DispatchDefersThenAppliesOnlyNewVerifiedRevisions()
        {
            var audio = Path.Combine(dir, "audio");
            File.WriteAllText(audio, "abc");
            const string id = "21372204";
            using (var db = Open())
            {
                db.CreateTable<Genre>();
                db.CreateTable<Artist>();
                db.CreateTable<Playlist>();
                db.Insert(new Playlist { ID = "mine", Name = "Keep" });
                db.Insert(new Cue { ID = "manual", ContentID = id, Kind = 2, InMsec = 2500 });
                db.Insert(new MyTag { ID = "private", Name = "Keep" });
                db.Insert(new SongMyTag { ID = "mine", MyTagID = "private", ContentID = id });
                db.Execute("ALTER TABLE djmdContent ADD COLUMN CustomValue TEXT DEFAULT 'Keep'");
                Assert.That(db.ExecuteScalar<int>("SELECT COUNT(*) FROM pragma_foreign_key_check"), Is.Zero);
                db.Execute("UPDATE djmdContent SET FolderPath=?, ISRC='USABC1234567', GenreID=NULL WHERE ID=?", audio, id);
            }
            var revision = "one";
            var hash = "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad";
            var reports = new List<string>();
            var server = new FakeServer();
            server.Respond = request =>
            {
                if (request.Content != null)
                {
                    var body = request.Content.ReadAsStringAsync().Result;
                    reports.Add((string)Newtonsoft.Json.Linq.JObject.Parse(body)["status"]);
                    return (201, body);
                }
                if (request.RequestUri.AbsolutePath.EndsWith("changes"))
                    return (200, "{next_cursor:'end',has_more:false,changes:[" + (revision == null ? "" : "{track_id:'x',change:'upsert',revision:'" + revision + "'}") + "]}");
                return (200, "{revision:'" + (revision ?? "one") + "',track:{schema_version:2,id:'x',isrc:'USABC1234567',audio:{sha256:'" + hash + "'},genres:['House'],hot_cues:[{slot:'A',position_ms:1000}],phrases:[{start_ms:1000}]}}");
            };
            using var http = new System.Net.Http.HttpClient(server);
            bool Dispatch() => SyncApply.Run(config, new Uri("https://sync.invalid"), "synthetic", 5, http, () => running, null);
            var before = File.ReadAllBytes(path);
            config.DryRun = true;
            Assert.That(Dispatch());
            Assert.That(File.ReadAllBytes(path), Is.EqualTo(before));
            Assert.That(Directory.GetFiles(dir).Length, Is.EqualTo(2));
            config.DryRun = false;
            running = true;
            Assert.That(Dispatch());
            Assert.That(reports, Is.Empty);
            running = false;
            revision = null;
            Assert.That(Dispatch());
            using (var db = Open())
            {
                Assert.That(db.Table<Genre>().Count(), Is.Zero);
                Assert.That(db.Table<Cue>().Any(c => c.ContentID == id && c.Kind == 1), Is.True);
                Assert.That(new RekordboxWorkflowRepository(db).GetAssignedTagNames(id, WorkflowTaxonomy.LoadDefault().Categories.Genres), Does.Contain("House"));
            }
            revision = "one";
            config.WriteGenreColumn = true;
            Assert.That(Dispatch());
            revision = "two";
            Assert.That(Dispatch());
            revision = "three";
            Assert.That(Dispatch());
            revision = "four";
            hash = new string('0', 64);
            Assert.That(Dispatch(), Is.False);
            Assert.That(reports, Is.EqualTo(new[] { "applied", "applied", "skipped", "failed" }));
            Assert.That(Directory.GetFiles(dir, "*.sync-backup.*").Length, Is.EqualTo(2));
            using var final = Open();
            Assert.That(final.Table<Genre>().Single().Name, Is.EqualTo("House"));
            Assert.That(final.Get<Playlist>("mine").Name, Is.EqualTo("Keep"));
            Assert.That(final.Get<Cue>("manual").InMsec, Is.EqualTo(2500));
            Assert.That(final.Get<SongMyTag>("mine").MyTagID, Is.EqualTo("private"));
            Assert.That(final.ExecuteScalar<string>("SELECT CustomValue FROM djmdContent WHERE ID=?", id), Is.EqualTo("Keep"));
            Assert.That(final.ExecuteScalar<int>("SELECT COUNT(*) FROM pragma_foreign_key_check"), Is.Zero);
        }

        [TestCase("{schema_version:2,genres:'House'}")]
        [TestCase("{schema_version:2,hot_cues:{}}")]
        public void MalformedCategoriesAreNotNoOps(string json)
        {
            using var db = Open();
            Assert.Throws<InvalidDataException>(() => importer.PrepareSync(db, Newtonsoft.Json.Linq.JObject.Parse(json)));
        }

        [Test]
        public void UnsafeDatabaseNeverOpened()
        {
            File.WriteAllText(path, "invalid");
            running = true;
            Assert.That(importer.ApplySync(guard, db => throw new Exception()), Is.EqualTo("deferred"));
            running = false;
            File.WriteAllText(path + "-wal", "busy");
            Assert.That(importer.ApplySync(guard, db => throw new Exception()), Is.EqualTo("deferred"));
        }

        [Test]
        public void OneOriginalBackupAcrossTracksAndPerTrackRollback()
        {
            var before = File.ReadAllBytes(path);
            Assert.That(importer.ApplySync(guard, db => null), Is.EqualTo("skipped"));
            Assert.That(guard.BackupPath, Is.Null);
            string Write(int index, bool fail = false) => importer.ApplySync(guard, db => () =>
            {
                db.Execute("UPDATE djmdContent SET Title='sync' WHERE ID=(SELECT ID FROM djmdContent ORDER BY ID LIMIT 1 OFFSET ?)", index);
                if (fail) throw new InvalidDataException();
            });
            Assert.That(Write(0), Is.EqualTo("applied"));
            running = true;
            Assert.That(Write(1), Is.EqualTo("deferred"));
            running = false;
            Assert.Throws<InvalidDataException>(() => Write(1, true));
            using (var db = Open()) Assert.That(db.ExecuteScalar<int>("SELECT count(*) FROM djmdContent WHERE Title='sync'"), Is.EqualTo(1));
            Assert.That(Write(1), Is.EqualTo("applied"));
            Assert.That(File.ReadAllBytes(Directory.GetFiles(dir, "*.sync-backup.*").Single()), Is.EqualTo(before));
        }
    }
}
