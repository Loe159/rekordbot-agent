using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace CueGen.Sync
{
    /// <summary>
    /// Client for the Rekordbot server sync protocol v1 (Docs/agent/sync/sync-protocol.md).
    /// The agent token is sent per request and only to the server's own origin; it is never logged.
    /// </summary>
    public sealed partial class SyncClient
    {
        public const int MaxPageSize = 500;
        public const int MaxReasonLength = 1000;

        private static readonly Regex Sha256Pattern = new Regex("^[0-9a-f]{64}$", RegexOptions.CultureInvariant);
        private static readonly Regex TrackIdPattern = new Regex("^[A-Za-z0-9][A-Za-z0-9_-]{0,127}$", RegexOptions.CultureInvariant);
        private static readonly Regex RevisionPattern = new Regex("^(?:[0-9a-f]{40}|[0-9a-f]{64})$", RegexOptions.CultureInvariant);
        private static readonly Regex OperationIdPattern = new Regex("^[A-Za-z0-9_-]{8,128}$", RegexOptions.CultureInvariant);

        private readonly SyncClientOptions options;
        private readonly HttpClient httpClient;

        public SyncClient(SyncClientOptions options, HttpClient httpClient = null)
        {
            this.options = options ?? throw new ArgumentNullException(nameof(options));
            options.Validate();
            this.httpClient = httpClient ?? new HttpClient();
        }

        public Uri ServerUrl => options.ServerUrl;

        public SyncChangesPage GetChanges(string cursor, int limit = 100)
        {
            if (limit < 1 || limit > MaxPageSize)
                throw new ArgumentOutOfRangeException(nameof(limit), $"limit must be between 1 and {MaxPageSize}");

            var query = new List<string>();
            if (!string.IsNullOrEmpty(cursor))
                query.Add("cursor=" + Uri.EscapeDataString(cursor));
            query.Add("limit=" + limit);
            return GetJson<SyncChangesPage>("api/v1/sync/changes?" + string.Join("&", query));
        }

        public SyncTrack GetTrack(string trackId, string revision = null)
        {
            RequireTrackId(trackId, nameof(trackId));
            if (revision != null && !RevisionPattern.IsMatch(revision))
                throw new ArgumentException("revision must be 40 or 64 lowercase hex characters", nameof(revision));

            var path = "api/v1/sync/tracks/" + Uri.EscapeDataString(trackId);
            if (revision != null)
                path += "?revision=" + revision;
            return GetJson<SyncTrack>(path);
        }

        public SyncStatusResponse GetStatus(SyncStatusQuery query = null)
        {
            var parameters = new List<string>();
            if (query != null)
            {
                if (!string.IsNullOrEmpty(query.TrackId))
                    parameters.Add("track_id=" + Uri.EscapeDataString(query.TrackId));
                if (!string.IsNullOrEmpty(query.State))
                    parameters.Add("state=" + Uri.EscapeDataString(query.State));
                if (!string.IsNullOrEmpty(query.After))
                    parameters.Add("after=" + Uri.EscapeDataString(query.After));
                if (query.Limit.HasValue)
                {
                    if (query.Limit < 1 || query.Limit > MaxPageSize)
                        throw new ArgumentOutOfRangeException(nameof(query), $"limit must be between 1 and {MaxPageSize}");
                    parameters.Add("limit=" + query.Limit.Value);
                }
            }
            var path = "api/v1/sync/status" + (parameters.Count == 0 ? string.Empty : "?" + string.Join("&", parameters));
            return GetJson<SyncStatusResponse>(path);
        }

        public AudioManifest GetAudioManifest(string sha256)
        {
            RequireSha256(sha256, nameof(sha256));
            return GetJson<AudioManifest>("api/v1/audio/" + sha256 + "/manifest");
        }

        /// <summary>Open retries of current revisions, oldest first. Reading them changes nothing on the server.</summary>
        public SyncRetriesPage GetRetries(long? after = null, int limit = 100)
        {
            if (after < 1)
                throw new ArgumentOutOfRangeException(nameof(after), "after must be a positive retry id");
            if (limit < 1 || limit > MaxPageSize)
                throw new ArgumentOutOfRangeException(nameof(limit), $"limit must be between 1 and {MaxPageSize}");
            return GetJson<SyncRetriesPage>("api/v1/sync/retries?" + (after == null ? string.Empty : "after=" + after + "&") + "limit=" + limit);
        }

        /// <summary>
        /// Takes a retry for this agent token just before applying it. Claiming again with the same token,
        /// after a crash for example, succeeds.
        /// </summary>
        public void ClaimRetry(long retryId)
        {
            if (retryId < 1)
                throw new ArgumentOutOfRangeException(nameof(retryId), "retry id must be positive");
            using var request = CreateRequest(HttpMethod.Post, new Uri(options.ServerUrl, "api/v1/sync/retries/" + retryId + "/claim"));
            using var response = httpClient.SendAsync(request).GetAwaiter().GetResult();
            if (!response.IsSuccessStatusCode)
                throw SyncApiException.FromResponse(response, response.Content.ReadAsStringAsync().GetAwaiter().GetResult());
        }

        public SyncReportResponse ReportResult(SyncResultRequest result)
        {
            if (result == null)
                throw new ArgumentNullException(nameof(result));
            if (result.OperationId == null || !OperationIdPattern.IsMatch(result.OperationId))
                throw new ArgumentException("operation_id must be 8-128 characters of [A-Za-z0-9_-]", nameof(result));
            RequireTrackId(result.TrackId, nameof(result));
            if (result.Revision == null || !RevisionPattern.IsMatch(result.Revision))
                throw new ArgumentException("revision must be 40 or 64 lowercase hex characters", nameof(result));
            if (result.Status != SyncResultStatus.Applied
                && (string.IsNullOrEmpty(result.Reason) || result.Reason.Length > MaxReasonLength))
                throw new ArgumentException($"A skipped or failed result needs a reason of 1-{MaxReasonLength} characters", nameof(result));
            if (result.Reason != null && result.Reason.Length > MaxReasonLength)
                throw new ArgumentException($"reason must be at most {MaxReasonLength} characters", nameof(result));
            if (result.RetryId < 1)
                throw new ArgumentException("retry_id must be positive", nameof(result));

            using var request = CreateRequest(HttpMethod.Post, new Uri(options.ServerUrl, "api/v1/sync/results"));
            request.Content = new StringContent(JsonConvert.SerializeObject(result), Encoding.UTF8, "application/json");
            using var response = httpClient.SendAsync(request).GetAwaiter().GetResult();
            var body = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            if (response.StatusCode != HttpStatusCode.Created && response.StatusCode != HttpStatusCode.OK)
                throw SyncApiException.FromResponse(response, body);

            return new SyncReportResponse
            {
                Outcome = response.StatusCode == HttpStatusCode.Created ? SyncReportOutcome.Created : SyncReportOutcome.Replayed,
                Record = string.IsNullOrWhiteSpace(body) ? null : JsonConvert.DeserializeObject<SyncResultRecord>(body)
            };
        }

        /// <summary>
        /// Reports agent presence. The response body is not used (the server schema may grow); only the
        /// status code matters. The caller decides what a failure means, this method only throws.
        /// </summary>
        public void Heartbeat(SyncHeartbeatState state, string message = null, string runId = null, long? sequence = null,
            CancellationToken cancellationToken = default, SyncActivity activity = null)
        {
            if (!IsHeartbeatState(state))
                throw new ArgumentException("unknown agent state", nameof(state));
            if ((state == SyncHeartbeatState.WaitingRekordbox || state == SyncHeartbeatState.Error)
                && (string.IsNullOrEmpty(message) || message.Length > MaxReasonLength))
                throw new ArgumentException($"waiting_rekordbox and error need a message of 1-{MaxReasonLength} characters", nameof(message));
            if (message != null && message.Length > MaxReasonLength)
                throw new ArgumentException($"message must be at most {MaxReasonLength} characters", nameof(message));

            using var request = CreateRequest(HttpMethod.Post, new Uri(options.ServerUrl, "api/v1/sync/heartbeat"));
            request.Content = new StringContent(
                JsonConvert.SerializeObject(new SyncHeartbeatRequest { State = state, Message = message, RunId = runId, Sequence = sequence, Activity = activity }),
                Encoding.UTF8, "application/json");
            using var response = httpClient.SendAsync(request, cancellationToken).GetAwaiter().GetResult();
            if (!response.IsSuccessStatusCode)
                throw SyncApiException.FromResponse(response, response.Content.ReadAsStringAsync().GetAwaiter().GetResult());
        }

        private static bool IsHeartbeatState(SyncHeartbeatState state) =>
            state == SyncHeartbeatState.Idle || state == SyncHeartbeatState.Syncing
            || state == SyncHeartbeatState.WaitingRekordbox || state == SyncHeartbeatState.Error;

        /// <summary>
        /// Deterministic operation id: retrying the same report after a crash replays it (200)
        /// instead of conflicting (409). A retry is a new operation even when it ends the same way, so its
        /// id is part of the input; without one the id is the same as before retries existed.
        /// </summary>
        public static string OperationId(string trackId, string revision, SyncResultStatus status, string reason, long? retryId = null)
        {
            var statusText = status.ToString().ToLowerInvariant();
            var input = string.Join("\n", trackId ?? string.Empty, revision ?? string.Empty, statusText, reason ?? string.Empty);
            if (retryId != null)
                input += "\nretry=" + retryId;
            using var sha = SHA256.Create();
            return "op_" + ToHex(sha.ComputeHash(Encoding.UTF8.GetBytes(input))).Substring(0, 40);
        }

        private T GetJson<T>(string relativePath)
        {
            using var request = CreateRequest(HttpMethod.Get, new Uri(options.ServerUrl, relativePath));
            using var response = httpClient.SendAsync(request).GetAwaiter().GetResult();
            var body = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            if (!response.IsSuccessStatusCode)
                throw SyncApiException.FromResponse(response, body);
            return JsonConvert.DeserializeObject<T>(body);
        }

        private HttpRequestMessage CreateRequest(HttpMethod method, Uri url)
        {
            var request = new HttpRequestMessage(method, url);
            if (options.HasToken && IsSameOrigin(url, options.ServerUrl))
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", options.Token);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            return request;
        }

        private static bool IsSameOrigin(Uri url, Uri server) =>
            string.Equals(url.Scheme, server.Scheme, StringComparison.OrdinalIgnoreCase)
            && string.Equals(url.Host, server.Host, StringComparison.OrdinalIgnoreCase)
            && url.Port == server.Port;

        private static void RequireTrackId(string trackId, string parameterName)
        {
            if (trackId == null || !TrackIdPattern.IsMatch(trackId))
                throw new ArgumentException("track_id must match ^[A-Za-z0-9][A-Za-z0-9_-]{0,127}$", parameterName);
        }

        internal static bool IsSha256(string value) => value != null && Sha256Pattern.IsMatch(value);

        private static void RequireSha256(string sha256, string parameterName)
        {
            if (!IsSha256(sha256))
                throw new ArgumentException("sha256 must be 64 lowercase hex characters", parameterName);
        }

        private static string ToHex(byte[] bytes)
        {
            var builder = new StringBuilder(bytes.Length * 2);
            foreach (var b in bytes)
                builder.Append(b.ToString("x2"));
            return builder.ToString();
        }
    }
}
