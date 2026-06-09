using System;
using System.Collections.Generic;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace DocumentLocator
{
    /// <summary>
    /// Client for the DocumentLocator named-pipe service.
    ///
    /// Starts the service on demand if it is not running — no elevation needed,
    /// any authenticated user can start a registered service via the SCM.
    /// </summary>
    public static class PipeClient
    {
        private const int ConnectTimeoutMs  = 1_500;
        private const int StartupPollMs     = 200;
        private const int StartupTimeoutMs  = 15_000;

        // ── Win32 SCM ─────────────────────────────────────────────────────────────

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr OpenSCManager(
            string lpMachineName, string lpDatabaseName, uint dwDesiredAccess);

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr OpenService(
            IntPtr hSCManager, string lpServiceName, uint dwDesiredAccess);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool StartService(
            IntPtr hService, uint dwNumServiceArgs, IntPtr lpServiceArgVectors);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool CloseServiceHandle(IntPtr hSCObject);

        private const uint SC_MANAGER_CONNECT         = 0x0001;
        private const uint SERVICE_START              = 0x0010;
        private const int  ERROR_SERVICE_ALREADY_RUNNING = 1056;
        private const string SvcName                  = "DocumentLocatorSvc";

        // ── Public result type ────────────────────────────────────────────────────

        public sealed class Result
        {
            public string       Status  { get; }
            public string       Message { get; }
            public List<string> Paths   { get; }
            /// <summary>Full match count in the index. May exceed Paths.Count when a limit was applied.</summary>
            public int          Total   { get; }

            private Result(string status, string message, List<string> paths, int total)
            {
                Status  = status;
                Message = message;
                Paths   = paths ?? new List<string>();
                Total   = total > 0 ? total : Paths.Count;
            }

            public static Result Ok(List<string> paths, int total)
                => new Result("ok", null, paths, total);
            public static Result Building(string message)
                => new Result("building", message, null, 0);
            public static Result Error(string message)
                => new Result("error", message, null, 0);
        }

        // ── Public API ────────────────────────────────────────────────────────────

        /// <summary>
        /// Sends a search query to the service, starting it on demand if needed.
        /// <paramref name="limit"/> caps the paths returned; defaults to unlimited.
        /// </summary>
        public static async Task<Result> SearchAsync(
            string query, char? drive, CancellationToken ct, int limit = 0)
        {
            string request = PipeProtocol.MakeSearchRequest(query, drive, limit);

            // First attempt — service may already be running
            string response = await TryCallAsync(request, ct).ConfigureAwait(false);

            if (response == null)
            {
                // Not running — start via SCM (no elevation needed to start a
                // registered service) then wait for the pipe to appear
                EnsureServiceStarted();
                await WaitForPipeAsync(ct).ConfigureAwait(false);

                response = await TryCallAsync(request, ct).ConfigureAwait(false);
                if (response == null)
                    throw new InvalidOperationException(
                        "DocumentLocator Service did not respond after start.");
            }

            var (status, message, total, count, paths) = PipeProtocol.ParseSearchResponse(response);
            switch (status)
            {
                case "ok":       return Result.Ok(paths, total);
                case "building": return Result.Building(message);
                default:         return Result.Error(message ?? "Unknown error");
            }
        }

        /// <summary>
        /// Queries the service for its current index state without performing a search.
        /// Use this on startup to show build progress to the user.
        /// Returns null if the service is not running.
        /// </summary>
        public static async Task<(string state, string message, int count)?>
            GetStatusAsync(CancellationToken ct)
        {
            string response = await TryCallAsync(
                PipeProtocol.StatusRequest, ct).ConfigureAwait(false);
            if (response == null) return null;
            return PipeProtocol.ParseStatusResponse(response);
        }

        // ── SCM start ─────────────────────────────────────────────────────────────

        private static void EnsureServiceStarted()
        {
            IntPtr scm = OpenSCManager(null, null, SC_MANAGER_CONNECT);
            if (scm == IntPtr.Zero)
                throw new InvalidOperationException(
                    $"Cannot connect to SCM (error {Marshal.GetLastWin32Error()}). " +
                    "Is DocumentLocator Service installed?");
            try
            {
                IntPtr svc = OpenService(scm, SvcName, SERVICE_START);
                if (svc == IntPtr.Zero)
                    throw new InvalidOperationException(
                        "DocumentLocator Service is not installed. " +
                        "Call ServiceSetup.EnsureInstalled() at application startup.");
                try
                {
                    bool started = StartService(svc, 0, IntPtr.Zero);
                    if (!started)
                    {
                        int err = Marshal.GetLastWin32Error();
                        if (err != ERROR_SERVICE_ALREADY_RUNNING)
                            throw new InvalidOperationException(
                                $"StartService failed (error {err}).");
                    }
                }
                finally { CloseServiceHandle(svc); }
            }
            finally { CloseServiceHandle(scm); }
        }

        // ── Pipe helpers ──────────────────────────────────────────────────────────

        /// <summary>Tries once; returns null on timeout (pipe not ready).</summary>
        private static async Task<string> TryCallAsync(string request, CancellationToken ct)
        {
            try
            {
                return await CallServiceAsync(request, ConnectTimeoutMs, ct)
                    .ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                return null;
            }
        }

        /// <summary>Polls until the service pipe is accepting connections.</summary>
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
                    using (var pipe = new NamedPipeClientStream(
                        ".", PipeProtocol.PipeName, PipeDirection.InOut))
                    {
                        await pipe.ConnectAsync(300, ct).ConfigureAwait(false);
                        return;
                    }
                }
                catch { /* not ready yet */ }
            }
            throw new TimeoutException(
                "DocumentLocator Service did not start within the expected time.");
        }

        private static async Task<string> CallServiceAsync(
            string request, int timeoutMs, CancellationToken ct)
        {
            using (var pipe = new NamedPipeClientStream(
                ".", PipeProtocol.PipeName,
                PipeDirection.InOut, PipeOptions.Asynchronous))
            {
                var connectTask = pipe.ConnectAsync(timeoutMs, ct);
                if (!connectTask.Wait(timeoutMs + 500, ct))
                    throw new TimeoutException();
                await connectTask.ConfigureAwait(false);

                PipeProtocol.WriteFrame(pipe, request);
                return PipeProtocol.ReadFrame(pipe);
            }
        }
    }
}
