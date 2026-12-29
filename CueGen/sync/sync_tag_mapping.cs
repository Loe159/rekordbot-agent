using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;

namespace CueGen.Sync
{
    /// <summary>
    /// The versioned table of server tag values that map to a managed My Tag category. A value it does not
    /// know is reported, never invented. Bump <see cref="Version"/> whenever the rows or the energy rule
    /// change, so the journal reconsiders the tracks it already applied.
    /// </summary>
    public sealed class SyncTagMapping
    {
        // The only My Tag category a server tag may target: the other three are written from other fields.
        public const string CategoryKey = "situations";

        [JsonProperty("version", Required = Required.Always)]
        public string Version { get; set; }

        [JsonProperty("tags", Required = Required.Always)]
        public Dictionary<string, SyncTagMappingTarget> Tags { get; set; }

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
            if (targets.Any(t => !string.Equals(t?.Category, CategoryKey, StringComparison.Ordinal))
                || targets.Any(t => string.IsNullOrWhiteSpace(t?.Tag)))
                throw new JsonException("The server tag mapping must target the situations category");
            var keys = mapping.Tags.Keys.Select(Normalize).ToList();
            if (keys.Count != keys.Distinct(StringComparer.Ordinal).Count())
                throw new JsonException("The server tag mapping has duplicate tags");
            return mapping;
        }

        public static string Normalize(string value) => value?.Trim().ToLowerInvariant();

        /// <summary>The tag to write in the situations category, or null when the server value is unknown.</summary>
        public string Resolve(string value) =>
            Tags.TryGetValue(Normalize(value) ?? "", out var target) ? target.Tag : null;
    }

    public sealed class SyncTagMappingTarget
    {
        [JsonProperty("category", Required = Required.Always)]
        public string Category { get; set; }

        [JsonProperty("tag", Required = Required.Always)]
        public string Tag { get; set; }
    }
}