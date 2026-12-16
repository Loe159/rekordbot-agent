using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NLog;
using System;
using System.IO;

namespace CueGen.Sync
{
    /// <summary>
    /// Local file holding the change-feed cursor of the last completed pass. The cursor value is never logged.
    /// </summary>
    public sealed class SyncStateStore
    {
        private static readonly Logger Log = LogManager.GetCurrentClassLogger();

        private readonly Uri serverUrl;

        public SyncStateStore(string path, Uri serverUrl)
        {
            if (string.IsNullOrWhiteSpace(path))
                throw new ArgumentException("A sync state path is required", nameof(path));
            Path = path;
            this.serverUrl = serverUrl ?? throw new ArgumentNullException(nameof(serverUrl));
        }

        public string Path { get; }

        public string LoadCursor()
        {
            if (!File.Exists(Path))
                return null;

            JObject state;
            try
            {
                state = JToken.Parse(File.ReadAllText(Path)) as JObject;
            }
            catch (JsonReaderException)
            {
                state = null;
            }
            if (state == null)
                throw new InvalidOperationException(
                    $"The sync state file {Path} is corrupt; delete it to resync from a full snapshot");

            if (!string.Equals(state.Value<string>("server_url"), serverUrl.ToString(), StringComparison.Ordinal))
            {
                Log.Warn("The sync state file {0} belongs to another server; starting from a full snapshot", Path);
                return null;
            }
            return state.Value<string>("cursor");
        }

        public void SaveCursor(string cursor)
        {
            var directory = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(Path));
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);

            var state = new JObject
            {
                ["server_url"] = serverUrl.ToString(),
                ["cursor"] = cursor,
                ["saved_at"] = DateTimeOffset.UtcNow.ToString("o")
            };
            var temporary = Path + ".tmp";
            File.WriteAllText(temporary, state.ToString(Formatting.Indented));
            if (File.Exists(Path))
                File.Replace(temporary, Path, null);
            else
                File.Move(temporary, Path);
        }
    }
}
