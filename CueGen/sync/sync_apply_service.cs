using NLog;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;

namespace CueGen.Sync
{
    public sealed class SyncPlannedChange
    {
        public string TrackId { get; set; }
        public string Change { get; set; }
        public string Revision { get; set; }
        public SyncTrackOutcome Outcome { get; set; }
    }

    public sealed class SyncRunSummary
    {
        public bool Snapshot { get; set; }
        public bool Restarted { get; set; }
        public string Until { get; set; }
        public List<SyncChange> Changes { get; } = new List<SyncChange>();
        public List<SyncPlannedChange> Processed { get; } = new List<SyncPlannedChange>();
        public bool Deferred { get; set; }
        public string DeferralReason { get; set; }
        // Work left for the next run, without the tracks that only wait for a manual import.
        public int Pending { get; set; }
        public int ReadyToImport { get; set; }
        // Tracks whose validated cues could not all be written: reported failed, retried next run.
        public int Incomplete { get; set; }
        public int Retry { get; set; }
        public int Unacknowledged { get; set; }
    }

    /// <summary>
    /// One incremental sync run: report stored results, read the change feed into the journal, then apply
    /// pending revisions one by one. The journal is saved before the cursor so a crash replays instead of
    /// skipping, and every result is saved before it is reported so a lost acknowledgement is retried
    /// with the same operation id.
    /// </summary>
    internal sealed class SyncApplyService
    {
        private static readonly Logger Log = LogManager.GetCurrentClassLogger();
        private const string TrackNotFound = "track_not_found";
        private const string RevisionNotFound = "revision_not_found";

        private readonly SyncClient client;
        private readonly SyncStateStore store;
        private readonly SyncJournal journal;
        private readonly Func<SyncChange, SyncTrackOutcome> apply;
        private readonly int pageSize;
        private readonly string audioDir;
        private readonly string mappingVersion;
        // Results the server could not match; retired only once the feed proves them obsolete.
        private readonly HashSet<SyncResultRequest> missingTargets = new HashSet<SyncResultRequest>();

        public SyncApplyService(SyncClient client, SyncStateStore store, SyncJournal journal,
            Func<SyncChange, SyncTrackOutcome> apply, int pageSize = 100, string audioDir = null, string mappingVersion = null)
        {
            this.client = client ?? throw new ArgumentNullException(nameof(client));
            this.store = store ?? throw new ArgumentNullException(nameof(store));
            this.journal = journal ?? throw new ArgumentNullException(nameof(journal));
            this.apply = apply ?? throw new ArgumentNullException(nameof(apply));
            this.pageSize = pageSize;
            this.audioDir = audioDir;
            this.mappingVersion = mappingVersion;
        }

        public SyncRunSummary Run()
        {
            var state = journal.State;
            var summary = new SyncRunSummary();
            Flush();

            var stored = store.LoadCursor();
            var snapshot = stored == null || stored != state.Cursor || state.AudioDir != audioDir || state.MappingVersion != mappingVersion;
            var pass = new SyncChangeFeed(client, store, pageSize).Run(new SyncChangeCollector(), persistCursor: false, fromSnapshot: snapshot);
            snapshot |= pass.Restarted;
            summary.Snapshot = snapshot;
            summary.Restarted = pass.Restarted;
            summary.Until = pass.Until;
            summary.Changes.AddRange(pass.Changes);

            if (snapshot)
            {
                // A snapshot omits deleted tracks: their pending revisions can never be applied.
                var present = new HashSet<string>(pass.Changes.Select(c => c.TrackId));
                state.Pending.RemoveAll(c => !present.Contains(c.TrackId));
            }
            foreach (var change in pass.Changes)
                journal.Enqueue(change);
            foreach (var result in missingTargets.ToArray())
            {
                var latest = pass.Changes.LastOrDefault(c => c.TrackId == result.TrackId);
                if (latest == null ? snapshot : latest.Revision != result.Revision)
                {
                    state.Results.Remove(result);
                    missingTargets.Remove(result);
                }
            }
            state.Cursor = pass.NextCursor;
            state.AudioDir = audioDir;
            state.MappingVersion = mappingVersion;
            journal.Save();
            if (!journal.DryRun)
                store.SaveCursor(pass.NextCursor);

            foreach (var change in state.Pending.ToArray())
            {
                SyncTrackOutcome outcome;
                try
                {
                    outcome = apply(change);
                }
                catch (SyncApiException e) when (e.StatusCode == HttpStatusCode.NotFound)
                {
                    // The revision vanished from the server; a later feed supersedes or drops it.
                    Log.Warn("Track {0} revision {1} is not on the server ({2}); keeping it pending", change.TrackId, change.Revision, e.Code);
                    continue;
                }
                summary.Processed.Add(new SyncPlannedChange { TrackId = change.TrackId, Change = change.Change, Revision = change.Revision, Outcome = outcome });

                if (outcome.Deferred)
                {
                    summary.Deferred = true;
                    summary.DeferralReason ??= outcome.DeferralReason;
                    if (journal.DryRun)
                        continue;
                    Log.Warn("Database writes deferred ({0}); the remaining tracks stay pending for the next run", outcome.DeferralReason);
                    break;
                }
                if (outcome.Audio == SyncAudioState.Ready)
                    summary.ReadyToImport++;
                if (outcome.Audio == SyncAudioState.Retry)
                    summary.Retry++;
                if (outcome.Unapplied != null && outcome.Unapplied.Count != 0)
                    summary.Incomplete++;
                if (journal.DryRun || outcome.Audio == SyncAudioState.Retry)
                    continue;

                // A ready track stays pending: the run after its manual import applies it without a new revision.
                // An incomplete track stays pending too: the next run retries the cues a manual cue blocks.
                if (outcome.Audio != SyncAudioState.Ready && outcome.Unapplied == null)
                    state.Pending.Remove(change);
                var operationId = SyncClient.OperationId(change.TrackId, change.Revision, outcome.Status, outcome.Reason);
                if (state.Results.All(r => r.OperationId != operationId))
                    state.Results.Add(new SyncResultRequest
                    {
                        OperationId = operationId,
                        TrackId = change.TrackId,
                        Revision = change.Revision,
                        Status = outcome.Status,
                        Reason = outcome.Reason
                    });
                journal.Save();
                Flush();
            }

            summary.Pending = state.Pending.Count - summary.ReadyToImport - summary.Incomplete;
            summary.Unacknowledged = state.Results.Count;
            return summary;
        }

        private void Flush()
        {
            if (journal.DryRun)
                return;
            var state = journal.State;
            foreach (var result in state.Results.ToArray())
            {
                if (missingTargets.Contains(result))
                    continue;
                try
                {
                    client.ReportResult(result);
                }
                catch (SyncApiException e) when (e.StatusCode == HttpStatusCode.NotFound && (e.Code == TrackNotFound || e.Code == RevisionNotFound))
                {
                    // The server keeps no record of deleted tracks, so a deletion report can never be stored.
                    var deletion = e.Code == TrackNotFound && result.Status == SyncResultStatus.Skipped && result.Reason == SyncReasons.DeletionNotManaged;
                    if (!deletion)
                    {
                        missingTargets.Add(result);
                        continue;
                    }
                }
                catch (Exception e) when (IsTransient(e))
                {
                    Log.Warn("The server did not acknowledge a sync result ({0}); it will be retried", e.Message);
                    return;
                }
                state.Results.Remove(result);
                journal.Save();
            }
        }

        private static bool IsTransient(Exception e) =>
            e is SyncApiException api && (int)api.StatusCode >= 500
            || e is HttpRequestException
            || e is TaskCanceledException;
    }
}
