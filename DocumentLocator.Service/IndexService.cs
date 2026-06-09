using System;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.ServiceProcess;
using System.Threading;
using DocumentLocator;

namespace DocumentLocator.Service
{
    /// <summary>
    /// Windows Service that:
    ///   1. Runs as Local System (so it can open raw NTFS volumes via MFT).
    ///   2. Opens (or builds) the Lucene index next to the service exe
    ///      (PathIndex.DefaultIndexPath → "filesystemindex" subfolder beside the exe).
    ///   3. Listens on a named pipe and serves search requests from unprivileged
    ///      processes (e.g. the WinForms UI or a VSTO add-in).
    ///   4. Stops itself automatically after IdleTimeoutMinutes of no connections,
    ///      so it consumes zero resources when not in use.
    ///
    /// The index lives on disk permanently — reopening it after an idle stop takes
    /// ~1 second (just memory-mapping existing files), not 30 seconds.
    ///
    /// The pipe allows any authenticated user to connect, so clients do not need
    /// elevation — identical to how Everything.exe works.
    /// </summary>
    public class IndexService : ServiceBase
    {
        /// <summary>The SCM service name.</summary>
        public const string SvcName = "DocumentLocatorSvc";

        public IndexService()
        {
            this.ServiceName = SvcName;
        }

        /// <summary>
        /// Stop the service after this many minutes of no pipe connections.
        /// The client will restart it on demand next time it is needed.
        /// </summary>
        private const int IdleTimeoutMinutes = 5;

        // ── Win32 working-set trim ────────────────────────────────────────────────

        [DllImport("kernel32.dll")]
        private static extern bool SetProcessWorkingSetSize(
            IntPtr hProcess, IntPtr dwMinimumWorkingSetSize, IntPtr dwMaximumWorkingSetSize);

        /// <summary>
        /// Flush our working set so Windows can reclaim memory while idle.
        /// Pages are faulted back in within ~50ms on the next search request.
        /// </summary>
        private static void TrimWorkingSet()
        {
            SetProcessWorkingSetSize(
                System.Diagnostics.Process.GetCurrentProcess().Handle,
                new IntPtr(-1), new IntPtr(-1));
        }

        private PathIndex               _index;
        private Thread                  _pipeThread;
        private CancellationTokenSource _cts;

        private IdleGuard _idleGuard;

        // ── ServiceBase lifecycle ─────────────────────────────────────────────────

        protected override void OnStart(string[] args)
        {
            _cts = new CancellationTokenSource();

            // Open (or build) the index on a background thread so OnStart returns
            // quickly — SCM requires OnStart to return within ~30 seconds.
            var buildThread = new Thread(() => BuildIndex(_cts.Token))
            {
                IsBackground = true,
                Name         = "IndexBuilder"
            };
            buildThread.Start();

            _pipeThread = new Thread(() => RunPipeServer(_cts.Token))
            {
                IsBackground = true,
                Name         = "PipeServer"
            };
            _pipeThread.Start();

            // Stop the service after IdleTimeoutMinutes of no connections.
            // The client will restart it on demand — re-opening the on-disk index
            // takes ~1 second, not 30 s, so this is cheap.
            _idleGuard = new IdleGuard(
                timeout:       TimeSpan.FromMinutes(IdleTimeoutMinutes),
                checkInterval: TimeSpan.FromMinutes(1),
                onIdle:        Stop);   // SCM-friendly self-stop
        }

        protected override void OnStop()
        {
            _idleGuard?.Dispose();
            _cts?.Cancel();

            // Unblock the pipe server thread which is stuck in WaitForConnection().
            // A dummy client connect releases the blocking call so the thread can
            // see the cancellation and exit cleanly.
            try
            {
                using (var dummy = new System.IO.Pipes.NamedPipeClientStream(
                    ".", PipeProtocol.PipeName, System.IO.Pipes.PipeDirection.Out))
                {
                    dummy.Connect(200);
                }
            }
            catch { /* service may already be gone — ignore */ }

            _pipeThread?.Join(5_000);
            _index?.Dispose();
        }

        // ── Index build ───────────────────────────────────────────────────────────

        private volatile string _buildStatus  = "Building index…";
        private volatile bool   _indexReady   = false;

        private void BuildIndex(CancellationToken ct)
        {
            try
            {
                _index = new PathIndex(PathIndex.DefaultIndexPath);

                // If there are already documents in the index, flag it as usable
                // immediately while we rebuild in the background.
                if (_index.Count() > 0)
                {
                    _indexReady  = true;
                    _buildStatus = "Refreshing index…";
                }

                _index.Build(
                    msg => { _buildStatus = msg; },
                    ct);

                _indexReady  = true;
                _buildStatus = $"Ready — {_index.Count():N0} paths indexed";

                // Release all pages we no longer need — the OS will page them back
                // in within ~50ms when the next search request arrives.
                TrimWorkingSet();
            }
            catch (OperationCanceledException)
            {
                // Service stopping — normal
            }
            catch (Exception ex)
            {
                _buildStatus = $"Build error: {ex.Message}";
                // Index might be partially built; keep whatever is there
                _indexReady = _index?.Count() > 0;
            }
        }

