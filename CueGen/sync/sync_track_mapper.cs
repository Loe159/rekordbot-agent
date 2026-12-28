using CueGen.Sync;
using Newtonsoft.Json.Linq;
using SQLite;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using static CueGen.Workflow.WorkflowTrackResolver;

namespace CueGen.Sync
{
    public static class SyncReasons
    {
        public const string DeletionNotManaged = "Deletion not managed";
        public const string NoManagedFields = "No managed fields";
        public const string NoUniqueLocalTrack = "No unique local track";
        public const string LocalAudioUnavailable = "Local audio unavailable";
        public const string LocalAudioMismatch = "Local audio hash mismatch";
        public const string InvalidTrack = "Invalid track document";
        public const string PreflightRejected = "Rekordbox preflight rejected the track";
        public const string DatabaseWriteFailed = "Database write failed";
    }

    // Why a write was deferred. Printed by the CLI as deferred_reason, never sent to the server.
    public static class SyncDeferral
    {
        public const string RekordboxRunning = "rekordbox_running";
        public const string RekordboxCheckFailed = "rekordbox_check_failed";
        public const string SidecarFiles = "sidecar_files";
        public const string DatabaseUnavailable = "database_unavailable";
    }

    // A deferred outcome is never reported: the change stays pending until Rekordbox is closed.
    public sealed class SyncTrackOutcome
    {
        public bool Deferred { get; set; }
        public string DeferralReason { get; set; }
        public SyncResultStatus Status { get; set; }
        public string Reason { get; set; }
        public bool Changed { get; set; }

        internal static SyncTrackOutcome Defer(string cause) => new() { Deferred = true, DeferralReason = cause };
        internal static SyncTrackOutcome Of(SyncResultStatus status, string reason = null, bool changed = false) =>
            new() { Status = status, Reason = reason, Changed = changed };
    }

    internal sealed class SyncTrackRejectedException : Exception
    {
        public SyncTrackRejectedException(SyncResultStatus status, string reason) : base(reason)
        {
            Status = status;
        }

        public SyncResultStatus Status { get; }
    }

    internal sealed class SyncTrackApplier
    {
        private readonly Workflow.WorkflowImportService importer;
        private readonly SyncWriteGuard guard;

        public SyncTrackApplier(Workflow.WorkflowImportService importer, SyncWriteGuard guard)
        {
            this.importer = importer;
            this.guard = guard;
        }

        public SyncTrackOutcome Apply(SyncChange change, Func<SyncTrack> fetch)
        {
            if (change.Change == SyncChangeKind.Deleted)
                return SyncTrackOutcome.Of(SyncResultStatus.Skipped, SyncReasons.DeletionNotManaged);
            if (change.Change != SyncChangeKind.Upsert)
                return SyncTrackOutcome.Of(SyncResultStatus.Failed, SyncReasons.InvalidTrack);
            // No network or database work while Rekordbox owns the library.
            if (!guard.CanAccess())
                return SyncTrackOutcome.Defer(guard.Deferral);

            SyncTrack track;
            try
            {
                track = fetch();
            }
            catch (SyncApiException e) when (e.StatusCode == System.Net.HttpStatusCode.UnprocessableEntity && e.Code == "invalid_track")
            {
                return SyncTrackOutcome.Of(SyncResultStatus.Failed, SyncReasons.InvalidTrack);
            }
            if (track?.Track == null || track.Revision != change.Revision)
                return SyncTrackOutcome.Of(SyncResultStatus.Failed, SyncReasons.InvalidTrack);

            try
            {
                return importer.ApplySync(guard, db => importer.PrepareSync(db, track.Track)) switch
                {
                    Workflow.SyncWrite.Deferred => SyncTrackOutcome.Defer(guard.Deferral),
                    Workflow.SyncWrite.Unchanged => SyncTrackOutcome.Of(SyncResultStatus.Applied),
                    _ => SyncTrackOutcome.Of(SyncResultStatus.Applied, changed: true)
                };
            }
            catch (SyncTrackRejectedException e)
            {
                return SyncTrackOutcome.Of(e.Status, e.Message);
            }
            catch (InvalidOperationException)
            {
                return SyncTrackOutcome.Of(SyncResultStatus.Failed, SyncReasons.PreflightRejected);
            }
            catch (SQLiteException e) when (e.Result == SQLite3.Result.Busy || e.Result == SQLite3.Result.Locked)
            {
                return SyncTrackOutcome.Defer(SyncDeferral.DatabaseUnavailable);
            }
            catch (SQLiteException e) when (e.Result == SQLite3.Result.Constraint)
            {
                return SyncTrackOutcome.Of(SyncResultStatus.Failed, SyncReasons.DatabaseWriteFailed);
            }
            // Any other SQLite error (wrong key, corrupt file, I/O, read-only) is about the database, not
            // this track: let it abort the run so the revision stays pending instead of being reported failed.
        }
    }
}

