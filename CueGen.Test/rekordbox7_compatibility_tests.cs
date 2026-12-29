using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using CueGen.Analysis;
using CueGen.Workflow;
using NUnit.Framework;
using SQLite;

namespace CueGen.Test
{
    /// <summary>
    /// Characterization tests backing Docs/agent/09_rekordbox7_spike.md.
    /// They describe what the existing code already does; they never touch the fixture files.
    /// </summary>
    [TestFixture]
    public class Rekordbox7CompatibilityTests
    {
        private const uint Pqt2Magic = 0x50515432;
        private string directory;

        [SetUp]
        public void SetUp()
        {
            directory = Path.Combine(Path.GetTempPath(), "rekordbot-rb7-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
        }

        [TearDown]
        public void TearDown()
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }

        [Test]
        public void SqlCipherDatabaseRoundTripsWithRekordboxSettingsOnThisPlatform()
        {
            var databasePath = Path.Combine(directory, "master.db");
            var generator = new Generator(new Config { DatabasePath = databasePath, UseSqlCipher = true, DryRun = false });

            using (var database = new SQLiteConnection(generator.ConnectionString))
            {
                database.Execute("CREATE TABLE probe (ID TEXT PRIMARY KEY)");
                database.Execute("INSERT INTO probe (ID) VALUES ('1')");
            }

            using (var database = new SQLiteConnection(generator.ConnectionString))
            {
                Assert.That(database.ExecuteScalar<int>("SELECT COUNT(*) FROM probe"), Is.EqualTo(1));
                Assert.That(database.ExecuteScalar<string>("PRAGMA cipher_version"), Does.StartWith("4."));
            }

            var header = new byte[15];
            using (var stream = File.OpenRead(databasePath))
                Assert.That(stream.Read(header, 0, header.Length), Is.EqualTo(header.Length));
            Assert.That(Encoding.ASCII.GetString(header), Is.Not.EqualTo("SQLite format 3"));

            Assert.Throws<SQLiteException>(() =>
            {
                using var plain = new SQLiteConnection(new SQLiteConnectionString(databasePath, SQLiteOpenFlags.ReadOnly, false));
                plain.ExecuteScalar<int>("SELECT COUNT(*) FROM sqlite_master");
            });
        }

        [TestCaseSource(nameof(AnlzFixtures))]
        public void AnlzFixturesRoundTripByteForByte(string relativePath)
        {
            var bytes = File.ReadAllBytes(FixturePath(relativePath));

            CollectionAssert.AreEqual(bytes, Anlz.Deserialize(bytes).Serialize());
        }

        [Test]
        public void BeatGridEditOnlyChangesPqtzSection()
        {
            var relativePath = AnlzFixtures().First(path => path.EndsWith(".DAT", StringComparison.Ordinal));
            var original = File.ReadAllBytes(FixturePath(relativePath));
            var anlz = Anlz.Deserialize(original);
            var grid = (BeatGridSection)anlz.Sections.Single(section => section.Magic == AnlzMagic.PQTZ).Content;
            var newTime = grid.Beats[0].Time + 1;
            grid.Beats[0].Time = newTime;

            var edited = anlz.Serialize();

            var reparsed = Anlz.Deserialize(edited);
            var reparsedGrid = (BeatGridSection)reparsed.Sections.Single(section => section.Magic == AnlzMagic.PQTZ).Content;
            Assert.That(reparsedGrid.Beats[0].Time, Is.EqualTo(newTime));
            Assert.That(edited.Length, Is.EqualTo(original.Length));

            var before = SplitSections(original);
            var after = SplitSections(edited);
            Assert.That(after.Select(section => section.Magic), Is.EqualTo(before.Select(section => section.Magic)));
            for (var i = 0; i < before.Count; i++)
            {
                if (before[i].Magic == (uint)AnlzMagic.PQTZ)
                    CollectionAssert.AreNotEqual(before[i].Bytes, after[i].Bytes);
                else
                    CollectionAssert.AreEqual(before[i].Bytes, after[i].Bytes, "section {0} changed", MagicName(before[i].Magic));
            }
        }

