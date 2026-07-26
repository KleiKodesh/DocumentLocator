using System;
using System.IO;
using System.Text;

namespace DocumentLocator
{
    /// <summary>
    /// Wire protocol for the named-pipe IPC between the service and any client.
    ///
    /// Every message is a UTF-8 length-prefixed frame:
    ///   [4-byte little-endian int32 length][UTF-8 payload bytes]
    ///
    /// Search request  (client → service):
    ///   {"q":"search term","drive":"C","limit":100}
    ///   drive and limit are optional; omitting limit returns all matches.
    ///
    /// Search response (service → client):
    ///   {"status":"ok","total":4231,"count":100,"paths":["c:\\..."]}
    ///   total = full match count; count = paths actually returned (≤ total).
    ///   or {"status":"building","message":"Crawling C:…"}
    ///   or {"status":"error","message":"..."}
    /// </summary>
    public static class PipeProtocol
    {
        public const string PipeName = "DocumentLocator";

        // ── Frame I/O ─────────────────────────────────────────────────────────────

        public static void WriteFrame(Stream stream, string text)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(text);
            byte[] len   = BitConverter.GetBytes(bytes.Length);
            stream.Write(len, 0, 4);
            stream.Write(bytes, 0, bytes.Length);
            stream.Flush();
        }

        public static string ReadFrame(Stream stream)
        {
            byte[] lenBuf = ReadExact(stream, 4);
            if (lenBuf == null) return null;

            int length = BitConverter.ToInt32(lenBuf, 0);
            if (length <= 0 || length > 64 * 1024 * 1024)
                throw new InvalidDataException($"Bad frame length: {length}");

            byte[] payload = ReadExact(stream, length);
            if (payload == null) return null;
            return Encoding.UTF8.GetString(payload);
        }

        private static byte[] ReadExact(Stream s, int count)
        {
            byte[] buf = new byte[count];
            int read = 0;
            while (read < count)
            {
                int n = s.Read(buf, read, count - read);
                if (n == 0) return null;
                read += n;
            }
            return buf;
        }

        // ── JSON helpers ──────────────────────────────────────────────────────────

        // ── Status request/response ───────────────────────────────────────────────
        // A client sends {"type":"status"} to get the current index state without
        // performing a search. The service responds with:
        //   {"type":"status","state":"building","message":"Crawling C:… 120,000 entries","count":0}
        //   {"type":"status","state":"ready","message":"Ready","count":45231}
        //   {"type":"status","state":"error","message":"Build error: ...","count":0}

        public static readonly string StatusRequest   = "{\"type\":\"status\"}";
        public static readonly string ShutdownRequest = "{\"type\":\"shutdown\"}";
        public static readonly string ReindexRequest  = "{\"type\":\"reindex\"}";

        public static bool IsStatusRequest(string json)
            => json != null && json.IndexOf("\"type\":\"status\"", StringComparison.Ordinal) >= 0;

        public static bool IsShutdownRequest(string json)
            => json != null && json.IndexOf("\"type\":\"shutdown\"", StringComparison.Ordinal) >= 0;

        public static bool IsReindexRequest(string json)
            => json != null && json.IndexOf("\"type\":\"reindex\"", StringComparison.Ordinal) >= 0;

        // ── Excluded folders request/response ─────────────────────────────────────
        // getExcludedFolders request (client → service):
        //   {"type":"getExcludedFolders"}
        // getExcludedFolders response (service → client):
        //   {"type":"getExcludedFolders","folders":["C:\\foo","D:\\bar"]}
        //
        // setExcludedFolders request (client → service):
        //   {"type":"setExcludedFolders","folders":["C:\\foo","D:\\bar"]}
        // setExcludedFolders response (service → client):
        //   {"type":"setExcludedFolders","status":"ok"}
        //   or {"type":"setExcludedFolders","status":"error","message":"..."}

        public static readonly string GetExcludedFoldersRequest = "{\"type\":\"getExcludedFolders\"}";

        public static bool IsGetExcludedFoldersRequest(string json)
            => json != null && json.IndexOf("\"type\":\"getExcludedFolders\"", StringComparison.Ordinal) >= 0;