namespace CueGen.Workflow
{
    internal enum SyncWrite
    {
        Deferred,
        Unchanged,
        WouldApply,
        Applied
    }

    public sealed partial class WorkflowImportService
    {
        private static Exception Invalid() => new SyncTrackRejectedException(SyncResultStatus.Failed, SyncReasons.InvalidTrack);

        // Maps only what the server contract verifies: taxonomy genres and phrase-aligned hot cues.
        internal Action PrepareSync(SQLiteConnection db, JObject track)
        {
            if (track["schema_version"]?.Type != JTokenType.Integer || (int)track["schema_version"] != 2)
                throw Invalid();
            foreach (var field in new[] { "genres", "hot_cues", "phrases" })
                if (track[field] != null && track[field].Type != JTokenType.Null && !(track[field] is JArray))
                    throw Invalid();

            var genres = new List<string>();
            foreach (var genre in track["genres"] as JArray ?? new JArray())
            {
                if (genre.Type != JTokenType.String || string.IsNullOrWhiteSpace((string)genre))
                    throw Invalid();
                if (!taxonomy.Genres.Contains((string)genre))
                {
                    // A partial category replacement would erase managed values.
                    genres.Clear();
                    break;
                }
                if (genres.Contains((string)genre))
                    throw Invalid();
                genres.Add((string)genre);
            }

            var phraseStarts = (track["phrases"] as JArray ?? new JArray())
                .Where(p => p is JObject && p["start_ms"]?.Type == JTokenType.Integer)
                .Select(p => (long)p["start_ms"])
                .ToHashSet();
            var cues = new List<WorkflowHotCue>();
            foreach (var cue in track["hot_cues"] as JArray ?? new JArray())
            {
                if (!(cue is JObject) || cue["slot"]?.Type != JTokenType.String || cue["position_ms"]?.Type != JTokenType.Integer)
                    throw Invalid();
                var slot = (string)cue["slot"];
                var position = (long)cue["position_ms"];
                if (!taxonomy.HotCues.TryGetValue(slot, out var mapping) || position < 0 || position > int.MaxValue)
                    throw Invalid();
                // No evidence for vocal, drop-offset or loop verification in the server contract.
                if (slot == "B" || slot == "C" || slot == "F" || slot == "H" || cue["end_ms"]?.Type > JTokenType.Null
                    || !phraseStarts.Contains(position))
                    continue;
                var label = cue["label"]?.Type == JTokenType.String ? (string)cue["label"] : mapping.Name;
                if (!mapping.AcceptsName(label))
                    continue;
                cues.Add(new WorkflowHotCue { Slot = slot, PositionMs = (int)position, Name = label, Color = mapping.Color, PhraseStartVerified = true });
            }

            if (genres.Count == 0 && cues.Count == 0)
                throw new SyncTrackRejectedException(SyncResultStatus.Skipped, SyncReasons.NoManagedFields);
            var errors = new List<string>();
            validator.ValidateHotCues(cues, errors);
            if (errors.Count != 0)
                throw Invalid();

            var repository = new RekordboxWorkflowRepository(db);
            var content = ResolveSync(repository, track);
            var changes = new List<WorkflowImportChange>();
            string primary = null;
            if (genres.Count > 0)
            {
                AddTagChange(changes, repository, content.ID, "my_tags.genres", taxonomy.Categories.Genres, genres);
                if (config.WriteGenreColumn)
                {
                    primary = genres[0];
                    repository.ValidateGenrePreflight(primary);
                    AddScalarChange(changes, "genre", repository.GetGenreName(content), primary);
                }
            }
            if (cues.Count > 0)
            {
                repository.ValidateHotCuePreflight(content, cues);
                foreach (var old in repository.GetManagedHotCueStates(content.ID, taxonomy))
                    if (!cues.Any(c => c.Slot == old.Slot))
                        cues.Add(new WorkflowHotCue { Slot = old.Slot, PositionMs = old.PositionMs, Name = old.Name, LoopBeats = old.LoopBeats, PreserveExistingRow = true });
                AddHotCueChange(changes, repository, content.ID, cues);
            }
            if (changes.Count == 0)
                return null;
            return () =>
            {
                if (changes.Any(c => c.Field == "genre")) repository.UpdateMetadata(content, null, null, repository.EnsureGenre(primary));
                if (changes.Any(c => c.Field == "my_tags.genres")) repository.SyncCategory(content.ID, taxonomy.Categories.Genres, genres);
                if (changes.Any(c => c.Field == "hot_cues")) repository.SyncHotCues(content, cues, taxonomy);
            };
        }

