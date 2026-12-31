using CueGen.Analysis;
using Mono.Options;
using CueGen.Sync;
using CueGen.Workflow;
using Newtonsoft.Json;
using NLog;
using NLog.Config;
using NLog.Targets;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;

namespace CueGen.Console
{
    class Program
    {
        static readonly Logger Log = LogManager.GetCurrentClassLogger();
        readonly Config Config = new();
        bool Backup = true;
        bool ReportProgress = true;
        bool AirtableSync;
        bool DeactivateGeneratedLoops;
        bool RekordboxReport;
        string ImportPath;
        string TaxonomyPath;
        bool Sync;
        string ServerUrl;
        string AgentTokenFile;
        string SyncStatePath;
        int SyncRetain = 5;
        string AudioDir;

        static int Main(string[] args)
        {
            LoadDotEnv();
            try
            {
                var logConfig = new LoggingConfiguration();
                var logConsole = new ColoredConsoleTarget("console")
                {
                    Encoding = Encoding.UTF8,
                    UseDefaultRowHighlightingRules = true,
                    StdErr = true,
                    Layout = "${level:format=FullName}: ${message} ${exception:format=toString,Data}"
                };
                System.Console.OutputEncoding = Encoding.UTF8;
                var program = new Program();
                var showHelp = false;
                var showVersion = false;
                var colors = "";
                var logPath = "";
                var logLevel = LogLevel.Warn;
                var phraseNames = "";
                var phraseOrder = "";
                var logToConsole = true;
                var pathMaps = new List<string>();

                logConfig.AddRule(logLevel, LogLevel.Fatal, logConsole);

                LogManager.Configuration = logConfig;

                program.Config.BeatportUsername = Environment.GetEnvironmentVariable("BEATPORT_USERNAME");
                program.Config.BeatportPassword = Environment.GetEnvironmentVariable("BEATPORT_PASSWORD");

                try
                {
                    var workflowEnvironment = WorkflowEnvironmentConfiguration.Load(
                        Environment.GetEnvironmentVariable);
                    workflowEnvironment.Apply(program.Config);
                    program.TaxonomyPath = workflowEnvironment.TaxonomyPath;

                    var options = new OptionSet
                    {
                        { "h|help", "Show this message and exit", v => showHelp = v != null },
                        { "version", "Print the version and source commit, then exit", v => showVersion = v != null },
                        { "dryrun", "Do not alter Rekordbox database, only perform a test run", v => program.Config.DryRun = v != null },
                        { "deactivate-generated-loops", "Disable automatic activation of RekordBot loops without moving cues", v => program.DeactivateGeneratedLoops = v != null },
                        { "rekordbox-report", "Print a read-only schema compatibility report for the database and exit (exit code 2 if not write compatible)", v => program.RekordboxReport = v != null },
                        { "import=", "Import one RekordBot workflow 2.0 metadata document", v => program.ImportPath = v },
                        { "write-genre", "With --import/--airtable-sync/--workflow-hotcues/--sync, also write the primary genre to the Rekordbox Genre column (unverified on Rekordbox 7)", v => program.Config.WriteGenreColumn = v != null },
                        { "airtable-sync", "Import Airtable tracks waiting for Rekordbox preparation", v => program.AirtableSync = v != null },
                        { "workflow-hotcues|generate-workflow-hotcues", "Generate deterministic workflow Hot Cues and Memory Cues for tracks selected by --glob", v => program.Config.GenerateWorkflowHotCues = v != null },
                        { "preserve-workflow-placements", "Update workflow B/F/H while preserving other existing managed Hot Cues and all Memory Cues", v => program.Config.PreserveWorkflowPlacements = v != null },
                        { "sync", "Pull validated tracks from the Rekordbot server and apply verified genres and Hot Cues to matching tracks in --db (backs up the database first, defers while Rekordbox runs; exit code 3 = work left for the next run). With --dryrun, only lists changes and planned outcomes", v => program.Sync = v != null },
                        { "sync-retain=", "Number of automatic pre-sync database backups to keep for --sync (default is 5)", (int v) => program.SyncRetain = v },
                        { "audio-dir=", "Folder where --sync downloads the server's audio for validated tracks that are not in Rekordbox yet, ready for a manual import (default is disabled)", v => program.AudioDir = v },
                        { "server-url=", "Rekordbot server base URL for --sync (overrides REKORDBOT_SERVER_URL)", v => program.ServerUrl = v },
                        { "agent-token-file=", "File containing the agent token for --sync (overrides REKORDBOT_AGENT_TOKEN)", v => program.AgentTokenFile = v },
                        { "sync-state=", "Sync cursor state file for --sync (overrides REKORDBOT_SYNC_STATE)", v => program.SyncStatePath = v },
                        { "taxonomy=", "Workflow 2.0 taxonomy JSON (default is embedded)", v => program.TaxonomyPath = v },
                        { "path-map=", "Map a Windows drive in Rekordbox track paths to a local directory, e.g. C:=/home/me/.wine/drive_c (repeatable, ';' separates several; overrides REKORDBOT_PATH_MAP)", v => pathMaps.Add(v) },
                        { "hc|hotcues", "Create hot cue points instead of memory cue points", v => program.Config.HotCues = v != null },
                        { "m|merge", "Merge with existing cue points (default is enabled)", v => program.Config.Merge = v != null },
                        { "d|distance=", "Minimum distance in bars to existing cue points (default is 4)", (int v) => program.Config.MinDistanceBars = v },
                        { "colors=", "Comma separated list of hot cue colors, same order as in Rekordbox, top left is 1 (default is 1, 4, 6, 9, 12, 13, 14, 15)", v => colors = v },
                        { "x|max=", "Maximum number of cue points to create (default is 8)", (int v) => program.Config.MaxCues = v },
                        { "comment=", "Comment template, # will be replaced by energy level (default is \"Energy #\")", v => program.Config.Comment = v },
                        { "g|glob=", "File glob of track file paths to include, e.g. C:\\Music\\*.mp3 (default is all in Rekordbox database)", v => program.Config.FileGlob = v },
                        { "r|remove", "Remove all cue points created through this program", v => program.Config.RemoveOnly = v != null },
                        { "b|backup", "Require a verified database backup before mutation (mandatory unless dry-run)", v => program.Backup = v != null },
                        { "s|snap", "Snap cue points to nearest bar (default is enabled)", v => program.Config.SnapToBar = v != null },
                        { "p|phrase", "Create cue points from phrases (default is disabled)", v => program.Config.PhraseCues = v != null },
                        { "my|mytag", "Create MyTag with energy level (default is disabled)", v => program.Config.MyTagEnergy = v != null },
                        { "e|energy", "Set track color according to energy level (default is disabled)", v => program.Config.ColorEnergy = v != null },
                        { "energycolor", "Set cue point color according to cue point's energy level (default is enabled)", v => program.Config.CueColorEnergy = v != null },
                        { "phrasecolor", "Set cue point color according to cue point's phrase (default is enabled)", v => program.Config.CueColorPhrase = v != null },
                        { "progress", "Report progress (default is enabled)", v => program.ReportProgress = v != null },
                        { "db|database=", "File path to Rekordbox database (default is autodetect)", v => program.Config.DatabasePath = v },
                        { "v|verbosity=", "Verbosity level (default is warn, possible values are off, fatal, error, warn, info, debug, trace)", v => logLevel = LogLevel.FromString(v) },
                        { "l|log=", "File path to write log file to", v => logPath = v },
                        { "c|console", "Log to console (default is enabled)", v => logToConsole = v != null },
                        { "n|names=", "Phrase names, comma separated (default are Intro,Verse,Bridge,Chorus,Outro,Up,Down)", v => phraseNames = v },
                        { "o|order=", "Phrase group order, comma separated groups of slash separated phrase names (default is Intro,Outro,Verse,Chorus,Bridge,Up/Down)", v => phraseOrder = v },
                        { "phraselength=", "Minimum length of phrase group in bars (default is 4)", (int v) => program.Config.MinPhraseLength = v },
                        { "mindate=", "Minimum creation date of tracks (default is any, format is 2021-12-32T23:31:00, time is optional)", v => program.Config.MinCreatedDate =
                            DateTime.Parse(v, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeLocal) },
                        { "li|loopintro=", "Length in beats of active loop intro (default is disabled)", (int v) => program.Config.LoopIntroLength = v },
                        { "lo|loopoutro=", "Length in beats of active loop outro (default is disabled)", (int v) => program.Config.LoopOutroLength = v },
                        { "of|offset=", "Number of beats to offset cue points by, may be negative (default is 0)", (int v) => program.Config.CueOffset = v },
                        { "phm|phrasehotmemory", "Create hot cues at phrase starts and memory cues every 32 beats (default is disabled)", v => program.Config.PhraseHotCuesMemoryCues = v != null },
                        { "ss|separatestems", "Separate audio tracks into vocals and instrumental stems using Demucs (default is disabled)", v => program.Config.SeparateStems = v != null },
                        { "so|stemsoutput=", "Output directory for separated stems (required when --separatestems is enabled)", v => program.Config.StemsOutputDirectory = v },
                        { "dc|demucscommand=", "Path to Demucs executable or command (default is \"python\")", v => program.Config.DemucsCommand = v },
                        { "dm|demucsmodel=", "Demucs model to use for separation (default is \"htdemucs\")", v => program.Config.DemucsModel = v },
                        { "sc|soundcharts", "Fetch and update track metadata from Soundcharts (default is disabled)", v => program.Config.UpdateFromSoundcharts = v != null },
                        { "scappid=", "Soundcharts App ID (overrides default)", v => program.Config.SoundchartsAppId = v },
                        { "scapikey=", "Soundcharts API Key (overrides default)", v => program.Config.SoundchartsApiKey = v },
                    };

                    var remainingArguments = options.Parse(args);
                    if (remainingArguments.Count > 0)
                        throw new OptionException($"Unknown argument: {remainingArguments[0]}", remainingArguments[0]);

                    if (showHelp)
                    {
                        ShowHelp(options);
                        return 0;
                    }

                    if (showVersion)
                    {
                        System.Console.WriteLine(typeof(Generator).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>().InformationalVersion);
                        return 0;
                    }

                    if (pathMaps.Count > 0)
                        program.Config.PathMap = program.Config.PathMap.Override(
                            WorkflowPathMap.Parse(string.Join(";", pathMaps), "--path-map"));

                    if (!logToConsole)
                    {
                        logConfig.LoggingRules.Remove(logConfig.LoggingRules[0]);
                    }
                    else if (logLevel != LogLevel.Warn)
                    {
                        logConfig.LoggingRules[0].SetLoggingLevels(logLevel, LogLevel.Fatal);
                    }

                    if (!string.IsNullOrEmpty(logPath))
                    {
                        var logFile = new FileTarget("file")
                        {
                            Encoding = Encoding.UTF8,
                            FileName = logPath,
                            Layout = "${longdate}|${level:uppercase=true}|${message} ${exception:format=toString,Data}",
                            DeleteOldFileOnStartup = true
                        };
                        logConfig.AddRule(logLevel, LogLevel.Fatal, logFile);
                    }

                    LogManager.Configuration = logConfig;

                    if (!string.IsNullOrEmpty(colors))
                        program.Config.Colors = colors.Split(',', StringSplitOptions.RemoveEmptyEntries)
                            .Select(c => int.Parse(c.Trim()) - 1).Where(i => i >= 0 && i < 16).ToList();

                    if (!string.IsNullOrEmpty(phraseNames))
                        program.Config.PhraseNames = phraseNames.Split(',', StringSplitOptions.RemoveEmptyEntries)
                            .Take(Enum.GetValues<PhraseGroup>().Length)
                            .Select((n, i) => (Index: i, Name: n))
                            .ToDictionary(n => (PhraseGroup)(n.Index + 1), n => n.Name);

                    if (!string.IsNullOrEmpty(phraseOrder))
                    {
                        var phraseGroups = Enum.GetNames<PhraseGroup>().ToDictionary(n => n, n => Enum.Parse<PhraseGroup>(n));

                        program.Config.PhraseOrder = phraseOrder.Split(',', StringSplitOptions.RemoveEmptyEntries)
                            .Select((n, i) => (Index: i, Names: n.Split('/', StringSplitOptions.RemoveEmptyEntries)))
                            .SelectMany(e => e.Names.Select(n => (e.Index, Name: n)))
                            .ToDictionary(n => phraseGroups.Single(g => g.Key.StartsWith(n.Name, StringComparison.OrdinalIgnoreCase)).Value, n => n.Index);
                    }

                    static void CheckLoopLength(int l)
                    {
                        if ((l & (l - 1)) != 0 || l < 0 || l > 512)
                            throw new ArgumentException("Loop length must be a power of 2 and less than or equal to 512");
                    }

                    CheckLoopLength(program.Config.LoopIntroLength);
                    CheckLoopLength(program.Config.LoopOutroLength);

                }
                catch (Exception ex)
                {
                    Log.Fatal(ex, "Error parsing command line arguments");
                    return 1;
                }

                if (program.Sync)
                    return program.RunSync();

                if (program.AudioDir != null)
                {
                    Log.Error("--audio-dir only works with --sync");
                    return 1;
                }

                if (program.RekordboxReport)
                    program.Config.DryRun = true;

                return program.Generate() ? 0 : program.RekordboxReport ? 2 : 1;
            }
            catch (Exception ex)
            {
                Log.Fatal(ex, "An error has occurred");
                return 2;
            }
        }

