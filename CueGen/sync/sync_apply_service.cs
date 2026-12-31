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
        // The owner's retry request answered by this change, null for a change from the feed.
        public long? RetryId { get; set; }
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
        // Ready tracks whose last check still holds: nothing was fetched, read or reported for them.
        public int Unchanged { get; set; }
        // Tracks whose validated cues could not all be written: reported failed, retried next run.
        public int Incomplete { get; set; }
        public int Retry { get; set; }
        public int Unacknowledged { get; set; }
    }

    /// <summary>
    /// One incremental sync run: report stored results, read the change feed into the journal, then apply
    /// pending revisions and the retries the owner requested one by one. The journal is saved before the
    /// cursor so a crash replays instead of skipping, and every result is saved before it is reported so a
    /// lost acknowledgement is retried with the same operation id.
    /// </summary>
    internal sealed class SyncApplyService
    {
        private static readonly Logger Log = LogManager.GetCurrentClassLogger();
        private const string TrackNotFound = "track_not_found";
        private const string RevisionNotFound = "revision_not_found";
        private const string RetryNotFound = "retry_not_found";
        private const string RetryMismatch = "retry_mismatch";
        private static readonly string[] RefusedClaims = { "retry_claimed", "retry_superseded", "retry_closed", RetryNotFound };

        private sealed class WorkItem
        {
            public SyncChange Change { get; set; }
            // False for a retry of a revision the journal no longer holds: the server alone keeps it open.
            public bool Queued { get; set; }
            public long? RetryId { get; set; }
        }

        private sealed class RetryRefusedException : Exception
        {
        }

        private readonly SyncClient client;
        private readonly SyncStateStore store;
        private readonly SyncJournal journal;
        // The action must run just before the track is fetched, once the database is known to be writable.
        // The last check of a ready track comes along, except for a retry: the owner asked for the full work.
        private readonly Func<SyncChange, Action, SyncWaiting, SyncTrackOutcome> apply;
        private readonly int pageSize;
        private readonly string audioDir;
        private readonly string mappingVersion;
        // Results the server could not match; retired only once the feed proves them obsolete.
        private readonly HashSet<SyncResultRequest> missingTargets = new HashSet<SyncResultRequest>();

        public SyncApplyService(SyncClient client, SyncStateStore store, SyncJournal journal,
            Func<SyncChange, Action, SyncWaiting, SyncTrackOutcome> apply, int pageSize = 100, string audioDir = null, string mappingVersion = null)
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
                state.Waiting.RemoveAll(w => !present.Contains(w.TrackId));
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

            var work = PlanWork();
            var openRetries = work.Count(w => !w.Queued);
            foreach (var item in work)
            {
                var change = item.Change;
                var known = state.Waiting.Find(w => w.TrackId == change.TrackId && w.Revision == change.Revision);
                SyncTrackOutcome outcome;
                try
                {
                    outcome = apply(change, () => Claim(item), item.RetryId == null && !journal.DryRun ? known : null);
                }
                catch (RetryRefusedException)
                {
                    openRetries--;
                    continue;
                }
                catch (SyncApiException e) when (e.StatusCode == HttpStatusCode.NotFound)
                {
                    // The revision vanished from the server; a later feed supersedes or drops it.
                    Log.Warn("Track {0} revision {1} is not on the server ({2}); keeping it pending", change.TrackId, change.Revision, e.Code);
                    continue;
                }
                summary.Processed.Add(new SyncPlannedChange { TrackId = change.TrackId, Change = change.Change, Revision = change.Revision, RetryId = item.RetryId, Outcome = outcome });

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
                if (outcome.Unchanged)
                {
                    summary.Unchanged++;
                    continue;
                }
                if (outcome.Audio == SyncAudioState.Retry)
                    summary.Retry++;
                if (outcome.Unapplied != null && outcome.Unapplied.Count != 0)
                    summary.Incomplete++;
                if (journal.DryRun)
                    continue;

                // A ready track stays pending: the run after its manual import applies it without a new revision.
                // A failed download stays pending too: the next run resumes it.
                // So does an incomplete track: the next run retries the cues a manual cue blocks.
                // Reporting closes a retry, so its follow-up moves to the journal in the same save.
                state.Waiting.RemoveAll(w => w.TrackId == change.TrackId);
                if (outcome.Audio == SyncAudioState.None && outcome.Unapplied == null)
                    state.Pending.Remove(change);
                else if (!item.Queued)
                    journal.Enqueue(change);
                if (!item.Queued)
                    openRetries--;
                var operationId = SyncClient.OperationId(change.TrackId, change.Revision, outcome.Status, outcome.Reason, item.RetryId);
                if (outcome.Audio == SyncAudioState.Ready && outcome.Fingerprint != null)
                    state.Waiting.Add(new SyncWaiting
                    {
                        TrackId = change.TrackId,
                        Revision = change.Revision,
                        Fingerprint = outcome.Fingerprint,
                        CheckedAt = DateTime.UtcNow,
                        OperationId = SyncClient.OperationId(change.TrackId, change.Revision, outcome.Status, outcome.Reason),
                        Title = outcome.Title,
                        Artist = outcome.Artist,
                        AudioPath = outcome.AudioPath
                    });
                // The same ready answer after a new check was already queued, and is resent until acknowledged.
                if (known?.OperationId != operationId && state.Results.All(r => r.OperationId != operationId))
                    state.Results.Add(new SyncResultRequest
                    {
                        OperationId = operationId,
                        TrackId = change.TrackId,
                        Revision = change.Revision,
                        Status = outcome.Status,
                        Reason = outcome.Reason,
                        RetryId = item.RetryId
                    });
                journal.Save();
                Flush();
            }

            summary.Pending = state.Pending.Count + openRetries - summary.ReadyToImport - summary.Incomplete;
            summary.Unacknowledged = state.Results.Count;
            return summary;
        }

        /// <summary>Pending changes first, then the open retries; a track is processed at most once per run.</summary>
        private List<WorkItem> PlanWork()
        {
            var state = journal.State;
            var work = state.Pending.Select(c => new WorkItem { Change = c, Queued = true }).ToList();
            foreach (var retry in ListRetries())
            {
                // Already processed: only the acknowledgement is missing.
                if (state.Results.Any(r => r.RetryId == retry.Id))
                    continue;
                var known = work.FirstOrDefault(w => w.Change.TrackId == retry.TrackId);
                if (known == null)
                    work.Add(new WorkItem
                    {
                        Change = new SyncChange { TrackId = retry.TrackId, Change = SyncChangeKind.Upsert, Revision = retry.Revision },
                        RetryId = retry.Id
                    });
                else if (known.Change.Revision == retry.Revision && known.Change.Change == SyncChangeKind.Upsert)
                    known.RetryId = retry.Id;
                else
                    Log.Info("Retry {0} of track {1} is left alone: another change of this track is waiting", retry.Id, retry.TrackId);
            }
            return work;
        }

        private List<SyncRetry> ListRetries()
        {
            var retries = new List<SyncRetry>();
            try
            {
                long? after = null;
                while (true)
                {
                    var page = client.GetRetries(after, pageSize)?.Retries ?? new List<SyncRetry>();
                    retries.AddRange(page);
                    if (page.Count < pageSize || page[^1].Id <= (after ?? 0))
                        return retries;
                    after = page[^1].Id;
                }
            }
            catch (Exception e) when (IsTransient(e) || e is SyncApiException { StatusCode: HttpStatusCode.NotFound })
            {
                // An older server has no retries, and an open one waits on the server: normal changes go on.
                Log.Warn("The requested retries could not be listed ({0}); continuing without the missing ones", e.Message);
                return retries;
            }
        }

        private void Claim(WorkItem item)
        {
            if (item.RetryId == null || journal.DryRun)
                return;
            try
            {
                client.ClaimRetry(item.RetryId.Value);
                Log.Info("Retrying track {0} revision {1} (retry {2})", item.Change.TrackId, item.Change.Revision, item.RetryId);
            }
            catch (SyncApiException e) when (RefusedClaims.Contains(e.Code))
            {
                Log.Info("Retry {0} of track {1} was not granted ({2})", item.RetryId, item.Change.TrackId, e.Code);
                if (!item.Queued)
                    throw new RetryRefusedException();
                item.RetryId = null;
            }
        }

        private void Report(SyncResultRequest result)
        {
            try
            {
                client.ReportResult(result);
            }
            catch (SyncApiException e) when (result.RetryId != null && (e.Code == RetryNotFound || e.Code == RetryMismatch))
            {
                // The result itself is still true: send it as an ordinary one instead of failing every run.
                Log.Warn("The server does not accept retry {0} ({1}); reporting track {2} without it", result.RetryId, e.Code, result.TrackId);
                result.RetryId = null;
                journal.Save();
                client.ReportResult(result);
            }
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
                    Report(result);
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
