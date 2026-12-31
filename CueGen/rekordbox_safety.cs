using CueGen.Sync;
using SQLite;
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;

namespace CueGen
{
    public sealed class SyncWriteGuard
    {
        private const string Timestamp = "yyyyMMddHHmmssfffffff";
        private readonly string path;
        private readonly int retention;
        private readonly Func<bool> isRunning;
        private readonly Action<Stream, Stream> copy;
        private readonly Func<SQLiteConnection> open;

        private readonly bool dryRun;
        public string BackupPath { get; private set; }

        // Why the last CanAccess() refused (a SyncDeferral value), null when it succeeded.
        public string Deferral { get; private set; }

        // open gives a read-write connection, used to let SQLite clean up empty leftover sidecars. Without it
        // every sidecar defers.
        public SyncWriteGuard(string databasePath, int retention = 5, Func<bool> isRunning = null,
            Action<Stream, Stream> copy = null, bool dryRun = false,
            Func<SQLiteConnection> open = null)
        {
            this.dryRun = dryRun;
            if (retention < 1)
                throw new ArgumentOutOfRangeException(nameof(retention));
            path = Path.GetFullPath(databasePath);
            this.retention = retention;
            this.isRunning = isRunning ?? RekordboxSafety.IsRekordboxRunning;
            this.copy = copy ?? ((source, destination) => source.CopyTo(destination));
            this.open = open;
        }

        // Call it with no connection of ours open: it may recover empty sidecars.
        public bool CanAccess() => Check(recover: true);

        private bool Check(bool recover)
        {
            Deferral = FindDeferral(recover);
            return Deferral == null;
        }

