using System;
using System.IO;
using System.Reflection;
using System.ServiceProcess;

namespace DocumentLocator.Service
{
    /// <summary>
    /// Entry point.
    ///
    /// All dependency DLLs are embedded as resources inside this exe.
    /// The AssemblyResolve handler loads them from memory so no external
    /// files are needed — the service ships as a single file.
    ///
    /// IMPORTANT: the resolver must be registered in Main() before ANY other
    /// code runs, because the JIT resolves assembly references at method-call
    /// time. If any method that references Lucene is called before the resolver
    /// is registered, the CLR will throw FileNotFoundException. That is why
    /// Main() itself contains only the resolver setup and then immediately
    /// delegates to Run() — Run() is never inlined by the JIT.
    ///
    /// When run as a Windows Service:
    ///   net start DocumentLocatorSvc
    ///
    /// When run from the command line (for debugging):
    ///   DocumentLocator.Service.exe --console
    ///
    /// To install/uninstall (run as Administrator):
    ///   DocumentLocator.Service.exe --install
    ///   DocumentLocator.Service.exe --uninstall
    /// </summary>
    internal static class Program
    {
        [STAThread]
        static void Main(string[] args)
        {
            // Register the embedded-resource resolver FIRST — before any method
            // that touches Lucene or other bundled assemblies is JIT-compiled.
            AppDomain.CurrentDomain.AssemblyResolve += ResolveEmbeddedAssembly;
            Run(args);
        }

        // Separate method so the JIT doesn't try to resolve Lucene types while
        // compiling Main() itself.
        [System.Runtime.CompilerServices.MethodImpl(
            System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        static void Run(string[] args)
        {
            bool console   = Array.IndexOf(args, "--console")   >= 0;
            bool install   = Array.IndexOf(args, "--install")   >= 0;
            bool uninstall = Array.IndexOf(args, "--uninstall") >= 0;

            if (install)   { ServiceInstaller.Install();   return; }
            if (uninstall) { ServiceInstaller.Uninstall(); return; }

            bool fixdacl = Array.IndexOf(args, "--fixdacl") >= 0;
            if (fixdacl) { ServiceInstaller.FixDacl(); return; }

            bool stop      = Array.IndexOf(args, "--stop")      >= 0;
            bool pipeStop  = Array.IndexOf(args, "--pipe-stop")  >= 0;
            bool start     = Array.IndexOf(args, "--start")      >= 0;
            if (stop)  { ServiceInstaller.Stop();  return; }
            if (start) { ServiceInstaller.Start(); return; }
            if (pipeStop)
            {
                // Send a shutdown message over the named pipe — no elevation needed.
                // Any authenticated user can connect and send {"type":"shutdown"}.
                try
                {
                    using (var pipe = new System.IO.Pipes.NamedPipeClientStream(
                        ".", DocumentLocator.PipeProtocol.PipeName,
                        System.IO.Pipes.PipeDirection.InOut))
                    {
                        pipe.Connect(2_000);
                        DocumentLocator.PipeProtocol.WriteFrame(pipe,
                            DocumentLocator.PipeProtocol.ShutdownRequest);
                        DocumentLocator.PipeProtocol.ReadFrame(pipe); // wait for ack
                    }
                    // Give the service a moment to fully stop before we return,
                    // so the build can immediately overwrite the exe.
                    System.Threading.Thread.Sleep(1_500);
                }
                catch
                {
                    // Service not running — nothing to do, that's fine.
                }
                return;
            }

            if (console)
            {
                var svc = new IndexService();
                svc.GetType()
                   .GetMethod("OnStart",
                       BindingFlags.NonPublic | BindingFlags.Instance)
                   ?.Invoke(svc, new object[] { args });

                Console.WriteLine("Service running. Press Enter to stop.");
                Console.ReadLine();

                svc.GetType()
                   .GetMethod("OnStop",
                       BindingFlags.NonPublic | BindingFlags.Instance)
                   ?.Invoke(svc, null);
                return;
            }

            ServiceBase.Run(new IndexService());
        }

        // ── Embedded assembly resolver ────────────────────────────────────────────

        /// <summary>
        /// Loads a bundled DLL from an embedded resource when the CLR cannot find
        /// it on disk. Resource names follow the convention:
        ///   DocumentLocator.Service.Lib.{AssemblyName}.dll
        /// </summary>
        private static Assembly ResolveEmbeddedAssembly(object sender, ResolveEventArgs args)
        {
            // args.Name is the full assembly name, e.g. "Lucene.Net, Version=4.0.0.0, ..."
            string shortName = new AssemblyName(args.Name).Name;
            string resourceName = $"DocumentLocator.Service.Lib.{shortName}.dll";

            Assembly executingAssembly = Assembly.GetExecutingAssembly();
            using (Stream stream = executingAssembly.GetManifestResourceStream(resourceName))
            {
                if (stream == null) return null;   // not one of our bundled assemblies

                byte[] bytes = new byte[stream.Length];
                stream.Read(bytes, 0, bytes.Length);
                return Assembly.Load(bytes);
            }
        }
    }
}
