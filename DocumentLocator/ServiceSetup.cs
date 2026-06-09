using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

namespace DocumentLocator
{
    /// <summary>
    /// One-call helper that ensures the DocumentLocator Windows Service is
    /// installed on the current machine.
    ///
    /// Call <see cref="EnsureInstalled"/> once at application startup (e.g. in
    /// ThisAddIn_Startup for VSTO, or Form_Load for WinForms). It is a no-op if
    /// the service is already installed.
    ///
    /// If the service is not installed, it launches the service exe with --install
    /// via ShellExecute "runas" which triggers a single UAC prompt. The user clicks
    /// Yes once and is never prompted again.
    ///
    /// The service exe must live alongside the calling assembly (same folder).
    /// </summary>
    public static class ServiceSetup
    {
        private const string ServiceExeName = "DocumentLocator.Service.exe";
        private const string RegistryKey    =
            @"SYSTEM\CurrentControlSet\Services\DocumentLocatorSvc";

        // ── Win32 ShellExecute ────────────────────────────────────────────────────

        [DllImport("shell32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr ShellExecuteW(
            IntPtr hwnd, string lpOperation, string lpFile,
            string lpParameters, string lpDirectory, int nShowCmd);

        private const int SW_HIDE = 0;

        // ── Public API ────────────────────────────────────────────────────────────

        /// <summary>
        /// Checks whether the service is registered in the SCM.
        /// If not, prompts for elevation and installs it silently from the same
        /// folder as the calling assembly.
        ///
        /// Returns true if the service is installed (either already was, or was
        /// just installed successfully).
        /// Returns false if the user declined the UAC prompt.
        /// Throws if the service exe is not found in the expected location.
        /// </summary>
        public static bool EnsureInstalled()
        {
            if (IsInstalled()) return true;

            string serviceExe = FindServiceExe();

            // ShellExecute with "runas" triggers UAC and runs the process elevated.
            // We pass --install so the exe registers the SCM service and exits.
            IntPtr result = ShellExecuteW(
                IntPtr.Zero,
                "runas",
                serviceExe,
                "--install",
                Path.GetDirectoryName(serviceExe),
                SW_HIDE);

            // ShellExecute returns a value > 32 on success
            if (result.ToInt64() <= 32)
            {
                int err = Marshal.GetLastWin32Error();
                if (err == 1223)   // ERROR_CANCELLED — user clicked No on UAC
                    return false;
                throw new InvalidOperationException(
                    $"ShellExecute --install failed (error {err}).");
            }

            // Wait briefly for the SCM registration to propagate
            System.Threading.Thread.Sleep(1500);
            return IsInstalled();
        }

        /// <summary>
        /// Returns true if the service is already registered in the SCM.
        /// Does not require elevation — reads HKLM which is readable by any user.
        /// </summary>
        public static bool IsInstalled()
        {
            using (var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(RegistryKey))
                return key != null;
        }

        // ── Helpers ───────────────────────────────────────────────────────────────

        private static string FindServiceExe()
        {
            // Look next to the calling assembly first
            string assemblyDir = Path.GetDirectoryName(
                System.Reflection.Assembly.GetCallingAssembly().Location
                ?? System.Reflection.Assembly.GetExecutingAssembly().Location);

            string candidate = Path.Combine(assemblyDir ?? "", ServiceExeName);
            if (File.Exists(candidate)) return candidate;

            throw new FileNotFoundException(
                $"{ServiceExeName} not found in '{assemblyDir}'. " +
                $"Deploy {ServiceExeName} alongside your application.",
                candidate);
        }
    }
}
