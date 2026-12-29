using SQLite;
using System;
using System.Linq;

namespace CueGen.Workflow
{
    public sealed class WorkflowLoopDeactivationService
    {
        private readonly Config config;

        public WorkflowLoopDeactivationService(Config config)
        {
            this.config = config ?? throw new ArgumentNullException(nameof(config));
        }

        public WorkflowImportResult Deactivate()
        {
            var result = new WorkflowImportResult { DryRun = config.DryRun };
            try
            {
                RekordboxSafety.ValidateDatabase(config.DatabasePath);
                using var database = new SQLiteConnection(new Generator(config).ConnectionString);
                var repository = new RekordboxWorkflowRepository(database);
                var contentIds = repository.GetContentsWithManagedAutomaticLoops();
                var active = database.Table<Cue>().ToList()
                    .Where(cue => cue.ActiveLoop == 1 && cue.UUID != null &&
                        cue.UUID.StartsWith(Generator.UUIDPrefix, StringComparison.Ordinal))
                    .OrderBy(cue => cue.ID, StringComparer.Ordinal)
                    .Select(cue => new { CueId = cue.ID, ContentId = cue.ContentID,
                        PositionMs = cue.InMsec, LoopEndMs = cue.OutMsec, Kind = cue.Kind })
                    .ToList();
                if (active.Count > 0)
                {
                    new LocalUsnAllocator(database).EnsureAvailable();
                    result.Changes.Add(new WorkflowImportChange {
                        Field = "generated_loops.auto_activate", Before = active,
                        After = new { ActiveLoop = false, CueCount = active.Count }
                    });
                    if (!config.DryRun)
                    {
                        var contents = repository.GetContents().ToDictionary(content => content.ID, StringComparer.Ordinal);
                        database.RunInTransaction(() => {
                            foreach (var contentId in contentIds)
                                repository.DisableManagedAutomaticLoops(contents[contentId]);
                        });
                    }
                }
                result.Success = true;
            }
            catch (Exception exception)
            {
                result.Errors.Add(exception.Message);
            }
            return result;
        }
    }
}