        // Only an existing Rekordbox track whose local file has the server's audio hash is touched.
        private Content ResolveSync(RekordboxWorkflowRepository repository, JObject track)
        {
            var contents = repository.GetContents();
            var artists = repository.GetArtists();
            var identity = new WorkflowTrackIdentity { Isrc = track["isrc"]?.Type == JTokenType.String ? (string)track["isrc"] : null };
            List<Content> matches;
            if (!string.IsNullOrWhiteSpace(identity.Isrc))
            {
                var code = NormalizeIsrc(identity.Isrc);
                if (code.Length != 12)
                    throw Invalid();
                matches = contents.Where(c => NormalizeIsrc(c.ISRC) == code).ToList();
            }
            else
            {
                identity.Title = NormalizeText(track.SelectToken("metadata.title")?.Type == JTokenType.String ? (string)track.SelectToken("metadata.title") : null);
                identity.Artist = NormalizeText(track.SelectToken("metadata.artist")?.Type == JTokenType.String ? (string)track.SelectToken("metadata.artist") : null);
                if (identity.Title == "" || identity.Artist == "")
                    throw Invalid();
                matches = contents.Where(c => NormalizeText(c.Title).Equals(identity.Title, StringComparison.OrdinalIgnoreCase)
                    && artists.Any(a => a.ID == c.ArtistID && NormalizeText(a.Name).Equals(identity.Artist, StringComparison.OrdinalIgnoreCase))).ToList();
            }
            if (matches.Count != 1 || string.IsNullOrWhiteSpace(matches[0].FolderPath))
                throw new SyncTrackRejectedException(SyncResultStatus.Skipped, SyncReasons.NoUniqueLocalTrack);

            identity.Path = matches[0].FolderPath;
            Content content;
            try
            {
                content = resolver.Resolve(identity, contents, artists, config.DatabasePath);
            }
            catch (FileNotFoundException)
            {
                throw new SyncTrackRejectedException(SyncResultStatus.Skipped, SyncReasons.LocalAudioUnavailable);
            }
            catch (InvalidOperationException)
            {
                throw new SyncTrackRejectedException(SyncResultStatus.Skipped, SyncReasons.NoUniqueLocalTrack);
            }

            var expected = track.SelectToken("audio.sha256")?.Type == JTokenType.String ? (string)track.SelectToken("audio.sha256") : null;
            if (string.IsNullOrWhiteSpace(expected))
                throw Invalid();
            string digest;
            try
            {
                var file = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(config.DatabasePath)), config.PathMap.Map(identity.Path));
                using var stream = File.OpenRead(file);
                using var sha = SHA256.Create();
                digest = BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "");
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                throw new SyncTrackRejectedException(SyncResultStatus.Skipped, SyncReasons.LocalAudioUnavailable);
            }
            if (!digest.Equals(expected, StringComparison.OrdinalIgnoreCase))
                throw new SyncTrackRejectedException(SyncResultStatus.Skipped, SyncReasons.LocalAudioMismatch);
            return content;
        }
    }
}
