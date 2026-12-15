using System;
using System.IO;
using System.Linq;
using NUnit.Framework;
using SQLite;

namespace CueGen.Test
{
    [TestFixture]
    public class RekordboxSchemaReportTests
    {
        private string directory;

        [SetUp]
        public void SetUp()
        {
            directory = Path.Combine(Path.GetTempPath(), "rekordbot-report-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
        }

        [TearDown]
        public void TearDown()
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }

        private string CopyFixture()
        {
            var path = Path.Combine(directory, "master.db");
            File.Copy(Path.Combine(TestContext.CurrentContext.TestDirectory, "test.db"), path);
            return path;
        }

        private static SQLiteConnection Open(string path, bool readOnly = false) =>
            new(new Generator(new Config { DatabasePath = path, UseSqlCipher = false, DryRun = readOnly }).ConnectionString);

        private string CreateCompleteDatabase()
        {
            var path = Path.Combine(directory, "complete.db");
            using var db = Open(path);
            db.CreateTable<Content>();
            db.CreateTable<Artist>();
            db.CreateTable<Cue>();
            db.CreateTable<ContentCue>();
            db.CreateTable<MyTag>();
            db.CreateTable<SongMyTag>();
            db.CreateTable<Playlist>();
            db.CreateTable<SongPlaylist>();
            db.CreateTable<Key>();
            db.CreateTable<Genre>();
            db.Execute("CREATE TABLE djmdProperty (DBID VARCHAR(255) PRIMARY KEY, DBVersion VARCHAR(255))");
            db.Execute("INSERT INTO djmdProperty (DBID, DBVersion) VALUES ('1', '6000')");
            db.Execute("CREATE TABLE agentRegistry (registry_id VARCHAR(255) PRIMARY KEY, int_1 INTEGER)");
            db.Execute("INSERT INTO agentRegistry (registry_id, int_1) VALUES ('localUpdateCount', 42)");
            return path;
        }

        [Test]
        public void ReportOnFixtureListsAbsentRegistryTablesAsNull()
        {
            using var db = Open(CopyFixture(), readOnly: true);

            var report = RekordboxSchemaReport.Inspect(db);

            Assert.IsNull(report.DbVersion);
            Assert.IsNull(report.LocalUpdateCount);
            Assert.IsFalse(report.Tables.Single(t => t.Name == "djmdPlaylist").Exists);
            Assert.IsFalse(report.Tables.Single(t => t.Name == "djmdSongPlaylist").Exists);
            Assert.IsFalse(report.Tables.Single(t => t.Name == "djmdGenre").Exists);
            Assert.IsTrue(report.Tables.Single(t => t.Name == "djmdContent").Exists);
            Assert.IsFalse(report.IsWriteCompatible);
            StringAssert.Contains("djmdPlaylist: MISSING TABLE", report.ToText());
        }

        [Test]
        public void ReportReadsDbVersionAndLocalUpdateCount()
        {
            using var db = Open(CreateCompleteDatabase(), readOnly: true);

            var report = RekordboxSchemaReport.Inspect(db);

            Assert.AreEqual("6000", report.DbVersion);
            Assert.AreEqual(42, report.LocalUpdateCount);
            Assert.That(report.Tables.All(t => t.Exists && t.MissingColumns.Count == 0));
            Assert.IsTrue(report.IsWriteCompatible);
            StringAssert.Contains("Write compatible: yes", report.ToText());
        }

        [Test]
        public void ReportFlagsMissingMappedColumn()
        {
            var path = CreateCompleteDatabase();
            using (var db = Open(path))
            {
                db.DropTable<Cue>();
                var columns = db.GetMapping<Cue>().Columns.Select(c => c.Name).Where(c => c != "ContentUUID");
                db.Execute($"CREATE TABLE djmdCue ({string.Join(", ", columns)})");
            }

            using var readOnly = Open(path, readOnly: true);
            var report = RekordboxSchemaReport.Inspect(readOnly);

            CollectionAssert.AreEqual(new[] { "ContentUUID" }, report.Tables.Single(t => t.Name == "djmdCue").MissingColumns);
            Assert.IsFalse(report.IsWriteCompatible);
            StringAssert.Contains("missing mapped columns: ContentUUID", report.ToText());
        }

        [Test]
        public void ReportListsExtraColumnsWithoutFailing()
        {
            var path = CreateCompleteDatabase();
            using (var db = Open(path))
                db.Execute("ALTER TABLE djmdContent ADD COLUMN Rb7Probe TEXT");

            using var readOnly = Open(path, readOnly: true);
            var report = RekordboxSchemaReport.Inspect(readOnly);

            CollectionAssert.Contains(report.Tables.Single(t => t.Name == "djmdContent").ExtraColumns, "Rb7Probe");
            Assert.IsTrue(report.IsWriteCompatible);
        }

        [Test]
        public void ReportDoesNotModifyDatabase()
        {
            var path = CopyFixture();
            var copy = Path.Combine(directory, "reference.db");
            File.Copy(path, copy);

            using (var db = Open(path, readOnly: true))
                RekordboxSchemaReport.Inspect(db).ToText();

            Assert.IsTrue(RekordboxSafety.FilesMatch(copy, path));
            CollectionAssert.AreEquivalent(new[] { "master.db", "reference.db" },
                Directory.GetFiles(directory).Select(Path.GetFileName));
        }

        [Test]
        public void ReportTextContainsNoRowValues()
        {
            const string sentinel = "SENTINEL-TITLE-7f3a";
            var path = CreateCompleteDatabase();
            using (var db = Open(path))
                db.Execute("INSERT INTO djmdContent (ID, Title, FolderPath, created_at, updated_at) VALUES ('1', ?, ?, '2026-01-01', '2026-01-01')",
                    sentinel, "/music/" + sentinel + ".mp3");

            using var readOnly = Open(path, readOnly: true);
            var text = RekordboxSchemaReport.Inspect(readOnly).ToText();

            StringAssert.Contains("djmdContent: rows=1", text);
            StringAssert.DoesNotContain(sentinel, text);
        }

        [Test]
        public void MaxLocalUsnExceedingLocalUpdateCountIsVisible()
        {
            var path = CreateCompleteDatabase();
            using (var db = Open(path))
                db.Execute("INSERT INTO djmdContent (ID, rb_local_usn, created_at, updated_at) VALUES ('1', 100, '2026-01-01', '2026-01-01')");

            using var readOnly = Open(path, readOnly: true);
            var report = RekordboxSchemaReport.Inspect(readOnly);
            var text = report.ToText();

            Assert.AreEqual(42, report.LocalUpdateCount);
            Assert.AreEqual(100, report.Tables.Single(t => t.Name == "djmdContent").MaxLocalUsn);
            StringAssert.Contains("agentRegistry localUpdateCount: 42", text);
            StringAssert.Contains("max rb_local_usn=100", text);
        }
    }
}
