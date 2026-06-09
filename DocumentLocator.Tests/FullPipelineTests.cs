using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Microsoft.Win32;
using DocumentLocator;

namespace DocumentLocator.Tests
{
    /// <summary>
    /// Full end-to-end pipeline test.
    ///
    /// Proves that the demo's exact usage pattern works:
    ///   1. Uninstall any existing service (runas — one-time admin op)
    ///   2. Install fresh via runas  (one-time admin op)
    ///   3. Verify DACL allows non-elevated start
    ///   4. Start the service  ← NON-ELEVATED (this is the key assertion)
    ///   5. Verify pipe opens
    ///   6. Send status request, get valid response
    ///   7. Send a search query, get results back
    ///
    /// Steps 4-7 all run without elevation — exactly as the demo does it.
    /// If any of those steps require elevation the test will fail and say so.
    ///
    /// PREREQUISITE: Run the test process normally (not as Administrator).
    ///               Steps 1-2 fire UAC prompts for the one-time admin work.
    ///               Steps 3-7 must succeed in the non-elevated context.
    /// </summary>
    [TestClass]
    public class FullPipelineTests
    {
        private const string SvcName  = "DocumentLocatorSvc";
        private const string PipeName = "DocumentLocator";
        private const string RegKey   = @"SYSTEM\CurrentControlSet\Services\DocumentLocatorSvc";
        private const string ExeName  = "DocumentLocator.Service.exe";

        private static readonly string ServiceExePath =
            Path.Combine(
                Path.GetDirectoryName(typeof(FullPipelineTests).Assembly.Location),
                ExeName);

        // ── Win32 ─────────────────────────────────────────────────────────────────

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr OpenSCManager(string machine, string db, uint access);

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr OpenService(IntPtr scm, string name, uint access);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool StartService(IntPtr svc, uint argc, IntPtr argv);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool QueryServiceStatus(IntPtr svc, ref SERVICE_STATUS s);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool CloseServiceHandle(IntPtr h);

        [StructLayout(LayoutKind.Sequential)]
        private struct SERVICE_STATUS
        {
            public uint dwServiceType, dwCurrentState, dwControlsAccepted;
            public uint dwWin32ExitCode, dwServiceSpecificExitCode;
            public uint dwCheckPoint, dwWaitHint;
        }

        private const uint SC_MANAGER_CONNECT  = 0x0001;
        private const uint SC_MANAGER_ALL      = 0xF003F;
        private const uint SERVICE_START       = 0x0010;
        private const uint SERVICE_QUERY       = 0x0004;
        private const uint SERVICE_RUNNING     = 0x0004;
        private const int  ERR_ALREADY_RUNNING = 1056;
        private const int  ERR_ACCESS_DENIED   = 5;

        // ─────────────────────────────────────────────────────────────────────────
        // Pipeline — these are ordered. Run them in sequence.
        // ─────────────────────────────────────────────────────────────────────────

        // ── Stage 1: pre-flight ───────────────────────────────────────────────────

        [TestMethod]
        public void Pipeline01_ServiceExeExists()
        {
            Assert.IsTrue(File.Exists(ServiceExePath),
                "[FAIL] Service exe not found: " + ServiceExePath + "\n" +
                "Build DocumentLocator.Service in Debug first.");

            long kb = new FileInfo(ServiceExePath).Length / 1024;
            Console.WriteLine("[PASS] " + ExeName + " — " + kb + " KB");
        }

        [TestMethod]
        public void Pipeline02_ProcessIsNotElevated()
        {
            // The whole point of this suite: steps 4-7 must work non-elevated.
            // If the test runner itself is elevated the test is meaningless.
            bool elevated;
            using (var id = WindowsIdentity.GetCurrent())
                elevated = new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);

