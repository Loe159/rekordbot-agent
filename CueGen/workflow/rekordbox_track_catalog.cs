using SQLite;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace CueGen.Workflow
{
    public interface IRekordboxTrackCatalog
    {
        IList<RekordboxTrackCandidate> Load();
    }

    public sealed class RekordboxTrackCatalog : IRekordboxTrackCatalog
    {
        private readonly Config config;
        private readonly IReadOnlyDictionary<string, string> explicitSpotifyIdsByContentId;

        public RekordboxTrackCatalog(
            Config config,
            IReadOnlyDictionary<string, string> explicitSpotifyIdsByContentId = null)
        {
            this.config = config ?? throw new ArgumentNullException(nameof(config));
            this.explicitSpotifyIdsByContentId = explicitSpotifyIdsByContentId;
        }

        public IList<RekordboxTrackCandidate> Load()
        {
            var databasePath = RekordboxSafety.ValidateDatabase(config.DatabasePath);
            using var database = new SQLiteConnection(new Generator(config).ConnectionString);
            var repository = new RekordboxWorkflowRepository(database);
            var artists = repository.GetArtists()
                .GroupBy(artist => artist.ID, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.First().Name, StringComparer.Ordinal);
            var databaseDirectory = Path.GetDirectoryName(Path.GetFullPath(databasePath))
                ?? throw new InvalidOperationException("The Rekordbox database directory could not be resolved");

            return repository.GetContents().Select(content =>
            {
                artists.TryGetValue(content.ArtistID, out var artist);
                string spotifyTrackId = null;
                explicitSpotifyIdsByContentId?.TryGetValue(content.ID, out spotifyTrackId);
                var path = NormalizeContentPath(content.FolderPath, databaseDirectory);
                return new RekordboxTrackCandidate
                {
                    ContentId = content.ID,
                    Title = content.Title,
                    Artist = artist,
                    Isrc = content.ISRC,
                    SpotifyTrackId = spotifyTrackId,
                    Path = path,
                    FileExists = !string.IsNullOrWhiteSpace(path) && File.Exists(path)
                };
            }).ToList();
        }

        private string NormalizeContentPath(string path, string databaseDirectory)
        {
            if (string.IsNullOrWhiteSpace(path)) return null;
            path = config.PathMap.Map(path);
            var combined = Path.IsPathRooted(path) ? path : Path.Combine(databaseDirectory, path);
            return Path.GetFullPath(combined).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
    }

    public sealed class RekordboxTrackCandidate
    {
        public string ContentId { get; set; }
        public string Title { get; set; }
        public string Artist { get; set; }
        public string Isrc { get; set; }
        public string SpotifyTrackId { get; set; }
        public string Path { get; set; }
        public bool FileExists { get; set; }
    }
}
