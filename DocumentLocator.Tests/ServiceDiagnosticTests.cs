using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Threading;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Microsoft.Win32;
using DocumentLocator;

namespace DocumentLocator.Tests
{
    /// <summary>
    /// Diagnostic tests that replicate exactly what ServiceBridge does in the demo,
    /// so we can pinpoint where the chain breaks.
    ///
    /// Run them in order — each test is one step in the startup sequence:
    ///   Step1  IsElevated             — do we have admin rights at all?
    ///   Step2  ServiceExeExists       — is the exe where we expect it?
    ///   Step3  ServiceIsInstalled     — is it registered in the SCM?
    ///   Step4  ServiceImagePathValid  — does the registered path actually exist?
    ///   Step5  CanOpenServiceViaSCM   — can we even open the SCM handle?
    ///   Step6  CanStartService        — can we start it via SCM?
    ///   Step7  PipeOpensWithin10s     — does the pipe become reachable?
    ///   Step8  PipeRespondsToStatus   — does it return valid status JSON?
    ///   Step9  ConsoleModeStartsPipe  — sanity: --console with no SCM involved.
    ///
    /// Each test prints a [PASS]/[FAIL]/[WARN] line with the exact reason.
    /// </summary>
    [TestClass]
    public class ServiceDiagnosticTests
    {
        // ── Constants ─────────────────────────────────────────────────────────────

        private const string SvcName  = "DocumentLocatorSvc";
        private const string PipeName = "DocumentLocator";
        private const string RegKey   = @"SYSTEM\CurrentControlSet\Services\DocumentLocatorSvc";
        private const string ExeName  = "DocumentLocator.Service.exe";

        /// <summary>Expected location: same folder as this test DLL.</summary>
        private static readonly string ServiceExePath =
            Path.Combine(
                Path.GetDirectoryName(typeof(ServiceDiagnosticTests).Assembly.Location),
                ExeName);

        // ── Win32 SCM ─────────────────────────────────────────────────────────────

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr OpenSCManager(string machine, string db, uint access);

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr OpenService(IntPtr scm, string name, uint access);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool StartService(IntPtr svc, uint argc, IntPtr argv);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool CloseServiceHandle(IntPtr h);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool QueryServiceStatus(IntPtr hService, ref SERVICE_STATUS lpServiceStatus);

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

        // ── Step 1: elevation ─────────────────────────────────────────────────────

        [TestMethod]
        public void Step1_IsElevated()
        {
            bool elevated;
            using (var id = WindowsIdentity.GetCurrent())
                elevated = new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);

            Console.WriteLine(elevated
                ? "[PASS] Process is elevated (Administrator)"
                : "[WARN] NOT elevated — StartService via SCM will fail with Access Denied.\n" +
                  "       Steps 6+ need the test runner launched as Administrator.");
        }

        // ── Step 2: exe on disk ───────────────────────────────────────────────────

        [TestMethod]
        public void Step2_ServiceExeExists()
        {
            Console.WriteLine("[INFO] Looking for: " + ServiceExePath);

            if (!File.Exists(ServiceExePath))
            {
                string dir = Path.GetDirectoryName(ServiceExePath);
                Console.WriteLine("[INFO] Files in " + dir + ":");
                if (Directory.Exists(dir))
                    foreach (var f in Directory.GetFiles(dir, "*.exe"))
                        Console.WriteLine("         " + Path.GetFileName(f));

                Assert.Fail(
                    "[FAIL] " + ExeName + " not found at " + ServiceExePath + "\n" +
                    "The test project's CopyServiceExeToTests target should have copied it here.\n" +
                    "Make sure DocumentLocator.Service is built in the same configuration.");
            }

            long kb = new FileInfo(ServiceExePath).Length / 1024;
            Console.WriteLine("[PASS] " + ExeName + " found — " + kb + " KB");
        }

        // ── Step 3: SCM registration ──────────────────────────────────────────────

