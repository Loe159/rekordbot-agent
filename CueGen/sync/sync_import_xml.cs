using CueGen.Workflow;
using NLog;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace CueGen.Sync
{
    /// <summary>
    /// The Rekordbox XML library listing the downloaded tracks that wait for "Import To Collection".
    /// Rekordbox itself creates and analyses the entries; the agent never inserts a track.
    /// </summary>
    internal sealed class SyncImportXml
    {
        public const string FileName = "rekordbot-import.xml";
        private const string Product = "rekordbot-agent";
        private static readonly Logger Log = LogManager.GetCurrentClassLogger();
        private static readonly Regex Drive = new Regex("^[A-Za-z]:$");

        private readonly string directory;
        private readonly WorkflowPathMap pathMap;
        private readonly bool needsMapping;

        /// <param name="needsMapping">Rekordbox cannot open native paths of this system (Linux, where it runs under Wine).</param>
        public SyncImportXml(string directory, WorkflowPathMap pathMap, bool needsMapping)
        {
            this.directory = directory ?? throw new ArgumentNullException(nameof(directory));
            this.pathMap = pathMap ?? WorkflowPathMap.Empty;
            this.needsMapping = needsMapping;
        }

        private string FilePath => Path.Combine(directory, FileName);

        /// <summary>Makes the file list exactly these tracks. Returns its path, or null when there is no current file.</summary>
        public string Update(IEnumerable<SyncTrackOutcome> waiting)
        {
            try
            {
                return Write(Entries(waiting));
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                // The tracks are downloaded and reported: only the shortcut to import them is missing.
                Log.Warn("Cannot write {0}: {1}", FilePath, e.Message);
                return null;
            }
        }

        private string Write(IReadOnlyCollection<XElement> tracks)
        {
            var exists = File.Exists(FilePath);
            if (!exists && tracks.Count == 0)
                return null;

            var data = Serialize(tracks);
            if (exists)
            {
                var current = File.ReadAllBytes(FilePath);
                if (current.AsSpan().SequenceEqual(data))
                    return FilePath;
                if (!IsOurs(current))
                {
                    Log.Warn("{0} was not written by {1}; it is left alone", FilePath, Product);
                    return null;
                }
            }

            var temporary = FilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var stream = File.Open(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    stream.Write(data, 0, data.Length);
                    stream.Flush(true);
                }
                if (exists)
                    File.Replace(temporary, FilePath, null);
                else
                    File.Move(temporary, FilePath);
            }
            finally
            {
                File.Delete(temporary);
            }
            return FilePath;
        }

        private List<XElement> Entries(IEnumerable<SyncTrackOutcome> waiting)
        {
            var entries = new SortedDictionary<string, SyncTrackOutcome>(StringComparer.Ordinal);
            foreach (var track in waiting)
            {
                var location = Location(track.AudioPath);
                if (location == null)
                    // Already said by the run that checked the track.
                    Log.Log(track.Unchanged ? LogLevel.Debug : LogLevel.Warn, "{0} is not listed in {1}: no drive Rekordbox can open leads to it, set --path-map (for example Z:=/)",
                        track.AudioPath, FileName);
                else
                    entries.TryAdd(location, track);
            }
            return entries.Select((entry, index) =>
            {
                var title = Clean(entry.Value.Title);
                var artist = Clean(entry.Value.Artist);
                return new XElement("TRACK",
                    new XAttribute("TrackID", index + 1),
                    new XAttribute("Name", title ?? Clean(Path.GetFileNameWithoutExtension(entry.Value.AudioPath)) ?? string.Empty),
                    artist == null ? null : new XAttribute("Artist", artist),
                    new XAttribute("Location", entry.Key));
            }).ToList();
        }

        private string Location(string file)
        {
            var path = pathMap.Unmap(file);
            if (path == null && !needsMapping)
                path = file.Replace(Path.DirectorySeparatorChar, '/');
            // A network share has no documented form in the XML.
            if (path == null || path.StartsWith("//", StringComparison.Ordinal))
                return null;
            var segments = path.TrimStart('/').Split('/');
            return "file://localhost/" + string.Join("/",
                segments.Select((segment, index) => index == 0 && Drive.IsMatch(segment) ? segment : Uri.EscapeDataString(segment)));
        }

        // Drops what XML 1.0 cannot hold: control characters and lone surrogates.
        private static string Clean(string value)
        {
            var builder = new StringBuilder();
            for (var i = 0; i < (value?.Length ?? 0); i++)
            {
                if (XmlConvert.IsXmlChar(value[i]))
                    builder.Append(value[i]);
                else if (i + 1 < value.Length && XmlConvert.IsXmlSurrogatePair(value[i + 1], value[i]))
                    builder.Append(value[i]).Append(value[++i]);
            }
            var text = builder.ToString().Trim();
            return text.Length == 0 ? null : text;
        }

        private static byte[] Serialize(IReadOnlyCollection<XElement> tracks)
        {
            var document = new XDocument(new XElement("DJ_PLAYLISTS",
                new XAttribute("Version", "1.0.0"),
                new XElement("PRODUCT", new XAttribute("Name", Product)),
                new XElement("COLLECTION", new XAttribute("Entries", tracks.Count), tracks),
                new XElement("PLAYLISTS",
                    new XElement("NODE", new XAttribute("Type", 0), new XAttribute("Name", "ROOT"), new XAttribute("Count", 0)))));
            using var stream = new MemoryStream();
            using (var writer = XmlWriter.Create(stream, new XmlWriterSettings { Encoding = new UTF8Encoding(false), Indent = true, NewLineChars = "\n" }))
                document.Save(writer);
            return stream.ToArray();
        }

        private static bool IsOurs(byte[] data)
        {
            try
            {
                using var stream = new MemoryStream(data);
                return (string)XDocument.Load(stream).Root.Element("PRODUCT")?.Attribute("Name") == Product;
            }
            catch (XmlException)
            {
                return false;
            }
        }
    }
}
