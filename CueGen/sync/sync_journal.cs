using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace CueGen
{
    internal sealed class SyncChange
    {
        public string Id { get; }
        public string Revision { get; }
        public bool Deleted { get; }
        public string Attempt { get; set; }
        [JsonIgnore] public string Key => JsonConvert.SerializeObject(new[] { Id, Revision });

        public SyncChange(string id, string revision, bool deleted = false)
        {
            if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(revision)) throw new InvalidDataException();
            Id = id;
            Revision = revision;
            Deleted = deleted;
        }
    }

    internal sealed class SyncResult
    {
        // Also identifies deletion reports already persisted by earlier agents.
        public const string DeletionReason = "Deletion not managed";

        [JsonProperty("operation_id", Required = Required.Always)] public string OperationId { get; set; }
        [JsonProperty("track_id", Required = Required.Always)] public string Id { get; set; }
        [JsonProperty("revision", Required = Required.Always)] public string Revision { get; set; }
        [JsonProperty("status", Required = Required.Always)] public string Status { get; set; }
        [JsonProperty("reason", NullValueHandling = NullValueHandling.Ignore)] public string Reason { get; set; }
    }

    internal sealed class SyncState
    {
        public int Version { get; set; }
        public string Database { get; set; }
        public string Server { get; set; }
        public string Cursor { get; set; }
        public List<SyncChange> Pending { get; set; }
        public HashSet<string> Seen { get; set; }
        [JsonProperty(Required = Required.AllowNull)] public SyncResult Result { get; set; }
    }

    internal sealed class SyncJournal : IDisposable
    {
        private readonly FileStream writer;
        public string FileName { get; }
        public SyncState State { get; }
        public bool DryRun => writer == null;

        public SyncJournal(string database, string server, bool dryRun)
        {
            database = Path.GetFullPath(database);
            using var hash = SHA256.Create();
            var scope = BitConverter.ToString(hash.ComputeHash(Encoding.UTF8.GetBytes(server))).Replace("-", "");
            FileName = database + ".sync-" + scope + ".json";
            if (!dryRun) writer = File.Open(database + ".sync.lock", FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
            try
            {
                State = new SyncState { Version = 1, Database = database, Server = server, Pending = new List<SyncChange>(), Seen = new HashSet<string>() };
                string json;
                try { json = File.ReadAllText(FileName); }
                catch (FileNotFoundException) { return; }
                State = JsonConvert.DeserializeObject<SyncState>(json, new JsonSerializerSettings { DateParseHandling = DateParseHandling.None });
                if (State?.Version != 1 || State.Database != database || State.Server != server || string.IsNullOrWhiteSpace(State.Cursor)
                    || State.Pending == null || State.Seen == null || State.Pending.Any(c => c == null || !State.Seen.Contains(c.Key))
                    || State.Pending.Select(c => c.Id).Distinct().Count() != State.Pending.Count)
                    throw new InvalidDataException();
                var result = State.Result;
                if (result != null && (!Guid.TryParseExact(result.OperationId, "N", out _) || string.IsNullOrWhiteSpace(result.Id)
                    || string.IsNullOrWhiteSpace(result.Revision) || !(result.Status == "applied" || result.Status == "failed" || result.Status == "skipped")))
                    throw new InvalidDataException();
            }
            catch (JsonException) { Dispose(); throw new InvalidDataException("Invalid sync state"); }
            catch { Dispose(); throw; }
        }

        public void Save()
        {
            if (DryRun) return;
            var temp = FileName + "." + Guid.NewGuid().ToString("N");
            try
            {
                using (var stream = File.Open(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    var data = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(State));
                    stream.Write(data, 0, data.Length);
                    stream.Flush(true);
                }
                if (File.Exists(FileName)) File.Replace(temp, FileName, null);
                else File.Move(temp, FileName);
            }
            finally { File.Delete(temp); }
        }

        public void Dispose() => writer?.Dispose();
    }
}