        int RunSync()
        {
            if (!string.IsNullOrWhiteSpace(ImportPath) || AirtableSync || Config.GenerateWorkflowHotCues
                || RekordboxReport || DeactivateGeneratedLoops)
            {
                Log.Error("--sync cannot be combined with --import, --airtable-sync, --workflow-hotcues, --rekordbox-report or --deactivate-generated-loops");
                return 1;
            }

            if (SyncRetain < 1)
            {
                Log.Error("--sync-retain must be at least 1");
                return 1;
            }

            if (AudioDir != null && string.IsNullOrWhiteSpace(AudioDir))
            {
                Log.Error("--audio-dir needs a folder");
                return 1;
            }

            if (!Config.DryRun && string.IsNullOrWhiteSpace(Config.DatabasePath))
            {
                Log.Error("--sync needs an explicit --db (work on a closed Rekordbox, ideally a copy); use --sync --dryrun to only list changes");
                return 1;
            }

            try
            {
                var options = SyncClientOptions.Load(Environment.GetEnvironmentVariable)
                    .WithServerUrl(ServerUrl)
                    .WithTokenFromFile(AgentTokenFile)
                    .WithStatePath(SyncStatePath);
                options.Validate();
                Log.Info("Sync options: {0}", options);

                if (Config.DryRun && string.IsNullOrWhiteSpace(Config.DatabasePath))
                {
                    var client = new SyncClient(options);
                    var store = new SyncStateStore(options.StatePath, options.ServerUrl);
                    var result = new SyncChangeFeed(client, store).Run(new SyncChangeCollector(), persistCursor: false);
                    var output = new
                    {
                        dry_run = true,
                        restarted = result.Restarted,
                        until = result.Until,
                        changes = result.Changes.Select(c => new { track_id = c.TrackId, change = c.Change, revision = c.Revision })
                    };
                    System.Console.Out.WriteLine(JsonConvert.SerializeObject(output, Formatting.Indented));
                    return 0;
                }

                var taxonomy = string.IsNullOrWhiteSpace(TaxonomyPath) ? null : WorkflowTaxonomy.Load(TaxonomyPath);
                var report = SyncApply.Run(Config, options, SyncRetain, taxonomy, AudioDir);
                var summary = report.Summary;
                System.Console.Out.WriteLine(JsonConvert.SerializeObject(SyncOutput(report), report.NothingNew ? Formatting.None : Formatting.Indented));
                if (Config.DryRun)
                    return 0;
                return summary.Deferred || summary.Pending > 0 || summary.Unacknowledged > 0 ? 3 : 0;
            }
            catch (SyncApiException ex)
            {
                Log.Error("Sync server error: HTTP {0} {1}: {2} (request_id {3})",
                    (int)ex.StatusCode, ex.Code, ex.Message, ex.RequestId ?? "none");
                return 1;
            }
            catch (SQLite.SQLiteException ex)
            {
                Log.Error("Sync stopped: cannot use the Rekordbox database ({0}); nothing was reported, pending tracks stay queued", ex.Result);
                return 1;
            }
            catch (LocalUsnUnavailableException ex)
            {
                Log.Error("Sync stopped: {0}; pending tracks stay queued", ex.Message);
                return 1;
            }
            catch (Exception ex) when (ex is InvalidOperationException || ex is System.Net.Http.HttpRequestException
                || ex is IOException || ex is TaskCanceledException || ex is ArgumentException || ex is UnauthorizedAccessException)
            {
                Log.Error("Sync failed: {0}", ex.Message);
                return 1;
            }
        }