        [TestMethod]
        public void Step3_ServiceIsInstalled()
        {
            using (var key = Registry.LocalMachine.OpenSubKey(RegKey))
            {
                if (key == null)
                {
                    Console.WriteLine("[FAIL] Service is NOT installed.");
                    Console.WriteLine("[INFO] Register key: HKLM\\" + RegKey);
                    Console.WriteLine("[FIX]  Run as Administrator: DocumentLocator.Service.exe --install");
                    Assert.Fail("Service not installed.");
                }

                string imagePath = key.GetValue("ImagePath") as string;
                Console.WriteLine("[PASS] Service is installed");
                Console.WriteLine("[INFO] ImagePath = " + imagePath);
            }
        }

        // ── Step 4: ImagePath actually points to a file ───────────────────────────

        [TestMethod]
        public void Step4_ServiceImagePathPointsToExistingFile()
        {
            using (var key = Registry.LocalMachine.OpenSubKey(RegKey))
            {
                if (key == null)
                {
                    Assert.Inconclusive("Service not installed — Step3 must pass first.");
                    return;
                }

                string imagePath = (key.GetValue("ImagePath") as string ?? "").Trim('"');
                Console.WriteLine("[INFO] Registered ImagePath: " + imagePath);

                if (!File.Exists(imagePath))
                {
                    Console.WriteLine("[FAIL] File does NOT exist: " + imagePath);
                    Console.WriteLine("[CAUSE] The exe was probably moved, or the output folder was cleaned.");
                    Console.WriteLine("[FIX]   Uninstall and re-install from the current build folder:");
                    Console.WriteLine("          DocumentLocator.Service.exe --uninstall");
                    Console.WriteLine("          DocumentLocator.Service.exe --install");
                    Assert.Fail("Registered exe not found: " + imagePath);
                }

                if (!string.Equals(imagePath, ServiceExePath, StringComparison.OrdinalIgnoreCase))
                {
                    Console.WriteLine("[WARN] Registered exe is NOT the one next to these tests.");
                    Console.WriteLine("[WARN]   Registered : " + imagePath);
                    Console.WriteLine("[WARN]   Test-local : " + ServiceExePath);
                    Console.WriteLine("[WARN] SCM will start the registered copy, not the latest build.");
                }

                Console.WriteLine("[PASS] ImagePath exists — " + new FileInfo(imagePath).Length / 1024 + " KB");
            }
        }

        // ── Step 5: can we even open the SCM ─────────────────────────────────────

        [TestMethod]
        public void Step5_CanOpenServiceViaSCM()
        {
            IntPtr scm = OpenSCManager(null, null, SC_MANAGER_CONNECT);
            if (scm == IntPtr.Zero)
            {
                int err = Marshal.GetLastWin32Error();
                Assert.Fail("[FAIL] OpenSCManager error " + err);
            }
            try
            {
                IntPtr svc = OpenService(scm, SvcName, SERVICE_QUERY);
                if (svc == IntPtr.Zero)
                {
                    int err = Marshal.GetLastWin32Error();
                    string msg = (err == ERR_ACCESS_DENIED)
                        ? "[FAIL] Access Denied — process needs elevation"
                        : "[FAIL] OpenService error " + err;
                    Assert.Fail(msg);
                }
                CloseServiceHandle(svc);
                Console.WriteLine("[PASS] OpenService (QUERY) succeeded");
            }
            finally { CloseServiceHandle(scm); }
        }

        // ── Step 6: start the service and wait for RUNNING ────────────────────────

