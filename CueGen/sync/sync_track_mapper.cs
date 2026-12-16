using Newtonsoft.Json.Linq;
using SQLite;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using static CueGen.Workflow.WorkflowTrackResolver;

namespace CueGen.Workflow
{
    public static class SyncApply
    {
        public static bool Run(Config config, Uri server, string token, int retention, Action<string> log)
        {
            using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
            return Run(config, server, token, retention, http, null, log);
        }

        internal static bool Run(Config config, Uri server, string token, int retention, HttpClient http,
            Func<bool> running, Action<string> log)
        {
            config.DatabasePath = RekordboxSafety.ValidateDatabase(config.DatabasePath);
            var client = new SyncClient(http, server, token);
            var guard = new SyncWriteGuard(config.DatabasePath, retention, running, dryRun: config.DryRun);
            var importer = new WorkflowImportService(config);
            using var journal = new SyncJournal(config.DatabasePath, server.AbsoluteUri, config.DryRun);
            string Apply(SyncChange change)
            {
                if (!guard.CanAccess()) return "deferred";
                try
                {
                    var track = client.Track(change);
                    return importer.ApplySync(guard, db => importer.PrepareSync(db, track));
                }
                catch (Exception e) when (e is InvalidDataException || e is InvalidOperationException || e is SQLiteException
                    || e is FileNotFoundException || e is UnauthorizedAccessException || e is ArgumentException || e is OverflowException)
                {
                    return "failed";
                }
            }
            return new SyncApplyService(journal).Run(client.Changes, Apply, client.Report, log);
        }
    }

    public sealed partial class WorkflowImportService
    {
        internal Action PrepareSync(SQLiteConnection db, JObject track)
        {
            if (track["schema_version"]?.Type != JTokenType.Integer || (int)track["schema_version"] != 2)
                throw new InvalidDataException();
            foreach (var field in new[] { "genres", "hot_cues", "phrases" })
                if (track[field] != null && !(track[field] is JArray)) throw new InvalidDataException();
            var genres = new List<string>();
            foreach (var genre in track["genres"] as JArray ?? new JArray())
            {
                if (genre.Type != JTokenType.String || string.IsNullOrWhiteSpace((string)genre)) throw new InvalidDataException();
                if (!taxonomy.Genres.Contains((string)genre))
                {
                    // A partial category replacement would erase managed values.
                    genres.Clear();
                    break;
                }
                if (genres.Contains((string)genre)) throw new InvalidDataException();
                genres.Add((string)genre);
            }
            var cues = new List<WorkflowHotCue>();
            foreach (var cue in track["hot_cues"] as JArray ?? new JArray())
            {
                var slot = (string)cue["slot"];
                if (slot == null || !taxonomy.HotCues.TryGetValue(slot, out var mapping) || cue["position_ms"]?.Type != JTokenType.Integer)
                    throw new InvalidDataException();
                var position = (int)cue["position_ms"];
                if (position < 0) throw new InvalidDataException();
                // No evidence for vocal, drop-offset or loop verification in the server contract.
                if (slot == "B" || slot == "C" || slot == "F" || slot == "H" || cue["end_ms"]?.Type > JTokenType.Null
                    || !(track["phrases"] is JArray phrases) || !phrases.Any(p => p["start_ms"]?.Type == JTokenType.Integer && (int)p["start_ms"] == position)) continue;
                var label = (string)cue["label"] ?? mapping.Name;
                if (!mapping.AcceptsName(label)) continue;
                cues.Add(new WorkflowHotCue { Slot = slot, PositionMs = position, Name = label, Color = mapping.Color, PhraseStartVerified = true });
            }
            if (genres.Count == 0 && cues.Count == 0) return null;
            var errors = new List<string>();
            validator.ValidateHotCues(cues, errors);
            if (errors.Count != 0) throw new InvalidDataException();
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
            if (changes.Count == 0) return null;
            return () =>
            {
                if (changes.Any(c => c.Field == "genre")) repository.UpdateMetadata(content, null, null, repository.EnsureGenre(primary));
                if (changes.Any(c => c.Field == "my_tags.genres")) repository.SyncCategory(content.ID, taxonomy.Categories.Genres, genres);
                if (changes.Any(c => c.Field == "hot_cues")) repository.SyncHotCues(content, cues, taxonomy);
            };
        }

        private Content ResolveSync(RekordboxWorkflowRepository repository, JObject track)
        {
            var contents = repository.GetContents();
            var artists = repository.GetArtists();
            var identity = new WorkflowTrackIdentity { Isrc = (string)track["isrc"] };
            Content candidate;
            if (!string.IsNullOrWhiteSpace(identity.Isrc))
            {
                var code = NormalizeIsrc(identity.Isrc);
                if (code.Length != 12) throw new InvalidDataException();
                candidate = contents.Single(c => NormalizeIsrc(c.ISRC) == code);
            }
            else
            {
                identity.Title = NormalizeText((string)track.SelectToken("metadata.title"));
                identity.Artist = NormalizeText((string)track.SelectToken("metadata.artist"));
                if (identity.Title == "" || identity.Artist == "") throw new InvalidDataException();
                candidate = contents.Single(c => NormalizeText(c.Title).Equals(identity.Title, StringComparison.OrdinalIgnoreCase)
                    && artists.Any(a => a.ID == c.ArtistID && NormalizeText(a.Name).Equals(identity.Artist, StringComparison.OrdinalIgnoreCase)));
            }
            identity.Path = candidate.FolderPath;
            var content = resolver.Resolve(identity, contents, artists, config.DatabasePath);
            var file = Path.Combine(Path.GetDirectoryName(config.DatabasePath), config.PathMap.Map(identity.Path));
            using var stream = File.OpenRead(file);
            using var sha = SHA256.Create();
            var digest = BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "");
            if (!digest.Equals((string)track.SelectToken("audio.sha256"), StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException();
            return content;
        }
    }
}