            Console.WriteLine(elevated
                ? "[WARN] Test process IS elevated — steps 4-7 will trivially succeed.\n" +
                  "       Re-run without elevation to get a meaningful result."
                : "[PASS] Test process is NOT elevated — non-elevation steps are meaningful.");
            // Not a hard fail — just a warning so the result is interpreted correctly.
        }

        // ── Stage 2: clean slate — uninstall existing service ─────────────────────

        [TestMethod]
        [Timeout(30_000)]
        public void Pipeline03_UninstallViaRunas()
        {
            if (!IsInstalled())
            {
                Console.WriteLine("[SKIP] Service not installed — nothing to uninstall.");
                return;
            }

            // Stop it first if running, otherwise uninstall fails
            StopIfRunning();

            Console.WriteLine("[INFO] Uninstalling via runas --uninstall …");
            RunElevated(ServiceExePath, "--uninstall", waitMs: 10_000);

            // Give SCM a moment to deregister
            Thread.Sleep(1_500);

            Assert.IsFalse(IsInstalled(),
                "[FAIL] Service still shows as installed after --uninstall.\n" +
                "Check Event Viewer for errors from the --uninstall run.");

            Console.WriteLine("[PASS] Service uninstalled.");
        }

        // ── Stage 3: fresh install ────────────────────────────────────────────────

        [TestMethod]
        [Timeout(30_000)]
        public void Pipeline04_InstallViaRunas()
        {
            Assert.IsFalse(IsInstalled(),
                "[PREREQ] Service is still installed — Pipeline03 must run first.");

            Console.WriteLine("[INFO] Installing via runas --install …");
            RunElevated(ServiceExePath, "--install", waitMs: 10_000);

            Thread.Sleep(1_500);

            Assert.IsTrue(IsInstalled(),
                "[FAIL] Service not installed after --install.\n" +
                "Check Event Viewer for errors from the --install run.");

            Console.WriteLine("[PASS] Service installed.");

            // Confirm ImagePath points to the exe we just used
            using (var key = Registry.LocalMachine.OpenSubKey(RegKey))
            {
                string imagePath = key?.GetValue("ImagePath") as string;
                Console.WriteLine("[INFO] Registered ImagePath: " + imagePath);
                Assert.IsTrue(
                    string.Equals(imagePath, ServiceExePath, StringComparison.OrdinalIgnoreCase),
                    "[FAIL] ImagePath is wrong.\n" +
                    "  Expected : " + ServiceExePath + "\n" +
                    "  Actual   : " + imagePath);
            }
        }

        // ── Stage 4: verify DACL grants non-elevated start ────────────────────────

        [TestMethod]
        public void Pipeline05_DaclAllowsNonElevatedStart()
        {
            // The --install command must have called GrantStartToAuthenticatedUsers.
            // We verify by checking the SDDL contains an ACE for AU (Authenticated Users)
            // with RP (start) permission.
            //
            // We do this by actually trying to open the service for START from our
            // non-elevated token — the most direct test possible.
            Assert.IsTrue(IsInstalled(), "[PREREQ] Service not installed.");

            IntPtr scm = OpenSCManager(null, null, SC_MANAGER_CONNECT);
            Assert.AreNotEqual(IntPtr.Zero, scm, "OpenSCManager failed.");
            try
            {
                IntPtr svc = OpenService(scm, SvcName, SERVICE_START | SERVICE_QUERY);
                int err = Marshal.GetLastWin32Error();

                if (svc == IntPtr.Zero && err == ERR_ACCESS_DENIED)
                {
                    Assert.Fail(
                        "[FAIL] Cannot open service for START — Access Denied.\n" +
                        "The --install command did not grant SERVICE_START to Authenticated Users.\n" +
                        "Check ServiceInstaller.GrantStartToAuthenticatedUsers().");
                }

                Assert.AreNotEqual(IntPtr.Zero, svc,
                    "[FAIL] OpenService failed (error " + err + ").");

                CloseServiceHandle(svc);
                Console.WriteLine("[PASS] Non-elevated process can open service for START.");
            }
            finally { CloseServiceHandle(scm); }
        }

