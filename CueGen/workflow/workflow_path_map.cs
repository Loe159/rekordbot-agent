using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace CueGen.Workflow
{
    /// <summary>
    /// Maps Windows drive letters (as stored by Rekordbox under Wine) to local directories,
    /// e.g. <c>C:=/home/dj/.wine/drive_c</c>. Several mappings are separated by <c>;</c>.
    /// </summary>
    public sealed class WorkflowPathMap
    {
        private readonly IReadOnlyDictionary<char, string> targets;

        public static WorkflowPathMap Empty { get; } = new(new Dictionary<char, string>());

        private WorkflowPathMap(IReadOnlyDictionary<char, string> targets)
        {
            this.targets = targets;
        }

        public bool IsEmpty => targets.Count == 0;

        /// <summary>The same text for the same mappings, whatever order they were given in.</summary>
        public override string ToString() =>
            string.Join(";", targets.OrderBy(pair => pair.Key).Select(pair => pair.Key + ":=" + pair.Value));

        public static WorkflowPathMap Parse(string spec, string sourceName)
        {
            if (string.IsNullOrWhiteSpace(spec))
                return Empty;

            var result = new Dictionary<char, string>();
            foreach (var rawEntry in spec.Split(';'))
            {
                var entry = rawEntry.Trim();
                if (entry.Length == 0)
                    continue;

                var separator = entry.IndexOf('=');
                var drive = separator < 0 ? entry : entry.Substring(0, separator).Trim();
                var target = separator < 0 ? string.Empty : entry.Substring(separator + 1).Trim();
                if (drive.Length != 2 || drive[1] != ':' || !IsDriveLetter(drive[0]))
                    throw new InvalidOperationException(
                        $"{sourceName}: '{entry}' must look like C:=/path/to/drive_c");
                if (target.Length == 0 || !Path.IsPathRooted(target))
                    throw new InvalidOperationException(
                        $"{sourceName}: the target of drive {drive} must be an absolute path");

                var letter = char.ToUpperInvariant(drive[0]);
                if (result.ContainsKey(letter))
                    throw new InvalidOperationException(
                        $"{sourceName}: drive {letter}: is mapped more than once");

                var trimmed = target.TrimEnd('/', '\\');
                result[letter] = trimmed.Length == 0 ? target.Substring(0, 1) : trimmed;
            }

            return new WorkflowPathMap(result);
        }

        /// <summary>
        /// Returns a map holding this map's entries, replaced by <paramref name="other"/>'s for the same drive.
        /// </summary>
        public WorkflowPathMap Override(WorkflowPathMap other)
        {
            if (other == null || other.IsEmpty)
                return this;

            var merged = targets.ToDictionary(pair => pair.Key, pair => pair.Value);
            foreach (var pair in other.targets)
                merged[pair.Key] = pair.Value;
            return new WorkflowPathMap(merged);
        }

        /// <summary>
        /// Translates a drive-letter path through the map. Paths without a mapped drive are returned unchanged.
        /// </summary>
        public string Map(string path)
        {
            if (!TryGetDrive(path, out var letter) || !targets.TryGetValue(letter, out var target))
                return path;

            var remainder = path.Substring(2).Replace('\\', '/').TrimStart('/');
            if (remainder.Length == 0)
                return target;
            return target.EndsWith("/", StringComparison.Ordinal) || target.EndsWith("\\", StringComparison.Ordinal)
                ? target + remainder
                : target + "/" + remainder;
        }

        /// <summary>
        /// Translates a local path back to the drive path Rekordbox uses, through the deepest mapped directory
        /// that contains it. Returns null when no drive leads to it.
        /// </summary>
        public string Unmap(string localPath)
        {
            // A backslash inside a Unix file name would become a separator.
            if (string.IsNullOrEmpty(localPath) || Path.DirectorySeparatorChar == '/' && localPath.Contains('\\'))
                return null;

            var path = Normalize(localPath);
            foreach (var (letter, root) in targets.Select(pair => (pair.Key, Normalize(pair.Value)))
                .OrderByDescending(pair => pair.Item2.Length).ThenBy(pair => pair.Key))
            {
                if (path == root)
                    return letter + ":/";
                if (path.StartsWith(root + "/", StringComparison.Ordinal))
                    return letter + ":" + path.Substring(root.Length);
            }
            return null;

            static string Normalize(string value) =>
                Path.GetFullPath(value).Replace(Path.DirectorySeparatorChar, '/').TrimEnd('/');
        }

        /// <summary>
        /// Gets the drive letter of a Windows drive path that has no mapping, or null.
        /// </summary>
        public char? UnmappedDrive(string path)
        {
            return TryGetDrive(path, out var letter) && !targets.ContainsKey(letter) ? letter : null;
        }

        private static bool TryGetDrive(string path, out char letter)
        {
            letter = default;
            if (string.IsNullOrEmpty(path) || path.Length < 2 || path[1] != ':' || !IsDriveLetter(path[0]))
                return false;
            if (path.Length > 2 && path[2] != '/' && path[2] != '\\')
                return false;

            letter = char.ToUpperInvariant(path[0]);
            return true;
        }

        private static bool IsDriveLetter(char value)
        {
            return (value >= 'A' && value <= 'Z') || (value >= 'a' && value <= 'z');
        }
    }
}
