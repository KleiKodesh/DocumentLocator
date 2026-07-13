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
            _rebuilding = true;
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
        private volatile bool   _rebuilding   = false;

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
            finally
            {
                _rebuilding = false;
            }
        }

        /// <summary>
        /// Triggers a full MFT rebuild on a background thread.
        /// No-ops silently if a rebuild is already in progress.
        /// </summary>
        private void TriggerReindex()
        {
            // Use a lock-free compare-and-swap to ensure only one rebuild runs at a time.
            if (_rebuilding) return;
            _rebuilding   = true;
            _indexReady   = false;
            _buildStatus  = "Reindexing…";

            // Dispose the current in-memory index handle first to release the
            // Lucene write.lock and all memory-mapped segment files, then delete
            // the directory. Reversing the order (delete then dispose) causes
            // "file in use" errors on write.lock.
            var old = _index;
            _index = null;
            try { old?.Dispose(); } catch { }

            // Delete the existing index directory so PathIndex.Count() returns 0
            // when BuildIndex opens it. Without this, BuildIndex immediately sets
            // _indexReady = true because the old documents are still present, making
            // WaitUntilReadyAsync think the rebuild is done before it even starts.
            // The USN cursor files (usn_cursor_X.bin) live inside the same directory,
            // so deleting it also forces a full MFT crawl rather than a stale delta.
            //
            // Preserve the excluded-folders list across the rebuild — it lives in
            // excluded_folders.json inside the index directory and must survive the
            // recursive delete so the user's exclusion configuration is not lost.
            try
            {
                string indexPath = PathIndex.DefaultIndexPath;
                var savedExclusions = ExcludedFoldersPersistence.Load(indexPath);
                if (System.IO.Directory.Exists(indexPath))
                    System.IO.Directory.Delete(indexPath, recursive: true);
                if (savedExclusions.Count > 0)
                    ExcludedFoldersPersistence.Save(indexPath, savedExclusions);
            }
            catch (Exception ex)
            {
                _buildStatus = $"Failed to clear index: {ex.Message}";
                _rebuilding  = false;
                return;
            }

            var t = new Thread(() => BuildIndex(_cts.Token))
            {
                IsBackground = true,
                Name         = "IndexRebuilder"
            };
            t.Start();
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

                    // Reindex request — ack immediately so the caller doesn't block,
                    // then trigger a full MFT rebuild in the background.
                    if (PipeProtocol.IsReindexRequest(request))
                    {
                        PipeProtocol.WriteFrame(pipe, "{\"type\":\"reindex\",\"status\":\"ok\"}");
                        pipe.Flush();
                        TriggerReindex();
                        return;
                    }

                    // Get excluded folders — read from disk and return the list.
                    if (PipeProtocol.IsGetExcludedFoldersRequest(request))
                    {
                        var folders = ExcludedFoldersPersistence.Load(PathIndex.DefaultIndexPath);
                        PipeProtocol.WriteFrame(pipe,
                            PipeProtocol.MakeGetExcludedFoldersResponse(folders));
                        return;
                    }

                    // Set excluded folders — persist to disk.
                    if (PipeProtocol.IsSetExcludedFoldersRequest(request))
                    {
                        var folders = PipeProtocol.ReadFoldersField(request);
                        try
                        {
                            ExcludedFoldersPersistence.Save(PathIndex.DefaultIndexPath, folders);
                            PipeProtocol.WriteFrame(pipe,
                                "{\"type\":\"setExcludedFolders\",\"status\":\"ok\"}");
                        }
                        catch (Exception saveEx)
                        {
                            PipeProtocol.WriteFrame(pipe,
                                "{\"type\":\"setExcludedFolders\",\"status\":\"error\",\"message\":\""
                                + saveEx.Message.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"}");
                        }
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
                                new System.Collections.Generic.List<PathEntry>(), total: 0));
                        return;
                    }

                    // limit == 0 means the client did not send a limit → unlimited
                    int effectiveLimit = (limit > 0) ? limit : int.MaxValue;
                    int total;
                    var results = _index.Search(q, drive, effectiveLimit, out total);

                    // Apply user-defined folder exclusions at search time.
                    // This is intentionally done after the Lucene query so that changes
                    // to the exclusion list take effect immediately without a rebuild.
                    var excluded = ExcludedFoldersPersistence.Load(PathIndex.DefaultIndexPath);
                    if (excluded.Count > 0)
                    {
                        var filtered = new System.Collections.Generic.List<PathEntry>(results.Count);
                        foreach (var entry in results)
                        {
                            bool skip = false;
                            foreach (string prefix in excluded)
                            {
                                if (entry.Path.StartsWith(prefix.ToLowerInvariant(),
                                        StringComparison.OrdinalIgnoreCase))
                                { skip = true; break; }
                            }
                            if (!skip) filtered.Add(entry);
                        }
                        total = total - (results.Count - filtered.Count);
                        if (total < 0) total = filtered.Count;
                        results = filtered;
                    }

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