        object SyncOutput(SyncApplyReport report)
        {
            var summary = report.Summary;
            var changes = summary.Changes.Select(c => new { track_id = c.TrackId, change = c.Change, revision = c.Revision });
            if (Config.DryRun)
                return new
                {
                    dry_run = true,
                    restarted = summary.Restarted,
                    until = summary.Until,
                    changes,
                    deferred_reason = summary.DeferralReason,
                    planned = summary.Processed.Select(p => new
                    {
                        track_id = p.TrackId,
                        change = p.Change,
                        revision = p.Revision,
                        retry_id = p.RetryId,
                        outcome = PlannedOutcome(p.Outcome),
                        changed = p.Outcome.Changed,
                        reason = p.Outcome.Reason,
                        audio_path = p.Outcome.AudioPath,
                        deferred_reason = p.Outcome.DeferralReason,
                        unapplied = UnappliedOutput(p.Outcome)
                    })
                };

            var done = summary.Processed.Where(p => !p.Outcome.Deferred).ToList();
            var final = done.Where(p => p.Outcome.Audio != SyncAudioState.Retry).ToList();
            return new
            {
                dry_run = false,
                restarted = summary.Restarted,
                until = summary.Until,
                changes,
                applied = final.Count(p => p.Outcome.Status == SyncResultStatus.Applied),
                skipped = final.Count(p => p.Outcome.Status == SyncResultStatus.Skipped),
                failed = final.Count(p => p.Outcome.Status == SyncResultStatus.Failed),
                ready_to_import = summary.ReadyToImport,
                unchanged = summary.Unchanged,
                import_xml = report.ImportXmlPath,
                incomplete = summary.Incomplete,
                retry = summary.Retry,
                deferred = summary.Deferred,
                deferred_reason = summary.DeferralReason,
                pending = summary.Pending,
                unacknowledged = summary.Unacknowledged,
                backup = report.BackupPath,
                results = done.Select(p => new
                {
                    track_id = p.TrackId,
                    revision = p.Revision,
                    retry_id = p.RetryId,
                    status = p.Outcome.Audio == SyncAudioState.Retry ? "retry" : p.Outcome.Status.ToString().ToLowerInvariant(),
                    changed = p.Outcome.Changed,
                    reason = p.Outcome.Reason,
                    audio_path = p.Outcome.AudioPath,
                    unapplied = UnappliedOutput(p.Outcome)
                })
            };
        }

