using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace DocumentLocator.Client
{
    /// <summary>
    /// Client-side bridge to the DocumentLocator Service.
    ///
    /// Handles everything needed to talk to the service from any host application:
    /// service installation (UAC prompt once), starting on demand via SCM,
    /// and querying via the named pipe.
    ///
    /// Uses only .NET 4.8 BCL — no project references, no NuGet packages.
    ///
    ///   ServiceBridge.EnsureInstalled()   — UAC prompt once, first time only
    ///   ServiceBridge.SearchAsync(...)    — query via named pipe, starts service on demand
    ///   ServiceBridge.GetStatusAsync(...) — poll index build state
    /// </summary>
    public static class ServiceBridge
    {
        private const string PipeName   = "DocumentLocator";
        private const string SvcName    = "DocumentLocatorSvc";
        private const string SvcExeName = "DocumentLocator.Service.exe";
        private const string RegKey     = @"SYSTEM\CurrentControlSet\Services\DocumentLocatorSvc";

        private const int ConnectTimeoutMs = 1_500;
        private const int StartupTimeoutMs = 30_000;  // .NET service cold start can take ~5s
        private const int StartupPollMs    = 500;

        // ── Win32 ─────────────────────────────────────────────────────────────────

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr OpenSCManager(string machine, string db, uint access);

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr OpenService(IntPtr scm, string name, uint access);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool StartService(IntPtr svc, uint argc, IntPtr argv);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool CloseServiceHandle(IntPtr h);

        private const uint SC_MANAGER_CONNECT         = 0x0001;
        private const uint SERVICE_START              = 0x0010;
        private const int  ERROR_ACCESS_DENIED           = 5;
        private const int  ERROR_FILE_NOT_FOUND          = 2;
        private const int  ERROR_PATH_NOT_FOUND          = 3;
        private const int  ERROR_SERVICE_ALREADY_RUNNING = 1056;
        private const int  ERROR_SERVICE_DISABLED        = 1058;
        private const int  ERROR_SERVICE_DOES_NOT_EXIST  = 1060;

        /// <summary>Why StartService failed — lets callers show a targeted message.</summary>
        public enum ServiceStartFailure
        {
            /// <summary>Service is not registered with the SCM.</summary>
            NotInstalled,
            /// <summary>Service is registered but its startup type is Disabled.</summary>
            Disabled,
            /// <summary>SCM refused access — likely group policy or security software blocking it.</summary>
            AccessDenied,
            /// <summary>Service is registered but DocumentLocator.Service.exe is missing on disk.</summary>
            ExeMissing,
            /// <summary>Any other SCM failure.</summary>
            Other,
        }

        /// <summary>Thrown by <see cref="StartService"/> with a classified failure reason.</summary>
        public sealed class ServiceStartException : InvalidOperationException
        {
            public ServiceStartFailure Reason { get; }
            public ServiceStartException(ServiceStartFailure reason, string message)
                : base(message) { Reason = reason; }
        }

        // ── Public result types ───────────────────────────────────────────────────

        public sealed class SearchResult
        {
            public string       Status  { get; }   // "ok" | "building" | "error"
            public string       Message { get; }
            public List<string> Paths   { get; }
            /// <summary>
            /// Full match count in the index. Equals Paths.Count when no limit
            /// was requested; may be larger when a limit was applied.
            /// </summary>
            public int          Total   { get; }
            /// <summary>
            /// Path + last-write date pairs from the new "entries" wire format.
            /// Populated when the service returns entries with date data.
            /// Falls back to deriving from Paths (with date = 0) when absent.
            /// </summary>
            public List<PathDateEntry> Entries { get; }

            internal SearchResult(string status, string message, List<string> paths, int total,
                                  List<PathDateEntry> entries)
            {
                Status  = status;
                Message = message;
                Paths   = paths ?? new List<string>();
                Total   = total > 0 ? total : Paths.Count;
                Entries = entries ?? BuildEntriesFromPaths(Paths);
            }

            private static List<PathDateEntry> BuildEntriesFromPaths(List<string> paths)
            {
                var list = new List<PathDateEntry>(paths.Count);
                foreach (var p in paths) list.Add(new PathDateEntry(p, 0));
                return list;
            }
        }

        /// <summary>A file path with its last-write time as Unix milliseconds and optional addin name.</summary>
        public sealed class PathDateEntry
        {
            public string Path      { get; }
            public long   DateMs    { get; }
            /// <summary>Non-empty only for Otzaria addin entry-point files. "תוסף אוצריא: {name}".</summary>
            public string AddinName { get; }
            public PathDateEntry(string path, long dateMs, string addinName = "")
            { Path = path; DateMs = dateMs; AddinName = addinName ?? ""; }
        }

        public sealed class StatusResult
        {
            public string State   { get; }   // "building" | "ready" | "error"
            public string Message { get; }
            public int    Count   { get; }
            public StatusResult(string state, string message, int count)
            { State = state; Message = message; Count = count; }
        }

        // ── Public API ────────────────────────────────────────────────────────────

        /// <summary>
        /// Ensures the service is installed and its registered path matches the
        /// current exe location. Triggers a UAC-elevated --install if needed.
        /// Returns false only if the user explicitly cancels the UAC prompt.
        /// Throws on any other failure.
        /// </summary>
        public static bool EnsureInstalled()
        {
            if (IsInstalledAndCurrent()) return true;

            string exe = ServiceExePath();

            // Launch --install elevated and wait for it to finish.
            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName        = exe,
                Arguments       = "--install",
                Verb            = "runas",
                UseShellExecute = true,
                WindowStyle     = System.Diagnostics.ProcessWindowStyle.Hidden,
            };

            try
            {
                using (var proc = System.Diagnostics.Process.Start(psi))
                {
                    // proc can be null on some Windows versions with UseShellExecute=true.
                    // If we get a handle, wait for the install to actually finish.
                    proc?.WaitForExit(30_000);
                }
            }
            catch (System.ComponentModel.Win32Exception ex)
                when (ex.NativeErrorCode == 1223) // ERROR_CANCELLED — user clicked No
            {
                return false;
            }
            // Any other exception (file not found, access denied, etc.) propagates as-is.

            // Poll until the registry reflects the new installation (up to 10s).
            // --install exits only after SCM registration, but SCM propagation can lag.
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (DateTime.UtcNow < deadline)
            {
                if (IsInstalledAndCurrent()) return true;
                Thread.Sleep(300);
            }

            // Last chance check with a diagnostic message if it still isn't there.
            if (!IsInstalled())
                throw new InvalidOperationException(
                    "Service installation appeared to succeed (--install exited) but the " +
                    "registry key is still absent. Check Event Viewer for errors from the " +
                    "elevated install process.");

            if (!IsInstalledAndCurrent())
                throw new InvalidOperationException(
                    $"Service is registered but its ImagePath does not match the current exe.\n" +
                    $"Expected: {ServiceExePathUnchecked()}\n" +
                    $"Run DocumentLocator.Service.exe --uninstall then retry.");

            return true;
        }

        /// <summary>
        /// Sends a search query to the service over the named pipe.
        /// Starts the service on demand if it is not running (no elevation needed
        /// to start a registered service).
        /// <paramref name="limit"/> caps the paths returned; 0 or int.MaxValue means unlimited.
        /// </summary>
        public static async Task<SearchResult> SearchAsync(
            string query, char? drive, CancellationToken ct, int limit = int.MaxValue)
        {
            string request = BuildRequest(query, drive, limit);

            string response = await TryCallAsync(request, ct).ConfigureAwait(false);
            if (response == null)
            {
                StartServiceViaSCM();
                await WaitForPipeAsync(ct).ConfigureAwait(false);
                response = await TryCallAsync(request, ct).ConfigureAwait(false);
                if (response == null)
                    throw new InvalidOperationException(
                        "DocumentLocator Service did not respond after start.");
            }

            return ParseSearchResponse(response);
        }

        /// <summary>
        /// Sends a reindex request to the service, telling it to wipe its index and
        /// do a full MFT rebuild from scratch. Starts the service if not running.
        /// Returns null if the pipe call succeeds (acknowledgement from service),
        /// or throws on connection failure.
        /// </summary>
        public static async Task ReindexAsync(CancellationToken ct)
        {
            string response = await TryCallAsync(ReindexRequest, ct).ConfigureAwait(false);
            if (response == null)
            {
                StartServiceViaSCM();
                await WaitForPipeAsync(ct).ConfigureAwait(false);
                await TryCallAsync(ReindexRequest, ct).ConfigureAwait(false);
            }
        }

        private const string ReindexRequest = "{\"type\":\"reindex\"}";

        // ── Excluded folders ──────────────────────────────────────────────────────

        /// <summary>
        /// Reads the current excluded folders list from the service (which loads it
        /// from excluded_folders.json next to its index).
        /// Starts the service if not running.
        /// Returns an empty list on failure.
        /// </summary>
        public static async Task<List<string>> GetExcludedFoldersAsync(CancellationToken ct)
        {
            string response = await TryCallAsync(GetExcludedFoldersRequest, ct).ConfigureAwait(false);
            if (response == null)
            {
                StartServiceViaSCM();
                await WaitForPipeAsync(ct).ConfigureAwait(false);
                response = await TryCallAsync(GetExcludedFoldersRequest, ct).ConfigureAwait(false);
            }
            if (response == null) return new List<string>();
            return ReadFoldersField(response);
        }

        private const string GetExcludedFoldersRequest = "{\"type\":\"getExcludedFolders\"}";

        /// <summary>
        /// Saves a new excluded folders list to the service (persisted to
        /// excluded_folders.json next to the index).
        /// Starts the service if not running.
        /// Throws on connection failure.
        /// </summary>
        public static async Task SetExcludedFoldersAsync(
            List<string> folders, CancellationToken ct)
        {
            string request = BuildSetExcludedFoldersRequest(folders);
            string response = await TryCallAsync(request, ct).ConfigureAwait(false);
            if (response == null)
            {
                StartServiceViaSCM();
                await WaitForPipeAsync(ct).ConfigureAwait(false);
                await TryCallAsync(request, ct).ConfigureAwait(false);
            }
        }

        private static string BuildSetExcludedFoldersRequest(List<string> folders)
        {
            var sb = new StringBuilder();
            sb.Append("{\"type\":\"setExcludedFolders\",\"folders\":[");
            for (int i = 0; i < folders.Count; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append('"').Append(Esc(folders[i])).Append('"');
            }
            sb.Append("]}");
            return sb.ToString();
        }

        private static List<string> ReadFoldersField(string json)
        {
            var result = new List<string>();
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
                    int s = i + 1, e = s;
                    while (e < json.Length)
                    {
                        if (json[e] == '\\') { e += 2; continue; }
                        if (json[e] == '"')  break;
                        e++;
                    }
                    result.Add(Unesc(json.Substring(s, e - s)));
                    i = e + 1;
                }
                else { i++; }
            }
            return result;
        }

        /// <summary>
        /// Asks the service for its current index state without running a search.
        /// Starts the service if not running. Returns null if it can't connect.
        /// </summary>
        public static async Task<StatusResult> GetStatusAsync(CancellationToken ct)
        {
            string response = await TryCallAsync(StatusRequest, ct).ConfigureAwait(false);
            if (response == null)
            {
                StartServiceViaSCM();
                await WaitForPipeAsync(ct).ConfigureAwait(false);
                response = await TryCallAsync(StatusRequest, ct).ConfigureAwait(false);
            }
            if (response == null) return null;

            string state   = StringField(response, "state");
            string message = StringField(response, "message");
            int    count   = IntField(response, "count");
            return new StatusResult(state, message, count);
        }

        // ── Install check ─────────────────────────────────────────────────────────

        public static bool IsInstalled()
        {
            using (var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(RegKey))
                return key != null;
        }

        /// <summary>
        /// Returns true only when the service is registered AND its ImagePath
        /// points to the exe that lives alongside this assembly.
        /// A stale registration (e.g. after a clean build moved the exe) counts
        /// as not properly installed so EnsureInstalled will reinstall.
        /// </summary>
        private static bool IsInstalledAndCurrent()
        {
            using (var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(RegKey))
            {
                if (key == null) return false;
                string imagePath = (key.GetValue("ImagePath") as string ?? "").Trim('"');
                string expected  = ServiceExePathUnchecked();
                return string.Equals(imagePath, expected, StringComparison.OrdinalIgnoreCase)
                    && File.Exists(imagePath);
            }
        }

        /// <summary>
        /// If the service is running a binary older than the exe on disk (i.e. a
        /// rebuild happened), sends a shutdown message over the pipe so the fresh
        /// binary is used on the next start. No elevation required.
        /// </summary>
        public static void StopIfStale()
        {
            try
            {
                string exeOnDisk = ServiceExePathUnchecked();
                if (!File.Exists(exeOnDisk)) return;

                DateTime diskTime = File.GetLastWriteTimeUtc(exeOnDisk);
                bool stale = false;
                foreach (var p in System.Diagnostics.Process.GetProcessesByName("DocumentLocator.Service"))
                {
                    try   { if (p.StartTime.ToUniversalTime() < diskTime) stale = true; }
                    catch { }
                    finally { p.Dispose(); }
                }

                if (!stale) return;

                // Send shutdown over the pipe — authenticated users can always connect.
                using (var pipe = new System.IO.Pipes.NamedPipeClientStream(
                    ".", PipeName, System.IO.Pipes.PipeDirection.InOut))
                {
                    pipe.Connect(1_500);
                    WriteFrameSync(pipe, ShutdownRequest);
                    ReadFrameSync(pipe); // wait for ack before returning
                }
                Thread.Sleep(500); // let the service finish stopping
            }
            catch { /* non-critical — service may not be running */ }
        }

        private const string ShutdownRequest = "{\"type\":\"shutdown\"}";

        /// <summary>Returns the expected service exe path without checking existence.</summary>
        private static string ServiceExePathUnchecked()
        {
            string dir = Path.GetDirectoryName(
                System.Reflection.Assembly.GetExecutingAssembly().Location) ?? ".";
            return Path.Combine(dir, SvcExeName);
        }

        private static string ServiceExePath()
        {
            string path = ServiceExePathUnchecked();
            if (!File.Exists(path))
                throw new FileNotFoundException(
                    $"{SvcExeName} not found in '{Path.GetDirectoryName(path)}'. " +
                    "Deploy DocumentLocator.Service.exe alongside this application.", path);
            return path;
        }

        // ── SCM start (no elevation needed) ──────────────────────────────────────

        public static void StartService()
        {
            IntPtr scm = OpenSCManager(null, null, SC_MANAGER_CONNECT);
            if (scm == IntPtr.Zero)
            {
                int scmError = Marshal.GetLastWin32Error();
                throw new ServiceStartException(
                    scmError == ERROR_ACCESS_DENIED
                        ? ServiceStartFailure.AccessDenied
                        : ServiceStartFailure.Other,
                    $"Cannot connect to the Service Control Manager (error {scmError}).");
            }
            try
            {
                IntPtr svc = OpenService(scm, SvcName, SERVICE_START);
                if (svc == IntPtr.Zero)
                {
                    int openError = Marshal.GetLastWin32Error();
                    if (openError == ERROR_ACCESS_DENIED)
                        throw new ServiceStartException(ServiceStartFailure.AccessDenied,
                            "Access to the DocumentLocator Service was denied (error 5).");
                    throw new ServiceStartException(
                        openError == ERROR_SERVICE_DOES_NOT_EXIST
                            ? ServiceStartFailure.NotInstalled
                            : ServiceStartFailure.Other,
                        "DocumentLocator Service is not installed.\n\n" +
                        "Place DocumentLocator.Service.exe in the same folder as this app " +
                        "and restart — it will prompt for elevation automatically.");
                }
                try
                {
                    bool ok = StartService(svc, 0, IntPtr.Zero);
                    if (!ok)
                    {
                        int startError = Marshal.GetLastWin32Error();
                        switch (startError)
                        {
                            case ERROR_SERVICE_ALREADY_RUNNING:
                                break; // fine — nothing to do
                            case ERROR_SERVICE_DISABLED:
                                throw new ServiceStartException(ServiceStartFailure.Disabled,
                                    "DocumentLocator Service is disabled (error 1058). " +
                                    "Set its startup type to Manual or Automatic in services.msc.");
                            case ERROR_ACCESS_DENIED:
                                throw new ServiceStartException(ServiceStartFailure.AccessDenied,
                                    "Starting the DocumentLocator Service was denied (error 5).");
                            case ERROR_FILE_NOT_FOUND:
                            case ERROR_PATH_NOT_FOUND:
                                throw new ServiceStartException(ServiceStartFailure.ExeMissing,
                                    "DocumentLocator.Service.exe is registered but missing on disk " +
                                    $"(error {startError}). Reinstall the service.");
                            default:
                                throw new ServiceStartException(ServiceStartFailure.Other,
                                    $"StartService failed (error {startError}).");
                        }
                    }
                }
                finally { CloseServiceHandle(svc); }
            }
            finally { CloseServiceHandle(scm); }
        }

        private static void StartServiceViaSCM() => StartService();

        // ── Pipe helpers ──────────────────────────────────────────────────────────

        private static async Task<string> TryCallAsync(string request, CancellationToken ct)
        {
            try   { return await CallAsync(request, ConnectTimeoutMs, ct).ConfigureAwait(false); }
            catch (TimeoutException)           { return null; }
            catch (System.IO.IOException)      { return null; } // pipe not yet available
        }

        private static async Task WaitForPipeAsync(CancellationToken ct)
        {
            int elapsed = 0;
            while (elapsed < StartupTimeoutMs)
            {
                ct.ThrowIfCancellationRequested();
                await Task.Delay(StartupPollMs, ct).ConfigureAwait(false);
                elapsed += StartupPollMs;
                try
                {
                    await Task.Run(() =>
                    {
                        using (var p = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut))
                            p.Connect(300);
                    }, ct).ConfigureAwait(false);
                    return;
                }
                catch { /* not ready yet */ }
            }
            throw new TimeoutException("Service did not start in time.");
        }

        private static async Task<string> CallAsync(
            string request, int timeoutMs, CancellationToken ct)
        {
            // Use a synchronous (non-overlapped) pipe handle so Read/Write work
            // correctly without PipeOptions.Asynchronous.  The async appearance is
            // achieved by running the whole blocking call on a thread-pool thread via
            // Task.Run — the UI thread stays free and the pipe I/O is never mixed.
            return await Task.Run(() =>
            {
                using (var pipe = new NamedPipeClientStream(
                    ".", PipeName, PipeDirection.InOut))
                {
                    pipe.Connect(timeoutMs);
                    WriteFrameSync(pipe, request);
                    return ReadFrameSync(pipe);
                }
            }, ct).ConfigureAwait(false);
        }

        // ── Frame I/O (synchronous, matches PipeProtocol on the service side) ────

        private static void WriteFrameSync(Stream s, string text)
        {
            byte[] body = Encoding.UTF8.GetBytes(text);
            byte[] len  = BitConverter.GetBytes(body.Length);
            s.Write(len,  0, len.Length);
            s.Write(body, 0, body.Length);
            s.Flush();
        }

        private static string ReadFrameSync(Stream s)
        {
            byte[] lb = ReadExactSync(s, 4);
            if (lb == null) return null;
            int len = BitConverter.ToInt32(lb, 0);
            if (len <= 0 || len > 64 * 1024 * 1024)
                throw new InvalidDataException($"Bad frame length: {len}");
            byte[] body = ReadExactSync(s, len);
            return body == null ? null : Encoding.UTF8.GetString(body);
        }

        private static byte[] ReadExactSync(Stream s, int count)
        {
            byte[] buf  = new byte[count];
            int    read = 0;
            while (read < count)
            {
                int n = s.Read(buf, read, count - read);
                if (n == 0) return null;
                read += n;
            }
            return buf;
        }

        // ── Minimal JSON ──────────────────────────────────────────────────────────

        private const string StatusRequest = "{\"type\":\"status\"}";

        private static string BuildRequest(string query, char? drive, int limit = 0)
        {
            string q = Esc(query);
            var sb = new StringBuilder();
            sb.Append("{\"q\":\"").Append(q).Append('"');
            if (drive.HasValue)
                sb.Append(",\"drive\":\"").Append(char.ToUpper(drive.Value)).Append('"');
            if (limit > 0 && limit != int.MaxValue)
                sb.Append(",\"limit\":").Append(limit);
            sb.Append('}');
            return sb.ToString();
        }

        private static SearchResult ParseSearchResponse(string json)
        {
            string status  = StringField(json, "status");
            string message = StringField(json, "message");
            int    total   = IntField(json, "total");
            var    paths   = new List<string>();
            List<PathDateEntry> entries = null;

            // Try new "entries" format first
            int arrStart = json.IndexOf("\"entries\":[", StringComparison.Ordinal);
            if (arrStart >= 0)
            {
                entries = new List<PathDateEntry>();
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
                        string path = StringField(obj, "path");
                        long   date = LongField(obj, "date");
                        string addinName = StringField(obj, "addin_name") ?? "";
                        if (path != null)
                        {
                            entries.Add(new PathDateEntry(path, date, addinName));
                            paths.Add(path);
                        }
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
                            int s = i + 1, e = json.IndexOf('"', s);
                            if (e < 0) break;
                            paths.Add(Unesc(json.Substring(s, e - s)));
                            i = e + 1;
                        }
                        else i++;
                    }
                }
            }

            return new SearchResult(status, message, paths, total, entries);
        }

        private static string StringField(string json, string key)
        {
            string k = $"\"{key}\":\"";
            int i = json.IndexOf(k, StringComparison.Ordinal);
            if (i < 0) return null;
            int s = i + k.Length, e = s;
            while (e < json.Length)
            {
                if (json[e] == '\\') { e += 2; continue; }
                if (json[e] == '"')  break;
                e++;
            }
            return Unesc(json.Substring(s, e - s));
        }

        private static int IntField(string json, string key)
        {
            string k = $"\"{key}\":";
            int i = json.IndexOf(k, StringComparison.Ordinal);
            if (i < 0) return 0;
            int s = i + k.Length, e = s;
            while (e < json.Length && (char.IsDigit(json[e]) || json[e] == '-')) e++;
            return int.TryParse(json.Substring(s, e - s), out int v) ? v : 0;
        }

        private static long LongField(string json, string key)
        {
            string k = $"\"{key}\":";
            int i = json.IndexOf(k, StringComparison.Ordinal);
            if (i < 0) return 0L;
            int s = i + k.Length, e = s;
            while (e < json.Length && (char.IsDigit(json[e]) || json[e] == '-')) e++;
            return long.TryParse(json.Substring(s, e - s), out long v) ? v : 0L;
        }

        private static string Esc(string s) => s == null ? "" :
            s.Replace("\\", "\\\\").Replace("\"", "\\\"")
             .Replace("\r", "\\r").Replace("\n", "\\n");

        private static string Unesc(string s) => s == null ? "" :
            s.Replace("\\\\", "\x00").Replace("\\\"", "\"")
             .Replace("\\r", "\r").Replace("\\n", "\n")
             .Replace("\x00", "\\");
    }
}
