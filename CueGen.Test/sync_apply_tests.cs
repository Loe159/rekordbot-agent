using CueGen.Sync;
using CueGen.Workflow;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using SQLite;
using System;
using System.IO;
using System.Linq;
using System.Net;

namespace CueGen.Test
{
    public class SyncApplyTests
    {
        private const string Id = "21372204";
        private const string AbcSha256 = "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad";
        private static readonly string Revision = new string('a', 40);
        private string dir, path, audio;
        private Config config;
        private WorkflowImportService importer;
        private bool running;
        private SyncWriteGuard guard;

        private SQLiteConnection Open() => new(new Generator(config).ConnectionString);
        private string[] Backups() => Directory.GetFiles(dir, "*.sync-backup.*");

        [SetUp]
        public void Setup()
        {
            dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString())).FullName;
            path = Path.Combine(dir, "master.db");
            File.Copy(Path.Combine(TestContext.CurrentContext.TestDirectory, "test.db"), path);
            LocalUsnFixture.AddCounter(path);
            audio = Path.Combine(dir, "audio.mp3");
            File.WriteAllText(audio, "abc");
            config = new Config { DatabasePath = path, UseSqlCipher = false };
            using (var db = Open())
            {
                db.CreateTable<Genre>();
                db.CreateTable<Artist>();
                db.Execute("UPDATE djmdContent SET FolderPath=?, ISRC='USABC1234567', GenreID=NULL WHERE ID=?", audio, Id);
            }
            importer = new WorkflowImportService(config);
            running = false;
            guard = NewGuard();
        }

        [TearDown]
        public void Cleanup() => Directory.Delete(dir, true);

        private SyncWriteGuard NewGuard() => new(path, isRunning: () => running, dryRun: config.DryRun);

        private static string Document(string genres = "['House']", string cues = "[{slot:'A',position_ms:1000}]",
            string sha = AbcSha256, string isrc = "USABC1234567", string memory = null, string loops = null,
            int? energy = null, string tags = null) =>
            "{schema_version:2,id:'x',isrc:'" + isrc + "',audio:{sha256:'" + sha + "'},genres:" + genres
            + (energy == null ? "" : ",musical:{energy:" + energy + "}")
            + (tags == null ? "" : ",tags:" + tags)
            + ",hot_cues:" + cues + (memory == null ? "" : ",memory_cues:" + memory)
            + (loops == null ? "" : ",loops:" + loops)
            + ",phrases:[{id:'p1',type:'intro',start_ms:1000,end_ms:9000}]}";

        private SyncTrackOutcome Apply(string document = null, string kind = SyncChangeKind.Upsert, Func<SyncTrack> fetch = null)
        {
            var change = new SyncChange { TrackId = "x", Change = kind, Revision = Revision };
            fetch ??= () => new SyncTrack { Revision = Revision, Track = JObject.Parse(document ?? Document()) };
            return new SyncTrackApplier(importer, guard).Apply(change, fetch);
        }

        // The fixture database may already hold the category roots; reuse them instead of duplicating.
        private static string Root(SQLiteConnection db, string category) =>
            db.Query<MyTag>("SELECT * FROM djmdMyTag WHERE Name=? AND Attribute=1", category).Single().ID;

        private static void AssertOutcome(SyncTrackOutcome outcome, SyncResultStatus status, string reason = null, bool changed = false)
        {
            Assert.That(outcome.Deferred, Is.False);
            Assert.That(outcome.Status, Is.EqualTo(status));
            Assert.That(outcome.Reason, Is.EqualTo(reason));
            Assert.That(outcome.Changed, Is.EqualTo(changed));
        }

        [Test]
        public void AppliesVerifiedFieldsOnceAndReplayIsUnchangedWithoutBackup()
        {
            var before = File.ReadAllBytes(path);
            AssertOutcome(Apply(), SyncResultStatus.Applied, changed: true);
            Assert.That(File.ReadAllBytes(Backups().Single()), Is.EqualTo(before));

            using (var db = Open())
            {
                Assert.That(new RekordboxWorkflowRepository(db).GetAssignedTagNames(Id, WorkflowTaxonomy.LoadDefault().Categories.Genres), Does.Contain("House"));
                Assert.That(db.Table<Cue>().Any(c => c.ContentID == Id && c.Kind == 1 && c.InMsec == 1000), Is.True);
                Assert.That(db.ExecuteScalar<string>("SELECT GenreID FROM djmdContent WHERE ID=?", Id), Is.Null, "--write-genre is off");
                Assert.That(db.Table<Genre>().Count(), Is.Zero);
            }

            var applied = File.ReadAllBytes(path);
            guard = NewGuard();
            AssertOutcome(Apply(), SyncResultStatus.Applied);
            Assert.That(File.ReadAllBytes(path), Is.EqualTo(applied));
            Assert.That(guard.BackupPath, Is.Null);
            Assert.That(Backups().Length, Is.EqualTo(1));
        }

        [Test]
        public void PreservesUserDataAndWritesGenreColumnOnlyWhenOptedIn()
        {
            using (var db = Open())
            {
                db.CreateTable<Playlist>();
                db.Insert(new Playlist { ID = "mine", Name = "Keep" });
                db.Insert(new Cue { ID = "manual", ContentID = Id, Kind = 2, InMsec = 2500 });
                db.Insert(new MyTag { ID = "private", Name = "Keep" });
                db.Insert(new SongMyTag { ID = "mine", MyTagID = "private", ContentID = Id });
                db.Execute("ALTER TABLE djmdContent ADD COLUMN CustomValue TEXT DEFAULT 'Keep'");
            }
            config.WriteGenreColumn = true;
            AssertOutcome(Apply(), SyncResultStatus.Applied, changed: true);

            using var final = Open();
            Assert.That(final.Table<Genre>().Single().Name, Is.EqualTo("House"));
            Assert.That(final.ExecuteScalar<string>("SELECT GenreID FROM djmdContent WHERE ID=?", Id), Is.EqualTo(final.Table<Genre>().Single().ID));
            Assert.That(final.Get<Playlist>("mine").Name, Is.EqualTo("Keep"));
            Assert.That(final.Get<Cue>("manual").InMsec, Is.EqualTo(2500));
            Assert.That(final.Get<SongMyTag>("mine").MyTagID, Is.EqualTo("private"));
            Assert.That(final.ExecuteScalar<string>("SELECT CustomValue FROM djmdContent WHERE ID=?", Id), Is.EqualTo("Keep"));
            Assert.That(final.ExecuteScalar<int>("SELECT COUNT(*) FROM pragma_foreign_key_check"), Is.Zero);
        }

        [TestCase("deleted", null, SyncReasons.DeletionNotManaged)]
        [TestCase("upsert", "genres:['Not a genre'],cues:[]", SyncReasons.NoManagedFields)]
        [TestCase("upsert", "tags:['uplifting'],cues:[]", SyncReasons.NoManagedFields)]
        [TestCase("upsert", "isrc:'GBXYZ7654321'", SyncReasons.NoUniqueLocalTrack)]
        [TestCase("upsert", "sha", SyncReasons.LocalAudioMismatch)]
        [TestCase("upsert", "missing", SyncReasons.LocalAudioUnavailable)]
        public void UnrepresentableTracksAreSkippedWithoutTouchingTheDatabase(string kind, string variant, string reason)
        {
            var document = variant switch
            {
                "genres:['Not a genre'],cues:[]" => Document(genres: "['Not a genre']", cues: "[]"),
                "tags:['uplifting'],cues:[]" => Document(genres: "[]", cues: "[]", tags: "['uplifting']"),
                "isrc:'GBXYZ7654321'" => Document(isrc: "GBXYZ7654321"),
                "sha" => Document(sha: new string('0', 64)),
                _ => Document()
            };
            if (variant == "missing")
                File.Delete(audio);
            var before = File.ReadAllBytes(path);
            AssertOutcome(Apply(document, kind), SyncResultStatus.Skipped, reason);
            Assert.That(File.ReadAllBytes(path), Is.EqualTo(before));
            Assert.That(Backups(), Is.Empty);
        }

        [TestCase("{schema_version:1,genres:['House']}")]
        [TestCase("{schema_version:2,genres:'House'}")]
        [TestCase("{schema_version:2,hot_cues:{}}")]
        [TestCase("{schema_version:2,hot_cues:[{slot:'A',position_ms:'1000'}]}")]
        [TestCase("{schema_version:2,genres:[],hot_cues:[],musical:{energy:0}}")]
        [TestCase("{schema_version:2,genres:[],hot_cues:[],musical:{energy:11}}")]
        [TestCase("{schema_version:2,genres:[],hot_cues:[],musical:{energy:7.5}}")]
        [TestCase("{schema_version:2,genres:[],hot_cues:[],musical:{energy:'7'}}")]
        [TestCase("{schema_version:2,genres:[],hot_cues:[],tags:'lounge'}")]
        public void MalformedDocumentsFailInsteadOfBeingNoOps(string document)
        {
            var before = File.ReadAllBytes(path);
            AssertOutcome(Apply(document), SyncResultStatus.Failed, SyncReasons.InvalidTrack);
            Assert.That(File.ReadAllBytes(path), Is.EqualTo(before));
        }

        [Test]
        public void InvalidServerTrackOrRevisionMismatchFails()
        {
            AssertOutcome(Apply(fetch: () => throw new SyncApiException((HttpStatusCode)422, "invalid_track", "bad", "req", null)),
                SyncResultStatus.Failed, SyncReasons.InvalidTrack);
            AssertOutcome(Apply(fetch: () => new SyncTrack { Revision = new string('b', 40), Track = JObject.Parse(Document()) }),
                SyncResultStatus.Failed, SyncReasons.InvalidTrack);
            Assert.Throws<SyncApiException>(() => Apply(fetch: () => throw new SyncApiException(HttpStatusCode.ServiceUnavailable, "unavailable", "down", "req", null)));
            Assert.That(Backups(), Is.Empty);
        }

        [Test]
        [TestCase(1, 1)]
        [TestCase(2, 1)]
        [TestCase(7, 4)]
        [TestCase(10, 5)]
        public void ServerEnergyBecomesAOneToFiveStarRating(int score, int rating)
        {
            AssertOutcome(Apply(Document(energy: score)), SyncResultStatus.Applied, changed: true);
            using var db = Open();
            Assert.That(db.ExecuteScalar<int?>("SELECT Rating FROM djmdContent WHERE ID=?", Id), Is.EqualTo(rating));
        }

        [Test]
        public void MappedServerTagsBecomeSituationMyTagsAndTheOthersAreOnlyReported()
        {
            AssertOutcome(Apply(Document(cues: "[]", tags: "['Lounge','peak time','uplifting']")), SyncResultStatus.Skipped,
                "Partially applied. Not written: tags \"uplifting\"", changed: true);
            using var db = Open();
            Assert.That(new RekordboxWorkflowRepository(db).GetAssignedTagNames(Id, "Situation"),
                Is.EquivalentTo(new[] { "Lounge", "Peak Time" }));
            AssertOutcome(Apply(Document(cues: "[]", tags: "['Lounge','peak time','uplifting']")), SyncResultStatus.Skipped,
                "Partially applied. Not written: tags \"uplifting\"");
        }

        [Test]
        public void KnownGenresAreWrittenEvenWhenOneIsUnknownAndTheUnknownOneIsReported()
        {
            using (var db = Open())
            {
                db.Execute("UPDATE djmdContent SET GenreID=NULL WHERE ID=?", Id);
                db.Insert(new MyTag { ID = "5002", UUID = "g2", Name = "Hardgroove", ParentId = Root(db, "Genre"), Seq = 1, Attribute = 0 });
                db.Insert(new SongMyTag { ID = "keptgenre", UUID = "kg", MyTagID = "5002", ContentID = Id, TrackNo = 1 });
                db.Insert(new MyTag { ID = "5004", UUID = "s2", Name = "Midnight", ParentId = Root(db, "Situation"), Seq = 1, Attribute = 0 });
                db.Insert(new SongMyTag { ID = "keepmid", UUID = "km", MyTagID = "5004", ContentID = Id, TrackNo = 1 });
            }
            AssertOutcome(Apply(Document(genres: "['House','Not a genre']", tags: "['Lounge']")), SyncResultStatus.Skipped,
                "Partially applied. Not written: genres \"Not a genre\"", changed: true);
            using (var db = Open())
            {
                var repository = new RekordboxWorkflowRepository(db);
                Assert.That(repository.GetAssignedTagNames(Id, "Genre"), Does.Contain("House"), "the known genre is still written");
                Assert.That(repository.GetAssignedTagNames(Id, "Genre"), Is.EquivalentTo(new[] { "House" }),
                    "genres still replace the managed category");
                Assert.That(repository.GetAssignedTagNames(Id, "Situation"), Does.Contain("Lounge"));
                Assert.That(repository.GetAssignedTagNames(Id, "Situation"), Does.Contain("Midnight"), "the owner's own tag is never removed");
            }
        }

        private string[] Assigned(string category)
        {
            using var db = Open();
            return new RekordboxWorkflowRepository(db).GetAssignedTagNames(Id, category).ToArray();
        }

        // Leaves the track with exactly one hand-set genre and one hand-set situation.
        private void SetOwnerTags()
        {
            using var db = Open();
            db.Execute("DELETE FROM djmdSongMyTag WHERE ContentID=?", Id);
            db.Insert(new MyTag { ID = "5002", UUID = "g2", Name = "Hardgroove", ParentId = Root(db, "Genre"), Seq = 1, Attribute = 0 });
            db.Insert(new SongMyTag { ID = "keptgenre", UUID = "kg", MyTagID = "5002", ContentID = Id, TrackNo = 1 });
            db.Insert(new MyTag { ID = "5004", UUID = "s2", Name = "Midnight", ParentId = Root(db, "Situation"), Seq = 1, Attribute = 0 });
            db.Insert(new SongMyTag { ID = "keepmid", UUID = "km", MyTagID = "5004", ContentID = Id, TrackNo = 1 });
        }

        [Test]
        public void AcidAndBreakbeatTagsJoinTheDocumentGenresOnce()
        {
            var document = Document(tags: "['acid','Breakbeat']");
            AssertOutcome(Apply(document), SyncResultStatus.Applied, changed: true);
            Assert.That(Assigned("Genre"), Is.EquivalentTo(new[] { "House", "Acid", "Breakbeat" }));

            var applied = File.ReadAllBytes(path);
            AssertOutcome(Apply(document), SyncResultStatus.Applied);
            Assert.That(File.ReadAllBytes(path), Is.EqualTo(applied));
        }

        [Test]
        public void AGenreTagWithoutDocumentGenresKeepsTheOwnersTagsAndTheGenreColumn()
        {
            SetOwnerTags();
            config.WriteGenreColumn = true;
            AssertOutcome(Apply(Document(genres: "[]", cues: "[]", tags: "['acid']")), SyncResultStatus.Applied, changed: true);
            Assert.That(Assigned("Genre"), Is.EquivalentTo(new[] { "Hardgroove", "Acid" }));
            Assert.That(Assigned("Situation"), Is.EquivalentTo(new[] { "Midnight" }));
            using var db = Open();
            Assert.That(db.ExecuteScalar<string>("SELECT GenreID FROM djmdContent WHERE ID=?", Id), Is.Null);
            Assert.That(db.Table<Genre>().Count(), Is.Zero);
        }

        [Test]
        public void IgnoredTagsAreNeitherWrittenNorReported()
        {
            // Rekordbox ships its own "Vocal" My Tag, so compare with the untouched library.
            const string count = "SELECT COUNT(*) FROM djmdMyTag WHERE lower(Name) IN ('hypnotic','instrumental','vocal')";
            int before;
            using (var original = Open())
                before = original.ExecuteScalar<int>(count);
            AssertOutcome(Apply(Document(tags: "['hypnotic','instrumental','vocal']")), SyncResultStatus.Applied, changed: true);
            Assert.That(Assigned("Genre"), Is.EquivalentTo(new[] { "House" }));
            using var db = Open();
            Assert.That(db.ExecuteScalar<int>(count), Is.EqualTo(before));
        }

        [Test]
        public void OnlyTheUnknownTagIsReportedNextToMappedAndIgnoredOnes()
        {
            AssertOutcome(Apply(Document(tags: "['acid','vocal','uplifting']")), SyncResultStatus.Skipped,
                "Partially applied. Not written: tags \"uplifting\"", changed: true);
            Assert.That(Assigned("Genre"), Is.EquivalentTo(new[] { "House", "Acid" }));
        }

        [Test]
        public void ATrackWithOnlyIgnoredTagsHasNothingToManage()
        {
            var before = File.ReadAllBytes(path);
            AssertOutcome(Apply(Document(genres: "[]", cues: "[]", tags: "['hypnotic','instrumental','vocal']")),
                SyncResultStatus.Skipped, SyncReasons.NoManagedFields);
            Assert.That(File.ReadAllBytes(path), Is.EqualTo(before));
            Assert.That(Backups(), Is.Empty);
        }

        [Test]
        public void TheSameGenreFromTheDocumentAndATagIsWrittenOnce()
        {
            AssertOutcome(Apply(Document(genres: "['Acid']", tags: "['acid']")), SyncResultStatus.Applied, changed: true);
            Assert.That(Assigned("Genre"), Is.EqualTo(new[] { "Acid" }));
        }

        [Test]
        public void DryRunReportsAGenreTagWithoutWritingIt()
        {
            config.DryRun = true;
            guard = NewGuard();
            var before = File.ReadAllBytes(path);
            AssertOutcome(Apply(Document(genres: "[]", cues: "[]", tags: "['acid']")), SyncResultStatus.Applied, changed: true);
            Assert.That(File.ReadAllBytes(path), Is.EqualTo(before));
        }

        [Test]
        public void ARefusedGenreTagWriteRollsBackEveryTag()
        {
            SetOwnerTags();
            // The genre goes first: refusing only the situation proves the genre is rolled back with it.
            using (var db = Open())
                db.Execute("CREATE TRIGGER refuse BEFORE INSERT ON djmdSongMyTag WHEN (SELECT Name FROM djmdMyTag WHERE ID=NEW.MyTagID)='Lounge' BEGIN SELECT RAISE(ABORT,'no'); END");
            AssertOutcome(Apply(Document(genres: "[]", cues: "[]", tags: "['acid','lounge']")), SyncResultStatus.Failed,
                SyncReasons.DatabaseWriteFailed);
            Assert.That(Assigned("Genre"), Is.EquivalentTo(new[] { "Hardgroove" }));
            Assert.That(Assigned("Situation"), Is.EquivalentTo(new[] { "Midnight" }));
        }

        [Test]
        public void AGenreTagOutsideACustomTaxonomyIsReported()
        {
            var taxonomy = WorkflowTaxonomy.LoadDefault();
            taxonomy.Genres = taxonomy.Genres.Where(g => g != "Acid").ToList();
            importer = new WorkflowImportService(config, taxonomy);
            AssertOutcome(Apply(Document(tags: "['acid']")), SyncResultStatus.Skipped,
                "Partially applied. Not written: tags \"acid\"", changed: true);
            Assert.That(Assigned("Genre"), Is.EquivalentTo(new[] { "House" }));
        }

        [Test]
        public void AFailedWriteLeavesEnergyAndTagsUntouched()
        {
            // Refuse the situation write the way an ID clash or a foreign key would.
            using (var db = Open())
                db.Execute("CREATE TRIGGER refuse BEFORE INSERT ON djmdSongMyTag BEGIN SELECT RAISE(ABORT,'no'); END");
            var before = new RekordboxWorkflowRepository(Open()).GetAssignedTagNames(Id, "Situation");
            AssertOutcome(Apply(Document(cues: "[]", energy: 7, tags: "['Lounge']")), SyncResultStatus.Failed,
                SyncReasons.DatabaseWriteFailed);
            using (var db = Open())
            {
                // The energy and the tags of the same track are rolled back together.
                Assert.That(db.ExecuteScalar<int?>("SELECT Rating FROM djmdContent WHERE ID=?", Id), Is.EqualTo(4));
                Assert.That(new RekordboxWorkflowRepository(db).GetAssignedTagNames(Id, "Situation"),
                    Is.EquivalentTo(before));
            }
        }

        [Test]
        public void DryRunReportsChangeWithoutWritingAnything()
        {
            config.DryRun = true;
            guard = NewGuard();
            var before = File.ReadAllBytes(path);
            var files = Directory.GetFiles(dir).OrderBy(f => f).ToArray();
            AssertOutcome(Apply(), SyncResultStatus.Applied, changed: true);
            Assert.That(File.ReadAllBytes(path), Is.EqualTo(before));
            Assert.That(Directory.GetFiles(dir).OrderBy(f => f), Is.EqualTo(files));
        }

        [Test]
        public void WalDatabaseIsWrittenAndTheLastWriterCheckStillDefers()
        {
            using (var db = Open()) Assert.That(db.ExecuteScalar<string>("PRAGMA journal_mode=WAL"), Is.EqualTo("wal"));
            var before = File.ReadAllBytes(path);

            // Rekordbox started while the changes were being prepared.
            Assert.That(importer.ApplySync(guard, db => { running = true; return () => { }; }), Is.EqualTo(SyncWrite.Deferred));
            Assert.That(File.ReadAllBytes(path), Is.EqualTo(before));
            running = false;

            AssertOutcome(Apply(), SyncResultStatus.Applied, changed: true);
            Assert.That(File.ReadAllBytes(Backups().Single()), Is.EqualTo(before));
            Assert.That(File.Exists(path + "-wal") || File.Exists(path + "-shm"), Is.False);
            AssertOutcome(Apply(), SyncResultStatus.Applied);
        }

        [Test]
        public void UnsafeDatabaseIsNeverOpened()
        {
            File.WriteAllText(path, "invalid");
            running = true;
            Assert.That(importer.ApplySync(guard, db => throw new Exception()), Is.EqualTo(SyncWrite.Deferred));
            running = false;
            File.WriteAllText(path + "-wal", "busy");
            Assert.That(importer.ApplySync(guard, db => throw new Exception()), Is.EqualTo(SyncWrite.Deferred));
        }

        [Test]
        public void WritesEverySlotLabelColourMemoryCueAndLoop()
        {
            using (var db = Open())
                db.Execute("UPDATE djmdContent SET Length=60, BPM=12800 WHERE ID=?", Id);
            var cues = "[{slot:'A',position_ms:1500}," +
                "{slot:'B',position_ms:2000,label:'HOOK',color:'aqua'}," +
                "{slot:'C',position_ms:3000}," +
                "{slot:'D',position_ms:4000,end_ms:5000}," +
                "{slot:'E',position_ms:6000}," +
                "{slot:'F',position_ms:7000,label:'ad-lib'}," +
                "{slot:'G',position_ms:8000,color:'purple'}," +
                "{slot:'H',position_ms:9000,end_ms:11000}]";
            var memory = "[{id:'m1',position_ms:1200,label:'drop',color:'yellow'}," +
                "{id:'m2',position_ms:13000}]";
            var loops = "[{id:'l1',start_ms:13500,end_ms:14000,label:'loop',color:'green'}]";
            AssertOutcome(Apply(Document(cues: cues, memory: memory, loops: loops)), SyncResultStatus.Applied, changed: true);

            using var written = Open();
            var cueRows = written.Table<Cue>().Where(c => c.ContentID == Id).OrderBy(c => c.Kind).ToList();
            // A..C, D..H map to kinds 1-3 and 5-9 (kind 4 unused); labels and colours fall back to the taxonomy.
            Assert.That(cueRows.Where(c => c.Kind >= 1 && c.Kind <= 9).Select(c => c.Kind), Is.EqualTo(new[] { 1, 2, 3, 5, 6, 7, 8, 9 }));
            Assert.That(cueRows.Single(c => c.Kind == 2).Comment, Is.EqualTo("HOOK"));
            Assert.That(cueRows.Single(c => c.Kind == 2).ColorTableIndex, Is.EqualTo(9), "aqua");
            Assert.That(cueRows.Single(c => c.Kind == 1).Comment, Is.EqualTo("INTRO"));
            Assert.That(cueRows.Single(c => c.Kind == 1).ColorTableIndex, Is.EqualTo(32), "yellow for INTRO");
            Assert.That(cueRows.Single(c => c.Kind == 7).Comment, Is.EqualTo("ad-lib"));
            // Hot loops: exact validated end, inactive, beat size only on whole beats (128 BPM = 468.75 ms/beat).
            var hotLoop = cueRows.Single(c => c.Kind == 5);
            Assert.That(hotLoop.OutMsec, Is.EqualTo(5000));
            Assert.That(hotLoop.ActiveLoop, Is.EqualTo(0));
            Assert.That(hotLoop.BeatLoopSize, Is.Null, "1000 ms is not a whole beat at 128 BPM");
            var slotLoop = cueRows.Single(c => c.Kind == 9);
            Assert.That(slotLoop.OutMsec, Is.EqualTo(11000));
            // Memory cues and loops.
            var drop = cueRows.Single(c => c.Kind == 0 && c.InMsec == 1200);
            Assert.That(drop.Comment, Is.EqualTo("drop"));
            Assert.That(drop.Color, Is.EqualTo(3), "yellow memory cue");
            var plain = cueRows.Single(c => c.Kind == 0 && c.InMsec == 13000);
            Assert.That(plain.Comment, Is.EqualTo(""));
            Assert.That(plain.Color, Is.EqualTo(-1), "no colour validated means none");
            var loop = cueRows.Single(c => c.Kind == 0 && c.InMsec == 13500);
            Assert.That(loop.OutMsec, Is.EqualTo(14000));
            Assert.That(loop.Color, Is.EqualTo(255), "loops carry the Rekordbox loop colour");
            Assert.That(written.Table<Cue>().Any(c => c.ContentID == Id && Generator.IsSyncCueUuid(c.UUID)), Is.True);

            var applied = File.ReadAllBytes(path);
            guard = NewGuard();
            AssertOutcome(Apply(Document(cues: cues, memory: memory, loops: loops)), SyncResultStatus.Applied);
            Assert.That(File.ReadAllBytes(path), Is.EqualTo(applied));
            Assert.That(guard.BackupPath, Is.Null);
        }

        [Test]
        public void ReplacedAndRemovedSyncCuesLeaveNoStaleCopiesAndKeptCuesStay()
        {
            using (var db = Open())
            {
                db.Execute("UPDATE djmdContent SET Length=60 WHERE ID=?", Id);
                // A local manual cue and an old-style agent cue must survive untouched.
                db.Insert(new Cue { ID = "manual", ContentID = Id, Kind = 3, InMsec = 55000 });
                db.Insert(new Cue { ID = "agent", ContentID = Id, Kind = 1, InMsec = 2000, UUID = Generator.UUIDPrefix + "aaaa-bbbbccccdddd" });
            }
            AssertOutcome(Apply(Document(cues: "[{slot:'A',position_ms:1000},{slot:'B',position_ms:2500}]")),
                SyncResultStatus.Applied, changed: true);
            using (var db = Open())
                Assert.That(db.Table<Cue>().Any(c => c.ContentID == Id && c.Kind == 1 && c.InMsec == 1000 && Generator.IsSyncCueUuid(c.UUID)),
                    Is.True, "the agent-managed slot A cue was taken over, not duplicated");
            // Second revision moves A to 1800 and drops B.
            AssertOutcome(Apply(Document(cues: "[{slot:'A',position_ms:1800}]")), SyncResultStatus.Applied, changed: true);
            using var final = Open();
            Assert.That(final.Table<Cue>().Any(c => c.ContentID == Id && c.Kind == 2 && Generator.IsSyncCueUuid(c.UUID)), Is.False, "sync-written B removed");
            Assert.That(final.Table<Cue>().Any(c => c.ContentID == Id && c.Kind == 1 && c.InMsec == 1000), Is.False, "old position cleaned up");
            Assert.That(final.Table<Cue>().Any(c => c.ContentID == Id && c.Kind == 1 && c.InMsec == 1800), Is.True);
            Assert.That(final.Get<Cue>("manual").InMsec, Is.EqualTo(55000));
            Assert.That(final.Get<Cue>("agent").InMsec, Is.EqualTo(1800), "local agent cue updated in place");
        }

        [Test]
        public void EmptyRevisionClearsSyncCue()
        {
            AssertOutcome(Apply(Document(genres: "[]")), SyncResultStatus.Applied, changed: true);
            var outcome = Apply(Document(genres: "[]", cues: "[]", memory: "[]", loops: "[]"));
            AssertOutcome(outcome, SyncResultStatus.Applied, changed: true);
            using var db = Open();
            Assert.That(db.Table<Cue>().Where(c => c.ContentID == Id).ToList().Any(c => Generator.IsSyncCueUuid(c.UUID)), Is.False);
        }

        [Test]
        public void MoveAtMemoryCapacityAppliesFirstTime()
        {
            using (var db = Open())
            {
                db.Execute("UPDATE djmdContent SET Length=60 WHERE ID=?", Id);
                var count = db.Table<Cue>().Count(c => c.ContentID == Id && c.Kind == 0);
                for (var i = count; i < 9; i++)
                    db.Insert(new Cue { ID = "review" + i, ContentID = Id, Kind = 0, InMsec = 100 + i });
            }
            AssertOutcome(Apply(Document(genres: "[]", cues: "[]", memory: "[{id:'m',position_ms:1000}]")), SyncResultStatus.Applied, changed: true);
            var moved = Document(genres: "[]", cues: "[]", memory: "[{id:'m',position_ms:2000}]");
            AssertOutcome(Apply(moved), SyncResultStatus.Applied, changed: true);
            using (var db = Open())
            {
                var memory = db.Table<Cue>().Where(c => c.ContentID == Id && c.Kind == 0).ToList();
                Assert.That(memory, Has.Count.EqualTo(10));
                Assert.That(memory.Single(c => Generator.IsSyncCueUuid(c.UUID)).InMsec, Is.EqualTo(2000));
            }
            AssertOutcome(Apply(moved), SyncResultStatus.Applied);
        }

        [Test]
        public void ReplayingOverCapacityKeepsTheSameMemoryCue()
        {
            using (var db = Open())
            {
                db.Execute("UPDATE djmdContent SET Length=60 WHERE ID=?", Id);
                var count = db.Table<Cue>().Count(c => c.ContentID == Id && c.Kind == 0);
                for (var i = count; i < 9; i++)
                    db.Insert(new Cue { ID = "review" + i, ContentID = Id, Kind = 0, InMsec = 100 + i });
                db.Insert(new Cue { ID = "88888", ContentID = Id, Kind = 0, InMsec = 5000,
                    UUID = Generator.CreateManagedCueUuid(88888) });
            }
            var document = Document(genres: "[]", cues: "[]", memory:
                "[{id:'early',position_ms:1000},{id:'later',position_ms:5000,label:'validated'}]");
            const string reason = "1 validated cue(s) not applied: memory_cue_limit=1";
            var first = Apply(document);
            AssertOutcome(first, SyncResultStatus.Failed, reason, changed: true);
            Assert.That(first.Unapplied.Single().Id, Is.EqualTo("early"));
            using (var db = Open())
            {
                var memory = db.Table<Cue>().Where(c => c.ContentID == Id && c.Kind == 0).ToList();
                Assert.That(memory, Has.Count.EqualTo(10));
                var selected = memory.Single(c => Generator.IsSyncCueUuid(c.UUID));
                Assert.That(selected.ID, Is.EqualTo("88888"));
                Assert.That(selected.InMsec, Is.EqualTo(5000));
            }

            var before = File.ReadAllBytes(path);
            var backups = Backups();
            var replay = Apply(document);
            Assert.Multiple(() =>
            {
                AssertOutcome(replay, SyncResultStatus.Failed, reason);
                Assert.That(replay.Unapplied.Single().Id, Is.EqualTo("early"));
                Assert.That(File.ReadAllBytes(path).SequenceEqual(before), Is.True);
                Assert.That(Backups(), Is.EquivalentTo(backups));
            });
        }

        [Test]
        public void ManualMemoryCueBlocksEveryEntryAtPosition()
        {
            using (var db = Open())
            {
                db.Execute("UPDATE djmdContent SET Length=60 WHERE ID=?", Id);
                db.Insert(new Cue { ID = "review-manual", ContentID = Id, Kind = 0, InMsec = 1200 });
            }
            var outcome = Apply(Document(genres: "[]", cues: "[]", memory: "[{id:'m',position_ms:1200}]", loops: "[{id:'l',start_ms:1200,end_ms:3000}]"));
            AssertOutcome(outcome, SyncResultStatus.Failed, "2 validated cue(s) not applied: manual_cue_conflict=2");
            Assert.That(outcome.Unapplied.Select(c => c.Id), Is.EquivalentTo(new[] { "m", "l" }));
            using var final = Open();
            Assert.That(final.Get<Cue>("review-manual").InMsec, Is.EqualTo(1200));
        }

        [Test]
        public void ManualCueConflictReportsFailedKeepsManualCueAndRetries()
        {
            using (var db = Open())
            {
                db.Execute("UPDATE djmdContent SET Length=60 WHERE ID=?", Id);
                db.Insert(new Cue { ID = "manual", ContentID = Id, Kind = 2, InMsec = 40000, Comment = "mine" });
            }
            var outcome = Apply(Document(cues: "[{slot:'A',position_ms:1000},{slot:'B',position_ms:2000}]"));
            AssertOutcome(outcome, SyncResultStatus.Failed, "1 validated cue(s) not applied: manual_cue_conflict=1", changed: true);
            Assert.That(outcome.Unapplied, Has.Count.EqualTo(1));
            Assert.That(outcome.Unapplied[0].Slot, Is.EqualTo("B"));
            using (var db = Open())
            {
                Assert.That(db.Get<Cue>("manual").InMsec, Is.EqualTo(40000), "the manual cue is never touched");
                Assert.That(db.Table<Cue>().Any(c => c.ContentID == Id && c.Kind == 1 && c.InMsec == 1000), Is.True, "other cues still written");
            }
            // The slot is freed: the next run completes, and a replay is then unchanged.
            using (var db = Open()) db.Execute("UPDATE djmdCue SET Kind=7 WHERE ID='manual'");
            AssertOutcome(Apply(Document(cues: "[{slot:'A',position_ms:1000},{slot:'B',position_ms:2000}]")),
                SyncResultStatus.Applied, changed: true);
            AssertOutcome(Apply(Document(cues: "[{slot:'A',position_ms:1000},{slot:'B',position_ms:2000}]")),
                SyncResultStatus.Applied);
        }

        [Test]
        public void MemoryCueLimitAndOutsideTrackAreReportedNotApplied()
        {
            using (var db = Open())
            {
                db.Execute("UPDATE djmdContent SET Length=60 WHERE ID=?", Id);
                for (var i = 0; i < WorkflowMemoryCueRuleEngine.MaximumMemoryCues; i++)
                    db.Insert(new Cue { ID = "m" + i, ContentID = Id, Kind = 0, InMsec = 100 + i });
            }
            using var probe = Open();
            var existingMemory = probe.Table<Cue>().Count(c => c.ContentID == Id && c.Kind == 0);
            var memory = "[{id:'m1',position_ms:20000},{id:'m2',position_ms:21000}]";
            var outcome = Apply(Document(genres: "[]", cues: "[]", memory: memory));
            AssertOutcome(outcome, SyncResultStatus.Failed, "2 validated cue(s) not applied: memory_cue_limit=2");
            Assert.That(outcome.Unapplied.Select(c => c.Reason), Is.All.EqualTo(SyncUnappliedReasons.MemoryCueLimit));
            using (var db = Open())
                Assert.That(db.Table<Cue>().Count(c => c.ContentID == Id && c.Kind == 0),
                    Is.EqualTo(existingMemory), "nothing inserted past the limit");

            // Positions beyond the track end.
            var past = Apply(Document(genres: "[]", cues: "[{slot:'A',position_ms:61500}]", memory: "[{id:'m9',position_ms:70000}]"));
            AssertOutcome(past, SyncResultStatus.Failed, "2 validated cue(s) not applied: outside_track=2");
            Assert.That(past.Unapplied.Select(c => c.Reason), Is.All.EqualTo(SyncUnappliedReasons.OutsideTrack));
        }

        [Test]
        public void DryRunListsUnappliedAndWritesNothing()
        {
            using (var db = Open()) db.Insert(new Cue { ID = "manual", ContentID = Id, Kind = 2, InMsec = 40000 });
            config.DryRun = true;
            guard = NewGuard();
            var before = File.ReadAllBytes(path);
            var files = Directory.GetFiles(dir).OrderBy(f => f).ToArray();
            var outcome = Apply(Document(cues: "[{slot:'B',position_ms:2000}]"));
            Assert.That(outcome.Deferred, Is.False);
            Assert.That(outcome.Status, Is.EqualTo(SyncResultStatus.Failed));
            Assert.That(outcome.Reason, Is.EqualTo("1 validated cue(s) not applied: manual_cue_conflict=1"));
            Assert.That(outcome.Unapplied, Has.Count.EqualTo(1));
            Assert.That(File.ReadAllBytes(path), Is.EqualTo(before));
            Assert.That(Directory.GetFiles(dir).OrderBy(f => f), Is.EqualTo(files));
        }

        [Test]
        public void OneOriginalBackupAcrossTracksAndPerTrackRollback()
        {
            var before = File.ReadAllBytes(path);
            Assert.That(importer.ApplySync(guard, db => null), Is.EqualTo(SyncWrite.Unchanged));
            Assert.That(guard.BackupPath, Is.Null);
            SyncWrite Write(int index, bool fail = false) => importer.ApplySync(guard, db => () =>
            {
                db.Execute("UPDATE djmdContent SET Title='sync' WHERE ID=(SELECT ID FROM djmdContent ORDER BY ID LIMIT 1 OFFSET ?)", index);
                if (fail) throw new InvalidDataException();
            });
            Assert.That(Write(0), Is.EqualTo(SyncWrite.Applied));
            running = true;
            Assert.That(Write(1), Is.EqualTo(SyncWrite.Deferred));
            running = false;
            Assert.Throws<InvalidDataException>(() => Write(1, true));
            using (var db = Open()) Assert.That(db.ExecuteScalar<int>("SELECT count(*) FROM djmdContent WHERE Title='sync'"), Is.EqualTo(1));
            Assert.That(Write(1), Is.EqualTo(SyncWrite.Applied));
            Assert.That(File.ReadAllBytes(Backups().Single()), Is.EqualTo(before));
        }
    }
}
