using System;
using System.Collections.Generic;
using System.Text;

namespace Renderforge.Localization
{
    /// <summary>RFC 4180 reader for strings.csv. No Unity: compiled into the unit tests as a linked source.</summary>
    internal static class Csv
    {
        /// <summary>A quoted field may hold commas, quotes ("" = one quote) and newlines. CR ignored, blank lines
        /// skipped, a leading BOM dropped.</summary>
        internal static List<string[]> Parse(string text)
        {
            var rows = new List<string[]>();
            var row = new List<string>();
            var cell = new StringBuilder();
            bool quoted = false;
            for (int i = text.Length > 0 && text[0] == '\uFEFF' ? 1 : 0; i < text.Length; i++)
            {
                char c = text[i];
                if (quoted)
                {
                    if (c == '"' && i + 1 < text.Length && text[i + 1] == '"') { cell.Append('"'); i++; }
                    else if (c == '"') quoted = false;
                    else cell.Append(c);
                }
                else if (c == '"') quoted = true;
                else if (c == ',') { row.Add(cell.ToString()); cell.Length = 0; }
                else if (c == '\r') { }
                else if (c == '\n')
                {
                    row.Add(cell.ToString()); cell.Length = 0;
                    if (row.Count > 1 || row[0].Length > 0) rows.Add(row.ToArray());
                    row.Clear();
                }
                else cell.Append(c);
            }
            if (cell.Length > 0 || row.Count > 0) { row.Add(cell.ToString()); rows.Add(row.ToArray()); }
            return rows;
        }

        /// <summary>Parses only the first non-empty RFC 4180 row and sets nextIndex to the character after its newline.</summary>
        internal static string[] ParseHeader(string text, out int nextIndex)
        {
            var row = new List<string>();
            var cell = new StringBuilder();
            bool quoted = false;
            int i = text.Length > 0 && text[0] == '\uFEFF' ? 1 : 0;
            for (; i < text.Length; i++)
            {
                char c = text[i];
                if (quoted)
                {
                    if (c == '"' && i + 1 < text.Length && text[i + 1] == '"') { cell.Append('"'); i++; }
                    else if (c == '"') quoted = false;
                    else cell.Append(c);
                }
                else if (c == '"') quoted = true;
                else if (c == ',') { row.Add(cell.ToString()); cell.Length = 0; }
                else if (c == '\r') { }
                else if (c == '\n')
                {
                    row.Add(cell.ToString()); cell.Length = 0;
                    if (row.Count > 1 || row[0].Length > 0) { nextIndex = i + 1; return row.ToArray(); }
                    row.Clear();
                }
                else cell.Append(c);
            }
            nextIndex = text.Length;
            if (cell.Length > 0 || row.Count > 0) { row.Add(cell.ToString()); return row.ToArray(); }
            return null;
        }

        /// <summary>Single-pass parse extracting only column 0 (key) and targetCol (value), skipping all other columns
        /// without allocating strings for them. Calls onRow only when both key and value are non-empty.</summary>
        internal static void ParseKeyAndColumn(string text, int startIndex, int targetCol, Action<string, string> onRow)
        {
            var cell = new StringBuilder(128);
            string key = null, val = null;
            int col = 0;
            bool quoted = false;
            bool keep = targetCol == 0 || col == 0;
            for (int i = startIndex; i < text.Length; i++)
            {
                char c = text[i];
                if (quoted)
                {
                    if (c == '"' && i + 1 < text.Length && text[i + 1] == '"') { if (keep) cell.Append('"'); i++; }
                    else if (c == '"') quoted = false;
                    else if (keep) cell.Append(c);
                }
                else if (c == '"') quoted = true;
                else if (c == ',')
                {
                    if (col == 0) { key = cell.ToString(); cell.Length = 0; }
                    else if (col == targetCol) { val = cell.ToString(); cell.Length = 0; }
                    col++;
                    keep = col == targetCol;
                }
                else if (c == '\r') { }
                else if (c == '\n')
                {
                    if (col == 0) { key = cell.ToString(); cell.Length = 0; }
                    else if (col == targetCol) { val = cell.ToString(); cell.Length = 0; }
                    if (col > 0 && !string.IsNullOrEmpty(key) && !string.IsNullOrEmpty(val))
                        onRow(key, val);
                    key = null; val = null; col = 0; keep = true;
                }
                else if (keep) cell.Append(c);
            }
            if (col == 0) { if (cell.Length > 0) key = cell.ToString(); }
            else if (col == targetCol) { val = cell.ToString(); }
            if (col > 0 && !string.IsNullOrEmpty(key) && !string.IsNullOrEmpty(val))
                onRow(key, val);
        }
    }
}
