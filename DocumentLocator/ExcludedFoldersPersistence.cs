using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace DocumentLocator
{
    /// <summary>
    /// Owns the user-defined excluded folders feature end to end: reading and writing
    /// the list, and applying it to search results.
    ///
    /// File: {indexPath}\excluded_folders.json
    /// Format: a plain JSON array of absolute path strings, e.g.
    ///   ["C:\\Users\\Alice\\Downloads","D:\\Temp"]
    ///
    /// No external JSON library is used — the file format is simple enough to
    /// parse and emit with the same minimal hand-rolled JSON helpers already
    /// used in PipeProtocol. Keeping it dependency-free is deliberate: the file is
    /// human-readable and hand-editable, and the library compiles for both net48
    /// and net10.0-windows without dragging in a serializer.
    ///
    /// EVERY host must go through this class — both the net48 DocumentLocator.Service
    /// (named pipe) and the net10 KitveiHakodeshService (in-process, which also backs
    /// the Vue settings dialog). The exclusion list is applied at SEARCH time, never
    /// baked into the index, so an edit takes effect on the next query with no rebuild.
    /// Do not re-implement the prefix test in a host — a second copy will drift.
    ///
    /// Thread safety: Load/Save are called only from the service thread or from
    /// a dedicated handler thread — no concurrent access is expected. Callers
    /// that need thread safety must synchronise externally.
    /// </summary>
    public static class ExcludedFoldersPersistence
    {
        private const string FileName = "excluded_folders.json";

        // ── Public API ────────────────────────────────────────────────────────────

        /// <summary>
        /// Returns the path to the excluded-folders file for a given index directory.
        /// The file may or may not exist.
        /// </summary>
        public static string FilePath(string indexPath)
            => Path.Combine(indexPath, FileName);

        /// <summary>
        /// Loads the excluded folders list from disk.
        /// Returns an empty list if the file does not exist or cannot be parsed.
        /// Never throws.
        /// </summary>
        public static List<string> Load(string indexPath)
        {
            string file = FilePath(indexPath);
            if (!File.Exists(file)) return new List<string>();

            try
            {
                string json = File.ReadAllText(file, Encoding.UTF8);
                return ParseJsonStringArray(json);
            }
            catch
            {
                return new List<string>();
            }
        }

        /// <summary>
        /// Saves the excluded folders list to disk as a UTF-8 JSON array.
        /// Creates the directory if it does not exist.
        /// Throws on I/O failure — callers should handle this.
        /// </summary>
        public static void Save(string indexPath, IEnumerable<string> folders)
        {
            Directory.CreateDirectory(indexPath);
            string json = BuildJsonStringArray(folders);
            File.WriteAllText(FilePath(indexPath), json, Encoding.UTF8);
        }

        // ── Filtering ─────────────────────────────────────────────────────────────

        /// <summary>
        /// True when <paramref name="path"/> sits inside one of <paramref name="excludedFolders"/>.
        ///
        /// An excluded folder covers every descendant but NOT a sibling whose name merely
        /// starts with the same characters: excluding "C:\Foo" hides "C:\Foo\a.pdf" and
        /// "C:\Foo" itself, but never "C:\FooBar\a.pdf". That separator boundary check is
        /// the reason this belongs in one shared place — a naive StartsWith gets it wrong.
        ///
        /// Comparison is case-insensitive (Windows paths). Trailing separators on the
        /// configured folder are ignored, so "D:\Temp\" and "D:\Temp" behave identically.
        /// </summary>
        public static bool IsExcluded(string path, IList<string> excludedFolders)
        {
            if (string.IsNullOrEmpty(path) || excludedFolders == null) return false;

            for (int i = 0; i < excludedFolders.Count; i++)
            {
                string folder = excludedFolders[i];
                if (string.IsNullOrEmpty(folder)) continue;

                string prefix = folder.TrimEnd('\\', '/');
                if (prefix.Length == 0) continue;
                if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;

                // Exact match (the folder itself), or a real child under a separator.
                if (path.Length == prefix.Length) return true;
                char boundary = path[prefix.Length];
                if (boundary == '\\' || boundary == '/') return true;
            }
            return false;
        }

        /// <summary>
        /// Removes every entry whose path is excluded, and reduces <paramref name="total"/>
        /// by the number dropped so callers can still report "showing X of Y" honestly.
        ///
        /// Returns the input list unchanged when nothing is excluded (no allocation in the
        /// common case). <paramref name="total"/> never goes below the surviving count.
        /// </summary>
        public static List<PathEntry> Filter(
            List<PathEntry> entries, IList<string> excludedFolders, ref int total)
        {
            if (entries == null || entries.Count == 0) return entries;
            if (excludedFolders == null || excludedFolders.Count == 0) return entries;

            var kept = new List<PathEntry>(entries.Count);
            foreach (var entry in entries)
            {
                if (!IsExcluded(entry.Path, excludedFolders)) kept.Add(entry);
            }

            if (kept.Count == entries.Count) return entries; // nothing dropped

            total -= entries.Count - kept.Count;
            if (total < kept.Count) total = kept.Count;
            return kept;
        }

        // ── JSON helpers (no external library) ────────────────────────────────────

        /// <summary>
        /// Emits a JSON array of strings, e.g. ["C:\\foo","D:\\bar"].
        /// Each string is escaped for JSON (backslashes and double-quotes only —
        /// sufficient for Windows absolute paths).
        /// </summary>
        private static string BuildJsonStringArray(IEnumerable<string> items)
        {
            var sb = new StringBuilder();
            sb.Append('[');
            bool first = true;
            foreach (string item in items)
            {
                if (!first) sb.Append(',');
                first = false;
                sb.Append('"');
                sb.Append(EscapeJsonString(item));
                sb.Append('"');
            }
            sb.Append(']');
            return sb.ToString();
        }

        /// <summary>
        /// Parses a JSON string array produced by <see cref="BuildJsonStringArray"/>.
        /// Tolerates extra whitespace but does not handle nested arrays or objects.
        /// Returns an empty list on any parse error.
        /// </summary>
        private static List<string> ParseJsonStringArray(string json)
        {
            var result = new List<string>();
            if (string.IsNullOrWhiteSpace(json)) return result;

            json = json.Trim();
            if (json.Length < 2 || json[0] != '[') return result;

            int i = 1;
            while (i < json.Length)
            {
                // Skip whitespace and commas between elements
                while (i < json.Length && (json[i] == ' ' || json[i] == '\t' ||
                       json[i] == '\r' || json[i] == '\n' || json[i] == ','))
                    i++;

                if (i >= json.Length || json[i] == ']') break;

                if (json[i] != '"') { i++; continue; } // unexpected — skip

                // Read quoted string
                int start = i + 1;
                int end   = start;
                while (end < json.Length)
                {
                    if (json[end] == '\\') { end += 2; continue; }  // skip escaped char
                    if (json[end] == '"')  break;
                    end++;
                }

                if (end < json.Length)
                    result.Add(UnescapeJsonString(json.Substring(start, end - start)));

                i = end + 1;
            }

            return result;
        }

        private static string EscapeJsonString(string s)
        {
            if (s == null) return string.Empty;
            // Windows paths only need backslash and double-quote escaping.
            return s.Replace("\\", "\\\\").Replace("\"", "\\\"");
        }

        private static string UnescapeJsonString(string s)
        {
            if (s == null) return string.Empty;
            // Reverse the two escape sequences produced by EscapeJsonString.
            // Use a placeholder to avoid double-processing.
            return s.Replace("\\\\", "\x00").Replace("\\\"", "\"")
                    .Replace("\x00", "\\");
        }
    }
}
