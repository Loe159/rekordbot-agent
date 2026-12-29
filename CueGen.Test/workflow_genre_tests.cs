using CueGen.Workflow;
using NUnit.Framework;
using SQLite;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace CueGen.Test
{
    [TestFixture]
    public class WorkflowGenreTests
    {
        private const string TargetContentId = "21372204";
        private string databasePath;

        [SetUp]
        public void SetUp()
        {
            databasePath = Path.Combine(
                TestContext.CurrentContext.TestDirectory,
                "workflow-genre-" + Guid.NewGuid().ToString("N") + ".db");
            File.Copy(Path.Combine(TestContext.CurrentContext.TestDirectory, "test.db"), databasePath);
            LocalUsnFixture.AddCounter(databasePath);
            using var database = OpenDatabase();
            database.CreateTable<Genre>();
            database.Execute("UPDATE djmdContent SET GenreID = NULL");
        }

        [TearDown]
        public void TearDown()
        {
            if (File.Exists(databasePath))
                File.Delete(databasePath);
        }

        [Test]
        public void FlagOffLeavesGenreColumnAndTableUntouched()
        {
            var result = CreateService(writeGenre: false).ImportJson(CreateJson("House", "Remix"));

            Assert.That(result.Success, Is.True, string.Join(Environment.NewLine, result.Errors));
            Assert.That(result.Changes.Select(change => change.Field), Has.None.EqualTo("genre"));
            using var database = OpenDatabase();
            Assert.That(database.Table<Genre>().Count(), Is.Zero);
            Assert.That(GetContent(database).GenreID, Is.Null);
        }

        [Test]
        public void DryRunReportsGenreChangeAndMutatesNothing()
        {
            InsertGenre("1", "Techno");
            SetContentGenre("1");
            var before = File.ReadAllBytes(databasePath);

            var result = CreateService(dryRun: true).ImportJson(CreateJson("House", "Remix"));

            Assert.That(result.Success, Is.True, string.Join(Environment.NewLine, result.Errors));
            var change = result.Changes.Single(item => item.Field == "genre");
            Assert.That(change.Before, Is.EqualTo("Techno"));
            Assert.That(change.After, Is.EqualTo("House"));
            Assert.That(File.ReadAllBytes(databasePath), Is.EqualTo(before));
        }

        [Test]
        public void ImportWritesPrimaryGenreOnceAndIsIdempotent()
        {
            InsertGenre("7", "Techno", rbLocalUsn: 40);

            var first = CreateService().ImportJson(CreateJson("House", "Remix"));
            var second = CreateService().ImportJson(CreateJson("House", "Remix"));

            Assert.That(first.Success, Is.True, string.Join(Environment.NewLine, first.Errors));
            Assert.That(first.Changes.Single(change => change.Field == "genre").After, Is.EqualTo("House"));
            Assert.That(second.Success, Is.True, string.Join(Environment.NewLine, second.Errors));
            Assert.That(second.Changes.Select(change => change.Field), Has.None.EqualTo("genre"));
            using var database = OpenDatabase();
            var house = database.Table<Genre>().Single(genre => genre.Name == "House");
            Assert.That(house.ID, Is.EqualTo("8"));
            Assert.That(house.rb_local_usn, Is.EqualTo(LocalUsnFixture.Start + 1));
            Assert.That(house.UUID, Is.Not.Null.And.Not.Empty);
            Assert.That(database.Table<Genre>().Count(), Is.EqualTo(2));
            Assert.That(database.Table<Genre>().Any(genre => genre.Name == "Remix"), Is.False);
            Assert.That(GetContent(database).GenreID, Is.EqualTo("8"));
        }

        [Test]
        public void ImportReusesExistingGenreRowByExactName()
        {
            InsertGenre("5", "House");
            InsertGenre("6", "house");

            var result = CreateService().ImportJson(CreateJson("House"));

            Assert.That(result.Success, Is.True, string.Join(Environment.NewLine, result.Errors));
            using var database = OpenDatabase();
            Assert.That(database.Table<Genre>().Count(), Is.EqualTo(2));
            Assert.That(GetContent(database).GenreID, Is.EqualTo("5"));
        }

        [Test]
        public void ChangingGenreKeepsPreviousGenreRowAndOtherTracks()
        {
            InsertGenre("1", "Techno");
            using (var database = OpenDatabase())
                database.Execute("UPDATE djmdContent SET GenreID = '1'");

            var result = CreateService().ImportJson(CreateJson("House"));

            Assert.That(result.Success, Is.True, string.Join(Environment.NewLine, result.Errors));
            using (var database = OpenDatabase())
            {
                Assert.That(database.Table<Genre>().Single(genre => genre.ID == "1").Name, Is.EqualTo("Techno"));
                var houseId = database.Table<Genre>().Single(genre => genre.Name == "House").ID;
                Assert.That(GetContent(database).GenreID, Is.EqualTo(houseId));
                Assert.That(database.Table<Content>().Where(content => content.ID != TargetContentId).ToList()
                    .Select(content => content.GenreID), Is.All.EqualTo("1"));
            }
        }

        [Test]
        public void WriteFailureRollsBackGenreRowAndColumn()
        {
            InsertGenre("1", "Techno");
            SetContentGenre("1");
            using (var database = OpenDatabase())
            {
                database.Execute(
                    "CREATE TRIGGER fail_workflow_relation BEFORE INSERT ON djmdSongMyTag " +
                    "BEGIN SELECT RAISE(ABORT, 'forced workflow failure'); END");
            }

            var result = CreateService().ImportJson(CreateJson("House"));

            Assert.That(result.Success, Is.False);
            Assert.That(result.Errors, Has.Some.Contains("forced workflow failure"));
            using var after = OpenDatabase();
            Assert.That(after.Table<Genre>().Select(genre => genre.Name).ToList(), Is.EqualTo(new[] { "Techno" }));
            Assert.That(GetContent(after).GenreID, Is.EqualTo("1"));
        }

        [Test]
        public void GenreWritePreservesColumnsUnknownToModels()
        {
            InsertGenre("1", "Techno");
            Content before;
            using (var database = OpenDatabase())
            {
                database.Execute("ALTER TABLE djmdGenre ADD COLUMN Rb7Probe TEXT DEFAULT 'default'");
                database.Execute("UPDATE djmdGenre SET Rb7Probe = 'keep'");
                database.Execute("ALTER TABLE djmdContent ADD COLUMN Rb7Probe TEXT");
                database.Execute("UPDATE djmdContent SET Rb7Probe = 'keep'");
                before = GetContent(database);
            }

            var result = CreateService().ImportJson(CreateJson("House"));

            Assert.That(result.Success, Is.True, string.Join(Environment.NewLine, result.Errors));
            using var after = OpenDatabase();
            Assert.That(after.ExecuteScalar<string>("SELECT Rb7Probe FROM djmdGenre WHERE ID = '1'"), Is.EqualTo("keep"));
            Assert.That(after.ExecuteScalar<string>("SELECT Rb7Probe FROM djmdGenre WHERE Name = 'House'"), Is.EqualTo("default"));
            Assert.That(after.ExecuteScalar<int>("SELECT COUNT(*) FROM djmdContent WHERE Rb7Probe IS NOT 'keep'"), Is.Zero);
            var content = GetContent(after);
            Assert.That(content.GenreID, Is.Not.Null);
            Assert.That(content.Title, Is.EqualTo(before.Title));
            Assert.That(content.FolderPath, Is.EqualTo(before.FolderPath));
            Assert.That(content.ArtistID, Is.EqualTo(before.ArtistID));
            Assert.That(content.BPM, Is.EqualTo(before.BPM));
            Assert.That(content.ReleaseYear, Is.EqualTo(before.ReleaseYear));
        }

        [Test]
        public void MissingGenreTableFailsBeforeMutation()
        {
            using (var database = OpenDatabase())
                database.Execute("DROP TABLE djmdGenre");
            var before = File.ReadAllBytes(databasePath);

            var result = CreateService().ImportJson(CreateJson("House"));

            Assert.That(result.Success, Is.False);
            Assert.That(result.Errors, Has.Some.Contains("djmdGenre"));
            Assert.That(File.ReadAllBytes(databasePath), Is.EqualTo(before));
        }

        [Test]
        public void DuplicateGenreNamesFailBeforeMutation()
        {
            InsertGenre("1", "House");
            InsertGenre("2", "House");
            var before = File.ReadAllBytes(databasePath);

            var result = CreateService().ImportJson(CreateJson("House"));

            Assert.That(result.Success, Is.False);
            Assert.That(result.Errors, Has.Some.Contains("Multiple Rekordbox genres named 'House'"));
            Assert.That(File.ReadAllBytes(databasePath), Is.EqualTo(before));
        }

        [Test]
        public void EmptyGenresLeaveGenreColumnUntouched()
        {
            InsertGenre("1", "Techno");
            SetContentGenre("1");

            var result = CreateService().ImportJson(CreateJson());

            Assert.That(result.Success, Is.True, string.Join(Environment.NewLine, result.Errors));
            Assert.That(result.Changes.Select(change => change.Field), Has.None.EqualTo("genre"));
            using var database = OpenDatabase();
            Assert.That(database.Table<Genre>().Count(), Is.EqualTo(1));
            Assert.That(GetContent(database).GenreID, Is.EqualTo("1"));
        }

        private void InsertGenre(string id, string name, long rbLocalUsn = 1)
        {
            using var database = OpenDatabase();
            database.Insert(new Genre
            {
                ID = id,
                Name = name,
                UUID = Guid.NewGuid().ToString(),
                rb_local_usn = rbLocalUsn,
                created_at = DateTime.UtcNow,
                updated_at = DateTime.UtcNow
            });
        }

        private void SetContentGenre(string genreId)
        {
            using var database = OpenDatabase();
            database.Execute("UPDATE djmdContent SET GenreID = ? WHERE ID = ?", genreId, TargetContentId);
        }

        private static Content GetContent(SQLiteConnection database)
        {
            return database.Table<Content>().Single(content => content.ID == TargetContentId);
        }

        private WorkflowImportService CreateService(bool dryRun = false, bool writeGenre = true)
        {
            return new WorkflowImportService(new Config
            {
                DatabasePath = databasePath,
                UseSqlCipher = false,
                DryRun = dryRun,
                WriteGenreColumn = writeGenre
            });
        }

        private SQLiteConnection OpenDatabase()
        {
            return new SQLiteConnection(new Generator(new Config
            {
                DatabasePath = databasePath,
                UseSqlCipher = false
            }).ConnectionString);
        }

        private string CreateJson(params string[] genres)
        {
            var document = new WorkflowImportDocument
            {
                SchemaVersion = "2.0",
                Track = new WorkflowTrackIdentity
                {
                    Path = Path.GetFullPath(Path.Combine(
                        Path.GetDirectoryName(databasePath),
                        "content",
                        "Microgainz - Mutex.mp3")),
                    Title = "Mutex"
                },
                Status = "Tags",
                Mood = new WorkflowMood { Color = "Red", Label = "Énergie" },
                Energy = 3,
                MyTags = new WorkflowMyTags
                {
                    Genres = new List<string>(genres),
                    YearOrigin = new List<string>(),
                    Situations = new List<string>()
                }
            };
            return Newtonsoft.Json.JsonConvert.SerializeObject(document, new Newtonsoft.Json.JsonSerializerSettings
            {
                NullValueHandling = Newtonsoft.Json.NullValueHandling.Ignore
            });
        }
    }
}
