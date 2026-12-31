using CueGen.Workflow;
using Newtonsoft.Json;
using System;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace CueGen.Sync
{
    /// <summary>
    /// What the last full check of a ready track found, kept in the journal next to its pending entry.
    /// While nothing it depends on changes, the next runs repeat the answer without any work.
    /// </summary>
    internal sealed class SyncWaiting
    {
        [JsonProperty("track_id")] public string TrackId { get; set; }
        [JsonProperty("revision")] public string Revision { get; set; }
        [JsonProperty("fingerprint", NullValueHandling = NullValueHandling.Ignore)] public string Fingerprint { get; set; }
        [JsonProperty("checked_at")] public DateTime CheckedAt { get; set; }
        // The ready result already queued for the server (without a retry id), so a new check does not report it again.
        [JsonProperty("operation_id")] public string OperationId { get; set; }
        [JsonProperty("title", NullValueHandling = NullValueHandling.Ignore)] public string Title { get; set; }
        [JsonProperty("artist", NullValueHandling = NullValueHandling.Ignore)] public string Artist { get; set; }
        [JsonProperty("audio_path")] public string AudioPath { get; set; }
    }

    /// <summary>
    /// Decides whether a <see cref="SyncWaiting"/> entry still holds, from file metadata and matching options.
    /// Every option that can change how a track is matched or listed must be part of the fingerprint.
    /// </summary>
    internal sealed class SyncWaitingCheck
    {
        // Catches what sizes and times cannot show.
        internal static readonly TimeSpan MaxAge = TimeSpan.FromHours(1);

        private readonly string databasePath;
        private readonly string options;

        public SyncWaitingCheck(Config config, WorkflowTaxonomy taxonomy, string audioDir, string mappingVersion)
        {
            databasePath = config.DatabasePath;
            options = JsonConvert.SerializeObject(new object[]
            {
                // Another build may match differently; its embedded tables are covered too.
                typeof(SyncWaitingCheck).Module.ModuleVersionId, audioDir, config.PathMap?.ToString(), taxonomy,
                mappingVersion, config.WriteGenreColumn
            });
        }

        public string DatabaseStamp() => SyncDatabaseStamp.Read(databasePath);

        /// <summary>Returns null, which matches nothing, when a file is missing or is a link.</summary>
        public string Fingerprint(string databaseStamp, string audioPath)
        {
            var audioStamp = Stamp(audioPath);
            if (databaseStamp == null || audioStamp == null)
                return null;
            using var sha = SHA256.Create();
            var input = string.Join("\n", databaseStamp, audioStamp, options);
            return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(input))).Replace("-", "").ToLowerInvariant();
        }

        public bool Holds(SyncWaiting entry, string databaseStamp)
        {
            var age = DateTime.UtcNow - entry.CheckedAt.ToUniversalTime();
            return !string.IsNullOrEmpty(entry.Fingerprint) && age >= TimeSpan.Zero && age < MaxAge
                && entry.Fingerprint == Fingerprint(databaseStamp, entry.AudioPath);
        }

        private static string Stamp(string path)
        {
            var file = new FileInfo(path);
            // A link shows its own size and time, not those of its target: always do the full check.
            return file.Exists && (file.Attributes & FileAttributes.ReparsePoint) == 0
                ? file.Length.ToString(CultureInfo.InvariantCulture) + ":" + file.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture)
                : null;
        }
    }
}