        // ── Stage 5: start service without elevation ──────────────────────────────

        [TestMethod]
        [Timeout(20_000)]
        public void Pipeline06_StartServiceNonElevated()
        {
            Assert.IsTrue(IsInstalled(), "[PREREQ] Service not installed.");

            // Stop it first so we get a clean start
            StopIfRunning();

            Console.WriteLine("[INFO] Starting service from non-elevated process …");

            IntPtr scm = OpenSCManager(null, null, SC_MANAGER_CONNECT);
            Assert.AreNotEqual(IntPtr.Zero, scm, "OpenSCManager failed.");
            try
            {
                IntPtr svc = OpenService(scm, SvcName, SERVICE_START | SERVICE_QUERY);
                int openErr = Marshal.GetLastWin32Error();
                if (svc == IntPtr.Zero)
                {
                    if (openErr == ERR_ACCESS_DENIED)
                        Assert.Fail("[FAIL] OpenService denied — DACL still wrong.");
                    Assert.Fail("[FAIL] OpenService error " + openErr);
                }
                try
                {
                    bool ok     = StartService(svc, 0, IntPtr.Zero);
                    int  err    = Marshal.GetLastWin32Error();

                    if (!ok && err != ERR_ALREADY_RUNNING)
                        Assert.Fail("[FAIL] StartService error " + err +
                            "\nCheck Event Viewer > Application for the crash details.");

                    // Poll for RUNNING
                    var status = new SERVICE_STATUS();
                    for (int i = 0; i < 20; i++)
                    {
                        QueryServiceStatus(svc, ref status);
                        Console.WriteLine("[INFO] " + (i + 1) * 500 + "ms — state=" + status.dwCurrentState);
                        if (status.dwCurrentState == SERVICE_RUNNING) break;
                        if (status.dwCurrentState == 1 /* STOPPED */)
                        {
                            Assert.Fail(
                                "[FAIL] Service stopped immediately after start.\n" +
                                "Win32ExitCode=" + status.dwWin32ExitCode + "\n" +
                                "Check Event Viewer > Application for the exception.");
                        }
                        Thread.Sleep(500);
                    }

                    Assert.AreEqual(SERVICE_RUNNING, status.dwCurrentState,
                        "[FAIL] Service did not reach RUNNING within 10s.\n" +
                        "State=" + status.dwCurrentState +
                        " Win32ExitCode=" + status.dwWin32ExitCode);

                    Console.WriteLine("[PASS] Service is RUNNING (started without elevation).");
                }
                finally { CloseServiceHandle(svc); }
            }
            finally { CloseServiceHandle(scm); }
        }

        // ── Stage 6: pipe connectivity ────────────────────────────────────────────

        [TestMethod]
        [Timeout(30_000)]
        public void Pipeline07_PipeOpens()
        {
            // Service should already be running from Pipeline06.
            // But the pipe thread starts immediately — no need to wait for index build.
            bool connected = false;
            for (int i = 0; i < 20; i++)
            {
                try
                {
                    using (var p = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut))
                    {
                        p.Connect(500);
                        connected = true;
                        Console.WriteLine("[PASS] Pipe connected after ~" + i * 500 + "ms");
                    }
                    break;
                }
                catch { Thread.Sleep(500); }
            }