        public static bool IsSetExcludedFoldersRequest(string json)
            => json != null && json.IndexOf("\"type\":\"setExcludedFolders\"", StringComparison.Ordinal) >= 0;

        public static string MakeGetExcludedFoldersResponse(System.Collections.Generic.List<string> folders)
        {
            var sb = new System.Text.StringBuilder();
            sb.Append("{\"type\":\"getExcludedFolders\",\"folders\":[");
            for (int i = 0; i < folders.Count; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append('"').Append(Escape(folders[i])).Append('"');
            }
            sb.Append("]}");
            return sb.ToString();
        }

        public static string MakeSetExcludedFoldersRequest(System.Collections.Generic.List<string> folders)
        {
            var sb = new System.Text.StringBuilder();
            sb.Append("{\"type\":\"setExcludedFolders\",\"folders\":[");
            for (int i = 0; i < folders.Count; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append('"').Append(Escape(folders[i])).Append('"');
            }
            sb.Append("]}");
            return sb.ToString();
        }

        /// <summary>
        /// Parses a JSON array field named "folders" from any pipe message.
        /// Returns an empty list if the field is absent or the array is empty.
        /// </summary>
        public static System.Collections.Generic.List<string> ReadFoldersField(string json)
        {
            var result = new System.Collections.Generic.List<string>();
            int arrStart = json.IndexOf("\"folders\":[", StringComparison.Ordinal);
            if (arrStart < 0) return result;

            int i = arrStart + 11;
            while (i < json.Length)
            {
                while (i < json.Length && (json[i] == ',' || json[i] == ' ' ||
                       json[i] == '\t' || json[i] == '\r' || json[i] == '\n')) i++;
                if (i >= json.Length || json[i] == ']') break;
                if (json[i] == '"')
                {
                    int start = i + 1;
                    int end   = start;
                    while (end < json.Length)
                    {
                        if (json[end] == '\\') { end += 2; continue; }
                        if (json[end] == '"')  break;
                        end++;
                    }
                    result.Add(Unescape(json.Substring(start, end - start)));
                    i = end + 1;
                }
                else { i++; }
            }
            return result;
        }

        public static string MakeStatusResponse(string state, string message, int count)
            => $"{{\"type\":\"status\",\"state\":\"{Escape(state)}\",\"message\":\"{Escape(message)}\",\"count\":{count}}}";

        public static (string state, string message, int count) ParseStatusResponse(string json)
        {
            string state   = ReadStringField(json, "state");
            string message = ReadStringField(json, "message");
            int    count   = ReadIntField(json, "count");
            return (state, message, count);
        }

        /// <summary>
        /// Builds a search request frame.
        /// <paramref name="limit"/> of 0 or <see cref="int.MaxValue"/> means unlimited
        /// and is omitted from the wire — the service will return all matches.
        /// </summary>
        public static string MakeSearchRequest(string query, char? drive, int limit = 0)
        {
            string q = Escape(query);
            var sb = new StringBuilder();
            sb.Append("{\"q\":\"").Append(q).Append('"');
            if (drive.HasValue)
                sb.Append(",\"drive\":\"").Append(char.ToUpper(drive.Value)).Append('"');
            if (limit > 0 && limit != int.MaxValue)
                sb.Append(",\"limit\":").Append(limit);
            sb.Append('}');
            return sb.ToString();
        }

        public static (string q, char? drive, int limit) ParseSearchRequest(string json)
        {
            string q    = ReadStringField(json, "q");
            string dStr = ReadStringField(json, "drive");
            char?  drive = (dStr != null && dStr.Length == 1)
                ? char.ToUpper(dStr[0]) : (char?)null;
            int limit = ReadIntField(json, "limit");
            return (q, drive, limit);
        }

        public static string MakeBuildingResponse(string message)
            => $"{{\"status\":\"building\",\"message\":\"{Escape(message)}\"}}";

        public static string MakeErrorResponse(string message)
            => $"{{\"status\":\"error\",\"message\":\"{Escape(message)}\"}}";

