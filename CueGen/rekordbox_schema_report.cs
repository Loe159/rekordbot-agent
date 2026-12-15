using SQLite;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace CueGen
{
    public sealed class TableReport
    {
        public string Name { get; set; }
        public bool Exists { get; set; }
        public IReadOnlyList<string> MissingColumns { get; set; }
        public IReadOnlyList<string> ExtraColumns { get; set; }
        public long RowCount { get; set; }
        public long? MaxLocalUsn { get; set; }
    }

    /// <summary>
    /// Read-only comparison of a Rekordbox database schema with the tables and columns this agent maps.
    /// Only names, counts and version numbers are collected, never row values.
    /// </summary>
    public sealed class RekordboxSchemaReport
    {
        static readonly Type[] MappedTypes =
        {
            typeof(Content), typeof(Artist), typeof(Cue), typeof(ContentCue), typeof(MyTag),
            typeof(SongMyTag), typeof(Playlist), typeof(SongPlaylist), typeof(Key), typeof(Genre)
        };

        public string DbVersion { get; private set; }
        public long? LocalUpdateCount { get; private set; }
        public IReadOnlyList<TableReport> Tables { get; private set; }
        public bool IsWriteCompatible => Tables.All(t => t.Exists && t.MissingColumns.Count == 0);

        public static RekordboxSchemaReport Inspect(SQLiteConnection db)
        {
            var existingTables = new HashSet<string>(
                db.QueryScalars<string>("SELECT name FROM sqlite_master WHERE type = 'table'"),
                StringComparer.OrdinalIgnoreCase);

            var report = new RekordboxSchemaReport();

            if (existingTables.Contains("djmdProperty") && ColumnNames(db, "djmdProperty").Contains("DBVersion"))
                report.DbVersion = db.ExecuteScalar<string>("SELECT DBVersion FROM djmdProperty LIMIT 1");

            if (existingTables.Contains("agentRegistry"))
            {
                var columns = ColumnNames(db, "agentRegistry");
                if (columns.Contains("registry_id") && columns.Contains("int_1"))
                    report.LocalUpdateCount = db.ExecuteScalar<long?>(
                        "SELECT int_1 FROM agentRegistry WHERE registry_id = 'localUpdateCount'");
            }

            report.Tables = MappedTypes.Select(type => InspectTable(db, db.GetMapping(type), existingTables)).ToList();
            return report;
        }

        static TableReport InspectTable(SQLiteConnection db, TableMapping mapping, HashSet<string> existingTables)
        {
            var mapped = mapping.Columns.Select(c => c.Name).ToList();

            if (!existingTables.Contains(mapping.TableName))
            {
                return new TableReport
                {
                    Name = mapping.TableName,
                    Exists = false,
                    MissingColumns = mapped,
                    ExtraColumns = Array.Empty<string>()
                };
            }

            var actual = ColumnNames(db, mapping.TableName);
            var quoted = Quote(mapping.TableName);

            return new TableReport
            {
                Name = mapping.TableName,
                Exists = true,
                MissingColumns = mapped.Where(c => !actual.Contains(c)).ToList(),
                ExtraColumns = actual.Where(c => !mapped.Contains(c, StringComparer.OrdinalIgnoreCase)).OrderBy(c => c, StringComparer.Ordinal).ToList(),
                RowCount = db.ExecuteScalar<long>($"SELECT COUNT(*) FROM {quoted}"),
                MaxLocalUsn = actual.Contains("rb_local_usn")
                    ? db.ExecuteScalar<long?>($"SELECT MAX(rb_local_usn) FROM {quoted}")
                    : null
            };
        }

        static HashSet<string> ColumnNames(SQLiteConnection db, string table) =>
            new(db.GetTableInfo(table).Select(c => c.Name), StringComparer.OrdinalIgnoreCase);

        static string Quote(string identifier) => "\"" + identifier.Replace("\"", "\"\"") + "\"";

        public string ToText()
        {
            var text = new StringBuilder();
            text.AppendLine("Rekordbox schema report (read-only)");
            text.AppendLine($"DBVersion: {DbVersion ?? "absent"}");
            text.AppendLine($"agentRegistry localUpdateCount: {LocalUpdateCount?.ToString() ?? "absent"}");

            foreach (var table in Tables)
            {
                if (!table.Exists)
                {
                    text.AppendLine($"{table.Name}: MISSING TABLE");
                    continue;
                }

                text.Append($"{table.Name}: rows={table.RowCount}");
                if (table.MaxLocalUsn.HasValue)
                    text.Append($" max rb_local_usn={table.MaxLocalUsn}");
                text.AppendLine();
                if (table.MissingColumns.Count > 0)
                    text.AppendLine($"  missing mapped columns: {string.Join(", ", table.MissingColumns)}");
                if (table.ExtraColumns.Count > 0)
                    text.AppendLine($"  unmapped columns: {string.Join(", ", table.ExtraColumns)}");
            }

            text.AppendLine($"Write compatible: {(IsWriteCompatible ? "yes" : "no")}");
            return text.ToString();
        }
    }
}
