using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Net;
using System.Net.Http;

namespace CueGen.Sync
{
    public sealed class SyncApiException : Exception
    {
        public const string CursorExpired = "cursor_expired";
        public const string OperationConflict = "operation_conflict";

        public HttpStatusCode StatusCode { get; }
        public string Code { get; }
        public string RequestId { get; }
        public JToken Details { get; }

        public SyncApiException(HttpStatusCode statusCode, string code, string message, string requestId, JToken details)
            : base(message)
        {
            StatusCode = statusCode;
            Code = code;
            RequestId = requestId;
            Details = details;
        }

        public static SyncApiException FromResponse(HttpResponseMessage response, string body)
        {
            if (response == null)
                throw new ArgumentNullException(nameof(response));

            var status = response.StatusCode;
            var root = TryParseObject(body);
            if (root?["error"] is JObject error && error["code"]?.Type == JTokenType.String)
            {
                return new SyncApiException(
                    status,
                    error.Value<string>("code"),
                    error.Value<string>("message") ?? response.ReasonPhrase,
                    error.Value<string>("request_id"),
                    NullIfEmpty(error["details"]));
            }

            // FastAPI request validation answers with {"detail": [...]} instead of the envelope.
            var details = NullIfEmpty(root?["detail"]);
            var excerpt = string.IsNullOrWhiteSpace(body)
                ? string.Empty
                : ": " + (body.Length > 200 ? body.Substring(0, 200) : body).Trim();
            return new SyncApiException(
                status,
                "http_" + (int)status,
                $"{(int)status} {response.ReasonPhrase}{excerpt}",
                null,
                details);
        }

        public override string ToString() =>
            $"{GetType().Name}: {(int)StatusCode} {Code}: {Message}" + (RequestId == null ? string.Empty : $" (request_id {RequestId})");

        private static JObject TryParseObject(string body)
        {
            if (string.IsNullOrWhiteSpace(body))
                return null;
            try
            {
                return JToken.Parse(body) as JObject;
            }
            catch (JsonReaderException)
            {
                return null;
            }
        }

        private static JToken NullIfEmpty(JToken token) =>
            token == null || token.Type == JTokenType.Null ? null : token;
    }

    public sealed class AudioIntegrityException : Exception
    {
        public AudioIntegrityException(string message) : base(message)
        {
        }
    }

    /// <summary>
    /// Raised when the download destination already holds something else. It is never overwritten.
    /// </summary>
    public sealed class AudioDestinationConflictException : Exception
    {
        public AudioDestinationConflictException(string path) : base($"A different file already exists at {path}")
        {
        }
    }

    public sealed class InsufficientDiskSpaceException : Exception
    {
        public InsufficientDiskSpaceException(long required, long available)
            : base($"The audio download needs {required} free bytes but only {available} are available")
        {
        }
    }
}
