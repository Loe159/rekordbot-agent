using CueGen.Workflow;
using Newtonsoft.Json;
using NUnit.Framework;
using SQLite;
using System;
using System.IO;
using System.Linq;

namespace CueGen.Test
{
    /// <summary>
    /// Rekordbox running under Wine stores track paths as Windows drive paths (C:/users/...).
    /// These tests use a copied fixture database and a throwaway "drive_c" directory, never a real Wine prefix.
    /// </summary>
    [TestFixture]
    public class WorkflowWinePathTests
    {
        private const string TargetContentId = "21372204";
        private const string FileName = "Microgainz - Mutex.mp3";
        private const string WindowsPath = "C:/users/dj/Music/" + FileName;
        private string databasePath;
        private string wineDirectory;
        private string driveC;
        private string localPath;

        [SetUp]
        public void SetUp()
        {
            var testDirectory = TestContext.CurrentContext.TestDirectory;
            var id = Guid.NewGuid().ToString("N");
            databasePath = Path.Combine(testDirectory, "workflow-wine-" + id + ".db");
            File.Copy(Path.Combine(testDirectory, "test.db"), databasePath);
            LocalUsnFixture.AddCounter(databasePath);

            wineDirectory = Path.Combine(testDirectory, "wine-" + id);
            driveC = Path.Combine(wineDirectory, "drive_c");
            var music = Path.Combine(driveC, "users", "dj", "Music");
            Directory.CreateDirectory(music);
            localPath = Path.Combine(music, FileName);
            File.Copy(Path.Combine(testDirectory, "content", FileName), localPath);

            SetFolderPath(TargetContentId, WindowsPath);
        }

        [TearDown]
        public void TearDown()
        {
            if (File.Exists(databasePath))
                File.Delete(databasePath);
            if (Directory.Exists(wineDirectory))
                Directory.Delete(wineDirectory, recursive: true);
        }

        [Test]
        public void ImportWithoutMapCannotFindWindowsPathAndHintsAtTheMap()
        {
            var result = CreateImportService(mapped: false, dryRun: true).ImportJson(CreateJson(WindowsPath));

            Assert.That(result.Success, Is.False);
            Assert.That(result.Errors, Has.Some.Contains("does not exist"));
            if (!System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform(System.Runtime.InteropServices.OSPlatform.Windows))
                Assert.That(result.Errors, Has.Some.Contains("drive C:"));
        }

        [Test]
        public void MappedDryRunResolvesTrackWithoutChangingDatabaseBytes()
        {
            var before = File.ReadAllBytes(databasePath);

            var result = CreateImportService(mapped: true, dryRun: true).ImportJson(CreateJson(WindowsPath));

            Assert.That(result.Success, Is.True, string.Join(Environment.NewLine, result.Errors));
            Assert.That(result.ContentId, Is.EqualTo(TargetContentId));
            Assert.That(result.Changes, Is.Not.Empty);
            Assert.That(File.ReadAllBytes(databasePath), Is.EqualTo(before));
        }

        [Test]
        public void MappedImportIsIdempotentAndNeverRewritesTheStoredPath()
        {
            var json = CreateJson(WindowsPath);

            var first = CreateImportService(mapped: true, dryRun: false).ImportJson(json);
            var second = CreateImportService(mapped: true, dryRun: false).ImportJson(json);

            Assert.That(first.Success, Is.True, string.Join(Environment.NewLine, first.Errors));
            Assert.That(first.Changes, Is.Not.Empty);
            Assert.That(second.Success, Is.True, string.Join(Environment.NewLine, second.Errors));
            Assert.That(second.Changes, Is.Empty);
            Assert.That(GetFolderPath(TargetContentId), Is.EqualTo(WindowsPath));
            Assert.That(Directory.GetFileSystemEntries(Path.GetDirectoryName(databasePath), "C:*"), Is.Empty);
        }

        [Test]
        public void DocumentMayCarryTheLocalOrTheWindowsPath()
        {
            var service = CreateImportService(mapped: true, dryRun: true);

            var windows = service.ImportJson(CreateJson(WindowsPath));
            var local = service.ImportJson(CreateJson(localPath));

            Assert.That(windows.Success, Is.True, string.Join(Environment.NewLine, windows.Errors));
            Assert.That(local.Success, Is.True, string.Join(Environment.NewLine, local.Errors));
            Assert.That(local.ContentId, Is.EqualTo(windows.ContentId));
        }

        [Test]
        public void BackslashFolderPathResolves()
        {
            SetFolderPath(TargetContentId, "C:\\users\\dj\\Music\\" + FileName);

            var result = CreateImportService(mapped: true, dryRun: true).ImportJson(CreateJson(localPath));

            Assert.That(result.Success, Is.True, string.Join(Environment.NewLine, result.Errors));
            Assert.That(result.ContentId, Is.EqualTo(TargetContentId));
        }

