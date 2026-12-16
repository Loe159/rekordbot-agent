using System;
using System.IO;

namespace CueGen.Sync
{
    public sealed class SyncClientOptions
    {
        public const string ServerUrlVariable = "REKORDBOT_SERVER_URL";
        public const string TokenVariable = "REKORDBOT_AGENT_TOKEN";
        public const string StatePathVariable = "REKORDBOT_SYNC_STATE";

        public Uri ServerUrl { get; private set; }
        public string Token { get; private set; }
        public string StatePath { get; private set; }

        public bool HasToken => !string.IsNullOrEmpty(Token);

        public static string DefaultStatePath => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "rekordbot-agent",
            "sync-state.json");

        public static SyncClientOptions Load(Func<string, string> readEnvironment)
        {
            if (readEnvironment == null)
                throw new ArgumentNullException(nameof(readEnvironment));

            var serverUrl = Trim(readEnvironment(ServerUrlVariable));
            var statePath = Trim(readEnvironment(StatePathVariable));
            return new SyncClientOptions
            {
                ServerUrl = string.IsNullOrEmpty(serverUrl) ? null : ParseServerUrl(serverUrl, ServerUrlVariable),
                Token = Trim(readEnvironment(TokenVariable)),
                StatePath = string.IsNullOrEmpty(statePath) ? DefaultStatePath : statePath
            };
        }

        public SyncClientOptions WithServerUrl(string serverUrl)
        {
            if (string.IsNullOrWhiteSpace(serverUrl))
                return this;
            var copy = Copy();
            copy.ServerUrl = ParseServerUrl(serverUrl.Trim(), "--server-url");
            return copy;
        }

        public SyncClientOptions WithTokenFromFile(string tokenFile)
        {
            if (string.IsNullOrWhiteSpace(tokenFile))
                return this;
            if (!File.Exists(tokenFile))
                throw new InvalidOperationException($"Agent token file not found: {tokenFile}");
            var token = Trim(File.ReadAllText(tokenFile));
            if (string.IsNullOrEmpty(token))
                throw new InvalidOperationException($"Agent token file is empty: {tokenFile}");
            var copy = Copy();
            copy.Token = token;
            return copy;
        }

        public SyncClientOptions WithStatePath(string statePath)
        {
            if (string.IsNullOrWhiteSpace(statePath))
                return this;
            var copy = Copy();
            copy.StatePath = statePath.Trim();
            return copy;
        }

        public void Validate()
        {
            if (ServerUrl == null)
                throw new InvalidOperationException(
                    $"The Rekordbot server URL is missing: set {ServerUrlVariable} or pass --server-url");
        }

        public override string ToString() =>
            $"server={ServerUrl?.ToString() ?? "unset"}, token={(HasToken ? "set" : "unset")}, state={StatePath}";

        private SyncClientOptions Copy() => new SyncClientOptions
        {
            ServerUrl = ServerUrl,
            Token = Token,
            StatePath = StatePath
        };

        private static Uri ParseServerUrl(string value, string source)
        {
            if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)
                || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
                throw new InvalidOperationException(
                    $"{source} must be an absolute http or https URL");
            if (!uri.AbsolutePath.EndsWith("/", StringComparison.Ordinal))
                uri = new UriBuilder(uri) { Path = uri.AbsolutePath + "/" }.Uri;
            return uri;
        }

        private static string Trim(string value) =>
            string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }
}
