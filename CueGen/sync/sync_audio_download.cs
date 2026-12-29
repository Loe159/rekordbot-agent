using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace CueGen.Sync
{
    public enum AudioDownloadOutcome
    {
        AlreadyPresent,
        Downloaded,
        Resumed
    }

    public sealed partial class SyncClient
    {
        private const int MaxDownloadAttempts = 2;
        internal const long DiskSpaceMargin = 64L * 1024 * 1024;

        // Free bytes on the volume of a directory, or null when unknown. Replaced in tests.
        internal Func<string, long?> FreeSpace { get; set; } = AvailableFreeSpace;

        /// <summary>
        /// Downloads the audio file described by <paramref name="manifest"/> to <paramref name="destinationPath"/>.
        /// Bytes go to "<destination>.part" first (resumed with Range/If-Range when present) and the file is moved
        /// into place only after its size and sha256 match the manifest. A corrupt file is never left at the destination,
        /// and an existing file with other content is never replaced (<see cref="AudioDestinationConflictException"/>).
        /// </summary>
        public AudioDownloadOutcome DownloadAudio(AudioManifest manifest, string expectedSha256, string destinationPath)
        {
            if (manifest == null)
                throw new ArgumentNullException(nameof(manifest));
            RequireSha256(expectedSha256, nameof(expectedSha256));
            if (!string.Equals(manifest.Sha256, expectedSha256, StringComparison.Ordinal))
                throw new AudioIntegrityException("The audio manifest describes a different file than the track expects");
            if (manifest.SizeBytes < 0)
                throw new AudioIntegrityException("The audio manifest has a negative size");
            if (string.IsNullOrWhiteSpace(manifest.Url))
                throw new AudioIntegrityException("The audio manifest has no download URL");
            if (string.IsNullOrWhiteSpace(destinationPath))
                throw new ArgumentException("A destination path is required", nameof(destinationPath));

            var url = new Uri(options.ServerUrl, manifest.Url);
            if (url.Scheme != Uri.UriSchemeHttp && url.Scheme != Uri.UriSchemeHttps)
                throw new AudioIntegrityException("The audio manifest URL must be http or https");

            if (IsVerified(destinationPath, manifest))
                return AudioDownloadOutcome.AlreadyPresent;
            if (File.Exists(destinationPath) || Directory.Exists(destinationPath))
                throw new AudioDestinationConflictException(destinationPath);

            var directory = Path.GetDirectoryName(Path.GetFullPath(destinationPath));
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);

            var partPath = destinationPath + ".part";
            if (IsVerified(partPath, manifest))
            {
                // Interrupted between the last byte and the move: nothing left to download.
                Promote(partPath, destinationPath);
                return AudioDownloadOutcome.Resumed;
            }
            for (var attempt = 0; attempt < MaxDownloadAttempts; attempt++)
            {
                if (attempt > 0 && File.Exists(partPath))
                    File.Delete(partPath);

                var resumed = Fetch(url, manifest, partPath);
                if (IsVerified(partPath, manifest))
                {
                    Promote(partPath, destinationPath);
                    return resumed ? AudioDownloadOutcome.Resumed : AudioDownloadOutcome.Downloaded;
                }
            }

            if (File.Exists(partPath))
                File.Delete(partPath);
            throw new AudioIntegrityException(
                $"Audio {expectedSha256} failed size or sha256 verification after {MaxDownloadAttempts} downloads");
        }

        /// <returns>true when the bytes were appended to an existing partial file.</returns>
        private bool Fetch(Uri url, AudioManifest manifest, string partPath)
        {
            long existing = File.Exists(partPath) ? new FileInfo(partPath).Length : 0;
            if (existing > manifest.SizeBytes || (existing == manifest.SizeBytes && existing > 0))
            {
                // A full-length part that failed verification (or an oversized one) cannot be resumed.
                File.Delete(partPath);
                existing = 0;
            }

            var required = manifest.SizeBytes - existing + DiskSpaceMargin;
            var available = FreeSpace(Path.GetDirectoryName(Path.GetFullPath(partPath)));
            if (available < required)
                throw new InsufficientDiskSpaceException(required, available.Value);

            using var response = SendAudioRequest(url, manifest.Sha256, existing);
            if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable && existing > 0)
            {
                File.Delete(partPath);
                using var full = SendAudioRequest(url, manifest.Sha256, 0);
                return WriteBody(full, manifest, partPath, 0);
            }
            return WriteBody(response, manifest, partPath, existing);
        }

        private bool WriteBody(HttpResponseMessage response, AudioManifest manifest, string partPath, long existing)
        {
            if (response.StatusCode == HttpStatusCode.PartialContent)
            {
                var range = response.Content.Headers.ContentRange;
                if (existing == 0 || range == null || range.From != existing)
                {
                    // The server answered a range we did not ask for: drop the part so verification fails cleanly.
                    if (File.Exists(partPath))
                        File.Delete(partPath);
                    return false;
                }
                CopyBody(response, partPath, FileMode.Append, manifest.SizeBytes - existing);
                return true;
            }

            if (response.StatusCode == HttpStatusCode.OK)
            {
                // 200 to a range request means the validator changed or ranges are unsupported: start over.
                CopyBody(response, partPath, FileMode.Create, manifest.SizeBytes);
                return false;
            }

            var body = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            throw SyncApiException.FromResponse(response, body);
        }

        private HttpResponseMessage SendAudioRequest(Uri url, string sha256, long offset)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            if (options.HasToken && IsSameOrigin(url, options.ServerUrl))
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", options.Token);
            if (offset > 0)
            {
                request.Headers.Range = new RangeHeaderValue(offset, null);
                request.Headers.IfRange = new RangeConditionHeaderValue(new EntityTagHeaderValue("\"" + sha256 + "\""));
            }
            return httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead).GetAwaiter().GetResult();
        }

        private static void CopyBody(HttpResponseMessage response, string partPath, FileMode mode, long remaining)
        {
            // Read at most one byte more than expected: enough to fail verification without filling the disk.
            var limit = remaining + 1;
            using var source = response.Content.ReadAsStreamAsync().GetAwaiter().GetResult();
            using var target = new FileStream(partPath, mode, FileAccess.Write, FileShare.None);
            var buffer = new byte[81920];
            while (limit > 0)
            {
                var read = source.Read(buffer, 0, (int)Math.Min(buffer.Length, limit));
                if (read <= 0)
                    break;
                target.Write(buffer, 0, read);
                limit -= read;
            }
            // On disk before the move: a power cut must not leave an empty file under the final name.
            target.Flush(true);
        }

        private static bool IsVerified(string path, AudioManifest manifest)
        {
            if (!File.Exists(path) || new FileInfo(path).Length != manifest.SizeBytes)
                return false;
            using var stream = File.OpenRead(path);
            using var sha = SHA256.Create();
            return string.Equals(ToHex(sha.ComputeHash(stream)), manifest.Sha256, StringComparison.Ordinal);
        }

        private static void Promote(string partPath, string destinationPath)
        {
            try
            {
                File.Move(partPath, destinationPath);
            }
            catch (IOException) when (File.Exists(destinationPath) || Directory.Exists(destinationPath))
            {
                throw new AudioDestinationConflictException(destinationPath);
            }
        }

        private static long? AvailableFreeSpace(string directory)
        {
            try
            {
                var volume = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? Path.GetPathRoot(directory) : directory;
                return new DriveInfo(volume).AvailableFreeSpace;
            }
            catch (Exception e) when (e is ArgumentException || e is IOException || e is UnauthorizedAccessException)
            {
                // Network shares have no drive to ask; a full disk still fails the write and keeps the part.
                return null;
            }
        }
    }
}