        [TestMethod]
        [Timeout(30_000)]
        public void Step6_CanStartService()
        {
            IntPtr scm = OpenSCManager(null, null, SC_MANAGER_ALL);
            if (scm == IntPtr.Zero)
            {
                int err = Marshal.GetLastWin32Error();
                if (err == ERR_ACCESS_DENIED)
                    Assert.Inconclusive("[SKIP] OpenSCManager needs elevation.");
                Assert.Fail("[FAIL] OpenSCManager error " + err);
                return;
            }
            try
            {
                IntPtr svc = OpenService(scm, SvcName, SERVICE_START | SERVICE_QUERY);
                if (svc == IntPtr.Zero)
                {
                    int err = Marshal.GetLastWin32Error();
                    if (err == ERR_ACCESS_DENIED)
                        Assert.Inconclusive("[SKIP] OpenService for START needs elevation.");
                    Assert.Fail("[FAIL] OpenService error " + err);
                    return;
                }
                try
                {
                    bool ok      = StartService(svc, 0, IntPtr.Zero);
                    int  lastErr = Marshal.GetLastWin32Error();

                    if (!ok && lastErr == ERR_ALREADY_RUNNING)
                        Console.WriteLine("[INFO] Service was already running.");
                    else if (!ok)
                        Assert.Fail("[FAIL] StartService error " + lastErr);
                    else
                        Console.WriteLine("[INFO] StartService called OK.");

                    // Poll for RUNNING (state 4)
                    var status = new SERVICE_STATUS();
                    for (int i = 0; i < 20; i++)
                    {
                        QueryServiceStatus(svc, ref status);
                        Console.WriteLine("[INFO] State at " + (i + 1) * 500 + "ms: " + status.dwCurrentState);
                        if (status.dwCurrentState == SERVICE_RUNNING) break;
                        Thread.Sleep(500);
                    }

                    if (status.dwCurrentState != SERVICE_RUNNING)
                    {
                        Console.WriteLine("[FAIL] Service did not reach RUNNING.");
                        Console.WriteLine("[INFO] Final state=" + status.dwCurrentState +
                            " Win32ExitCode=" + status.dwWin32ExitCode);
                        Assert.Fail("Service stuck in state " + status.dwCurrentState +
                            " (Win32Exit=" + status.dwWin32ExitCode + ")");
                    }

                    Console.WriteLine("[PASS] Service is RUNNING");
                }
                finally { CloseServiceHandle(svc); }
            }
            finally { CloseServiceHandle(scm); }
        }

        // ── Step 7: pipe becomes reachable ────────────────────────────────────────

        [TestMethod]
        [Timeout(35_000)]
        public void Step7_PipeOpensWithin10Seconds()
        {
            Console.WriteLine("[INFO] Polling pipe: \\\\.\\pipe\\" + PipeName);

            bool connected = false;
            for (int i = 0; i < 20; i++)
            {
                try
                {
                    using (var p = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut))
                    {
                        p.Connect(500);
                        connected = true;
                        Console.WriteLine("[PASS] Pipe connected after ~" + (i * 500) + "ms");
                    }
                    break;
                }
                catch (TimeoutException)
                {
                    Console.WriteLine("[...] Not ready yet (" + (i + 1) * 500 + "ms)");
                }
                catch (Exception ex)
                {
                    Console.WriteLine("[...] " + ex.GetType().Name + ": " + ex.Message);
                }
                Thread.Sleep(500);
            }