        /// <summary>
        /// Backward-compatible overload that accepts plain path strings (no date).
        /// Used only by callers that have not been updated to PathEntry yet.
        /// </summary>
        public static string MakeSearchResponse(System.Collections.Generic.List<string> paths,
                                                int total = -1)
        {
            int reportedTotal = total >= 0 ? total : paths.Count;
            var sb = new StringBuilder();
            sb.Append("{\"status\":\"ok\",\"total\":").Append(reportedTotal)
              .Append(",\"count\":").Append(paths.Count)
              .Append(",\"entries\":[");
            for (int i = 0; i < paths.Count; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append("{\"path\":\"").Append(Escape(paths[i])).Append("\",\"date\":0}");
            }
            sb.Append("]}");
            return sb.ToString();
        }

        /// <summary>
        /// Primary overload — serialises path+date entries from PathIndex.Search().
        /// Emits an "entries" array: [{"path":"c:\\...","date":1720000000000,"addin_name":"..."}, ...]
        /// addin_name is omitted from the object when empty.
        /// </summary>
        public static string MakeSearchResponse(System.Collections.Generic.List<PathEntry> entries,
                                                int total = -1)
        {
            int reportedTotal = total >= 0 ? total : entries.Count;
            var sb = new StringBuilder();
            sb.Append("{\"status\":\"ok\",\"total\":").Append(reportedTotal)
              .Append(",\"count\":").Append(entries.Count)
              .Append(",\"entries\":[");
            for (int i = 0; i < entries.Count; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append("{\"path\":\"").Append(Escape(entries[i].Path))
                  .Append("\",\"date\":").Append(entries[i].DateMs);
                if (!string.IsNullOrEmpty(entries[i].AddinName))
                    sb.Append(",\"addin_name\":\"").Append(Escape(entries[i].AddinName)).Append('"');
                sb.Append('}');
            }
            sb.Append("]}");
            return sb.ToString();
        }

        public static (string status, string message, int total, int count,
                        System.Collections.Generic.List<string> paths)
            ParseSearchResponse(string json)
        {
            string status  = ReadStringField(json, "status");
            string message = ReadStringField(json, "message");
            int    total   = ReadIntField(json, "total");
            int    count   = ReadIntField(json, "count");
            var    paths   = new System.Collections.Generic.List<string>();

            // Try the new "entries" format first; fall back to legacy "paths" array.
            int arrStart = json.IndexOf("\"entries\":[", StringComparison.Ordinal);
            if (arrStart >= 0)
            {
                // entries: [{"path":"c:\\...","date":1720000000000}, ...]
                int i = arrStart + 11;
                while (i < json.Length)
                {
                    while (i < json.Length && (json[i] == ',' || json[i] == ' ' ||
                           json[i] == '\t' || json[i] == '\r' || json[i] == '\n')) i++;
                    if (i >= json.Length || json[i] == ']') break;
                    if (json[i] == '{')
                    {
                        int objEnd = json.IndexOf('}', i);
                        if (objEnd < 0) break;
                        string obj = json.Substring(i, objEnd - i + 1);
                        string path = ReadStringField(obj, "path");
                        if (path != null) paths.Add(path);
                        i = objEnd + 1;
                    }
                    else { i++; }
                }
            }
            else
            {
                // Legacy "paths" array
                arrStart = json.IndexOf("\"paths\":[", StringComparison.Ordinal);
                if (arrStart >= 0)
                {
                    int i = arrStart + 9;
                    while (i < json.Length)
                    {
                        while (i < json.Length && (json[i] == ',' || json[i] == ' ')) i++;
                        if (i >= json.Length || json[i] == ']') break;
                        if (json[i] == '"')
                        {
                            int start = i + 1;
                            int end   = json.IndexOf('"', start);
                            if (end < 0) break;
                            paths.Add(Unescape(json.Substring(start, end - start)));
                            i = end + 1;
                        }
                        else { i++; }
                    }
                }
            }

            // Back-compat: old responses only had "count", not "total"
            if (total == 0 && count == 0) total = paths.Count;
            if (total == 0 && paths.Count > 0) total = paths.Count;

            return (status, message, total, count, paths);
        }

