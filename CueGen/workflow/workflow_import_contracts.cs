using Newtonsoft.Json;
using System.Collections.Generic;

namespace CueGen.Workflow
{
    public sealed class WorkflowImportDocument
    {
        [JsonProperty("schema_version", Required = Required.Always)]
        public string SchemaVersion { get; set; }

        [JsonProperty("track", Required = Required.Always)]
        public WorkflowTrackIdentity Track { get; set; }

        [JsonProperty("status", Required = Required.AllowNull)]
        public string Status { get; set; }

        [JsonProperty("mood")]
        public WorkflowMood Mood { get; set; }

        [JsonProperty("energy")]
        public int? Energy { get; set; }

        [JsonProperty("my_tags")]
        public WorkflowMyTags MyTags { get; set; }

        [JsonProperty("beatgrid_verified")]
        public bool? BeatgridVerified { get; set; }

        [JsonProperty("quantize_verified")]
        public bool? QuantizeVerified { get; set; }

        [JsonProperty("hot_cues")]
        public IList<WorkflowHotCue> HotCues { get; set; }

        [JsonProperty("desired_playlists")]
        public IList<string> DesiredPlaylists { get; set; }
    }

    public sealed class WorkflowTrackIdentity
    {
        [JsonProperty("path", Required = Required.Always)]
        public string Path { get; set; }

        [JsonProperty("isrc")]
        public string Isrc { get; set; }

        [JsonProperty("title")]
        public string Title { get; set; }

        [JsonProperty("artist")]
        public string Artist { get; set; }
    }

    public sealed class WorkflowMood
    {
        [JsonProperty("color", Required = Required.Always)]
        public string Color { get; set; }

        [JsonProperty("label", Required = Required.Always)]
        public string Label { get; set; }
    }

    public sealed class WorkflowMyTags
    {
        [JsonProperty("genres", Required = Required.Always)]
        public IList<string> Genres { get; set; }

        [JsonProperty("year_origin", Required = Required.Always)]
        public IList<string> YearOrigin { get; set; }

        [JsonProperty("situations", Required = Required.Always)]
        public IList<string> Situations { get; set; }
    }

    public sealed class WorkflowHotCue
    {
        [JsonProperty("slot", Required = Required.Always)]
        public string Slot { get; set; }

        [JsonProperty("name", Required = Required.Always)]
        public string Name { get; set; }

        [JsonProperty("color", Required = Required.Always)]
        public string Color { get; set; }

        [JsonProperty("position_ms", Required = Required.Always)]
        public int? PositionMs { get; set; }

        [JsonProperty("phrase_start_verified", Required = Required.Always)]
        public bool? PhraseStartVerified { get; set; }

        [JsonIgnore]
        internal bool PreserveExistingRow { get; set; }

        [JsonProperty("vocal_section_verified")]
        public bool? VocalSectionVerified { get; set; }

        [JsonProperty("drop_offset_beats")]
        public int? DropOffsetBeats { get; set; }

        [JsonProperty("loop_beats")]
        public int? LoopBeats { get; set; }

        [JsonProperty("loop_start_verified")]
        public bool? LoopStartVerified { get; set; }

        [JsonIgnore]
        public int? LoopEndMs { get; set; }
    }

    public sealed class WorkflowHotCueEvidence
    {
        public string Slot { get; set; }
        public int BeatIndex { get; set; }
        public int? PhraseNumber { get; set; }
        public string Rule { get; set; }
        public int? SourcePositionMs { get; set; }
    }

    public sealed class WorkflowHotCueProposal
    {
        public IList<WorkflowHotCue> HotCues { get; set; } = new List<WorkflowHotCue>();
        public IList<WorkflowHotCueEvidence> Evidence { get; set; } = new List<WorkflowHotCueEvidence>();
        public IList<string> Warnings { get; set; } = new List<string>();
        public bool Complete { get; set; }
    }

    public sealed class WorkflowHotCueState
    {
        public string Slot { get; set; }
        public string Name { get; set; }
        public string Color { get; set; }
        public int? ColorTableIndex { get; set; }
        public int PositionMs { get; set; }
        public int? LoopBeats { get; set; }
        public bool ActiveLoop { get; set; }
    }

