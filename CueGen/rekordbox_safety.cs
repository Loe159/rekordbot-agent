using CueGen.Sync;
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

        private readonly bool dryRun;
        public string BackupPath { get; private set; }

        // Why the last CanAccess() refused (a SyncDeferral value), null when it succeeded.
        public string Deferral { get; private set; }

        public SyncWriteGuard(string databasePath, int retention = 5, Func<bool> isRunning = null,
            Action<Stream, Stream> copy = null, bool dryRun = false)
        {
            this.dryRun = dryRun;
            if (retention < 1)
                throw new ArgumentOutOfRangeException(nameof(retention));
            path = Path.GetFullPath(databasePath);
            this.retention = retention;
            this.isRunning = isRunning ?? RekordboxSafety.IsRekordboxRunning;
            this.copy = copy ?? ((source, destination) => source.CopyTo(destination));
        }

        public bool CanAccess()
        {
            Deferral = FindDeferral();
            return Deferral == null;
        }

        private string FindDeferral()
        {
            try
            {
                if (isRunning())
                    return SyncDeferral.RekordboxRunning;
            }
            catch (Exception)
            {
                return SyncDeferral.RekordboxCheckFailed;
            }

            try
            {
                RekordboxSafety.ValidateDatabase(path);
                using var probe = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                return RekordboxSafety.HasSidecarFiles(path) ? SyncDeferral.SidecarFiles : null;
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
                    if (!CanAccess())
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
            return CanAccess();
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
