using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NLog;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace CueGen.Sync
{
    /// <summary>
    /// The --audio-dir folder: verified server audio for tracks that wait for a manual import in Rekordbox.
    /// Files are named "Artist - Title [first 12 hex of sha256].ext" and found again by that hash, so a
    /// renamed title neither downloads twice nor loses a partial file. Nothing existing is ever overwritten.
    /// </summary>
    internal sealed class SyncAudioStore
    {
        private static readonly Logger Log = LogManager.GetCurrentClassLogger();
        private const string PartExtension = ".part";
        // Leaves room for the hash, extension and .part within the usual 255-byte limit of a file name.
        private const int MaxNameBytes = 180;

        private static readonly Dictionary<string, string> Extensions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["audio/flac"] = ".flac",
            ["audio/wav"] = ".wav",
            ["audio/aiff"] = ".aiff",
            ["audio/mp4"] = ".m4a",
            ["audio/ogg"] = ".ogg",
            ["audio/mpeg"] = ".mp3",
            ["audio/aac"] = ".aac"
        };

        // Windows device names stay reserved when followed by a dot.
        private static readonly Regex ReservedName =
            new Regex(@"^(CON|PRN|AUX|NUL|COM\d|LPT\d)\s*(\.|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        private readonly SyncClient client;
        private readonly bool dryRun;
        private readonly Action<SyncActivity> report;

        public string Directory { get; }

        public SyncAudioStore(SyncClient client, string directory, bool dryRun, Action<SyncActivity> report = null)
        {
            this.client = client ?? throw new ArgumentNullException(nameof(client));
            this.dryRun = dryRun;
            this.report = report ?? (_ => { });
            Directory = Path.GetFullPath(directory);
            if (File.Exists(Directory))
                throw new InvalidOperationException($"The audio folder {Directory} is a file");
        }

        /// <summary>Returns the downloaded file with this sha256, or null.</summary>
        public string FindVerified(string sha256)
        {
            try
            {
                return Candidates(sha256).FirstOrDefault(path => HasSha256(path, sha256));
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                // Obtain meets the same error and turns it into a retry.
                return null;
            }
        }

        /// <summary>Makes the track's audio available in the folder, or says why the next run must try again.</summary>
        public SyncTrackOutcome Obtain(string trackId, string revision, SyncTrack track)
        {
            var sha256 = ((string)track.Track.SelectToken("audio.sha256")).ToLowerInvariant();
            try
            {
                var candidates = Candidates(sha256);
                var present = candidates.FirstOrDefault(path => HasSha256(path, sha256));
                if (present != null)
                    return Ready(present, track.Track);
                if (candidates.Count > 0)
                    return Retry(trackId, SyncReasons.AudioConflict, candidates[0], candidates[0]);
                if (track.Audio?.Available == false)
                    return Retry(trackId, SyncReasons.AudioUnavailable);

                // A dry run sends no manifest or audio request.
                var manifest = dryRun ? null : client.GetAudioManifest(sha256);
                if (!dryRun && manifest == null)
                    return Retry(trackId, SyncReasons.AudioIntegrity, "empty manifest");
                var contentType = dryRun ? track.Audio?.ContentType : manifest.ContentType;
                if (!Extensions.TryGetValue(contentType ?? string.Empty, out var extension))
                    return Retry(trackId, SyncReasons.AudioUnsupportedType, contentType);

                var destination = PartialDestination(sha256, extension)
                    ?? Path.Combine(Directory, FileName(trackId, track.Track, sha256, extension));
                if (dryRun)
                    return SyncTrackOutcome.OfAudio(SyncAudioState.WouldDownload, SyncReasons.AudioWouldDownload, destination);
                report(SyncActivity.DownloadingAudio(trackId, revision));
                try
                {
                    client.DownloadAudio(manifest, sha256, destination);
                }
                finally
                {
                    report(null);
                }
                return Ready(destination, track.Track);
            }
            catch (InsufficientDiskSpaceException e)
            {
                return Retry(trackId, SyncReasons.AudioInsufficientSpace, e.Message);
            }
            catch (AudioDestinationConflictException e)
            {
                return Retry(trackId, SyncReasons.AudioConflict, e.Message);
            }
            catch (Exception e) when (e is AudioIntegrityException || e is JsonException || e is UriFormatException)
            {
                return Retry(trackId, SyncReasons.AudioIntegrity, e.Message);
            }
            catch (SyncApiException e) when (e.StatusCode == HttpStatusCode.NotFound)
            {
                return Retry(trackId, SyncReasons.AudioUnavailable, e.Message);
            }
            catch (Exception e) when (IsDownloadFailure(e))
            {
                return Retry(trackId, SyncReasons.AudioDownloadFailed, e.Message);
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                return Retry(trackId, SyncReasons.AudioFolderUnavailable, e.Message);
            }
        }

        // A refused token concerns the whole run, not this track.
        private static bool IsDownloadFailure(Exception e) =>
            e is SyncApiException api && api.StatusCode != HttpStatusCode.Unauthorized && api.StatusCode != HttpStatusCode.Forbidden
            || e is HttpRequestException
            || e is TaskCanceledException;

        private static SyncTrackOutcome Ready(string path, JObject track)
        {
            var outcome = SyncTrackOutcome.OfAudio(SyncAudioState.Ready, SyncReasons.AudioReady, path);
            outcome.Title = Text(track, "metadata.title");
            outcome.Artist = Text(track, "metadata.artist");
            return outcome;
        }

        private static SyncTrackOutcome Retry(string trackId, string reason, string detail = null, string path = null)
        {
            Log.Warn("Track {0}: {1} ({2}); the next run tries again", trackId, reason, detail ?? "no detail");
            var outcome = SyncTrackOutcome.OfAudio(SyncAudioState.Retry, reason, path);
            outcome.Status = SyncResultStatus.Failed;
            return outcome;
        }

        private static string Tag(string sha256) => "[" + sha256.Substring(0, 12) + "]";

        private List<string> Candidates(string sha256)
        {
            if (!System.IO.Directory.Exists(Directory))
                return new List<string>();
            return System.IO.Directory.EnumerateFiles(Directory)
                .Where(path => Path.GetFileNameWithoutExtension(path).EndsWith(Tag(sha256), StringComparison.OrdinalIgnoreCase)
                    && Extensions.Values.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase))
                .OrderBy(path => path, StringComparer.Ordinal)
                .ToList();
        }

        private string PartialDestination(string sha256, string extension)
        {
            if (!System.IO.Directory.Exists(Directory))
                return null;
            var part = System.IO.Directory.EnumerateFiles(Directory)
                .Where(path => path.EndsWith(Tag(sha256) + extension + PartExtension, StringComparison.Ordinal))
                .OrderBy(path => path, StringComparer.Ordinal)
                .FirstOrDefault();
            return part?.Substring(0, part.Length - PartExtension.Length);
        }

        private static bool HasSha256(string path, string sha256)
        {
            using var stream = File.OpenRead(path);
            using var sha = SHA256.Create();
            return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "").Equals(sha256, StringComparison.OrdinalIgnoreCase);
        }

        internal static string FileName(string trackId, JObject track, string sha256, string extension)
        {
            var artist = SafeName(Text(track, "metadata.artist"));
            var title = SafeName(Text(track, "metadata.title"));
            var name = artist == "" || title == "" ? SafeName(trackId) : SafeName(artist + " - " + title);
            return name + " " + Tag(sha256) + extension;
        }

        private static string Text(JObject track, string path) =>
            track.SelectToken(path) is JValue value && value.Type == JTokenType.String ? (string)value : string.Empty;

        // Valid on Windows too: Rekordbox reads this folder through Wine or on another machine.
        private static string SafeName(string value)
        {
            // The round trip replaces lone surrogates, which neither Normalize nor a file name accepts.
            var text = Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(value)).Normalize(NormalizationForm.FormC);
            var builder = new StringBuilder(text.Length);
            foreach (var c in text)
                builder.Append(char.IsControl(c) || "<>:\"/\\|?*".IndexOf(c) >= 0 ? '_' : c);
            while (Encoding.UTF8.GetByteCount(builder.ToString()) > MaxNameBytes)
                builder.Length -= builder.Length > 1 && char.IsSurrogatePair(builder[builder.Length - 2], builder[builder.Length - 1]) ? 2 : 1;
            var name = builder.ToString().Trim(' ', '.');
            return ReservedName.IsMatch(name) ? "_" + name : name;
        }
    }
}
