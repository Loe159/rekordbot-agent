using CueGen.Workflow;
using SQLite;
using System;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;

namespace CueGen.Sync
{
    public sealed class SyncApplyReport
    {
        public SyncRunSummary Summary { get; set; }
        public string BackupPath { get; set; }
        // Rekordbox XML listing the tracks ready to import; null when there is no current file.
        public string ImportXmlPath { get; set; }
        // Everything still waits as an earlier run said. Never true for a dry run, which checks in full.
        public bool NothingNew => !Summary.Deferred && Summary.Changes.Count == 0 && BackupPath == null
            && Summary.Pending == 0 && Summary.Unacknowledged == 0 && Summary.Processed.All(p => p.Outcome.Unchanged);
    }

    /// <summary>
    /// Entry point for <c>--sync</c>: wires the merged sync client, the journal, the write guard and the
    /// workflow importer around one Rekordbox database.
    /// </summary>
    public static class SyncApply
    {
        public static SyncApplyReport Run(Config config, SyncClientOptions options, int retention, WorkflowTaxonomy taxonomy = null,
            string audioDir = null) =>
            Run(config, options, retention, taxonomy, null, null, audioDir);

        internal static SyncApplyReport Run(Config config, SyncClientOptions options, int retention, WorkflowTaxonomy taxonomy,
            HttpClient http, Func<bool> isRunning, string audioDir = null, TimeSpan? heartbeatInterval = null,
            TimeSpan? heartbeatTimeout = null)
        {
            if (config == null) throw new ArgumentNullException(nameof(config));
            if (options == null) throw new ArgumentNullException(nameof(options));
            config.DatabasePath = RekordboxSafety.ValidateDatabase(config.DatabasePath);

            var client = new SyncClient(options, http);
            var store = new SyncStateStore(options.StatePath, options.ServerUrl);
            var guard = new SyncWriteGuard(config.DatabasePath, retention, isRunning, dryRun: config.DryRun,
                open: () => new SQLiteConnection(new Generator(config).ConnectionString));
            SyncHeartbeat presence = null;
            var audio = audioDir == null ? null : new SyncAudioStore(client, audioDir, config.DryRun,
                activity => presence?.SetActivity(activity));
            var mappingVersion = SyncTagMapping.LoadDefault().Version;
            var applier = new SyncTrackApplier(new WorkflowImportService(config, taxonomy), guard, audio,
                waiting: audio == null ? null : new SyncWaitingCheck(config, taxonomy, audio.Directory, mappingVersion));
            using var journal = new SyncJournal(options.StatePath, config.DatabasePath, options.ServerUrl, config.DryRun);
            // A dry run reports nothing to the server, so it sends no presence either. The run is
            // created after the journal lock: a run refused on contention sends nothing.
            using var heartbeat = config.DryRun ? null : new SyncHeartbeat(client,
                heartbeatInterval ?? SyncHeartbeat.DefaultInterval, heartbeatTimeout ?? SyncHeartbeat.DefaultTimeout);
            presence = heartbeat;
            try
            {
                heartbeat?.SendSyncing();
                var summary = new SyncApplyService(client, store, journal,
                    (c, beforeFetch, known) => applier.Apply(c, () =>
                    {
                        beforeFetch();
                        return client.GetTrack(c.TrackId, c.Revision);
                    }, known), audioDir: audio?.Directory,
                    mappingVersion: mappingVersion).Run();
                // Before the last state: a run that fails here must not have said it was idle.
                var report = Report(summary);
                if (summary.Deferred && summary.DeferralReason == SyncDeferral.RekordboxRunning)
                    heartbeat?.Complete(SyncHeartbeatState.WaitingRekordbox, SyncHeartbeat.WaitingForRekordbox);
                else if (summary.Deferred)
                    heartbeat?.Complete(SyncHeartbeatState.Error, SyncHeartbeat.DeferredMessage(summary.DeferralReason));
                else
                    heartbeat?.Complete(SyncHeartbeatState.Idle);
                return report;
            }
            catch (Exception)
            {
                heartbeat?.Complete(SyncHeartbeatState.Error, SyncHeartbeat.Failed);
                throw;
            }

            SyncApplyReport Report(SyncRunSummary summary)
            {
                var report = new SyncApplyReport { Summary = summary, BackupPath = guard.BackupPath };
                // A deferred run stopped before seeing every waiting track: the previous list stays.
                if (audio != null && !config.DryRun && !summary.Deferred)
                    report.ImportXmlPath = new SyncImportXml(audio.Directory, config.PathMap, needsMapping: RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
                        .Update(summary.Processed.Select(p => p.Outcome).Where(o => o.Audio == SyncAudioState.Ready));
                return report;
            }
        }
    }
}
