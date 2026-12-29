using CueGen.Workflow;
using Newtonsoft.Json;
using NUnit.Framework;
using SQLite;
using System;
using System.IO;
using System.Linq;

namespace CueGen.Test
{
    // test.db has no agentRegistry table: temporary copies get the counter Rekordbox maintains.
    internal static class LocalUsnFixture
    {
        // Above every rb_local_usn of test.db, as in a consistent library.
        public const long Start = 30000;

        public static void AddCounter(string path, long value = Start)
        {
            using var database = new SQLiteConnection(path);
            database.Execute("CREATE TABLE agentRegistry (registry_id VARCHAR(255) PRIMARY KEY, int_1 BIGINT)");
            database.Execute("INSERT INTO agentRegistry (registry_id, int_1) VALUES ('localUpdateCount', ?), ('other', 7)", value);
        }

        public static long Read(SQLiteConnection database) =>
            database.ExecuteScalar<long>("SELECT int_1 FROM agentRegistry WHERE registry_id = 'localUpdateCount'");
    }

    [TestFixture]
    public class LocalUsnTests
    {
        private const string ContentId = "21372204";
        private const long Start = 718;
        private string directory;
        private string path;
        private Config config;

        [SetUp]
        public void SetUp()
        {
            directory = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString())).FullName;
            path = Path.Combine(directory, "master.db");
            File.Copy(Path.Combine(TestContext.CurrentContext.TestDirectory, "test.db"), path);
            LocalUsnFixture.AddCounter(path, Start);
            var track = Path.Combine(Directory.CreateDirectory(Path.Combine(directory, "content")).FullName, "Microgainz - Mutex.mp3");
            File.WriteAllBytes(track, Array.Empty<byte>());
            config = new Config { DatabasePath = path, UseSqlCipher = false };
            using var database = Open();
            database.CreateTable<Playlist>();
            database.CreateTable<SongPlaylist>();
            database.CreateTable<Genre>();
        }

        [TearDown]
        public void TearDown() => Directory.Delete(directory, true);

        private SQLiteConnection Open() => new(new Generator(config).ConnectionString);

        private long Counter()
        {
            using var database = Open();
            return LocalUsnFixture.Read(database);
        }

        private string ImportJson() => JsonConvert.SerializeObject(new
        {
            schema_version = "2.0",
            track = new { title = "Mutex", path = Path.Combine(directory, "content", "Microgainz - Mutex.mp3") },
            status = "Tags",
            energy = 3,
            mood = new { color = "Red", label = "Énergie" },
            my_tags = new { genres = new[] { "House" }, year_origin = new string[0], situations = new string[0] }
        });

        [Test]
        public void EveryWrittenRowTakesTheNextGlobalValue()
        {
            using var database = Open();
            database.RunInTransaction(() =>
            {
                var repository = new RekordboxWorkflowRepository(database);
                var content = repository.GetContents().Single(item => item.ID == ContentId);
                var genreId = repository.EnsureGenre("Global USN genre");
                repository.UpdateMetadata(content, null, null, genreId);
                repository.SyncCategory(ContentId, "Global USN category", new[] { "A" });
            });

            var root = database.Table<MyTag>().Single(tag => tag.Name == "Global USN category");
            var tag = database.Table<MyTag>().Single(item => item.ParentId == root.ID);
            var relation = database.Table<SongMyTag>().Single(item => item.MyTagID == tag.ID);
            Assert.That(new[]
            {
                database.Table<Genre>().Single().rb_local_usn,
                database.Find<Content>(ContentId).rb_local_usn,
                root.rb_local_usn,
                tag.rb_local_usn,
                relation.rb_local_usn
            }, Is.EqualTo(new long?[] { 719, 720, 721, 722, 723 }));
            Assert.That(LocalUsnFixture.Read(database), Is.EqualTo(723));
            Assert.That(database.ExecuteScalar<long>("SELECT int_1 FROM agentRegistry WHERE registry_id = 'other'"), Is.EqualTo(7));
        }

        [Test]
        public void HotCuesAndTheirAggregateFollowTheCounter()
        {
            var taxonomy = WorkflowTaxonomy.LoadDefault();
            var mapping = taxonomy.HotCues["A"];
            using var database = Open();
            void Sync(int position) => database.RunInTransaction(() =>
            {
                var repository = new RekordboxWorkflowRepository(database);
                repository.SyncHotCues(
                    repository.GetContents().Single(item => item.ID == ContentId),
                    new[] { new WorkflowHotCue { Slot = "A", PositionMs = position, Name = mapping.Name, Color = mapping.Color, PhraseStartVerified = true } },
                    taxonomy);
            });

            database.Execute("DELETE FROM djmdCue WHERE ContentID = ? AND Kind <> 0", ContentId);
            Sync(1000);
            var cue = database.Table<Cue>().Single(item => item.ContentID == ContentId && item.Kind == 1);
            var aggregate = database.Table<ContentCue>().Single(item => item.ContentID == ContentId);
            Assert.That((cue.rb_local_usn, aggregate.rb_local_usn), Is.EqualTo(((long?)719, (long?)720)));
            Assert.That(new RekordboxWorkflowRepository(database).IsContentCueConsistent(ContentId), Is.True);

            Sync(1000);
            Assert.That(LocalUsnFixture.Read(database), Is.EqualTo(720), "an unchanged cue allocates nothing");

            Sync(2000);
            Assert.That(database.Find<Cue>(cue.ID).rb_local_usn, Is.EqualTo(721));
            Assert.That(LocalUsnFixture.Read(database), Is.EqualTo(722));
        }

        [Test]
        public void DeletionAdvancesTheCounterOnce()
        {
            using var database = Open();
            void Sync(params string[] names) => database.RunInTransaction(() =>
                new RekordboxWorkflowRepository(database).SyncCategory(ContentId, "Deletion", names));
            Sync("A");
            var before = LocalUsnFixture.Read(database);
            var relations = database.Table<SongMyTag>().Count();

            Sync();

            Assert.That(database.Table<SongMyTag>().Count(), Is.EqualTo(relations - 1));
            Assert.That(LocalUsnFixture.Read(database), Is.EqualTo(before + 1));
            Assert.That(database.Table<SongMyTag>().Any(item => item.rb_local_usn == before + 1), Is.False);
        }

        [Test]
        public void RenumberedPlaylistRowsShareOneValue()
        {
            using var database = Open();
            database.RunInTransaction(() => new RekordboxWorkflowRepository(database).SyncPlaylists(ContentId, new[] { "Genre/House" }));
            var playlistId = database.Table<SongPlaylist>().Single().PlaylistID;
            foreach (var number in new[] { 2, 3 })
                database.Insert(new SongPlaylist { ID = "other" + number, UUID = "other" + number, PlaylistID = playlistId, ContentID = "other" + number, TrackNo = number });
            var before = LocalUsnFixture.Read(database);

            database.RunInTransaction(() => new RekordboxWorkflowRepository(database).SyncPlaylists(ContentId, new string[0]));

            var rows = database.Table<SongPlaylist>().OrderBy(item => item.TrackNo).ToList();
            Assert.That(rows.Select(item => item.TrackNo), Is.EqualTo(new int?[] { 1, 2 }));
            Assert.That(rows.Select(item => item.rb_local_usn), Is.All.EqualTo(before + 2), "one step for the deletion, one for the move");
            Assert.That(LocalUsnFixture.Read(database), Is.EqualTo(before + 2));
        }

        [Test]
        public void RollbackRestoresTheCounterAndTheSameRepositoryResumesFromIt()
        {
            using var database = Open();
            var repository = new RekordboxWorkflowRepository(database);
            Assert.Throws<InvalidDataException>(() => database.RunInTransaction(() =>
            {
                repository.EnsureGenre("Rolled back");
                Assert.That(LocalUsnFixture.Read(database), Is.EqualTo(719));
                throw new InvalidDataException();
            }));
            Assert.That(LocalUsnFixture.Read(database), Is.EqualTo(Start));
            Assert.That(database.Table<Genre>().Count(), Is.Zero);

            database.RunInTransaction(() => repository.EnsureGenre("Kept"));
            Assert.That(database.Table<Genre>().Single().rb_local_usn, Is.EqualTo(719));
        }

        [Test]
        public void AllocationOutsideATransactionIsRefused()
        {
            using var database = Open();
            Assert.Throws<InvalidOperationException>(() => new LocalUsnAllocator(database).Next());
            Assert.That(LocalUsnFixture.Read(database), Is.EqualTo(Start));
        }

        [Test]
        public void ImportAdvancesTheCounterOnceAndDryRunOrReplayLeaveItAlone()
        {
            config.DryRun = true;
            var bytes = File.ReadAllBytes(path);
            var planned = new WorkflowImportService(config).ImportJson(ImportJson());
            Assert.That(planned.Success, Is.True, string.Join(Environment.NewLine, planned.Errors));
            Assert.That(planned.Changes, Is.Not.Empty);
            Assert.That(File.ReadAllBytes(path), Is.EqualTo(bytes));

            config.DryRun = false;
            Assert.That(new WorkflowImportService(config).ImportJson(ImportJson()).Success, Is.True);
            var after = Counter();
            Assert.That(after, Is.GreaterThan(Start));

            var replay = new WorkflowImportService(config).ImportJson(ImportJson());
            Assert.That(replay.Changes, Is.Empty);
            Assert.That(Counter(), Is.EqualTo(after));
        }

        [TestCase("DROP TABLE agentRegistry")]
        [TestCase("DELETE FROM agentRegistry WHERE registry_id = 'localUpdateCount'")]
        [TestCase("UPDATE agentRegistry SET int_1 = NULL WHERE registry_id = 'localUpdateCount'")]
        public void ImportWithoutCounterIsRefusedBeforeAnyWrite(string breakCounter)
        {
            using (var database = Open())
                database.Execute(breakCounter);
            var bytes = File.ReadAllBytes(path);

            foreach (var dryRun in new[] { true, false })
            {
                config.DryRun = dryRun;
                var result = new WorkflowImportService(config).ImportJson(ImportJson());
                Assert.That(result.Success, Is.False);
                Assert.That(result.Errors.Single(), Does.Contain("agentRegistry.localUpdateCount"));
                Assert.That(File.ReadAllBytes(path), Is.EqualTo(bytes));
            }
        }
    }
}