        [Test]
        public void ExtFileKeepsUnknownPqt2SectionThroughRoundTrip()
        {
            var relativePath = AnlzFixtures().First(path =>
                path.EndsWith(".EXT", StringComparison.Ordinal)
                && SplitSections(File.ReadAllBytes(FixturePath(path))).Any(section => section.Magic == Pqt2Magic));
            var original = File.ReadAllBytes(FixturePath(relativePath));

            var anlz = Anlz.Deserialize(original);
            var pqt2 = anlz.Sections.Single(section => (uint)section.Magic == Pqt2Magic);
            Assert.That(pqt2.Content, Is.TypeOf<UnknownSection>());

            var before = SplitSections(original).Single(section => section.Magic == Pqt2Magic);
            var after = SplitSections(anlz.Serialize()).Single(section => section.Magic == Pqt2Magic);
            CollectionAssert.AreEqual(before.Bytes, after.Bytes);
        }

        [Test]
        public void MetadataUpdatePreservesColumnsUnknownToModels()
        {
            var databasePath = Path.Combine(directory, "test.db");
            File.Copy(Path.Combine(TestContext.CurrentContext.TestDirectory, "test.db"), databasePath);
            LocalUsnFixture.AddCounter(databasePath);
            var config = new Config { DatabasePath = databasePath, UseSqlCipher = false, DryRun = false };

            string contentId;
            string newColor;
            using (var database = new SQLiteConnection(new Generator(config).ConnectionString))
            {
                database.Execute("ALTER TABLE djmdContent ADD COLUMN Rb7Probe TEXT");
                var content = database.Table<Content>().First();
                contentId = content.ID;
                newColor = content.ColorID == "5" ? "6" : "5";
                database.Execute("UPDATE djmdContent SET Rb7Probe = 'keep' WHERE ID = ?", contentId);

                database.RunInTransaction(() =>
                {
                    var repository = new RekordboxWorkflowRepository(database);
                    var target = repository.GetContents().Single(item => item.ID == contentId);
                    repository.UpdateMetadata(target, newColor, target.Rating == 3 ? 4 : 3);
                });
            }

            using (var database = new SQLiteConnection(new Generator(config).ConnectionString))
            {
                Assert.That(database.ExecuteScalar<string>("SELECT Rb7Probe FROM djmdContent WHERE ID = ?", contentId), Is.EqualTo("keep"));
                var updated = database.Table<Content>().Single(item => item.ID == contentId);
                Assert.That(updated.ColorID, Is.EqualTo(newColor));
                Assert.That(updated.Rating, Is.EqualTo(3).Or.EqualTo(4));
            }
        }

        private static IEnumerable<string> AnlzFixtures()
        {
            var root = Path.Combine(TestContext.CurrentContext.TestDirectory, "share", "PIONEER", "USBANLZ");
            return Directory.GetFiles(root, "ANLZ0000.*", SearchOption.AllDirectories)
                .Where(path => path.EndsWith(".DAT", StringComparison.Ordinal) || path.EndsWith(".EXT", StringComparison.Ordinal))
                .Select(path => Path.GetRelativePath(TestContext.CurrentContext.TestDirectory, path))
                .OrderBy(path => path, StringComparer.Ordinal)
                .ToList();
        }

        private static string FixturePath(string relativePath) =>
            Path.Combine(TestContext.CurrentContext.TestDirectory, relativePath);

        private static List<(uint Magic, byte[] Bytes)> SplitSections(byte[] file)
        {
            var sections = new List<(uint, byte[])>();
            var offset = (int)ReadUInt32(file, 4);
            while (offset + 12 <= file.Length)
            {
                var length = (int)ReadUInt32(file, offset + 8);
                sections.Add((ReadUInt32(file, offset), file.Skip(offset).Take(length).ToArray()));
                offset += length;
            }
            Assert.That(offset, Is.EqualTo(file.Length), "section lengths must cover the file exactly");
            return sections;
        }

        private static uint ReadUInt32(byte[] bytes, int offset) =>
            (uint)(bytes[offset] << 24 | bytes[offset + 1] << 16 | bytes[offset + 2] << 8 | bytes[offset + 3]);

        private static string MagicName(uint magic) =>
            Encoding.ASCII.GetString(new[] { (byte)(magic >> 24), (byte)(magic >> 16), (byte)(magic >> 8), (byte)magic });
    }
}
