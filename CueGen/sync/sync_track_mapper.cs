using CueGen.Sync;
using CueGen.Workflow;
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
        public const string AudioReady = "Audio file ready, import it in Rekordbox";
        // Some validated values were written and the agent cannot represent the rest. Never reported as applied.
        public const string PartiallyApplied = "Partially applied";
        // Local JSON only, never sent to the server.
        public const string AudioWouldDownload = "Audio file would be downloaded";
        // Reported as failed; the next run tries again. Fixed texts: paths and error details stay in the local log.
        public const string AudioFolderUnavailable = "Audio folder cannot be read or written";
        public const string AudioInsufficientSpace = "Not enough disk space for the audio file";
        public const string AudioConflict = "A different file already exists for this audio";
        public const string AudioUnavailable = "Audio not available on the server";
        public const string AudioIntegrity = "Audio download failed verification";
        public const string AudioDownloadFailed = "Audio download failed";
        public const string AudioUnsupportedType = "Unsupported audio type";
    }

    // The server accepts at most 1000 characters of reason; the list is cut in whole entries.
    public static class SyncOutcomes
    {
        public const int MaxReasonLength = 1000;

        public static string Unwritten(IList<string> unwritten) =>
            Truncate(SyncReasons.PartiallyApplied + ". Not written: " + string.Join("; ", unwritten));

        internal static string Truncate(string reason)
        {
            if (reason.Length <= MaxReasonLength)
                return reason;
            var cut = reason.LastIndexOf("; ", MaxReasonLength - 2, StringComparison.Ordinal);
            return cut > 0 ? reason.Substring(0, cut) + "; …" : reason.Substring(MaxReasonLength - 1) + "…";
        }
    }

    // Why a write was deferred. Printed by the CLI as deferred_reason, never sent to the server.
    public static class SyncDeferral
    {
        public const string RekordboxRunning = "rekordbox_running";
        public const string RekordboxCheckFailed = "rekordbox_check_failed";
        public const string SidecarFiles = "sidecar_files";
        public const string DatabaseUnavailable = "database_unavailable";
    }

    // Set when a track is not in Rekordbox yet and --audio-dir is on. The change stays pending in every case.
    public enum SyncAudioState
    {
        None,
        // The verified file waits for a manual import. Reported to the server as skipped.
        Ready,
        // The file could not be obtained. Reported to the server as failed; the next run tries again.
        Retry,
        // Dry run only.
        WouldDownload
    }

    // A deferred outcome is never reported: the change stays pending until Rekordbox is closed.
    public sealed class SyncTrackOutcome
    {
        public bool Deferred { get; set; }
        public string DeferralReason { get; set; }
        public SyncResultStatus Status { get; set; }
        public string Reason { get; set; }
        public bool Changed { get; set; }
        public SyncAudioState Audio { get; set; }
        public string AudioPath { get; set; }
        // Server metadata of a track ready to import.
        public string Title { get; set; }
        public string Artist { get; set; }
        // Ready, and nothing changed since an earlier run checked it: no work was done.
        public bool Unchanged { get; set; }
        // What a ready answer depends on; null when it must not be reused.
        internal string Fingerprint { get; set; }
        // Validated cues that could not be written; the track is reported failed and retried.
        public IList<SyncUnappliedCue> Unapplied { get; set; }

        internal static SyncTrackOutcome Defer(string cause) => new() { Deferred = true, DeferralReason = cause };
        internal static SyncTrackOutcome Of(SyncResultStatus status, string reason = null, bool changed = false) =>
            new() { Status = status, Reason = reason, Changed = changed };
        internal static SyncTrackOutcome OfAudio(SyncAudioState audio, string reason, string path = null) =>
            new() { Status = SyncResultStatus.Skipped, Reason = reason, Audio = audio, AudioPath = path };
    }

    internal sealed class SyncTrackRejectedException : Exception
    {
        public SyncTrackRejectedException(SyncResultStatus status, string reason, bool notInLibrary = false) : base(reason)
        {
            Status = status;
            NotInLibrary = notInLibrary;
        }

        public SyncResultStatus Status { get; }
        // No Rekordbox track matches at all, as opposed to an ambiguous or unusable match.
        public bool NotInLibrary { get; }
    }

    internal sealed class SyncTrackApplier
    {
        private readonly Workflow.WorkflowImportService importer;
        private readonly SyncWriteGuard guard;
        private readonly SyncAudioStore audio;
        private readonly SyncTagMapping tags;
        private readonly SyncWaitingCheck waiting;

        public SyncTrackApplier(Workflow.WorkflowImportService importer, SyncWriteGuard guard, SyncAudioStore audio = null,
            SyncTagMapping tags = null, SyncWaitingCheck waiting = null)
        {
            this.waiting = waiting;
            this.importer = importer;
            this.guard = guard;
            this.audio = audio;
            this.tags = tags ?? SyncTagMapping.LoadDefault();
        }

        /// <param name="known">The last check of this ready track, or null to do the full work.</param>
        public SyncTrackOutcome Apply(SyncChange change, Func<SyncTrack> fetch, SyncWaiting known = null)
        {
            if (change.Change == SyncChangeKind.Deleted)
                return SyncTrackOutcome.Of(SyncResultStatus.Skipped, SyncReasons.DeletionNotManaged);
            if (change.Change != SyncChangeKind.Upsert)
                return SyncTrackOutcome.Of(SyncResultStatus.Failed, SyncReasons.InvalidTrack);
            // No network or database work while Rekordbox owns the library.
            if (!guard.CanAccess())
                return SyncTrackOutcome.Defer(guard.Deferral);

            // Read before the work: a database changed meanwhile is checked again by the next run.
            var databaseStamp = waiting?.DatabaseStamp();
            if (known != null && waiting != null && waiting.Holds(known, databaseStamp))
            {
                var ready = SyncTrackOutcome.OfAudio(SyncAudioState.Ready, SyncReasons.AudioReady, known.AudioPath);
                ready.Title = known.Title;
                ready.Artist = known.Artist;
                ready.Unchanged = true;
                return ready;
            }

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
                // Prepare runs twice (preview, then write): one entry per value.
                var unwritten = new List<string>();
                var unapplied = new List<SyncUnappliedCue>();
                var write = importer.ApplySync(guard, db => importer.PrepareSync(db, track.Track, audio, unapplied, tags, unwritten));
                SyncTrackOutcome outcome;
                switch (write)
                {
                    case Workflow.SyncWrite.Deferred:
                        return SyncTrackOutcome.Defer(guard.Deferral);
                    case Workflow.SyncWrite.Unchanged:
                        outcome = SyncTrackOutcome.Of(SyncResultStatus.Applied);
                        break;
                    default:
                        outcome = SyncTrackOutcome.Of(SyncResultStatus.Applied, changed: true);
                        break;
                }
                if (unapplied.Count != 0)
                {
                    // Partial writes stay; the track must never be declared applied while validated
                    // cues are missing.
                    outcome.Status = SyncResultStatus.Failed;
                    outcome.Reason = DescribeUnapplied(unapplied);
                    outcome.Unapplied = unapplied;
                }
                else if (unwritten.Count != 0)
                {
                    // A value the agent cannot represent is not retried: it needs a wider mapping table.
                    unwritten = unwritten.Distinct().ToList();
                    outcome.Status = SyncResultStatus.Skipped;
                    outcome.Reason = SyncOutcomes.Unwritten(unwritten);
                }
                return outcome;
            }
            catch (SyncTrackRejectedException e) when (e.NotInLibrary && audio != null)
            {
                // ApplySync has closed the database: a slow download never holds a connection or transaction.
                var obtained = audio.Obtain(change.TrackId, change.Revision, track);
                if (obtained.Audio == SyncAudioState.Ready)
                    obtained.Fingerprint = waiting?.Fingerprint(databaseStamp, obtained.AudioPath);
                return obtained;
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

        // Server-facing reason: counts per cause, never cue labels, and well under the 1000-char limit.
        private static string DescribeUnapplied(IList<SyncUnappliedCue> unapplied)
        {
            var counts = unapplied
                .GroupBy(cue => cue.Reason, StringComparer.Ordinal)
                .OrderBy(group => group.Key, StringComparer.Ordinal)
                .Select(group => $"{group.Key}={group.Count()}");
            return $"{unapplied.Count} validated cue(s) not applied: {string.Join(", ", counts)}";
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

        // Maps every field the server contract validates: taxonomy genres, all hot cues (any slot,
        // any label, hot loops), memory cues and loops. A cue in a user-validated revision is the
        // proof; what cannot be written (manual conflict, memory cue limit, outside the track) is
        // reported as unapplied instead of being dropped or invented.
        // With an audio store, a track missing from Rekordbox is rejected as NotInLibrary so it can be downloaded.
        internal Action PrepareSync(SQLiteConnection db, JObject track, SyncAudioStore audio = null,
            IList<SyncUnappliedCue> unapplied = null, SyncTagMapping tags = null, ICollection<string> unwritten = null)
        {
            unapplied?.Clear();
            tags ??= SyncTagMapping.LoadDefault();
            unwritten ??= new List<string>();
            if (track["schema_version"]?.Type != JTokenType.Integer || (int)track["schema_version"] != 2)
                throw Invalid();
            foreach (var field in new[] { "genres", "hot_cues", "memory_cues", "loops", "phrases", "tags" })
                if (track[field] != null && track[field].Type != JTokenType.Null && !(track[field] is JArray))
                    throw Invalid();

            var genres = new List<string>();
            foreach (var genre in track["genres"] as JArray ?? new JArray())
            {
                if (genre.Type != JTokenType.String || string.IsNullOrWhiteSpace((string)genre))
                    throw Invalid();
                if (!taxonomy.Genres.Contains((string)genre))
                {
                    // The known genres are still written; the unknown one is reported.
                    unwritten.Add($"genres \"{genre}\"");
                    continue;
                }
                if (genres.Contains((string)genre))
                    throw Invalid();
                genres.Add((string)genre);
            }

            // Server tags reach the situations or genres category; ignored ones are skipped, unknown ones reported.
            var situations = new List<string>();
            var tagGenres = new List<string>();
            foreach (var tag in track["tags"] as JArray ?? new JArray())
            {
                if (tag.Type != JTokenType.String || string.IsNullOrWhiteSpace((string)tag))
                    throw Invalid();
                if (tags.IsIgnored((string)tag))
                    continue;
                var mapped = tags.Resolve((string)tag);
                var isGenre = mapped?.Category == SyncTagMapping.GenresKey;
                if (mapped == null || isGenre && !taxonomy.Genres.Contains(mapped.Tag))
                {
                    unwritten.Add($"tags \"{tag}\"");
                    continue;
                }
                var target = isGenre ? tagGenres : situations;
                if (!target.Contains(mapped.Tag))
                    target.Add(mapped.Tag);
            }

            var energy = SyncEnergy(track);

            var desired = ParseSyncCues(track);
            var repository = new RekordboxWorkflowRepository(db);
            var cleanupOnly = genres.Count == 0 && tagGenres.Count == 0 && desired.Count == 0 && !energy.HasValue && situations.Count == 0;
            var content = ResolveSync(repository, track, audio, cleanupOnly);
            var plan = repository.PlanSyncCues(content, desired);
            foreach (var item in plan.Unapplied)
                unapplied?.Add(item);

            var changes = new List<WorkflowImportChange>();
            string primary = null;
            // Document genres replace the category; without any, a tag is only added to the owner's genres.
            var genreTags = (genres.Count > 0 ? genres : repository.GetAssignedTagNames(content.ID, taxonomy.Categories.Genres))
                .Union(tagGenres, StringComparer.Ordinal).ToList();
            if (genres.Count > 0 || tagGenres.Count > 0)
                AddTagChange(changes, repository, content.ID, "my_tags.genres", taxonomy.Categories.Genres, genreTags);
            if (genres.Count > 0 && config.WriteGenreColumn)
            {
                primary = genres[0];
                repository.ValidateGenrePreflight(primary);
                AddScalarChange(changes, "genre", repository.GetGenreName(content), primary);
            }
            if (energy.HasValue)
                AddScalarChange(changes, "energy", content.Rating, energy.Value);
            if (situations.Count > 0)
            {
                // Tags are added, never removed: a mapped value stays next to what the owner already set.
                var owner = repository.GetAssignedTagNames(content.ID, taxonomy.Categories.Situations)
                    .Union(situations, StringComparer.Ordinal);
                AddTagChange(changes, repository, content.ID, "my_tags.situations", taxonomy.Categories.Situations, owner);
            }
            if (!plan.Changed && changes.Count == 0)
                // Nothing to write; the unapplied list still reaches the report through its out list.
                return null;
            return () =>
            {
                if (changes.Any(c => c.Field == "genre" || c.Field == "energy"))
                    repository.UpdateMetadata(content, null, energy, changes.Any(c => c.Field == "genre") ? repository.EnsureGenre(primary) : null);
                if (changes.Any(c => c.Field == "my_tags.genres")) repository.SyncCategory(content.ID, taxonomy.Categories.Genres, genreTags);
                if (changes.Any(c => c.Field == "my_tags.situations"))
                    repository.SyncCategory(content.ID, taxonomy.Categories.Situations,
                        repository.GetAssignedTagNames(content.ID, taxonomy.Categories.Situations).Union(situations, StringComparer.Ordinal));
                if (plan.Changed) repository.ApplySyncCues(content, plan);
            };
        }

        private const string InvalidCueColor = "Cue colour is not one of the eight Rekordbox colours";

        private static string CueColor(JObject cue)
        {
            if (cue["color"] == null || cue["color"].Type == JTokenType.Null)
                return null;
            if (cue["color"].Type != JTokenType.String)
                throw Invalid();
            var color = (string)cue["color"];
            if (!new[] { "pink", "red", "orange", "yellow", "green", "aqua", "blue", "purple" }.Contains(color))
                throw new SyncTrackRejectedException(SyncResultStatus.Failed, InvalidCueColor);
            return color;
        }

        private static string CueLabel(JObject cue) =>
            cue["label"]?.Type == JTokenType.String ? (string)cue["label"] : null;

        // Reads hot_cues, memory_cues and loops into one write list. Malformed entries fail the
        // track: the server validated them, so anything else is a corrupted document.
        private List<SyncCue> ParseSyncCues(JObject track)
        {
            var cues = new List<SyncCue>();
            var slots = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in track["hot_cues"] as JArray ?? new JArray())
            {
                if (!(item is JObject cue) || cue["slot"]?.Type != JTokenType.String || cue["position_ms"]?.Type != JTokenType.Integer)
                    throw Invalid();
                var slot = (string)cue["slot"];
                var position = (long)cue["position_ms"];
                if (!taxonomy.HotCues.ContainsKey(slot) || position < 0 || position > int.MaxValue || !slots.Add(slot))
                    throw Invalid();
                var end = ParseSyncCueEnd(cue, position);
                var label = CueLabel(cue);
                cues.Add(new SyncCue
                {
                    Id = (string)cue["id"] ?? $"hot-{slot}",
                    Kind = "hot_cue",
                    Slot = slot,
                    PositionMs = (int)position,
                    EndMs = end,
                    Label = label ?? taxonomy.HotCues[slot].Name,
                    Color = CueColor(cue) ?? taxonomy.HotCues[slot].Color.ToLowerInvariant()
                });
            }
            foreach (var item in track["memory_cues"] as JArray ?? new JArray())
            {
                if (!(item is JObject cue) || cue["position_ms"]?.Type != JTokenType.Integer)
                    throw Invalid();
                var position = (long)cue["position_ms"];
                if (position < 0 || position > int.MaxValue)
                    throw Invalid();
                cues.Add(new SyncCue
                {
                    Id = (string)cue["id"] ?? $"memory-{cues.Count}",
                    Kind = "memory_cue",
                    PositionMs = (int)position,
                    Label = CueLabel(cue),
                    Color = CueColor(cue)
                });
            }
            foreach (var item in track["loops"] as JArray ?? new JArray())
            {
                if (!(item is JObject cue) || cue["start_ms"]?.Type != JTokenType.Integer || cue["end_ms"]?.Type != JTokenType.Integer)
                    throw Invalid();
                var start = (long)cue["start_ms"];
                var end = (long)cue["end_ms"];
                if (start < 0 || end <= start || end > int.MaxValue)
                    throw Invalid();
                cues.Add(new SyncCue
                {
                    Id = (string)cue["id"] ?? $"loop-{cues.Count}",
                    Kind = "loop",
                    PositionMs = (int)start,
                    EndMs = (int)end,
                    Label = CueLabel(cue),
                    Color = CueColor(cue)
                });
            }
            return cues;
        }

        private static int? ParseSyncCueEnd(JObject cue, long position)
        {
            if (cue["end_ms"] == null || cue["end_ms"].Type == JTokenType.Null)
                return null;
            if (cue["end_ms"].Type != JTokenType.Integer)
                throw Invalid();
            var end = (long)cue["end_ms"];
            if (end <= position || end > int.MaxValue)
                throw Invalid();
            return (int)end;
        }

        // The server scores energy 1-10; Rekordbox stars are 1-5, so 1 and 2 become one star, 9 and 10 five.
        // A value outside that range is rejected with the whole document rather than clamped.
        private static int? SyncEnergy(JObject track)
        {
            var value = track["musical"]?["energy"];
            if (value == null || value.Type == JTokenType.Null)
                return null;
            if (value.Type != JTokenType.Integer)
                throw Invalid();
            var score = (int)value;
            if (score < 1 || score > 10)
                throw Invalid();
            return (score + 1) / 2;
        }

        private static Exception NotInLibrary() =>
            new SyncTrackRejectedException(SyncResultStatus.Skipped, SyncReasons.NoUniqueLocalTrack, notInLibrary: true);

        private static string AudioSha256(JObject track) =>
            track.SelectToken("audio.sha256")?.Type == JTokenType.String ? (string)track.SelectToken("audio.sha256") : null;

        private (WorkflowTrackIdentity Identity, List<Content> Matches) MatchSync(
            IList<Content> contents, IList<Artist> artists, JObject track, SyncAudioStore audio)
        {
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
                var named = identity.Title != "" && identity.Artist != "";
                if (!named && audio == null)
                    throw Invalid();
                matches = contents.Where(c => named && NormalizeText(c.Title).Equals(identity.Title, StringComparison.OrdinalIgnoreCase)
                    && artists.Any(a => a.ID == c.ArtistID && NormalizeText(a.Name).Equals(identity.Artist, StringComparison.OrdinalIgnoreCase))).ToList();
            }
            if (matches.Count == 0 && audio != null)
            {
                var sha256 = AudioSha256(track)?.ToLowerInvariant();
                if (!SyncClient.IsSha256(sha256))
                    throw Invalid();
                // A file imported without tags has no ISRC or title: recognise it by the path sync gave it.
                var file = audio.FindVerified(sha256);
                if (file != null)
                    return (new WorkflowTrackIdentity(), resolver.FindByFile(file, contents, config.DatabasePath));
            }
            return (identity, matches);
        }

        // Only an existing Rekordbox track whose local file has the server's audio hash is touched.
        private Content ResolveSync(RekordboxWorkflowRepository repository, JObject track, SyncAudioStore audio, bool cleanupOnly)
        {
            var contents = repository.GetContents();
            var artists = repository.GetArtists();
            var (identity, matches) = MatchSync(contents, artists, track, audio);
            if (matches.Count == 0 && (!cleanupOnly || audio != null))
                throw NotInLibrary();
            if (cleanupOnly && (matches.Count != 1 || !repository.HasSyncCues(matches[0].ID)))
                throw new SyncTrackRejectedException(SyncResultStatus.Skipped, SyncReasons.NoManagedFields);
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

            var expected = AudioSha256(track);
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
