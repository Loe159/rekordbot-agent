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
        // Some validated values were written and others could not be: never reported as applied.
        public const string PartiallyApplied = "Partially applied";
        public const string NoUniqueLocalTrack = "No unique local track";
        public const string LocalAudioUnavailable = "Local audio unavailable";
        public const string LocalAudioMismatch = "Local audio hash mismatch";
        public const string InvalidTrack = "Invalid track document";
        public const string PreflightRejected = "Rekordbox preflight rejected the track";
        public const string DatabaseWriteFailed = "Database write failed";
        public const string AudioReady = "Audio file ready, import it in Rekordbox";
        // Local JSON only, never sent to the server.
        public const string AudioWouldDownload = "Audio file would be downloaded";
        public const string AudioInsufficientSpace = "Not enough disk space for the audio file";
        public const string AudioConflict = "A different file already exists for this audio";
        public const string AudioUnavailable = "Audio not available on the server";
        public const string AudioIntegrity = "Audio download failed verification";
        public const string AudioDownloadFailed = "Audio download failed";
        public const string AudioUnsupportedType = "Unsupported audio type";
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
        // The download did not finish. Not reported; the next run tries again.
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

    // The reason a server value that could not be written is reported with.
    public static class SyncOutcomes
    {
        // The server accepts at most 1000 characters; the list is cut in whole entries.
        public const int MaxReasonLength = 1000;

        public static string Unwritten(IList<string> unwritten) =>
            Truncate(SyncReasons.PartiallyApplied + ". Not written: " + string.Join("; ", unwritten));

        public static string Truncate(string reason)
        {
            if (reason.Length <= MaxReasonLength)
                return reason;
            // Keep the last entry whole: "…; last" rather than a half value.
            var cut = reason.LastIndexOf("; ", MaxReasonLength - 2, StringComparison.Ordinal);
            return cut > 0 ? reason.Substring(0, cut) + "; …" : reason.Substring(0, MaxReasonLength - 1) + "…";
        }
    }

    internal sealed class SyncTrackApplier
    {
        private readonly Workflow.WorkflowImportService importer;
        private readonly SyncWriteGuard guard;
        private readonly SyncAudioStore audio;
        private readonly SyncTagMapping tags;

        public SyncTrackApplier(Workflow.WorkflowImportService importer, SyncWriteGuard guard, SyncAudioStore audio = null,
            SyncTagMapping tags = null)
        {
            this.importer = importer;
            this.guard = guard;
            this.audio = audio;
            this.tags = tags ?? SyncTagMapping.LoadDefault();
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
                var unwritten = new List<string>();
                var write = importer.ApplySync(guard, db => importer.PrepareSync(db, track.Track, audio, tags, unwritten));
                // Prepare runs twice (preview, then write): one entry per value.
                unwritten = unwritten.Distinct().ToList();
                if (unwritten.Count != 0)
                    return SyncTrackOutcome.Of(SyncResultStatus.Skipped, SyncOutcomes.Unwritten(unwritten), changed: write != Workflow.SyncWrite.Unchanged);
                return write switch
                {
                    Workflow.SyncWrite.Deferred => SyncTrackOutcome.Defer(guard.Deferral),
                    Workflow.SyncWrite.Unchanged => SyncTrackOutcome.Of(SyncResultStatus.Applied),
                    _ => SyncTrackOutcome.Of(SyncResultStatus.Applied, changed: true)
                };
            }
            catch (SyncTrackRejectedException e) when (e.NotInLibrary && audio != null)
            {
                // ApplySync has closed the database: a slow download never holds a connection or transaction.
                return audio.Obtain(change.TrackId, track);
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

        // Maps only what the server contract verifies: taxonomy genres, the situations My Tags mapped from
        // server tags, the energy as a 1-5 Rating and phrase-aligned hot cues. Values that cannot be written
        // are collected in `unwritten` so the caller can report them instead of claiming everything applied.
        // With an audio store, a track missing from Rekordbox is rejected as NotInLibrary so it can be downloaded.
        internal Action PrepareSync(SQLiteConnection db, JObject track, SyncAudioStore audio = null,
            SyncTagMapping tags = null, ICollection<string> unwritten = null)
        {
            tags ??= SyncTagMapping.LoadDefault();
            unwritten ??= new List<string>();
            if (track["schema_version"]?.Type != JTokenType.Integer || (int)track["schema_version"] != 2)
                throw Invalid();
            foreach (var field in new[] { "genres", "hot_cues", "phrases", "tags" })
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

            // Server tags only reach the situations category; the others (moods, descriptors) are reported.
            var situations = new List<string>();
            foreach (var tag in track["tags"] as JArray ?? new JArray())
            {
                if (tag.Type != JTokenType.String || string.IsNullOrWhiteSpace((string)tag))
                    throw Invalid();
                var mapped = tags.Resolve((string)tag);
                if (mapped == null)
                {
                    unwritten.Add($"tags \"{tag}\"");
                    continue;
                }
                if (!situations.Contains(mapped))
                    situations.Add(mapped);
            }

            var energy = SyncEnergy(track);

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
                {
                    unwritten.Add($"hot cue {slot}");
                    continue;
                }
                var label = cue["label"]?.Type == JTokenType.String ? (string)cue["label"] : mapping.Name;
                if (!mapping.AcceptsName(label))
                {
                    unwritten.Add($"hot cue {slot}");
                    continue;
                }
                cues.Add(new WorkflowHotCue { Slot = slot, PositionMs = (int)position, Name = label, Color = mapping.Color, PhraseStartVerified = true });
            }

            var repository = new RekordboxWorkflowRepository(db);
            if (genres.Count == 0 && cues.Count == 0 && !energy.HasValue && situations.Count == 0)
            {
                if (audio != null && MatchSync(repository.GetContents(), repository.GetArtists(), track, audio).Matches.Count == 0)
                    throw NotInLibrary();
                throw new SyncTrackRejectedException(SyncResultStatus.Skipped, SyncReasons.NoManagedFields);
            }
            var errors = new List<string>();
            validator.ValidateHotCues(cues, errors);
            if (errors.Count != 0)
                throw Invalid();

            var content = ResolveSync(repository, track, audio);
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
            if (energy.HasValue)
                AddScalarChange(changes, "energy", content.Rating, energy.Value);
            if (situations.Count > 0)
            {
                // Tags are added, never removed: a mapped value is kept next to what the owner already set.
                var desired = repository.GetAssignedTagNames(content.ID, taxonomy.Categories.Situations)
                    .Union(situations, StringComparer.Ordinal).OrderBy(name => name, StringComparer.Ordinal).ToList();
                AddTagChange(changes, repository, content.ID, "my_tags.situations", taxonomy.Categories.Situations, desired);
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
                if (changes.Any(c => c.Field == "genre" || c.Field == "energy"))
                    repository.UpdateMetadata(content, null, energy, changes.Any(c => c.Field == "genre") ? repository.EnsureGenre(primary) : null);
                if (changes.Any(c => c.Field == "my_tags.genres")) repository.SyncCategory(content.ID, taxonomy.Categories.Genres, genres);
                if (changes.Any(c => c.Field == "my_tags.situations")) repository.SyncCategory(content.ID, taxonomy.Categories.Situations,
                    repository.GetAssignedTagNames(content.ID, taxonomy.Categories.Situations).Union(situations, StringComparer.Ordinal));
                if (changes.Any(c => c.Field == "hot_cues")) repository.SyncHotCues(content, cues, taxonomy);
            };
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
        private Content ResolveSync(RekordboxWorkflowRepository repository, JObject track, SyncAudioStore audio)
        {
            var contents = repository.GetContents();
            var artists = repository.GetArtists();
            var (identity, matches) = MatchSync(contents, artists, track, audio);
            if (matches.Count == 0)
                throw NotInLibrary();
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