        private string FindDeferral(bool recover)
        {
            var process = FindProcessDeferral();
            if (process != null)
                return process;

            try
            {
                RekordboxSafety.ValidateDatabase(path);
                using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)) { }
                if (!RekordboxSafety.HasSidecarFiles(path))
                    return null;
                if (!recover || dryRun || open == null || !SidecarsHoldNothing())
                    return SyncDeferral.SidecarFiles;
                return RecoverEmptySidecars();
            }
            catch (IOException)
            {
                return SyncDeferral.DatabaseUnavailable;
            }
            catch (UnauthorizedAccessException)
            {
                return SyncDeferral.DatabaseUnavailable;
            }
        }

        private string FindProcessDeferral()
        {
            try
            {
                return isRunning() ? SyncDeferral.RekordboxRunning : null;
            }
            catch (Exception)
            {
                return SyncDeferral.RekordboxCheckFailed;
            }
        }

        // A -shm is only an index of the -wal: without frames there, it holds nothing either.
        private bool SidecarsHoldNothing()
        {
            var wal = new FileInfo(path + "-wal");
            return !File.Exists(path + "-journal") && (!wal.Exists || wal.Length == 0);
        }

        // A stopped process leaves an empty -wal and its -shm behind. SQLite removes them when the last
        // connection closes, so open the database once nobody else is proven to use it. Do not open master.db
        // or its sidecars with File here: on Linux closing any descriptor drops this process's SQLite locks.
        private string RecoverEmptySidecars()
        {
            try
            {
                using (var exclusive = open())
                {
                    // First statement: it must precede any read to lock out every other connection.
                    exclusive.ExecuteScalar<string>("PRAGMA locking_mode=EXCLUSIVE");
                    exclusive.Execute("BEGIN EXCLUSIVE");
                    var deferral = FindProcessDeferral() ?? (SidecarsHoldNothing() ? null : SyncDeferral.SidecarFiles);
                    exclusive.Execute("ROLLBACK");
                    if (deferral != null)
                        return deferral;
                }
                // An exclusive connection ignores the -shm; closing a normal one removes it.
                if (RekordboxSafety.HasSidecarFiles(path))
                {
                    using var normal = open();
                    normal.ExecuteScalar<int>("SELECT count(*) FROM sqlite_master");
                }
            }
            catch (SQLiteException exception) when (exception.Result == SQLite3.Result.Busy
                || exception.Result == SQLite3.Result.Locked || exception.Result == SQLite3.Result.CannotOpen)
            {
                return SyncDeferral.SidecarFiles;
            }
            return FindProcessDeferral() ?? (RekordboxSafety.HasSidecarFiles(path) ? SyncDeferral.SidecarFiles : null);
        }

        // Called only for a nonempty diff immediately before the track transaction.
        public bool BeforeWrite()
        {
            if (dryRun || !CanAccess())
                return false;
            if (BackupPath != null)
                return true;

            var prefix = path + ".sync-backup.";
            var stamp = DateTime.UtcNow.ToString(Timestamp, System.Globalization.CultureInfo.InvariantCulture);
            var destination = prefix + stamp + "." + Guid.NewGuid().ToString("N") + ".db";
            var temporary = destination + ".tmp";
            using (var source = File.OpenRead(path))
            {
                var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                try
                {
                    using (output)
                    {
                        copy(source, output);
                        output.Flush(true);
                    }
                    if (!RekordboxSafety.FilesMatch(path, temporary))
                        throw new IOException("The sync backup could not be verified");
                    // From here a new sidecar means another process opened the database: never recover it.
                    if (!Check(recover: false))
                        return false;
                    File.Move(temporary, destination);
                }
                finally
                {
                    File.Delete(temporary);
                }
            }

            bool IsSyncBackup(string file)
            {
                if (file == destination || !file.StartsWith(prefix, StringComparison.Ordinal))
                    return false;
                var parts = file.Substring(prefix.Length).Split('.');
                return parts.Length == 3 && parts[2] == "db" && Guid.TryParseExact(parts[1], "N", out _)
                    && DateTime.TryParseExact(parts[0], Timestamp, System.Globalization.CultureInfo.InvariantCulture,
                        System.Globalization.DateTimeStyles.None, out _);
            }

            var older = Directory.EnumerateFiles(Path.GetDirectoryName(path))
                .Where(IsSyncBackup)
                .OrderByDescending(file => file, StringComparer.Ordinal);
            foreach (var file in older.Skip(retention - 1))
                File.Delete(file);
            BackupPath = destination;
            return Check(recover: false);
        }
    }

    public static class RekordboxSafety
    {
        public static string ValidateDatabase(string databasePath)
        {
            if (string.IsNullOrWhiteSpace(databasePath))
                throw new ArgumentException("A Rekordbox database path is required", nameof(databasePath));

            var fullPath = Path.GetFullPath(databasePath);
            if (!File.Exists(fullPath))
                throw new FileNotFoundException("Rekordbox database not found", fullPath);

            if (new FileInfo(fullPath).Length == 0)
                throw new InvalidDataException("Rekordbox database is empty");

            return fullPath;
        }

        public static bool HasSidecarFiles(string databasePath) =>
            File.Exists(databasePath + "-wal") || File.Exists(databasePath + "-shm") || File.Exists(databasePath + "-journal");

        public static bool IsRekordboxRunning()
        {
            Process[] processes = null;
            try
            {
                processes = Process.GetProcessesByName("rekordbox")
                    .Concat(Process.GetProcessesByName("rekordbox.exe"))
                    .ToArray();
                return processes.Length > 0;
            }
            finally
            {
                if (processes != null)
                {
                    foreach (var process in processes)
                        process.Dispose();
                }
            }
        }

        public static string CreateVerifiedBackup(string databasePath)
        {
            var sourcePath = ValidateDatabase(databasePath);
            var directory = Path.GetDirectoryName(sourcePath)
                ?? throw new InvalidOperationException("The database directory could not be resolved");
            var fileName = Path.GetFileNameWithoutExtension(sourcePath);
            var extension = Path.GetExtension(sourcePath);
            var timestamp = DateTime.Now.ToString("yyyy-MM-dd-HH-mm-ss-fff");
            var backupPath = Path.Combine(directory, $"{fileName}.backup.{timestamp}{extension}");
            var suffix = 1;

            while (File.Exists(backupPath))
            {
                backupPath = Path.Combine(directory, $"{fileName}.backup.{timestamp}.{suffix}{extension}");
                suffix++;
            }

            File.Copy(sourcePath, backupPath, overwrite: false);

            if (!FilesMatch(sourcePath, backupPath))
            {
                File.Delete(backupPath);
                throw new IOException("The Rekordbox database backup could not be verified");
            }

            return backupPath;
        }

        public static bool FilesMatch(string firstPath, string secondPath)
        {
            var first = new FileInfo(firstPath);
            var second = new FileInfo(secondPath);
            if (!first.Exists || !second.Exists || first.Length != second.Length)
                return false;

            using var algorithm = SHA256.Create();
            using var firstStream = File.Open(first.FullName, FileMode.Open, FileAccess.Read, FileShare.Read);
            var firstHash = algorithm.ComputeHash(firstStream);
            using var secondStream = File.Open(second.FullName, FileMode.Open, FileAccess.Read, FileShare.Read);
            var secondHash = algorithm.ComputeHash(secondStream);
            return firstHash.SequenceEqual(secondHash);
        }
    }
}