        // ── Named-pipe server ─────────────────────────────────────────────────────

        private void RunPipeServer(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                NamedPipeServerStream pipe = null;
                try
                {
                    pipe = CreatePipe();
                    // Blocking wait — this thread is dedicated to accepting connections.
                    // We poll the cancellation token by using a short-timeout overload
                    // so the loop can exit cleanly when the service stops.
                    while (!ct.IsCancellationRequested)
                    {
                        // WaitForConnection has no timeout overload; we use the async
                        // variant with a cancellation token so OnStop unblocks cleanly.
                        try
                        {
                            pipe.WaitForConnection();
                            break;
                        }
                        catch (InvalidOperationException)
                        {
                            // Pipe was broken before a client connected — recreate it.
                            pipe.Dispose();
                            pipe = CreatePipe();
                        }
                    }

                    if (ct.IsCancellationRequested) { pipe?.Dispose(); break; }

                    // Hand off to a client thread — synchronous I/O on a sync pipe.
                    var clientPipe = pipe;
                    pipe = null;
                    var t = new Thread(() => HandleClient(clientPipe, ct))
                    {
                        IsBackground = true,
                        Name         = "PipeClient"
                    };
                    t.Start();
                }
                catch (OperationCanceledException) { pipe?.Dispose(); break; }
                catch (Exception ex)
                {
                    pipe?.Dispose();
                    System.Diagnostics.Debug.WriteLine(
                        $"[DocumentLocator] Pipe accept error: {ex.Message}");
                }
            }
        }

        private static NamedPipeServerStream CreatePipe()
        {
            // Grant any authenticated user Read+Write access so the UI (which
            // runs as the logged-in user, not Local System) can connect.
            var security = new PipeSecurity();
            security.AddAccessRule(new PipeAccessRule(
                new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null),
                PipeAccessRights.ReadWrite,
                AccessControlType.Allow));
            security.AddAccessRule(new PipeAccessRule(
                new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                PipeAccessRights.FullControl,
                AccessControlType.Allow));

            return new NamedPipeServerStream(
                PipeProtocol.PipeName,
                PipeDirection.InOut,
                NamedPipeServerStream.MaxAllowedServerInstances,
                PipeTransmissionMode.Byte,
                PipeOptions.None,
                4096, 4096,
                security);
        }

        private void HandleClient(NamedPipeServerStream pipe, CancellationToken ct)
        {
            _idleGuard.ConnectionOpened();

            using (pipe)
            {
                try
                {
                    string request = PipeProtocol.ReadFrame(pipe);
                    if (request == null) return;

                    // Status request
                    if (PipeProtocol.IsStatusRequest(request))
                    {
                        string state = _indexReady ? "ready"
                            : (_buildStatus.StartsWith("Build error") ? "error" : "building");
                        int count = _index?.Count() ?? 0;
                        PipeProtocol.WriteFrame(pipe,
                            PipeProtocol.MakeStatusResponse(state, _buildStatus, count));
                        return;
                    }

                    // Shutdown request — any authenticated user can ask the service
                    // to stop via the pipe, no elevation required.
                    if (PipeProtocol.IsShutdownRequest(request))
                    {
                        PipeProtocol.WriteFrame(pipe, "{\"type\":\"shutdown\",\"status\":\"ok\"}");
                        pipe.Flush();
                        // Stop() is the SCM-friendly self-stop used by the idle guard too.
                        // Run it on a background thread so this handler can return first
                        // and the pipe closes cleanly before the service tears down.
                        new Thread(() => { Thread.Sleep(200); Stop(); })
                            { IsBackground = true }.Start();
                        return;
                    }

                    if (!_indexReady)
                    {
                        PipeProtocol.WriteFrame(pipe,
                            PipeProtocol.MakeBuildingResponse(_buildStatus));
                        return;
                    }

                    var (q, drive, limit) = PipeProtocol.ParseSearchRequest(request);
                    if (string.IsNullOrWhiteSpace(q))
                    {
                        PipeProtocol.WriteFrame(pipe,
                            PipeProtocol.MakeSearchResponse(
                                new System.Collections.Generic.List<string>(), total: 0));
                        return;
                    }

                    // limit == 0 means the client did not send a limit → unlimited
                    int effectiveLimit = (limit > 0) ? limit : int.MaxValue;
                    int total;
                    var results = _index.Search(q, drive, effectiveLimit, out total);
                    PipeProtocol.WriteFrame(pipe,
                        PipeProtocol.MakeSearchResponse(results, total));
                }
                catch (OperationCanceledException) { }
                catch (Exception ex)
                {
                    try { PipeProtocol.WriteFrame(pipe, PipeProtocol.MakeErrorResponse(ex.Message)); }
                    catch { /* client gone */ }
                }
                finally
                {
                    _idleGuard.ConnectionClosed();
                }
            }
        }
    }
}