            Assert.IsTrue(connected,
                "[FAIL] Pipe never became available after 10s.\n" +
                "Possible causes:\n" +
                "  - Service started but is still building the index (pipe opens immediately, not after build)\n" +
                "  - Service crashed on startup (check Event Viewer > Application)\n" +
                "  - Pipe name mismatch (PipeProtocol.PipeName vs ServiceBridge.PipeName)");
        }

        // ── Step 8: pipe responds to status request ───────────────────────────────

        [TestMethod]
        [Timeout(10_000)]
        public void Step8_PipeRespondsToStatusRequest()
        {
            string response = null;
            try
            {
                using (var p = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut))
                {
                    p.Connect(2000);
                    PipeProtocol.WriteFrame(p, PipeProtocol.StatusRequest);
                    response = PipeProtocol.ReadFrame(p);
                }
            }
            catch (Exception ex)
            {
                Assert.Fail("[FAIL] " + ex.GetType().Name + ": " + ex.Message);
                return;
            }

            Console.WriteLine("[INFO] Raw response: " + response);

            if (response == null)
            {
                Assert.Fail("[FAIL] Service closed the pipe without sending a response.");
                return;
            }

            var result = PipeProtocol.ParseStatusResponse(response);
            Console.WriteLine("[INFO] state=" + result.state + ", message=" + result.message + ", count=" + result.count);

            Assert.IsNotNull(result.state, "[FAIL] Response has no 'state' field.");
            Assert.IsTrue(
                result.state == "building" || result.state == "ready" || result.state == "error",
                "[FAIL] Unexpected state '" + result.state + "' — expected building/ready/error");

            Console.WriteLine("[PASS] Status response valid — state=" + result.state);
        }

        // ── Step 9: console mode (no SCM needed) ──────────────────────────────────

        [TestMethod]
        [Timeout(25_000)]
        public void Step9_ConsoleModeStartsAndOpensPipe()
        {
            // Run --console directly — completely bypasses SCM and elevation.
            // If this passes but Step 6 fails, the problem is SCM/install, not the exe.
            // If this also fails, the exe itself is broken.

            if (!File.Exists(ServiceExePath))
            {
                Assert.Inconclusive("Service exe not found: " + ServiceExePath);
                return;
            }

            Console.WriteLine("[INFO] Starting: " + ServiceExePath + " --console");

            var psi = new ProcessStartInfo
            {
                FileName               = ServiceExePath,
                Arguments              = "--console",
                UseShellExecute        = false,
                RedirectStandardOutput = true,
                RedirectStandardError  = true,
                CreateNoWindow         = true
            };

            Process p = null;
            try
            {
                p = Process.Start(psi);
                if (p == null) { Assert.Fail("[FAIL] Process.Start returned null."); return; }

                Console.WriteLine("[PASS] Process started, PID=" + p.Id);

                // Drain stdout/stderr so the process doesn't deadlock on a full pipe buffer
                var stdout = new StringBuilder();
                var stderr = new StringBuilder();
                p.OutputDataReceived += (_, e) => { if (e.Data != null) { Console.WriteLine("  [svc] " + e.Data); stdout.AppendLine(e.Data); } };
                p.ErrorDataReceived  += (_, e) => { if (e.Data != null) { Console.WriteLine("  [svc-err] " + e.Data); stderr.AppendLine(e.Data); } };
                p.BeginOutputReadLine();
                p.BeginErrorReadLine();

                // Give it 2 seconds — if it exits that fast it crashed at startup
                if (p.WaitForExit(2000))
                {
                    Assert.Fail(
                        "[FAIL] Service exited immediately (exit code " + p.ExitCode + ").\n" +
                        "stdout:\n" + stdout + "\nstderr:\n" + stderr);
                    return;
                }

                Console.WriteLine("[INFO] Still running after 2s.");

                // Poll the pipe
                bool connected = false;
                for (int i = 0; i < 14; i++)
                {
                    try
                    {
                        using (var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut))
                        {
                            pipe.Connect(400);
                            connected = true;
                            Console.WriteLine("[PASS] Pipe connected after ~" + (i + 1) * 500 + "ms");
                        }
                        break;
                    }
                    catch { /* not ready yet */ }
                    Thread.Sleep(500);
                }

                if (!connected)
                {
                    if (p.HasExited)
                        Assert.Fail("[FAIL] Service crashed during startup (exit code " + p.ExitCode + ").\n" +
                                    "stdout:\n" + stdout + "\nstderr:\n" + stderr);
                    else
                        Assert.Fail("[FAIL] Service running but pipe never opened in 7s.");
                    return;
                }

                // Send a status request
                string response = null;
                using (var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut))
                {
                    pipe.Connect(1000);
                    PipeProtocol.WriteFrame(pipe, PipeProtocol.StatusRequest);
                    response = PipeProtocol.ReadFrame(pipe);
                }

                Console.WriteLine("[INFO] Status response: " + response);
                Assert.IsNotNull(response, "[FAIL] No response from service.");

                var result = PipeProtocol.ParseStatusResponse(response);
                Assert.IsNotNull(result.state, "[FAIL] Response has no state field.");
                Console.WriteLine("[PASS] Console-mode service responded: state=" + result.state +
                                  ", msg=" + result.message);
            }
            finally
            {
                if (p != null && !p.HasExited)
                {
                    Console.WriteLine("[INFO] Killing service process");
                    p.Kill();
                    p.WaitForExit(3000);
                }
                p?.Dispose();
            }
        }
    }
}
