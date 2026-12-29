using SQLite;
using System;
using System.Linq;

namespace CueGen.Workflow
{
    // Not an InvalidOperationException: sync reports those as a failure of one track, while a missing
    // counter concerns the whole database and must stop the run.
    public sealed class LocalUsnUnavailableException : Exception
    {
        public LocalUsnUnavailableException()
            : base("Rekordbox update counter 'agentRegistry.localUpdateCount' is unavailable; nothing was written")
        {
        }
    }

    /// <summary>
    /// Allocates rb_local_usn values from Rekordbox's global counter. The value is never cached, so a
    /// rolled-back transaction also restores the counter.
    /// </summary>
    internal sealed class LocalUsnAllocator
    {
        private readonly SQLiteConnection database;

        public LocalUsnAllocator(SQLiteConnection database)
        {
            this.database = database ?? throw new ArgumentNullException(nameof(database));
        }

        public void EnsureAvailable()
        {
            var columns = database.GetTableInfo("agentRegistry").Select(column => column.Name).ToList();
            if (!columns.Contains("registry_id") || !columns.Contains("int_1") ||
                database.ExecuteScalar<int>(
                    "SELECT COUNT(*) FROM agentRegistry WHERE registry_id = 'localUpdateCount' AND typeof(int_1) = 'integer'") != 1)
            {
                throw new LocalUsnUnavailableException();
            }
        }

        public long Next()
        {
            if (!database.IsInTransaction)
                throw new InvalidOperationException("A local USN can only be allocated inside a transaction");

            EnsureAvailable();
            database.Execute("UPDATE agentRegistry SET int_1 = int_1 + 1 WHERE registry_id = 'localUpdateCount'");
            return database.ExecuteScalar<long>("SELECT int_1 FROM agentRegistry WHERE registry_id = 'localUpdateCount'");
        }
    }
}
