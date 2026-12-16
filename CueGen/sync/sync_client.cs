using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;

namespace CueGen
{
    internal sealed class MissingReportTargetException : IOException { }

    internal sealed class SyncClient
    {
        private readonly HttpClient http;
        private readonly Uri root;
        private readonly AuthenticationHeaderValue auth;

        public SyncClient(HttpClient http, Uri origin, string token)
        {
            if ((origin.Scheme != "https" && !(origin.Scheme == "http" && origin.IsLoopback))
                || origin.AbsolutePath != "/" || origin.UserInfo != "" || origin.Query != "" || origin.Fragment != ""
                || string.IsNullOrWhiteSpace(token)) throw new InvalidDataException();
            this.http = http;
            root = new Uri(origin, "/api/v1/sync/");
            auth = new AuthenticationHeaderValue("Bearer", token);
        }

        private JObject Send(string path, SyncResult result = null, bool allowExpiry = false)
        {
            using var request = new HttpRequestMessage(result == null ? HttpMethod.Get : HttpMethod.Post, new Uri(root, path));
            request.Headers.Authorization = auth;
            if (result != null) request.Content = new StringContent(JsonConvert.SerializeObject(result), Encoding.UTF8, "application/json");
            try
            {
                using var response = http.SendAsync(request).GetAwaiter().GetResult();
                var body = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                var json = JsonConvert.DeserializeObject<JObject>(body, new JsonSerializerSettings { DateParseHandling = DateParseHandling.None });
                if (allowExpiry && response.StatusCode == HttpStatusCode.Gone && (string)json?.SelectToken("error.code") == "cursor_expired") return null;
                if (response.StatusCode == HttpStatusCode.NotFound && result != null)
                {
                    var code = (string)json?.SelectToken("error.code");
                    if (code == "track_not_found" && result.Status == "skipped" && result.Reason == SyncResult.DeletionReason)
                        return null;
                    if (code == "revision_not_found" || code == "track_not_found") throw new MissingReportTargetException();
                }
                if (json == null || !(response.StatusCode == HttpStatusCode.OK || result != null && response.StatusCode == HttpStatusCode.Created))
                    throw new InvalidDataException();
                return json;
            }
            catch (Exception e) when (e is HttpRequestException || e is OperationCanceledException || e is JsonException)
            {
                throw new InvalidDataException("Sync request failed");
            }
        }

        private static string Text(JToken obj, string field)
        {
            if (!(obj is JObject) || obj[field]?.Type != JTokenType.String || string.IsNullOrWhiteSpace((string)obj[field]))
                throw new InvalidDataException();
            return (string)obj[field];
        }

        public SyncPass Changes(string cursor)
        {
            var changes = new List<SyncChange>();
            var pages = new HashSet<string>();
            var reset = false;
            while (true)
            {
                if (!pages.Add(cursor)) throw new InvalidDataException();
                var page = Send("changes" + (cursor == null ? "" : "?cursor=" + Uri.EscapeDataString(cursor)), allowExpiry: !reset && cursor != null);
                if (page == null)
                {
                    reset = true;
                    cursor = null;
                    pages.Clear();
                    changes.Clear();
                    continue;
                }
                if (!(page["changes"] is JArray items) || page["has_more"]?.Type != JTokenType.Boolean) throw new InvalidDataException();
                foreach (var item in items)
                {
                    var kind = Text(item, "change");
                    if (kind != "deleted" && kind != "upsert") throw new InvalidDataException();
                    changes.Add(new SyncChange(Text(item, "track_id"), Text(item, "revision"), kind == "deleted"));
                }
                cursor = Text(page, "next_cursor");
                if (!(bool)page["has_more"]) return new SyncPass(cursor, changes, reset);
            }
        }

        public JObject Track(SyncChange change)
        {
            if (change.Id == "." || change.Id == "..") throw new InvalidDataException();
            var json = Send("tracks/" + Uri.EscapeDataString(change.Id) + "?revision=" + Uri.EscapeDataString(change.Revision));
            if (Text(json, "revision") != change.Revision || Text(json["track"], "id") != change.Id) throw new InvalidDataException();
            return (JObject)json["track"];
        }

        public void Report(SyncResult result)
        {
            var ack = Send("results", result);
            if (ack == null) return; // Deleted track: the server cannot store this result.
            if (Text(ack, "operation_id") != result.OperationId || Text(ack, "track_id") != result.Id
                || Text(ack, "revision") != result.Revision || Text(ack, "status") != result.Status) throw new InvalidDataException();
        }
    }
}
