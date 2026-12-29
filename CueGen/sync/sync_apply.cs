using CueGen.Workflow;
using System;
using System.Net.Http;

namespace CueGen.Sync
{
    public sealed class SyncApplyReport
    {
        public SyncRunSummary Summary { get; set; }
        public string BackupPath { get; set; }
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
            HttpClient http, Func<bool> isRunning, string audioDir = null)
        {
            if (config == null) throw new ArgumentNullException(nameof(config));
            if (options == null) throw new ArgumentNullException(nameof(options));
            config.DatabasePath = RekordboxSafety.ValidateDatabase(config.DatabasePath);

            var client = new SyncClient(options, http);
            var store = new SyncStateStore(options.StatePath, options.ServerUrl);
            var guard = new SyncWriteGuard(config.DatabasePath, retention, isRunning, dryRun: config.DryRun);
            var audio = audioDir == null ? null : new SyncAudioStore(client, audioDir, config.DryRun);
            var applier = new SyncTrackApplier(new WorkflowImportService(config, taxonomy), guard, audio);
            using var journal = new SyncJournal(options.StatePath, config.DatabasePath, options.ServerUrl, config.DryRun);
            var summary = new SyncApplyService(client, store, journal,
                c => applier.Apply(c, () => client.GetTrack(c.TrackId, c.Revision)), audioDir: audio?.Directory,
                mappingVersion: SyncTagMapping.LoadDefault().Version).Run();
            return new SyncApplyReport { Summary = summary, BackupPath = guard.BackupPath };
        }
    }
}