        [Test]
        public void CatalogReportsTheMappedLocalFile()
        {
            using (var database = OpenDatabase())
                database.CreateTable<Artist>();

            var unmapped = new RekordboxTrackCatalog(CreateConfig(mapped: false)).Load()
                .Single(candidate => candidate.ContentId == TargetContentId);
            var mapped = new RekordboxTrackCatalog(CreateConfig(mapped: true)).Load()
                .Single(candidate => candidate.ContentId == TargetContentId);

            Assert.That(unmapped.FileExists, Is.False);
            Assert.That(mapped.FileExists, Is.True);
            Assert.That(mapped.Path, Is.EqualTo(Path.GetFullPath(localPath)));
        }

        [Test]
        public void HotCueGenerationSelectsByWindowsGlobAndLocatesStemFilesThroughTheMap()
        {
            File.Copy(localPath, Path.Combine(Path.GetDirectoryName(localPath), "Microgainz - Mutex_vocal.mp3"));
            using (var database = OpenDatabase())
            {
                database.CreateTable<Playlist>();
                database.CreateTable<SongPlaylist>();
            }
            var before = File.ReadAllBytes(databasePath);

            var unmapped = CreateHotCueService(mapped: false).Generate();
            var mapped = CreateHotCueService(mapped: true).Generate();

            Assert.That(mapped.Success, Is.True, string.Join(Environment.NewLine, mapped.Errors.Concat(mapped.Tracks.SelectMany(track => track.Errors))));
            Assert.That(mapped.SelectedCount, Is.EqualTo(1));
            Assert.That(mapped.Tracks.Single().ContentId, Is.EqualTo(TargetContentId));
            Assert.That(mapped.Tracks.Single().Warnings, Has.Some.Contains("exists but is not an analyzed Rekordbox content row"));
            Assert.That(unmapped.Tracks.Single().Warnings, Has.Some.Contains("no analyzed vocal stem content row"));
            Assert.That(File.ReadAllBytes(databasePath), Is.EqualTo(before));
        }

        [Test]
        public void HotCueGenerationFindsWindowsVocalStemRow()
        {
            using (var database = OpenDatabase())
            {
                database.CreateTable<Playlist>();
                database.CreateTable<SongPlaylist>();
                var original = database.Table<Content>().Single(item => item.ID == TargetContentId);
                var stem = database.Table<Content>().First(item => item.ID != TargetContentId);
                stem.FolderPath = "C:\\users\\dj\\Music\\Microgainz - Mutex_vocal.mp3";
                stem.AnalysisDataPath = original.AnalysisDataPath;
                stem.Analysed = 1;
                database.Update(stem);
            }

            var result = CreateHotCueService(mapped: true).Generate();

            Assert.That(result.Success, Is.True, string.Join(Environment.NewLine, result.Errors.Concat(result.Tracks.SelectMany(track => track.Errors))));
            Assert.That(result.SelectedCount, Is.EqualTo(1));
            Assert.That(result.Tracks.Single().HotCues.Select(cue => cue.Slot), Does.Contain("B"));
        }

        private Config CreateConfig(bool mapped, bool dryRun = true)
        {
            return new Config
            {
                DatabasePath = databasePath,
                UseSqlCipher = false,
                DryRun = dryRun,
                FileGlob = "C:/users/dj/Music/**/*.mp3",
                PathMap = mapped
                    ? WorkflowPathMap.Parse("C:=" + driveC, "--path-map")
                    : WorkflowPathMap.Empty
            };
        }

        private WorkflowImportService CreateImportService(bool mapped, bool dryRun)
        {
            return new WorkflowImportService(CreateConfig(mapped, dryRun));
        }

        private WorkflowHotCueGenerationService CreateHotCueService(bool mapped)
        {
            return new WorkflowHotCueGenerationService(CreateConfig(mapped));
        }

        private SQLiteConnection OpenDatabase()
        {
            return new SQLiteConnection(new Generator(CreateConfig(mapped: false, dryRun: false)).ConnectionString);
        }

        private void SetFolderPath(string contentId, string folderPath)
        {
            using var database = OpenDatabase();
            database.Execute("UPDATE djmdContent SET FolderPath = ? WHERE ID = ?", folderPath, contentId);
        }

        private string GetFolderPath(string contentId)
        {
            using var database = OpenDatabase();
            return database.Table<Content>().Single(item => item.ID == contentId).FolderPath;
        }

        private static string CreateJson(string trackPath)
        {
            var document = new WorkflowImportDocument
            {
                SchemaVersion = "2.0",
                Track = new WorkflowTrackIdentity { Path = trackPath, Title = "Mutex" },
                Status = "Tags",
                Mood = new WorkflowMood { Color = "Red", Label = "Énergie" },
                Energy = 4
            };
            return JsonConvert.SerializeObject(document, Formatting.Indented, new JsonSerializerSettings
            {
                NullValueHandling = NullValueHandling.Ignore
            });
        }
    }
}
