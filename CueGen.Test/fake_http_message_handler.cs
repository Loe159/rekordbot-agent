using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace CueGen.Test
{
    public sealed class RecordedRequest
    {
        public HttpMethod Method { get; set; }
        public Uri Uri { get; set; }
        public string Authorization { get; set; }
        public string Range { get; set; }
        public string IfRange { get; set; }
        public string Body { get; set; }
    }

    /// <summary>
    /// In-memory HttpMessageHandler: answers queued responders in order (then the fallback) and records every request.
    /// </summary>
    public sealed class FakeHttpMessageHandler : HttpMessageHandler
    {
        private readonly Queue<Func<HttpRequestMessage, HttpResponseMessage>> responders =
            new Queue<Func<HttpRequestMessage, HttpResponseMessage>>();

        public List<RecordedRequest> Requests { get; } = new List<RecordedRequest>();
        public Func<HttpRequestMessage, HttpResponseMessage> Fallback { get; set; }

        public FakeHttpMessageHandler Enqueue(Func<HttpRequestMessage, HttpResponseMessage> responder)
        {
            responders.Enqueue(responder);
            return this;
        }

        public FakeHttpMessageHandler EnqueueJson(HttpStatusCode status, string json) =>
            Enqueue(_ => Json(status, json));

        public FakeHttpMessageHandler EnqueueError(HttpStatusCode status, string code, string message = "error", string requestId = "req-1") =>
            Enqueue(_ => Envelope(status, code, message, requestId));

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var recorded = new RecordedRequest
            {
                Method = request.Method,
                Uri = request.RequestUri,
                Authorization = request.Headers.Authorization?.ToString(),
                Range = request.Headers.Range?.ToString(),
                IfRange = request.Headers.IfRange?.ToString(),
                Body = request.Content == null ? null : await request.Content.ReadAsStringAsync()
            };
            Func<HttpRequestMessage, HttpResponseMessage> responder;
            // Heartbeats come from their own thread.
            lock (Requests)
            {
                Requests.Add(recorded);
                responder = responders.Count > 0 ? responders.Dequeue() : Fallback;
            }
            if (responder == null)
                throw new InvalidOperationException($"No fake response left for {request.Method} {request.RequestUri}");
            var response = responder(request);
            response.RequestMessage = request;
            return response;
        }

        public static HttpResponseMessage Json(HttpStatusCode status, string json) =>
            new HttpResponseMessage(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

        public static HttpResponseMessage Envelope(HttpStatusCode status, string code, string message, string requestId) =>
            Json(status, "{\"error\":{\"code\":\"" + code + "\",\"message\":\"" + message + "\",\"request_id\":\"" + requestId + "\",\"details\":null}}");

        /// <summary>
        /// Serves <paramref name="bytes"/> like the server's audio stream: honours a single "bytes=n-" Range when
        /// If-Range matches <paramref name="etag"/> (206 with Content-Range, 416 past the end), otherwise 200.
        /// </summary>
        public static Func<HttpRequestMessage, HttpResponseMessage> RangedFile(byte[] bytes, string etag)
        {
            return request =>
            {
                var range = request.Headers.Range?.Ranges.SingleOrDefault();
                var ifRange = request.Headers.IfRange?.EntityTag?.Tag;
                if (range != null && (ifRange == null || ifRange == "\"" + etag + "\""))
                {
                    var from = range.From ?? 0;
                    if (from >= bytes.Length)
                        return Envelope(HttpStatusCode.RequestedRangeNotSatisfiable, "range_not_satisfiable", "bad range", "req-416");
                    var tail = bytes.Skip((int)from).ToArray();
                    var partial = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent(tail) };
                    partial.Content.Headers.ContentRange = new ContentRangeHeaderValue(from, bytes.Length - 1, bytes.Length);
                    return partial;
                }
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
            };
        }
    }
}
