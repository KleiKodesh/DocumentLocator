using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace DocumentLocator.Service
{
    /// <summary>
    /// Self-install / uninstall for the Windows Service without needing installutil.
    /// Run as Administrator:
    ///   DocumentLocator.Service.exe --install
    ///   DocumentLocator.Service.exe --uninstall
    /// </summary>
    internal static class ServiceInstaller
    {
        // ── Win32 SCM ─────────────────────────────────────────────────────────────

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr OpenSCManager(
            string lpMachineName, string lpDatabaseName, uint dwDesiredAccess);

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr CreateService(
            IntPtr hSCManager, string lpServiceName, string lpDisplayName,
            uint dwDesiredAccess, uint dwServiceType, uint dwStartType,
            uint dwErrorControl, string lpBinaryPathName,
            string lpLoadOrderGroup, IntPtr lpdwTagId, string lpDependencies,
            string lpServiceStartName, string lpPassword);

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr OpenService(
            IntPtr hSCManager, string lpServiceName, uint dwDesiredAccess);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool DeleteService(IntPtr hService);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool CloseServiceHandle(IntPtr hSCObject);

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool ChangeServiceConfig2(
            IntPtr hService, uint dwInfoLevel, ref ServiceDescription lpInfo);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool SetServiceObjectSecurity(
            IntPtr hService, uint dwSecurityInformation, byte[] lpSecurityDescriptor);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool QueryServiceObjectSecurity(
            IntPtr hService, uint dwSecurityInformation,
            byte[] lpSecurityDescriptor, uint cbBufSize, out uint pcbBytesNeeded);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool StartService(
            IntPtr hService, uint dwNumServiceArgs, IntPtr lpServiceArgVectors);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool ControlService(
            IntPtr hService, uint dwControl, ref SERVICE_STATUS lpServiceStatus);

        [StructLayout(LayoutKind.Sequential)]
        private struct SERVICE_STATUS
        {
            public uint dwServiceType;
            public uint dwCurrentState;
            public uint dwControlsAccepted;
            public uint dwWin32ExitCode;
            public uint dwServiceSpecificExitCode;
            public uint dwCheckPoint;
            public uint dwWaitHint;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct ServiceDescription
        {
            public string lpDescription;
        }

        private const uint SC_MANAGER_CREATE_SERVICE        = 0x0002;
        private const uint SC_MANAGER_ALL_ACCESS             = 0xF003F;
        private const uint SERVICE_ALL_ACCESS                = 0xF01FF;
        private const uint SERVICE_START                     = 0x0010;
        private const uint SERVICE_STOP                      = 0x0020;
        private const uint SERVICE_WIN32_OWN_PROCESS         = 0x00000010;
        private const uint SERVICE_DEMAND_START              = 0x00000003;
        private const uint SERVICE_ERROR_NORMAL              = 0x00000001;
        private const uint SERVICE_CONFIG_DESCRIPTION        = 1;
        private const uint SERVICE_CONTROL_STOP              = 0x00000001;
        private const int  ERROR_SERVICE_ALREADY_RUNNING     = 1056;
        private const int  ERROR_SERVICE_NOT_ACTIVE          = 1062;
        private static readonly IntPtr NULL                  = IntPtr.Zero;

        // ── Public API ────────────────────────────────────────────────────────────

        public static void Install()
        {
            string exePath = System.Reflection.Assembly.GetExecutingAssembly().Location;

            IntPtr scm = OpenSCManager(null, null, SC_MANAGER_CREATE_SERVICE);
            if (scm == NULL)
                throw new InvalidOperationException(
                    $"OpenSCManager failed (error {Marshal.GetLastWin32Error()}). Run as Administrator.");
            try
            {
                IntPtr svc = CreateService(
                    scm,
                    IndexService.SvcName,
                    "Document Locator",
                    SERVICE_ALL_ACCESS,
                    SERVICE_WIN32_OWN_PROCESS,
                    SERVICE_DEMAND_START,        // started on demand by the client, not at boot
                    SERVICE_ERROR_NORMAL,
                    exePath,
                    null, NULL, null,
                    "LocalSystem",               // Local System — required for raw MFT access
                    null);

                if (svc == NULL)
                {
                    int err = Marshal.GetLastWin32Error();
                    const int ERROR_SERVICE_EXISTS = 1073;
                    if (err != ERROR_SERVICE_EXISTS)
                        throw new InvalidOperationException($"CreateService failed (error {err}).");

                    // Service already registered — uninstall it first, then reinstall.
                    // This handles the common case where the exe was rebuilt to a new path.
                    Console.WriteLine("Service already registered — reinstalling with updated path.");
                    Stop();
                    Thread.Sleep(1000); // let SCM finish stopping
                    Uninstall();
                    Thread.Sleep(500);

                    svc = CreateService(
                        scm,
                        IndexService.SvcName,
                        "Document Locator",
                        SERVICE_ALL_ACCESS,
                        SERVICE_WIN32_OWN_PROCESS,
                        SERVICE_DEMAND_START,
                        SERVICE_ERROR_NORMAL,
                        exePath,
                        null, NULL, null,
                        "LocalSystem",
                        null);

                    if (svc == NULL)
                        throw new InvalidOperationException(
                            $"CreateService failed after reinstall (error {Marshal.GetLastWin32Error()}).");
                }

                var desc = new ServiceDescription
                {
                    lpDescription = "Locates documents in the file system via NTFS MFT and serves " +
                                    "fast path searches over a named pipe. " +
                                    "Started on demand, stops automatically after idle."
                };
                ChangeServiceConfig2(svc, SERVICE_CONFIG_DESCRIPTION, ref desc);

                // Allow any authenticated user to START the service — no elevation needed.
                GrantStartToAuthenticatedUsers(svc);

                CloseServiceHandle(svc);
                Console.WriteLine($"Service installed. It will start automatically when first needed.");
            }
            finally
            {
                CloseServiceHandle(scm);
            }
        }

        public static void Start()
        {
            IntPtr scm = OpenSCManager(null, null, SC_MANAGER_ALL_ACCESS);
            if (scm == NULL) return;
            try
            {
                IntPtr svc = OpenService(scm, IndexService.SvcName, SERVICE_START);
                if (svc == NULL) return;
                try
                {
                    bool ok = StartService(svc, 0, NULL);
                    if (!ok && Marshal.GetLastWin32Error() != ERROR_SERVICE_ALREADY_RUNNING)
                        Console.WriteLine($"StartService error {Marshal.GetLastWin32Error()}.");
                }
                finally { CloseServiceHandle(svc); }
            }
            finally { CloseServiceHandle(scm); }
        }

        public static void Stop()
        {
            IntPtr scm = OpenSCManager(null, null, SC_MANAGER_ALL_ACCESS);
            if (scm == NULL) return;
            try
            {
                IntPtr svc = OpenService(scm, IndexService.SvcName, SERVICE_STOP);
                if (svc == NULL) return;
                try
                {
                    var status = new SERVICE_STATUS();
                    bool ok = ControlService(svc, SERVICE_CONTROL_STOP, ref status);
                    if (!ok && Marshal.GetLastWin32Error() != ERROR_SERVICE_NOT_ACTIVE)
                        Console.WriteLine($"ControlService stop error {Marshal.GetLastWin32Error()}.");
                }
                finally { CloseServiceHandle(svc); }
            }
            finally { CloseServiceHandle(scm); }
        }

        public static void Uninstall()
        {
            IntPtr scm = OpenSCManager(null, null, SC_MANAGER_ALL_ACCESS);
            if (scm == NULL)
                throw new InvalidOperationException(
                    $"OpenSCManager failed (error {Marshal.GetLastWin32Error()}). Run as Administrator.");
            try
            {
                IntPtr svc = OpenService(scm, IndexService.SvcName, SERVICE_ALL_ACCESS);
                if (svc == NULL)
                    throw new InvalidOperationException(
                        $"Service not found (error {Marshal.GetLastWin32Error()}).");
                try
                {
                    if (!DeleteService(svc))
                        throw new InvalidOperationException(
                            $"DeleteService failed (error {Marshal.GetLastWin32Error()}).");
                    Console.WriteLine("Service uninstalled.");
                }
                finally
                {
                    CloseServiceHandle(svc);
                }
            }
            finally
            {
                CloseServiceHandle(scm);
            }
        }

        /// <summary>
        /// Patches the DACL of an already-installed service so that any
        /// authenticated user can start it — no elevation needed by callers.
        /// Run this once as Administrator if the service was installed without
        /// this permission (e.g. by an older version of --install).
        /// </summary>
        public static void FixDacl()
        {
            IntPtr scm = OpenSCManager(null, null, SC_MANAGER_ALL_ACCESS);
            if (scm == NULL)
                throw new InvalidOperationException(
                    $"OpenSCManager failed (error {Marshal.GetLastWin32Error()}). Run as Administrator.");
            try
            {
                IntPtr svc = OpenService(scm, IndexService.SvcName, SERVICE_ALL_ACCESS);
                if (svc == NULL)
                    throw new InvalidOperationException(
                        $"Service not found (error {Marshal.GetLastWin32Error()}).");
                try
                {
                    GrantStartToAuthenticatedUsers(svc);
                    Console.WriteLine("DACL updated — authenticated users can now start the service.");
                }
                finally { CloseServiceHandle(svc); }
            }
            finally { CloseServiceHandle(scm); }
        }

        // ── DACL helper ───────────────────────────────────────────────────────────

        /// <summary>
        /// Adds an ACE to the service's DACL granting SERVICE_START (0x0010)
        /// and SERVICE_QUERY_STATUS (0x0004) to the Authenticated Users SID (S-1-5-11).
        ///
        /// This is equivalent to running:
        ///   sc.exe sdset DocumentLocatorSvc D:...(A;;RPWPCR;;;AU)...
        /// but done programmatically so --install can apply it atomically.
        ///
        /// We use the managed System.Security classes to manipulate the SDDL/binary
        /// DACL rather than raw Win32 ACL structs, which keeps the code short and
        /// avoids marshalling mistakes.
        /// </summary>
        private static void GrantStartToAuthenticatedUsers(IntPtr svcHandle)
        {
            // Authenticated Users = S-1-5-11
            var authUsers = new System.Security.Principal.SecurityIdentifier(
                System.Security.Principal.WellKnownSidType.AuthenticatedUserSid, null);

            // Read current binary security descriptor from the service
            uint needed = 0;
            QueryServiceObjectSecurity(svcHandle, 4 /*DACL_SECURITY_INFORMATION*/,
                null, 0, out needed);

            byte[] sdBytes = new byte[needed];
            if (!QueryServiceObjectSecurity(svcHandle, 4, sdBytes, needed, out needed))
                throw new InvalidOperationException(
                    $"QueryServiceObjectSecurity failed (error {Marshal.GetLastWin32Error()}).");

            // Deserialise, add the ACE, re-serialise
            var sd  = new System.Security.AccessControl.RawSecurityDescriptor(sdBytes, 0);
            var dacl = sd.DiscretionaryAcl
                ?? new System.Security.AccessControl.RawAcl(
                       System.Security.AccessControl.RawAcl.AclRevision, 1);

            // SERVICE_START | SERVICE_QUERY_STATUS = 0x0014
            // Using CommonAce with ObjectAceFlags.None (= simple allow ACE)
            dacl.InsertAce(dacl.Count, new System.Security.AccessControl.CommonAce(
                System.Security.AccessControl.AceFlags.None,
                System.Security.AccessControl.AceQualifier.AccessAllowed,
                0x0014,      // SERVICE_START | SERVICE_QUERY_STATUS
                authUsers,
                false, null));

            sd.DiscretionaryAcl = dacl;

            byte[] newSd = new byte[sd.BinaryLength];
            sd.GetBinaryForm(newSd, 0);

            if (!SetServiceObjectSecurity(svcHandle, 4, newSd))
                throw new InvalidOperationException(
                    $"SetServiceObjectSecurity failed (error {Marshal.GetLastWin32Error()}).");
        }
    }
}
