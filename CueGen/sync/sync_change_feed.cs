using System;
using System.Collections.Generic;
using System.Net;

namespace CueGen.Sync
{
    public interface ISyncChangeHandler
    {
        void Handle(SyncChange change);
    }

    public sealed class SyncChangeCollector : ISyncChangeHandler
    {
        public List<SyncChange> Changes { get; } = new List<SyncChange>();

        public void Handle(SyncChange change) => Changes.Add(change);
    }

    public sealed class SyncPassResult
    {
        public List<SyncChange> Changes { get; } = new List<SyncChange>();
        public bool Restarted { get; set; }
        public string Until { get; set; }
        public string NextCursor { get; set; }
        public bool CursorSaved { get; set; }
    }

    /// <summary>
    /// Runs one pass over the server change feed. The stored cursor moves only after every page of the pass
    /// was handled, so a crash replays the pass from the previous cursor.
    /// </summary>
    public sealed class SyncChangeFeed
    {
        private readonly SyncClient client;
        private readonly SyncStateStore store;
        private readonly int pageSize;

        public SyncChangeFeed(SyncClient client, SyncStateStore store, int pageSize = 100)
        {
            this.client = client ?? throw new ArgumentNullException(nameof(client));
            this.store = store ?? throw new ArgumentNullException(nameof(store));
            if (pageSize < 1 || pageSize > SyncClient.MaxPageSize)
                throw new ArgumentOutOfRangeException(nameof(pageSize));
            this.pageSize = pageSize;
        }

        public SyncPassResult Run(ISyncChangeHandler handler, bool persistCursor, bool fromSnapshot = false)
        {
            if (handler == null)
                throw new ArgumentNullException(nameof(handler));

            var result = new SyncPassResult();
            var cursor = fromSnapshot ? null : store.LoadCursor();
            while (true)
            {
                SyncChangesPage page;
                try
                {
                    page = client.GetChanges(cursor, pageSize);
                }
                catch (SyncApiException error) when (IsExpired(error) && !result.Restarted)
                {
                    cursor = null;
                    result.Restarted = true;
                    result.Changes.Clear();
                    continue;
                }

                foreach (var change in page.Changes)
                {
                    handler.Handle(change);
                    result.Changes.Add(change);
                }
                result.Until = page.Until;

                if (!page.HasMore)
                {
                    result.NextCursor = page.NextCursor;
                    if (persistCursor)
                    {
                        store.SaveCursor(page.NextCursor);
                        result.CursorSaved = true;
                    }
                    return result;
                }
                cursor = page.NextCursor;
            }
        }

        private static bool IsExpired(SyncApiException error) =>
            error.StatusCode == HttpStatusCode.Gone && error.Code == SyncApiException.CursorExpired;
    }
}
