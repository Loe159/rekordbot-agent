using NLog;
using System;
using System.Threading;

namespace CueGen.Sync
{
    /// <summary>
    /// Agent presence over POST /api/v1/sync/heartbeat. Presence must never break the sync: every
    /// failure is swallowed and logged. Once the server rejects the token (4xx: no scope, or an
    /// older server without the route) the rest of the run stops sending. Messages are fixed code
    /// constants, never exception text, paths or URLs.
    /// </summary>
    public sealed class SyncHeartbeat : IDisposable
    {
        private static readonly Logger Log = LogManager.GetCurrentClassLogger();

        internal static readonly TimeSpan DefaultInterval = TimeSpan.FromSeconds(60);

        // Fixed, path-free and secret-free messages (contract: 1-1000 characters).
        internal const string WaitingForRekordbox = "Deferred: Rekordbox is open, waiting for it to close";
        internal const string RekordboxCheckFailed = "Deferred: Rekordbox status could not be checked";
        internal const string SidecarFiles = "Deferred: Rekordbox sidecar files are present";
        internal const string DatabaseUnavailable = "Deferred: the Rekordbox database is unavailable";
        internal const string Failed = "Sync run failed";

        // A fixed message per deferral reason; an unknown reason stays generic.
        internal static string DeferredMessage(string reason)
        {
            if (reason == SyncDeferral.RekordboxCheckFailed) return RekordboxCheckFailed;
            if (reason == SyncDeferral.SidecarFiles) return SidecarFiles;
            if (reason == SyncDeferral.DatabaseUnavailable) return DatabaseUnavailable;
            return "Sync run deferred";
        }

        private readonly SyncClient client;
        private readonly TimeSpan interval;
        private readonly AutoResetEvent tick = new AutoResetEvent(false);
        private readonly Thread sender;
        private int enabled = 1;
        private volatile bool stopping;

        public SyncHeartbeat(SyncClient client, TimeSpan interval = default)
        {
            this.client = client ?? throw new ArgumentNullException(nameof(client));
            this.interval = interval == default ? DefaultInterval : interval;
            sender = new Thread(RunSender) { IsBackground = true, Name = "sync-heartbeat" };
            sender.Start();
        }

        public void Send(SyncHeartbeatState state, string message = null)
        {
            if (Interlocked.CompareExchange(ref enabled, 0, 0) != 1)
                return;
            try
            {
                client.Heartbeat(state, message);
            }
            catch (SyncApiException ex) when ((int)ex.StatusCode >= 400 && (int)ex.StatusCode < 500)
            {
                // The server will not take our presence (bad token, older server): stop for this run.
                Interlocked.Exchange(ref enabled, 0);
                Log.Warn("Heartbeat rejected by the server (HTTP {0}); presence reporting is off for this run", (int)ex.StatusCode);
            }
            catch (Exception ex)
            {
                Log.Warn("Heartbeat failed ({0}); the sync continues without presence", ex.Message);
            }
        }

        internal bool Enabled => Volatile.Read(ref enabled) == 1;

        private void RunSender()
        {
            // WaitOne times out (false) every interval: that is the tick. Only Dispose stops it.
            while (!stopping)
            {
                tick.WaitOne(interval);
                if (stopping || Volatile.Read(ref enabled) != 1)
                    return;
                Send(SyncHeartbeatState.Syncing);
            }
        }

        public void Dispose()
        {
            stopping = true;
            tick.Set();
        }
    }
}