        /// <summary>
        /// Parses the new "entries" array from a search response, returning path+date pairs.
        /// Falls back to the legacy "paths" array (date = 0) if "entries" is absent.
        /// </summary>
        public static System.Collections.Generic.List<PathEntry> ParseSearchEntries(string json)
        {
            var result = new System.Collections.Generic.List<PathEntry>();

            int arrStart = json.IndexOf("\"entries\":[", StringComparison.Ordinal);
            if (arrStart >= 0)
            {
                int i = arrStart + 11;
                while (i < json.Length)
                {
                    while (i < json.Length && (json[i] == ',' || json[i] == ' ' ||
                           json[i] == '\t' || json[i] == '\r' || json[i] == '\n')) i++;
                    if (i >= json.Length || json[i] == ']') break;
                    if (json[i] == '{')
                    {
                        int objEnd = json.IndexOf('}', i);
                        if (objEnd < 0) break;
                        string obj  = json.Substring(i, objEnd - i + 1);
                        string path = ReadStringField(obj, "path");
                        // date is a bare integer field — use ReadLongField helper
                        string date = ReadRawNumberField(obj, "date");
                        string addinName = ReadStringField(obj, "addin_name") ?? "";
                        if (path != null) result.Add(new PathEntry(path, date ?? "0", addinName));
                        i = objEnd + 1;
                    }
                    else { i++; }
                }
                return result;
            }

            // Legacy "paths" fallback
            arrStart = json.IndexOf("\"paths\":[", StringComparison.Ordinal);
            if (arrStart >= 0)
            {
                int i = arrStart + 9;
                while (i < json.Length)
                {
                    while (i < json.Length && (json[i] == ',' || json[i] == ' ')) i++;
                    if (i >= json.Length || json[i] == ']') break;
                    if (json[i] == '"')
                    {
                        int start = i + 1;
                        int end   = json.IndexOf('"', start);
                        if (end < 0) break;
                        result.Add(new PathEntry(Unescape(json.Substring(start, end - start)), "0"));
                        i = end + 1;
                    }
                    else { i++; }
                }
            }
            return result;
        }

        private static string ReadRawNumberField(string json, string field)
        {
            string key = $"\"{field}\":";
            int i = json.IndexOf(key, StringComparison.Ordinal);
            if (i < 0) return null;
            int start = i + key.Length;
            int end   = start;
            while (end < json.Length && (char.IsDigit(json[end]) || json[end] == '-')) end++;
            return start < end ? json.Substring(start, end - start) : null;
        }

        // ── String escaping ───────────────────────────────────────────────────────

        private static string Escape(string s)
        {
            if (s == null) return string.Empty;
            return s.Replace("\\", "\\\\").Replace("\"", "\\\"")
                    .Replace("\r", "\\r").Replace("\n", "\\n");
        }

        private static string Unescape(string s)
        {
            if (s == null) return string.Empty;
            return s.Replace("\\\\", "\x00").Replace("\\\"", "\"")
                    .Replace("\\r", "\r").Replace("\\n", "\n")
                    .Replace("\x00", "\\");
        }

        private static string ReadStringField(string json, string field)
        {
            string key = $"\"{field}\":\"";
            int i = json.IndexOf(key, StringComparison.Ordinal);
            if (i < 0) return null;
            int start = i + key.Length;
            int end   = start;
            while (end < json.Length)
            {
                if (json[end] == '\\') { end += 2; continue; }
                if (json[end] == '"')  break;
                end++;
            }
            return Unescape(json.Substring(start, end - start));
        }

        private static int ReadIntField(string json, string field)
        {
            string key = $"\"{field}\":";
            int i = json.IndexOf(key, StringComparison.Ordinal);
            if (i < 0) return 0;
            int start = i + key.Length;
            int end   = start;
            while (end < json.Length && (char.IsDigit(json[end]) || json[end] == '-')) end++;
            return int.TryParse(json.Substring(start, end - start), out int v) ? v : 0;
        }
    }
}
