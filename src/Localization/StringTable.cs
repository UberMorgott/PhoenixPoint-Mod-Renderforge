using System;
using System.Collections.Generic;

namespace Renderforge.Localization
{
    /// <summary>EN key -> per-language cells, built from strings.csv. Header = Key + TFTV's language names; a language
    /// is looked up by its I2 code exactly, then by the part before '-'. No Unity: shared with the unit tests.</summary>
    internal sealed class StringTable
    {
        internal static readonly Dictionary<string, string> ColumnCodes = new Dictionary<string, string>
        {
            { "Russian", "ru" }, { "Chinese (Simplified)", "zh-CN" }, { "French", "fr" }, { "German", "de" },
            { "Italian", "it" }, { "Polish", "pl" }, { "Spanish", "es" }
        };

        private readonly Dictionary<string, int> columnByCode;      // I2 language code -> cell index
        private readonly Dictionary<string, string[]> rows;         // EN key -> row cells (full Parse)
        private readonly Dictionary<string, string> singleRows;     // EN key -> cell (ParseLanguage)
        private string lastLang;
        private int lastCol;
        private bool lastFound;

        private StringTable(Dictionary<string, int> columnByCode, Dictionary<string, string[]> rows,
            Dictionary<string, string> singleRows)
        {
            this.columnByCode = columnByCode; this.rows = rows; this.singleRows = singleRows;
        }

        internal int KeyCount { get { return singleRows != null ? singleRows.Count : rows.Count; } }
        internal int LanguageCount { get { return columnByCode.Count; } }
        internal IEnumerable<string> Languages { get { return columnByCode.Keys; } }

        /// <summary>Null and a reason when the header is not "Key" + known language names.</summary>
        internal static StringTable Parse(string csv, out string error)
        {
            error = null;
            var parsed = Csv.Parse(csv);
            if (parsed.Count == 0 || parsed[0][0] != "Key") { error = "header must start with Key"; return null; }
            var cols = ParseHeaderColumns(parsed[0], out error);
            if (cols == null) return null;
            var table = new Dictionary<string, string[]>(parsed.Count);
            for (int r = 1; r < parsed.Count; r++)
                if (parsed[r].Length > 1 && parsed[r][0].Length > 0) table[parsed[r][0]] = parsed[r];
            return new StringTable(cols, table, null);
        }

        /// <summary>Parse only the column matching `lang` (exact code or prefix before '-'). Skips allocating strings
        /// for every other language. Returns an empty table (no error) when the header is valid but `lang` is absent.</summary>
        internal static StringTable ParseLanguage(string csv, string lang, out string error)
        {
            error = null;
            int bodyStart;
            var header = Csv.ParseHeader(csv ?? "", out bodyStart);
            if (header == null || header.Length == 0 || header[0] != "Key")
            {
                error = "header must start with Key";
                return null;
            }
            var cols = ParseHeaderColumns(header, out error);
            if (cols == null) return null;
            string matchedCode;
            int targetCol;
            if (!TryResolveColumn(cols, lang, out matchedCode, out targetCol))
                return new StringTable(new Dictionary<string, int>(0), null, new Dictionary<string, string>(0));
            var singleCols = new Dictionary<string, int>(1) { { matchedCode, targetCol } };
            var map = new Dictionary<string, string>(160);
            Csv.ParseKeyAndColumn(csv, bodyStart, targetCol, (k, v) => map[k] = v);
            return new StringTable(singleCols, null, map);
        }

        internal bool HasLanguage(string lang)
        {
            int unused;
            return lang != null && ColumnOf(lang, out unused);
        }

        /// <summary>The non-empty cell for (key, language code); null when the key, the language or the cell is missing.</summary>
        internal string Lookup(string en, string lang)
        {
            if (en == null || lang == null) return null;
            int col;
            if (!ColumnOf(lang, out col)) return null;
            if (singleRows != null)
            {
                string value;
                return singleRows.TryGetValue(en, out value) && value.Length > 0 ? value : null;
            }
            string[] row;
            if (rows.TryGetValue(en, out row) && col < row.Length && row[col].Length > 0)
                return row[col];
            return null;
        }

        private static Dictionary<string, int> ParseHeaderColumns(string[] header, out string error)
        {
            error = null;
            var cols = new Dictionary<string, int>(header.Length);
            for (int i = 1; i < header.Length; i++)
            {
                string code;
                if (!ColumnCodes.TryGetValue(header[i], out code)) { error = "unknown column '" + header[i] + "'"; return null; }
                cols[code] = i;
            }
            return cols;
        }

        private static bool TryResolveColumn(Dictionary<string, int> cols, string lang, out string matchedCode, out int col)
        {
            matchedCode = null;
            col = 0;
            if (string.IsNullOrEmpty(lang)) return false;
            if (cols.TryGetValue(lang, out col)) { matchedCode = lang; return true; }
            int dash = lang.IndexOf('-');
            if (dash > 0)
            {
                string prefix = lang.Substring(0, dash);
                if (cols.TryGetValue(prefix, out col)) { matchedCode = prefix; return true; }
            }
            return false;
        }

        private bool ColumnOf(string lang, out int col)
        {
            if (ReferenceEquals(lang, lastLang) || (lastLang != null && string.Equals(lang, lastLang, StringComparison.Ordinal)))
            {
                col = lastCol;
                return lastFound;
            }
            bool found = columnByCode.TryGetValue(lang, out col);
            if (!found)
            {
                int dash = lang.IndexOf('-');
                if (dash > 0) found = columnByCode.TryGetValue(lang.Substring(0, dash), out col);
            }
            lastLang = lang;
            lastCol = col;
            lastFound = found;
            return found;
        }
    }
}