            Assert.IsTrue(connected, "[FAIL] Pipe never opened after 10s.");
        }

        // ── Stage 7: status request ───────────────────────────────────────────────

        [TestMethod]
        [Timeout(10_000)]
        public void Pipeline08_StatusRequestReturnsValidResponse()
        {
            string raw = SendRequest(PipeProtocol.StatusRequest, connectTimeoutMs: 2000);

            Console.WriteLine("[INFO] Raw response: " + raw);
            Assert.IsNotNull(raw, "[FAIL] Service closed pipe without responding.");

            var result = PipeProtocol.ParseStatusResponse(raw);
            Assert.IsNotNull(result.state,
                "[FAIL] Response has no 'state' field — wrong format?\nRaw: " + raw);
            Assert.IsTrue(
                result.state == "building" || result.state == "ready" || result.state == "error",
                "[FAIL] Unknown state '" + result.state + "'");

            Console.WriteLine("[PASS] state=" + result.state + "  message=" + result.message +
                              "  count=" + result.count);
        }

        // ── Stage 8: search query ─────────────────────────────────────────────────

        [TestMethod]
        [Timeout(60_000)]
        public void Pipeline09_SearchQueryReturnsResults()
        {
            // Wait until the index is ready (service builds on first start)
            Console.WriteLine("[INFO] Waiting for index to become ready …");
            string state = null;
            string message = null;
            var sw = Stopwatch.StartNew();

            while (sw.Elapsed.TotalSeconds < 50)
            {
                string raw = SendRequest(PipeProtocol.StatusRequest, connectTimeoutMs: 2000);
                if (raw != null)
                {
                    var status = PipeProtocol.ParseStatusResponse(raw);
                    state   = status.state;
                    message = status.message;
                    Console.WriteLine("[INFO] " + sw.Elapsed.TotalSeconds.ToString("F0") +
                                      "s — state=" + state + "  " + message);

                    if (state == "ready")  break;
                    if (state == "error")
                        Assert.Fail("[FAIL] Index build error: " + message);
                }
                Thread.Sleep(1_000);
            }

            Assert.AreEqual("ready", state,
                "[FAIL] Index not ready after 50s. Last state=" + state + " msg=" + message);

            // Search for "windows" — must exist on any Windows machine
            string searchReq = PipeProtocol.MakeSearchRequest("windows", null);
            string searchRaw = SendRequest(searchReq, connectTimeoutMs: 2000);

            Assert.IsNotNull(searchRaw, "[FAIL] No response to search request.");
            Console.WriteLine("[INFO] Search response (first 300 chars): " +
                              searchRaw.Substring(0, Math.Min(300, searchRaw.Length)));

            var result = PipeProtocol.ParseSearchResponse(searchRaw);
            Assert.AreEqual("ok", result.status,
                "[FAIL] Search status='" + result.status + "' message='" + result.message + "'");
            Assert.IsTrue(result.paths.Count > 0,
                "[FAIL] Search for 'windows' returned 0 results — index may be empty.");

            Console.WriteLine("[PASS] Search returned " + result.paths.Count +
                              " of " + result.total + " total result(s).");
            Console.WriteLine("       First result: " + result.paths[0]);
        }

        [TestMethod]
        [Timeout(30_000)]
        public void Pipeline10_LimitIsRespectedAndTotalReflectsFullCount()
        {
            // First get the unlimited count so we have a baseline to compare against.
            string unlimitedReq = PipeProtocol.MakeSearchRequest("windows", null);
            string unlimitedRaw = SendRequest(unlimitedReq, connectTimeoutMs: 2000);
            Assert.IsNotNull(unlimitedRaw, "[FAIL] No response to unlimited search.");

            var unlimited = PipeProtocol.ParseSearchResponse(unlimitedRaw);
            Assert.AreEqual("ok", unlimited.status, "[FAIL] Unlimited search failed: " + unlimited.message);
            Assert.IsTrue(unlimited.total > 1,
                "[FAIL] Need at least 2 results to test limiting (got " + unlimited.total + ").");

            Console.WriteLine("[INFO] Unlimited: total=" + unlimited.total +
                              " paths.Count=" + unlimited.paths.Count);

            // Now ask for exactly 1 result.
            int limit = 1;
            string limitedReq = PipeProtocol.MakeSearchRequest("windows", null, limit);
            string limitedRaw = SendRequest(limitedReq, connectTimeoutMs: 2000);
            Assert.IsNotNull(limitedRaw, "[FAIL] No response to limited search.");

            var limited = PipeProtocol.ParseSearchResponse(limitedRaw);
            Assert.AreEqual("ok", limited.status, "[FAIL] Limited search failed: " + limited.message);

            Console.WriteLine("[INFO] Limited(1):  total=" + limited.total +
                              " paths.Count=" + limited.paths.Count);

            // paths returned must be capped at the limit
            Assert.AreEqual(limit, limited.paths.Count,
                "[FAIL] Expected exactly " + limit + " path(s) returned, got " + limited.paths.Count);

            // total must equal the full match count, not the capped count
            Assert.AreEqual(unlimited.total, limited.total,
                "[FAIL] total=" + limited.total + " does not match unlimited total=" + unlimited.total +
                " — service is not reporting the true match count.");

            Console.WriteLine("[PASS] limit=" + limit + " respected. " +
                              "Returned " + limited.paths.Count + " of " + limited.total + " total.");
        }

        // ─────────────────────────────────────────────────────────────────────────
        // Helpers
        // ─────────────────────────────────────────────────────────────────────────

        private static bool IsInstalled()
        {
            using (var key = Registry.LocalMachine.OpenSubKey(RegKey))
                return key != null;
        }

        /// <summary>
        /// Runs the service exe elevated via ShellExecute runas and waits for it to exit.
        /// Mirrors exactly what ServiceBridge.EnsureInstalled does.
        /// </summary>
        private static void RunElevated(string exe, string args, int waitMs)
        {
            var psi = new ProcessStartInfo
            {
                FileName        = exe,
                Arguments       = args,
                Verb            = "runas",
                UseShellExecute = true,
                WindowStyle     = ProcessWindowStyle.Hidden
            };

            Process p;
            try { p = Process.Start(psi); }
            catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
            {
                Assert.Fail("[FAIL] UAC prompt was cancelled. Accept the prompt to run this test.");
                return;
            }

            if (p == null) { Assert.Fail("[FAIL] Process.Start returned null."); return; }
            bool exited = p.WaitForExit(waitMs);
            p.Dispose();

            Assert.IsTrue(exited,
                "[FAIL] Elevated process '" + args + "' did not exit within " + waitMs / 1000 + "s.");
        }

        /// <summary>
        /// Stops the service via sc.exe stop if it is currently running.
        /// Uses an elevated call because the service DACL doesn't grant STOP to normal users
        /// (intentional — we only grant START, matching the demo's usage).
        /// </summary>
        private static void StopIfRunning()
        {
            // Check state without elevation (QUERY is permitted to all users)
            IntPtr scm = OpenSCManager(null, null, SC_MANAGER_CONNECT);
            if (scm == IntPtr.Zero) return;
            try
            {
                IntPtr svc = OpenService(scm, SvcName, SERVICE_QUERY);
                if (svc == IntPtr.Zero) return;
                try
                {
                    var status = new SERVICE_STATUS();
                    QueryServiceStatus(svc, ref status);
                    if (status.dwCurrentState == 1 /* STOPPED */) return;
                }
                finally { CloseServiceHandle(svc); }
            }
            finally { CloseServiceHandle(scm); }

            Console.WriteLine("[INFO] Stopping running service via elevated sc.exe stop …");
            RunElevated(
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "sc.exe"),
                "stop " + SvcName,
                waitMs: 10_000);
            Thread.Sleep(2_000); // give SCM time to record STOPPED
        }

        /// <summary>
        /// Opens the named pipe, sends a framed request, returns the framed response.
        /// Returns null if the pipe isn't available within connectTimeoutMs.
        /// </summary>
        private static string SendRequest(string request, int connectTimeoutMs)
        {
            try
            {
                using (var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut))
                {
                    pipe.Connect(connectTimeoutMs);
                    PipeProtocol.WriteFrame(pipe, request);
                    return PipeProtocol.ReadFrame(pipe);
                }
            }
            catch (TimeoutException) { return null; }
            catch (IOException)      { return null; }
        }
    }
}
