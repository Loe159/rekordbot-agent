using CueGen.Sync;
using System;
using System.IO;
using System.Linq;
using CueGen.Analysis;
using NUnit.Framework;

namespace CueGen.Test
{
    [TestFixture]
    public class MutationSafetyTests
    {
        [Test]
        public void VerifiedBackupMatchesSource()
        {
            var directory = CreateTemporaryDirectory();
            try
            {
                var databasePath = Path.Combine(directory, "fixture.db");
                File.WriteAllBytes(databasePath, new byte[] { 1, 2, 3, 4 });

                var backupPath = RekordboxSafety.CreateVerifiedBackup(databasePath);

                Assert.That(backupPath, Is.Not.EqualTo(databasePath));
                Assert.That(File.Exists(backupPath), Is.True);
                Assert.That(RekordboxSafety.FilesMatch(databasePath, backupPath), Is.True);
            }
            finally
            {
                Directory.Delete(directory, recursive: true);
            }
        }

        [Test]
        public void DryRunStemSeparationCreatesNoFilesOrDirectories()
        {
            var directory = CreateTemporaryDirectory();
            try
            {
                var audioPath = Path.Combine(directory, "track.mp3");
                var outputPath = Path.Combine(directory, "stems");
                File.WriteAllBytes(audioPath, new byte[] { 1 });
                var before = Directory.GetFileSystemEntries(directory).OrderBy(path => path).ToArray();
                var separator = new StemSeparator(outputPath, dryRun: true);

                Assert.That(separator.SeparateStems(audioPath), Is.True);
                Assert.That(Directory.Exists(outputPath), Is.False);
                Assert.That(Directory.GetFileSystemEntries(directory).OrderBy(path => path), Is.EqualTo(before));
            }
            finally
            {
                Directory.Delete(directory, recursive: true);
            }
        }

        [Test]
        public void DryRunBeatGridUpdatePreservesAnalysisBytes()
        {
            var testDirectory = TestContext.CurrentContext.TestDirectory;
            var seedDatabasePath = Path.Combine(testDirectory, "test.db");
            var seedConfig = new Config
            {
                DatabasePath = seedDatabasePath,
                UseSqlCipher = false,
                DryRun = true
            };
            var seedContent = new Generator(seedConfig).GetContents()
                .First(content => !string.IsNullOrEmpty(content.AnalysisDataPath));
            var relativeAnalysisPath = seedContent.AnalysisDataPath
                .Replace('/', Path.DirectorySeparatorChar)
                .Replace('\\', Path.DirectorySeparatorChar)
                .TrimStart(Path.DirectorySeparatorChar);
            var sourceAnalysisPath = Path.Combine(testDirectory, "share", relativeAnalysisPath);
            var directory = CreateTemporaryDirectory();

            try
            {
                var databasePath = Path.Combine(directory, "test.db");
                var analysisPath = Path.Combine(directory, "share", relativeAnalysisPath);
                Directory.CreateDirectory(Path.GetDirectoryName(analysisPath));
                File.Copy(seedDatabasePath, databasePath);
                File.Copy(sourceAnalysisPath, analysisPath);

                var config = new Config
                {
                    DatabasePath = databasePath,
                    UseSqlCipher = false,
                    DryRun = true
                };
                var content = new Generator(config).GetContents()
                    .Single(item => item.ID == seedContent.ID);
                var beats = content.GetBeats(config)
                    .Select(beat => new AnlzBeat
                    {
                        BeatNumber = beat.BeatNumber,
                        Tempo = beat.Tempo,
                        Time = beat.Time
                    })
                    .ToList();
                Assert.That(beats, Is.Not.Empty);
                beats[0].Time++;
                var before = File.ReadAllBytes(analysisPath);

                content.SetBeats(beats, config);

                Assert.That(File.ReadAllBytes(analysisPath), Is.EqualTo(before));
            }
            finally
            {
                Directory.Delete(directory, recursive: true);
            }
        }

        [TestFixture]
        public class SyncGuardTests
        {
            private string directory;
            private string path;

            [SetUp]
            public void CopyFixture()
            {
                directory = CreateTemporaryDirectory();
                path = Path.Combine(directory, "master.db");
                File.Copy(Path.Combine(TestContext.CurrentContext.TestDirectory, "test.db"), path);
            }

            [TearDown]
            public void Cleanup() => Directory.Delete(directory, recursive: true);

            [Test]
            public void FirstChangeBacksUpOnceAndEachTrackRechecksProcess()
            {
                var original = File.ReadAllBytes(path);
                var running = false;
                var guard = new SyncWriteGuard(path, isRunning: () => running);
                Assert.That(guard.CanAccess(), Is.True);
                Assert.That(guard.BackupPath, Is.Null);
                Assert.That(guard.BeforeWrite(), Is.True);
                File.AppendAllText(path, "change");
                Assert.That(guard.BeforeWrite(), Is.True);
                running = true;
                Assert.That(guard.BeforeWrite(), Is.False);
                Assert.That(guard.Deferral, Is.EqualTo(SyncDeferral.RekordboxRunning));
                running = false;
                Assert.That(guard.CanAccess(), Is.True);
                Assert.That(guard.Deferral, Is.Null, "a later success clears the cause");
                Assert.That(File.ReadAllBytes(guard.BackupPath), Is.EqualTo(original));
                Assert.That(Directory.GetFiles(directory), Has.Length.EqualTo(2));
            }

