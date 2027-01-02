using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;

namespace CueGen.Sync
{
    /// <summary>
    /// The versioned table of server tag values that map to a managed My Tag category, and of those that are
    /// deliberately not written. A value in neither list is reported, never invented. Bump
    /// <see cref="Version"/> whenever the rows, the ignored values or the energy rule change, so the journal
    /// reconsiders the tracks it already applied.
    /// </summary>
    public sealed class SyncTagMapping
    {
        // The only My Tag categories a server tag may target.
        public const string SituationsKey = "situations";
        public const string GenresKey = "genres";

        [JsonProperty("version", Required = Required.Always)]
        public string Version { get; set; }

        [JsonProperty("tags", Required = Required.Always)]
        public Dictionary<string, SyncTagMappingTarget> Tags { get; set; }

        /// <summary>Known values with no My Tag destination: neither written nor reported.</summary>
        [JsonProperty("ignored", Required = Required.Always)]
        public List<string> Ignored { get; set; }

        public static SyncTagMapping LoadDefault()
        {
            var assembly = typeof(SyncTagMapping).GetTypeInfo().Assembly;
            var resourceName = assembly.GetManifestResourceNames()
                .Single(name => name.EndsWith("sync_tag_mapping_v1.json", StringComparison.Ordinal));
            using var stream = assembly.GetManifestResourceStream(resourceName)
                ?? throw new InvalidOperationException("The embedded server tag mapping is missing");
            using var reader = new StreamReader(stream);
            return Parse(reader.ReadToEnd());
        }

        public static SyncTagMapping Parse(string json)
        {
            var mapping = JsonConvert.DeserializeObject<SyncTagMapping>(json, new JsonSerializerSettings
            {
                MissingMemberHandling = MissingMemberHandling.Error
            }) ?? throw new JsonException("The server tag mapping could not be parsed");
            if (string.IsNullOrWhiteSpace(mapping.Version))
                throw new JsonException("The server tag mapping needs a version");
            if (mapping.Tags == null || mapping.Tags.Count == 0)
                throw new JsonException("The server tag mapping has no tag");
            var targets = mapping.Tags.Values.ToList();
            if (targets.Any(t => t?.Category != SituationsKey && t?.Category != GenresKey)
                || targets.Any(t => string.IsNullOrWhiteSpace(t?.Tag)))
                throw new JsonException("The server tag mapping must target a tag of the situations or genres category");
            if (mapping.Ignored.Any(string.IsNullOrWhiteSpace))
                throw new JsonException("The server tag mapping has a blank ignored tag");
            var keys = mapping.Tags.Keys.Concat(mapping.Ignored).Select(Normalize).ToList();
            if (keys.Count != keys.Distinct(StringComparer.Ordinal).Count())
                throw new JsonException("The server tag mapping has duplicate tags");
            return mapping;
        }

        public static string Normalize(string value) => value?.Trim().ToLowerInvariant();

        /// <summary>The category and tag to write, or null when the table has no row for the server value.</summary>
        public SyncTagMappingTarget Resolve(string value) =>
            Tags.TryGetValue(Normalize(value) ?? "", out var target) ? target : null;

        public bool IsIgnored(string value) =>
            Ignored.Select(Normalize).Contains(Normalize(value), StringComparer.Ordinal);
    }

    public sealed class SyncTagMappingTarget
    {
        [JsonProperty("category", Required = Required.Always)]
        public string Category { get; set; }

        [JsonProperty("tag", Required = Required.Always)]
        public string Tag { get; set; }
    }
}