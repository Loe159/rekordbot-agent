using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using Newtonsoft.Json.Linq;
using System.Collections.Generic;
using System.Runtime.Serialization;

namespace CueGen.Sync
{
    public static class SyncChangeKind
    {
        public const string Upsert = "upsert";
        public const string Deleted = "deleted";
    }

    public sealed class SyncChangesPage
    {
        [JsonProperty("changes")] public List<SyncChange> Changes { get; set; } = new List<SyncChange>();
        [JsonProperty("since")] public string Since { get; set; }
        [JsonProperty("until")] public string Until { get; set; }
        [JsonProperty("has_more")] public bool HasMore { get; set; }
        [JsonProperty("next_cursor")] public string NextCursor { get; set; }
    }

    public sealed class SyncChange
    {
        [JsonProperty("track_id")] public string TrackId { get; set; }
        [JsonProperty("change")] public string Change { get; set; }
        [JsonProperty("revision")] public string Revision { get; set; }
    }

    public sealed class SyncTrack
    {
        [JsonProperty("revision")] public string Revision { get; set; }
        [JsonProperty("track")] public JObject Track { get; set; }
        [JsonProperty("audio")] public SyncAudioInfo Audio { get; set; }
    }

    public sealed class SyncAudioInfo
    {
        [JsonProperty("sha256")] public string Sha256 { get; set; }
        [JsonProperty("size_bytes")] public long? SizeBytes { get; set; }
        [JsonProperty("content_type")] public string ContentType { get; set; }
        [JsonProperty("available")] public bool Available { get; set; }
    }

    public sealed class AudioManifest
    {
        [JsonProperty("sha256")] public string Sha256 { get; set; }
        [JsonProperty("size_bytes")] public long SizeBytes { get; set; }
        [JsonProperty("content_type")] public string ContentType { get; set; }
        [JsonProperty("url")] public string Url { get; set; }
    }

    [JsonConverter(typeof(StringEnumConverter))]
    public enum SyncResultStatus
    {
        [EnumMember(Value = "applied")] Applied,
        [EnumMember(Value = "skipped")] Skipped,
        [EnumMember(Value = "failed")] Failed
    }

    public sealed class SyncResultRequest
    {
        [JsonProperty("operation_id")] public string OperationId { get; set; }
        [JsonProperty("track_id")] public string TrackId { get; set; }
        [JsonProperty("revision")] public string Revision { get; set; }
        [JsonProperty("status")] public SyncResultStatus Status { get; set; }
        [JsonProperty("reason", NullValueHandling = NullValueHandling.Ignore)] public string Reason { get; set; }
        // The owner's retry request this result answers; absent for a change from the feed.
        [JsonProperty("retry_id", NullValueHandling = NullValueHandling.Ignore)] public long? RetryId { get; set; }
    }

    /// <summary>The owner's request to process an already reported revision again.</summary>
    public sealed class SyncRetry
    {
        [JsonProperty("id")] public long Id { get; set; }
        [JsonProperty("track_id")] public string TrackId { get; set; }
        [JsonProperty("revision")] public string Revision { get; set; }
        [JsonProperty("state")] public string State { get; set; }
    }

    public sealed class SyncRetriesPage
    {
        [JsonProperty("retries")] public List<SyncRetry> Retries { get; set; } = new List<SyncRetry>();
    }

    public sealed class SyncResultRecord
    {
        [JsonProperty("operation_id")] public string OperationId { get; set; }
        [JsonProperty("track_id")] public string TrackId { get; set; }
        [JsonProperty("revision")] public string Revision { get; set; }
        [JsonProperty("status")] public SyncResultStatus Status { get; set; }
        [JsonProperty("reason")] public string Reason { get; set; }
        [JsonProperty("token_id")] public long? TokenId { get; set; }
        [JsonProperty("created_at")] public double? CreatedAt { get; set; }
    }

    public enum SyncReportOutcome
    {
        Created,
        Replayed
    }

    public sealed class SyncReportResponse
    {
        public SyncReportOutcome Outcome { get; set; }
        public SyncResultRecord Record { get; set; }
    }

    /// <summary>Agent presence states accepted by POST /api/v1/sync/heartbeat.</summary>
    [JsonConverter(typeof(StringEnumConverter))]
    public enum SyncHeartbeatState
    {
        [EnumMember(Value = "idle")] Idle,
        [EnumMember(Value = "syncing")] Syncing,
        [EnumMember(Value = "waiting_rekordbox")] WaitingRekordbox,
        [EnumMember(Value = "error")] Error
    }

    /// <summary>What a run is doing right now, for one track. A fact, never a percentage.</summary>
    public sealed class SyncActivity
    {
        [JsonProperty("step")] public string Step { get; set; }
        [JsonProperty("track_id")] public string TrackId { get; set; }
        [JsonProperty("revision")] public string Revision { get; set; }

        public static SyncActivity DownloadingAudio(string trackId, string revision) =>
            new SyncActivity { Step = "downloading_audio", TrackId = trackId, Revision = revision };
    }

    public sealed class SyncHeartbeatRequest
    {
        [JsonProperty("state")] public SyncHeartbeatState State { get; set; }
        [JsonProperty("message", NullValueHandling = NullValueHandling.Ignore)] public string Message { get; set; }
        // Both or neither: orders the heartbeats of one run, so the server can drop one that arrives late.
        [JsonProperty("run_id", NullValueHandling = NullValueHandling.Ignore)] public string RunId { get; set; }
        [JsonProperty("sequence", NullValueHandling = NullValueHandling.Ignore)] public long? Sequence { get; set; }
        // Only with syncing; servers that predate it ignore it.
        [JsonProperty("activity", NullValueHandling = NullValueHandling.Ignore)] public SyncActivity Activity { get; set; }
    }

    public sealed class SyncStatusQuery
    {
        public string TrackId { get; set; }
        public string State { get; set; }
        public string After { get; set; }
        public int? Limit { get; set; }
    }

    public sealed class SyncStatusResponse
    {
        [JsonProperty("counts")] public SyncStatusCounts Counts { get; set; }
        [JsonProperty("last_report_at")] public double? LastReportAt { get; set; }
        [JsonProperty("tracks")] public List<SyncTrackStatus> Tracks { get; set; } = new List<SyncTrackStatus>();
    }

    public sealed class SyncStatusCounts
    {
        [JsonProperty("pending")] public int Pending { get; set; }
        [JsonProperty("synced")] public int Synced { get; set; }
        [JsonProperty("skipped")] public int Skipped { get; set; }
        [JsonProperty("failed")] public int Failed { get; set; }
    }

    public sealed class SyncTrackStatus
    {
        [JsonProperty("track_id")] public string TrackId { get; set; }
        [JsonProperty("revision")] public string Revision { get; set; }
        [JsonProperty("state")] public string State { get; set; }
        [JsonProperty("last_result")] public SyncResultRecord LastResult { get; set; }
    }
}
