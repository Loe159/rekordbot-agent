using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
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

        /// <summary>
        /// Downloads the audio file described by <paramref name="manifest"/> to <paramref name="destinationPath"/>.
        /// Bytes go to "<destination>.part" first (resumed with Range/If-Range when present) and the file is moved
        /// into place only after its size and sha256 match the manifest. A corrupt file is never left at the destination.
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

            var directory = Path.GetDirectoryName(Path.GetFullPath(destinationPath));
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);

            var partPath = destinationPath + ".part";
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
            if (File.Exists(destinationPath))
                File.Replace(partPath, destinationPath, null);
            else
                File.Move(partPath, destinationPath);
        }
    }
}
