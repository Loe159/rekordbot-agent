using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace CueGen.Sync
{
    internal sealed class SyncJournalState
    {
        [JsonProperty("version")] public int Version { get; set; }
        [JsonProperty("database")] public string Database { get; set; }
        [JsonProperty("server_url")] public string ServerUrl { get; set; }
        // The cursor this journal last saved to the sync state. Any other stored cursor means the
        // state advanced for another database (or crashed in between), so the run starts from a snapshot.
        [JsonProperty("cursor")] public string Cursor { get; set; }
        // The --audio-dir this cursor was consumed with. Another value restarts from a snapshot, so tracks
        // skipped without the option are reconsidered.
        [JsonProperty("audio_dir", NullValueHandling = NullValueHandling.Ignore)] public string AudioDir { get; set; }
        // The server tag mapping version the pending revisions were computed with. A different version
        // restarts from a snapshot so tracks already applied are reconsidered with the new table.
        [JsonProperty("mapping_version", NullValueHandling = NullValueHandling.Ignore)] public string MappingVersion { get; set; }
        [JsonProperty("pending")] public List<SyncChange> Pending { get; set; } = new List<SyncChange>();
        [JsonProperty("results")] public List<SyncResultRequest> Results { get; set; } = new List<SyncResultRequest>();
        // Ready tracks whose last check may still hold. Only spares work: an entry that is missing or
        // unusable means a full check, and an older agent ignores and drops the list.
        [JsonProperty("waiting")] public List<SyncWaiting> Waiting { get; set; } = new List<SyncWaiting>();
        public bool ShouldSerializeWaiting() => Waiting.Count != 0;
    }

    /// <summary>
    /// Durable per-database record of revisions still to apply and results the server has not acknowledged.
    /// Lives next to the sync state, is locked for the whole run, and is replaced atomically on save.
    /// A dry run reads it without locking and never writes it.
    /// </summary>
    internal sealed class SyncJournal : IDisposable
    {
        private const int CurrentVersion = 1;
        private readonly FileStream lockStream;

        public string Path { get; }
        public bool DryRun { get; }
        public SyncJournalState State { get; }

        public SyncJournal(string statePath, string databasePath, Uri serverUrl, bool dryRun)
        {
            var database = System.IO.Path.GetFullPath(databasePath);
            var server = serverUrl.ToString();
            var stateFile = System.IO.Path.GetFullPath(statePath);
            Path = stateFile + "." + Scope(database + "\n" + server) + ".journal.json";
            DryRun = dryRun;

            if (!dryRun)
            {
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(stateFile));
                try
                {
                    lockStream = File.Open(stateFile + "." + Scope(database) + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                }
                catch (IOException e)
                {
                    throw new InvalidOperationException("Another sync is already running for this database", e);
                }
            }

            try
            {
                if (!File.Exists(Path))
                {
                    State = new SyncJournalState { Version = CurrentVersion, Database = database, ServerUrl = server };
                    return;
                }
                State = Load(Path, database, server);
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        private static SyncJournalState Load(string path, string database, string server)
        {
            SyncJournalState state;
            try
            {
                state = JsonConvert.DeserializeObject<SyncJournalState>(File.ReadAllText(path),
                    new JsonSerializerSettings { DateParseHandling = DateParseHandling.None });
            }
            catch (JsonException)
            {
                state = null;
            }
            if (state == null || state.Version != CurrentVersion || state.Database != database || state.ServerUrl != server
                || state.Pending == null || state.Results == null
                || state.Pending.Any(c => c == null || !Valid(c))
                || state.Pending.Select(c => c.TrackId).Distinct().Count() != state.Pending.Count
                || state.Results.Any(r => r == null || !Valid(r)))
                throw new InvalidDataException(
                    $"The sync journal {path} is corrupt; move it away and run --sync --dryrun to review a full resync");
            state.Waiting = (state.Waiting ?? new List<SyncWaiting>())
                .Where(w => w != null && !string.IsNullOrEmpty(w.AudioPath) && !string.IsNullOrEmpty(w.OperationId)
                    && state.Pending.Any(c => c.TrackId == w.TrackId && c.Revision == w.Revision && c.Change == SyncChangeKind.Upsert))
                .GroupBy(w => w.TrackId).Select(g => g.First()).ToList();
            return state;
        }

        private static bool Valid(SyncChange change) =>
            !string.IsNullOrEmpty(change.TrackId) && !string.IsNullOrEmpty(change.Revision)
            && (change.Change == SyncChangeKind.Upsert || change.Change == SyncChangeKind.Deleted);

        private static bool Valid(SyncResultRequest result) =>
            !string.IsNullOrEmpty(result.OperationId) && !string.IsNullOrEmpty(result.TrackId) && !string.IsNullOrEmpty(result.Revision)
            && Enum.IsDefined(typeof(SyncResultStatus), result.Status)
            && (result.RetryId == null || result.RetryId > 0)
            && (result.Status == SyncResultStatus.Applied || !string.IsNullOrEmpty(result.Reason));

        private static string Scope(string value)
        {
            using var sha = SHA256.Create();
            return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(value))).Replace("-", "").Substring(0, 16).ToLowerInvariant();
        }

        /// <summary>A newer revision of a track replaces its pending entry and forgets its last check.</summary>
        public void Enqueue(SyncChange change)
        {
            State.Waiting.RemoveAll(w => w.TrackId == change.TrackId);
            State.Pending.RemoveAll(c => c.TrackId == change.TrackId);
            State.Pending.Add(new SyncChange { TrackId = change.TrackId, Change = change.Change, Revision = change.Revision });
        }

        public void Save()
        {
            if (DryRun)
                return;
            var temporary = Path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var stream = File.Open(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    var data = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(State, Formatting.Indented));
                    stream.Write(data, 0, data.Length);
                    stream.Flush(true);
                }
                if (File.Exists(Path))
                    File.Replace(temporary, Path, null);
                else
                    File.Move(temporary, Path);
            }
            finally
            {
                File.Delete(temporary);
            }
        }

        public void Dispose() => lockStream?.Dispose();
    }
}
