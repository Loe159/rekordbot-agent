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
        // Far below the 100 s HttpClient default: presence is not worth holding a run for.
        internal static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(5);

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
        private readonly TimeSpan timeout;
        private readonly string runId = Guid.NewGuid().ToString("N");
        // Guards stopped, sequence and the sender's pause; never held during network I/O.
        private readonly object gate = new object();
        // Never disposed: it has no timer and no wait handle, and a stuck sender may still use it.
        private readonly CancellationTokenSource stop = new CancellationTokenSource();
        private readonly Thread sender;
        private int enabled = 1;
        private bool stopped;
        private long sequence;
        private SyncActivity activity;
        private bool activityChanged;

        public SyncHeartbeat(SyncClient client, TimeSpan interval = default, TimeSpan timeout = default)
        {
            this.client = client ?? throw new ArgumentNullException(nameof(client));
            this.interval = interval == default ? DefaultInterval : interval;
            this.timeout = timeout == default ? DefaultTimeout : timeout;
            sender = new Thread(RunSender) { IsBackground = true, Name = "sync-heartbeat" };
            sender.Start();
        }

        internal bool Enabled => Volatile.Read(ref enabled) == 1;

        /// <summary>
        /// Says what the run is doing, or null for nothing in particular. The sender thread reports it, so
        /// the sync never waits for it, and changes that follow each other quickly are sent as one.
        /// </summary>
        public void SetActivity(SyncActivity value)
        {
            lock (gate)
            {
                activity = value;
                activityChanged = true;
                Monitor.PulseAll(gate);
            }
        }

        /// <summary>Reports that the run is working. Does nothing once the run is complete.</summary>
        public void SendSyncing()
        {
            long number;
            SyncActivity current;
            lock (gate)
            {
                if (stopped)
                    return;
                number = ++sequence;
                current = activity;
            }
            Send(SyncHeartbeatState.Syncing, null, number, stop.Token, current);
        }

        /// <summary>
        /// Reports the state the run ends in: stops the periodic sender first, so no <c>syncing</c> can
        /// follow. Only the first call sends, and nothing is sent after <see cref="Dispose"/>.
        /// </summary>
        public void Complete(SyncHeartbeatState state, string message = null)
        {
            long number;
            lock (gate)
            {
                if (stopped)
                    return;
                stopped = true;
                // The highest number of the run: a cancelled request that still arrives is older.
                number = ++sequence;
                Monitor.PulseAll(gate);
            }
            StopSender();
            Send(state, message, number, CancellationToken.None);
        }

        public void Dispose()
        {
            lock (gate)
            {
                stopped = true;
                Monitor.PulseAll(gate);
            }
            StopSender();
        }

        private void StopSender()
        {
            stop.Cancel();
            sender.Join(timeout);
        }

        private void RunSender()
        {
            while (Enabled)
            {
                lock (gate)
                {
                    if (!stopped && !activityChanged)
                        Monitor.Wait(gate, interval);
                    if (stopped)
                        return;
                    activityChanged = false;
                }
                SendSyncing();
            }
        }

        private void Send(SyncHeartbeatState state, string message, long number, CancellationToken cancelled,
            SyncActivity current = null)
        {
            if (!Enabled)
                return;
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancelled);
            limit.CancelAfter(timeout);
            try
            {
                client.Heartbeat(state, message, runId, number, limit.Token, current);
            }
            catch (SyncApiException ex) when ((int)ex.StatusCode >= 400 && (int)ex.StatusCode < 500)
            {
                // The server will not take our presence (bad token, older server): stop for this run.
                Interlocked.Exchange(ref enabled, 0);
                Log.Warn("Heartbeat rejected by the server (HTTP {0}); presence reporting is off for this run", (int)ex.StatusCode);
            }
            catch (Exception) when (cancelled.IsCancellationRequested)
            {
                // Dropped on purpose: the run is over and its last state replaces this one.
            }
            catch (OperationCanceledException)
            {
                Log.Warn("Heartbeat got no answer within {0} s; the sync continues", timeout.TotalSeconds);
            }
            catch (Exception ex)
            {
                Log.Warn("Heartbeat failed ({0}); the sync continues without presence", ex.Message);
            }
        }
    }
}