    public sealed class WorkflowMemoryCue
    {
        public string Name { get; set; }
        public int PositionMs { get; set; }
        public int BeatIndex { get; set; }
        public int? DistanceBeats { get; set; }
        public int? LoopBeats { get; set; }
        public int? LoopEndMs { get; set; }
    }

    public sealed class WorkflowMemoryCueState
    {
        public string Name { get; set; }
        public int PositionMs { get; set; }
        public int? LoopBeats { get; set; }
        public int? LoopEndMs { get; set; }
        public bool Managed { get; set; }
        public bool ActiveLoop { get; set; }
    }

    public sealed class WorkflowMemoryCueProposal
    {
        public IList<WorkflowMemoryCue> MemoryCues { get; set; } = new List<WorkflowMemoryCue>();
        public IList<string> Warnings { get; set; } = new List<string>();
    }

    public sealed class WorkflowImportChange
    {
        public string Field { get; set; }
        public object Before { get; set; }
        public object After { get; set; }
    }

    public sealed class WorkflowImportResult
    {
        public bool Success { get; set; }
        public bool DryRun { get; set; }
        public string ContentId { get; set; }
        public IList<WorkflowImportChange> Changes { get; set; } = new List<WorkflowImportChange>();
        public IList<string> Errors { get; set; } = new List<string>();
    }

    public sealed class WorkflowHotCueTrackResult
    {
        public bool Success { get; set; }
        public string ContentId { get; set; }
        public string Path { get; set; }
        public string Status { get; set; }
        public bool Ready { get; set; }
        public IList<WorkflowHotCue> HotCues { get; set; } = new List<WorkflowHotCue>();
        public IList<WorkflowHotCueEvidence> Evidence { get; set; } = new List<WorkflowHotCueEvidence>();
        public IList<WorkflowMemoryCue> MemoryCues { get; set; } = new List<WorkflowMemoryCue>();
        public IList<WorkflowImportChange> Changes { get; set; } = new List<WorkflowImportChange>();
        public IList<string> Warnings { get; set; } = new List<string>();
        public IList<string> Errors { get; set; } = new List<string>();
    }

    public sealed class WorkflowHotCueBatchResult
    {
        public bool Success { get; set; }
        public bool DryRun { get; set; }
        public int SelectedCount { get; set; }
        public IList<WorkflowHotCueTrackResult> Tracks { get; set; } = new List<WorkflowHotCueTrackResult>();
        public IList<string> Errors { get; set; } = new List<string>();
    }

    // One validated cue from a server revision, as the sync writer consumes it. Slot is null for
    // memory cues and loops; EndMs turns a hot cue into a hot loop and a loop is a memory loop.
    public sealed class SyncCue
    {
        public string Id { get; set; }
        public string Kind { get; set; }
        public string Slot { get; set; }
        public int PositionMs { get; set; }
        public int? EndMs { get; set; }
        public string Label { get; set; }
        public string Color { get; set; }
    }

    public static class SyncUnappliedReasons
    {
        public const string ManualCueConflict = "manual_cue_conflict";
        public const string MemoryCueLimit = "memory_cue_limit";
        public const string OutsideTrack = "outside_track";
    }

    public sealed class SyncUnappliedCue
    {
        public string Id { get; set; }
        public string Kind { get; set; }
        public string Slot { get; set; }
        public int PositionMs { get; set; }
        public string Reason { get; set; }
    }

    public sealed class SyncCueWrite
    {
        public Cue Cue { get; set; }
        public SyncCue Spec { get; set; }
        public bool Insert { get; set; }
    }

    // Read-only result of PlanSyncCues: what ApplySyncCues would do, plus what it cannot.
    public sealed class SyncCuePlan
    {
        public IList<SyncCueWrite> Writes { get; } = new List<SyncCueWrite>();
        public IList<Cue> Deletes { get; } = new List<Cue>();
        // Sync-written cues already correct: kept as-is and exempt from the stale sweep.
        public IList<Cue> Kept { get; } = new List<Cue>();
        public IList<SyncUnappliedCue> Unapplied { get; } = new List<SyncUnappliedCue>();
        public bool Changed => Writes.Count != 0 || Deletes.Count != 0;
    }
}
