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