            [Test]
            public void DryRunNeverAuthorizesWriteOrCreatesBackup()
            {
                var guard = new SyncWriteGuard(path, dryRun: true, isRunning: () => false);
                Assert.That(guard.CanAccess(), Is.True);
                Assert.That(guard.BeforeWrite(), Is.False);
                Assert.That(Directory.GetFiles(directory), Is.EquivalentTo(new[] { path }));
            }

            [Test]
            public void OpeningDuringCopyDiscardsStagedBackup()
            {
                var running = false;
                var guard = new SyncWriteGuard(path, isRunning: () => running, copy: (source, destination) =>
                {
                    source.CopyTo(destination);
                    running = true;
                });
                Assert.That(guard.BeforeWrite(), Is.False);
                Assert.That(guard.Deferral, Is.EqualTo(SyncDeferral.RekordboxRunning));
                Assert.That(Directory.GetFiles(directory), Is.EquivalentTo(new[] { path }));
            }

            [TestCase("-wal")]
            [TestCase("-shm")]
            [TestCase("-journal")]
            public void SidecarDefersBeforeBackup(string suffix)
            {
                File.WriteAllText(path + suffix, "pending");
                var guard = new SyncWriteGuard(path, isRunning: () => false);
                Assert.That(guard.CanAccess(), Is.False);
                Assert.That(guard.BeforeWrite(), Is.False);
                Assert.That(guard.Deferral, Is.EqualTo(SyncDeferral.SidecarFiles));
                Assert.That(Directory.GetFiles(directory), Has.Length.EqualTo(2));
            }

            [Test]
            public void UnknownProcessOrBusyFileDefers()
            {
                var unknown = new SyncWriteGuard(path, isRunning: () => throw new InvalidOperationException());
                Assert.That(unknown.BeforeWrite(), Is.False);
                Assert.That(unknown.Deferral, Is.EqualTo(SyncDeferral.RekordboxCheckFailed));
                using var locked = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                var busy = new SyncWriteGuard(path, isRunning: () => false);
                Assert.That(busy.BeforeWrite(), Is.False);
                Assert.That(busy.Deferral, Is.EqualTo(SyncDeferral.DatabaseUnavailable));
                Assert.That(Directory.GetFiles(directory), Has.Length.EqualTo(1));
            }

            [Test]
            public void FailedVerificationCannotAuthorizeOrPrune()
            {
                var previous = new SyncWriteGuard(path, isRunning: () => false);
                Assert.That(previous.BeforeWrite(), Is.True);
                var guard = new SyncWriteGuard(path, 1, () => false, (_, destination) => destination.WriteByte(0));
                Assert.Throws<IOException>(() => guard.BeforeWrite());
                Assert.That(guard.BackupPath, Is.Null);
                Assert.That(RekordboxSafety.FilesMatch(path, previous.BackupPath), Is.True);
                Assert.That(Directory.GetFiles(directory), Has.Length.EqualTo(2));
            }

            [Test]
            public void RetentionOnlyPrunesOlderSyncCopiesForThisDatabase()
            {
                Assert.Throws<ArgumentOutOfRangeException>(() => new SyncWriteGuard(path, 0));
                var legacy = RekordboxSafety.CreateVerifiedBackup(path);
                var user = path + ".sync-backup.personal.db";
                File.WriteAllText(user, "mine");
                var other = new SyncWriteGuard(legacy, isRunning: () => false);
                Assert.That(other.BeforeWrite(), Is.True);
                var backups = Enumerable.Range(0, 6).Select(_ =>
                {
                    var guard = new SyncWriteGuard(path, isRunning: () => false);
                    Assert.That(guard.BeforeWrite(), Is.True);
                    return guard.BackupPath;
                }).ToArray();
                Assert.That(backups.Distinct().Count(), Is.EqualTo(6));
                Assert.That(backups.Count(File.Exists), Is.EqualTo(5));
                Assert.That(File.Exists(backups.Last()), Is.True);
                var last = new SyncWriteGuard(path, 1, () => false);
                Assert.That(last.BeforeWrite(), Is.True);
                Assert.That(Directory.GetFiles(directory), Is.EquivalentTo(new[] { path, legacy, other.BackupPath, user, last.BackupPath }));
            }
        }

        private static string CreateTemporaryDirectory()
        {
            var directory = Path.Combine(Path.GetTempPath(), "rekordbot-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            return directory;
        }
    }
}
