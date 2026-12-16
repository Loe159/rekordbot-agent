using System;
using System.Collections.Generic;
using System.Linq;

namespace CueGen
{
    internal sealed class SyncPass
    {
        public string Cursor { get; }
        public IEnumerable<SyncChange> Changes { get; }
        public bool Reset { get; }

        public SyncPass(string cursor, IEnumerable<SyncChange> changes, bool reset = false)
        {
            Cursor = cursor;
            Changes = changes;
            Reset = reset;
        }
    }

    internal sealed class SyncApplyService
    {
        private readonly SyncJournal journal;
        public SyncApplyService(SyncJournal journal) => this.journal = journal;

        public bool Run(Func<string, SyncPass> fetch, Func<SyncChange, string> apply, Action<SyncResult> report,
            Action<string> log = null)
        {
            var state = journal.State;
            void FlushReport()
            {
                if (journal.DryRun || state.Result == null) return;
                report(state.Result);
                state.Result = null;
                journal.Save();
            }

            SyncPass pass = null;
            try
            {
                FlushReport();
            }
            catch (MissingReportTargetException)
            {
                // A 404 alone isn't proof of a history change. Save the retirement and feed together.
                pass = fetch(state.Cursor);
                var latest = pass.Changes.LastOrDefault(c => c.Id == state.Result.Id);
                if (latest == null ? !pass.Reset : latest.Revision == state.Result.Revision)
                    throw new System.IO.InvalidDataException();
                state.Result = null;
            }
            pass ??= fetch(state.Cursor);
            if (pass.Reset)
            {
                // A new snapshot omits deleted tracks, so never retry absent revisions.
                var current = new HashSet<string>(pass.Changes.Select(c => c.Key));
                state.Pending.RemoveAll(c => !current.Contains(c.Key));
            }
            foreach (var change in pass.Changes)
            {
                if (!state.Seen.Add(change.Key)) continue;
                state.Pending.RemoveAll(c => c.Id == change.Id);
                state.Pending.Add(change);
            }
            state.Cursor = pass.Cursor;
            journal.Save();
            bool success = true;
            foreach (var change in state.Pending.ToArray())
            {
                // An interrupted attempt has no durable result. Recompute the diff before claiming success.
                change.Attempt ??= Guid.NewGuid().ToString("N");
                journal.Save();
                var status = change.Deleted ? "skipped" : apply(change);
                log?.Invoke(status);
                if (status == "failed") success = false;
                if (journal.DryRun || status == "deferred") continue;
                state.Result = new SyncResult
                {
                    Id = change.Id, Revision = change.Revision, Status = status, OperationId = change.Attempt,
                    Reason = status == "applied" ? null : change.Deleted ? SyncResult.DeletionReason :
                        status == "failed" ? "Track validation or apply failed" : "No supported difference"
                };
                if (status == "failed") change.Attempt = null;
                else state.Pending.Remove(change);
                journal.Save();
                FlushReport();
            }
            return success;
        }
    }
}