        static object UnappliedOutput(SyncTrackOutcome outcome) => outcome.Unapplied == null || outcome.Unapplied.Count == 0
            ? null
            : outcome.Unapplied.Select(c => new { id = c.Id, kind = c.Kind, slot = c.Slot, position_ms = c.PositionMs, reason = c.Reason }).ToList();

        static string PlannedOutcome(SyncTrackOutcome outcome)
        {
            if (outcome.Deferred) return "would-defer";
            return outcome.Audio switch
            {
                SyncAudioState.WouldDownload => "would-download",
                SyncAudioState.Retry => "would-retry",
                _ => "would-" + StatusVerb(outcome.Status)
            };
        }

        static string StatusVerb(SyncResultStatus status) => status switch
        {
            SyncResultStatus.Applied => "apply",
            SyncResultStatus.Skipped => "skip",
            _ => "fail"
        };

        static void LoadDotEnv()
        {
            try
            {
                var path = Path.Combine(Directory.GetCurrentDirectory(), ".env");
                if (!File.Exists(path)) return;

                foreach (var line in File.ReadAllLines(path))
                {
                    if (string.IsNullOrWhiteSpace(line) || line.StartsWith("#")) continue;

                    var parts = line.Split('=', 2);
                    if (parts.Length == 2)
                    {
                        var key = parts[0].Trim();
                        var value = parts[1].Trim();
                        // Remove quotes if present
                        if (value.StartsWith("\"") && value.EndsWith("\""))
                            value = value.Substring(1, value.Length - 2);
                        else if (value.StartsWith("'") && value.EndsWith("'"))
                            value = value.Substring(1, value.Length - 2);

                        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(key)))
                        {
                            Environment.SetEnvironmentVariable(key, value);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Warn(ex, "Failed to load .env file");
            }
        }

        static void ShowHelp(OptionSet p)
        {
            System.Console.WriteLine("Usage: CueGen.Console [OPTION]...");
            System.Console.WriteLine("Create Rekordbox cue points from MIK cue points.");
            System.Console.WriteLine("Version " + Version);
            System.Console.WriteLine("Append - to option to disable it, e.g. --progress- or -b-.");
            System.Console.WriteLine();
            System.Console.WriteLine("Options:");
            p.WriteOptionDescriptions(System.Console.Out);
        }

        static string Version => typeof(Generator).Assembly.GetCustomAttribute<AssemblyFileVersionAttribute>().Version;

        bool WriteRekordboxReport()
        {
            using var db = new SQLite.SQLiteConnection(new Generator(Config).ConnectionString);
            var report = RekordboxSchemaReport.Inspect(db);
            System.Console.Out.Write(report.ToText());
            return report.IsWriteCompatible;
        }

        bool Generate()
        {
            Log.Info("Starting CueGen version {version}", Version);

            if (string.IsNullOrEmpty(Config.DatabasePath))
            {
                var db = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ?
                    Environment.ExpandEnvironmentVariables(@"%AppData%\Pioneer\rekordbox\master.db") :
                    Environment.ExpandEnvironmentVariables("%HOME%/Library/Pioneer/rekordbox/master.db");
                if (!File.Exists(db))
                {
                    Log.Error("Rekordbox database not found at {database}", db);
                    throw new FileNotFoundException("Rekordbox database not found", db);
                }
                else
                    Log.Info("Rekordbox database is at {database}", db);

                Config.DatabasePath = db;
            }

            Config.DatabasePath = RekordboxSafety.ValidateDatabase(Config.DatabasePath);

            if (RekordboxReport)
                return WriteRekordboxReport();

            if (DeactivateGeneratedLoops && (AirtableSync || !string.IsNullOrWhiteSpace(ImportPath) || Config.GenerateWorkflowHotCues))
            {
                Log.Error("--deactivate-generated-loops cannot be combined with another workflow mode");
                return false;
            }

            if (AirtableSync && (!string.IsNullOrWhiteSpace(ImportPath) || Config.GenerateWorkflowHotCues))
            {
                Log.Error("--airtable-sync cannot be combined with --import or --workflow-hotcues");
                return false;
            }
            if (Config.GenerateWorkflowHotCues && !string.IsNullOrWhiteSpace(ImportPath))
            {
                Log.Error("--workflow-hotcues and --import cannot be used together");
                return false;
            }
            if (Config.GenerateWorkflowHotCues && string.IsNullOrWhiteSpace(Config.FileGlob))
            {
                Log.Error("--workflow-hotcues requires an explicit --glob selection");
                return false;
            }

            if (!Config.DryRun)
            {
                if (RekordboxSafety.IsRekordboxRunning())
                {
                    Log.Error("Rekordbox is running. Close it before changing the database");
                    return false;
                }

                if (!Backup)
                {
                    Log.Error("A verified database backup is mandatory before mutation");
                    return false;
                }

                var backupPath = RekordboxSafety.CreateVerifiedBackup(Config.DatabasePath);
                Log.Info("Created and verified database backup at {path}", backupPath);
            }
            else
            {
                Log.Info("Dry run: database backup skipped because no mutation is allowed");
            }

            if (DeactivateGeneratedLoops)
            {
                var result = new WorkflowLoopDeactivationService(Config).Deactivate();
                System.Console.Out.WriteLine(JsonConvert.SerializeObject(result, Formatting.Indented));
                return result.Success;
            }

            if (AirtableSync)
            {
                var taxonomy = string.IsNullOrWhiteSpace(TaxonomyPath)
                    ? WorkflowTaxonomy.LoadDefault()
                    : WorkflowTaxonomy.Load(TaxonomyPath);
                var airtableOptions = AirtableSyncOptions.Load(Environment.GetEnvironmentVariable);
                var result = new AirtableSyncService(Config, taxonomy, airtableOptions).Synchronize();
                System.Console.Out.WriteLine(JsonConvert.SerializeObject(result, Formatting.Indented));
                return result.Success;
            }

            if (!string.IsNullOrWhiteSpace(ImportPath))
            {
                var taxonomy = string.IsNullOrWhiteSpace(TaxonomyPath)
                    ? WorkflowTaxonomy.LoadDefault()
                    : WorkflowTaxonomy.Load(TaxonomyPath);
                var result = new WorkflowImportService(Config, taxonomy).ImportFile(ImportPath);
                System.Console.Out.WriteLine(JsonConvert.SerializeObject(result, Formatting.Indented));
                return result.Success;
            }

            if (Config.GenerateWorkflowHotCues)
            {
                var taxonomy = string.IsNullOrWhiteSpace(TaxonomyPath)
                    ? WorkflowTaxonomy.LoadDefault()
                    : WorkflowTaxonomy.Load(TaxonomyPath);
                var result = new WorkflowHotCueGenerationService(Config, taxonomy).Generate();
                System.Console.Out.WriteLine(JsonConvert.SerializeObject(result, Formatting.Indented));
                return result.Success;
            }

            var generator = new Generator(Config);
            var progress = new ProgressBar();

            if (Environment.UserInteractive && !System.Console.IsInputRedirected && ReportProgress)
            {
                generator.Progress.ProgressChanged += (s, e) =>
                {
                    var pct = (double)e.Count / e.Total;
                    progress.Report(pct, $"{e.Count + 1}/{e.Total}");
                };
            }

            return generator.Generate();
        }
    }
}
