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
            //
            // Claiming _rebuilding here makes a reindex request that arrives during the
            // initial build no-op rather than race it. The installer sends exactly that
            // at the end of every install.
            lock (_stateLock) _rebuilding = true;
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

            // Take the index out of circulation and let any in-flight search finish before
            // disposing it, so a late search cannot be cut off mid-query on the way down.
            PathIndex toDispose;
            lock (_stateLock)
            {
                toDispose = _index;
                _index    = null;

                var deadline = DateTime.UtcNow.AddSeconds(LeaseDrainTimeoutSeconds);
                while (_leases > 0)
                {
                    var remaining = deadline - DateTime.UtcNow;
                    if (remaining <= TimeSpan.Zero) break;
                    Monitor.Wait(_stateLock, remaining);
                }
            }
            try { toDispose?.Dispose(); } catch { /* shutting down anyway */ }
        }

        // ── Index build ───────────────────────────────────────────────────────────

        private volatile string _buildStatus  = "Building index…";
        private volatile bool   _indexReady   = false;
        private          bool   _rebuilding   = false;   // guarded by _stateLock

        /// <summary>
        /// How long a reindex waits for in-flight searches to finish before disposing the
        /// index anyway. Generous next to a normal search, short next to the rebuild that
        /// follows — it exists so a wedged client cannot block a reindex indefinitely.
        /// </summary>
        private const int LeaseDrainTimeoutSeconds = 10;

        /// <summary>
        /// Guards <see cref="_rebuilding"/>, the <see cref="_index"/> reference and
        /// <see cref="_leases"/>. Never held while building, searching or deleting — it is
        /// a short bookkeeping lock, and <see cref="Monitor.Wait"/> releases it while a
        /// reindex waits for in-flight searches to finish.
        /// </summary>
        private readonly object _stateLock = new object();

        /// <summary>
        /// How many searches are currently using <see cref="_index"/>.
        ///
        /// Locking the reference alone is not enough: a searcher can read a live index and
        /// still be querying it when a reindex disposes that same object, which surfaces as
        /// an ObjectDisposedException mid-search. Every pipe client runs on its own thread,
        /// so this is genuinely reachable. Searches take a lease; a reindex waits for the
        /// count to reach zero before disposing.
        /// </summary>
        private int _leases;

        /// <summary>
        /// Takes a lease on the current index, or returns null when there is none (a rebuild
        /// is in progress). Every successful lease MUST be released — use a try/finally.
        /// </summary>
        private PathIndex AcquireIndex()
        {
            lock (_stateLock)
            {
                if (_index != null) _leases++;
                return _index;
            }
        }

        /// <summary>Releases a lease taken by <see cref="AcquireIndex"/> and wakes a waiting rebuild.</summary>
        private void ReleaseIndex()
        {
            lock (_stateLock)
            {
                _leases--;
                Monitor.PulseAll(_stateLock);
            }
        }

        private void BuildIndex(CancellationToken ct)
        {
            // Build against a local reference throughout. Publishing it to _index only
            // happens under the lock, and every read below uses this local — so a
            // concurrent TriggerReindex nulling the field cannot turn any of these into
            // a NullReferenceException partway through the build.
            PathIndex index = null;
            try
            {
                index = new PathIndex(PathIndex.DefaultIndexPath);
                lock (_stateLock) _index = index;

                // If there are already documents in the index, flag it as usable
                // immediately while we rebuild in the background.
                if (index.Count() > 0)
                {
                    _indexReady  = true;
                    _buildStatus = "Refreshing index…";
                }

                index.Build(
                    msg => { _buildStatus = msg; },
                    ct);

                _indexReady  = true;
                _buildStatus = $"Ready — {index.Count():N0} paths indexed";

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
                try   { _indexReady = index?.Count() > 0; }
                catch { _indexReady = false; }   // a disposed/half-open index throws on Count
            }
            finally
            {
                lock (_stateLock) _rebuilding = false;
            }
        }

        /// <summary>
        /// Triggers a full MFT rebuild on a background thread.
        /// No-ops silently if a rebuild is already in progress.
        /// </summary>
        private void TriggerReindex()
        {
            // Claim the rebuild and take the old index out of circulation in ONE atomic
            // step. Testing _rebuilding and then setting it is not atomic no matter how the
            // field is declared — `volatile` orders reads and writes, it does not make
            // read-modify-write indivisible — so two reindex requests arriving together
            // could both get past the test and both start deleting the same directory.
            PathIndex old;
            lock (_stateLock)
            {
                if (_rebuilding) return;
                _rebuilding = true;

                // Publish the null inside the lock so a concurrent search either sees the
                // live index and finishes with it, or sees null and reports "building" —
                // never reads a non-null reference that becomes null before it is used.
                old   = _index;
                _index = null;

                // No new lease can be taken now that _index is null. Wait for the searches
                // already holding one to finish before disposing underneath them; without
                // this, a search that had read the reference a moment earlier keeps querying
                // an index we are about to dispose. Bounded so a wedged search cannot block
                // a reindex forever — worst case we fall back to the old behaviour.
                var deadline = DateTime.UtcNow.AddSeconds(LeaseDrainTimeoutSeconds);
                while (_leases > 0)
                {
                    var remaining = deadline - DateTime.UtcNow;
                    if (remaining <= TimeSpan.Zero) break;
                    Monitor.Wait(_stateLock, remaining);
                }
            }

            _indexReady   = false;
            _buildStatus  = "Reindexing…";

            // Dispose the current in-memory index handle first to release the
            // Lucene write.lock and all memory-mapped segment files, then delete
            // the directory. Reversing the order (delete then dispose) causes
            // "file in use" errors on write.lock.
            try { old?.Dispose(); } catch { }

            // Delete the existing index directory so PathIndex.Count() returns 0
            // when BuildIndex opens it. Without this, BuildIndex immediately sets
            // _indexReady = true because the old documents are still present, making
            // WaitUntilReadyAsync think the rebuild is done before it even starts.
            // The USN cursor files (usn_cursor_X.bin) live inside the same directory,
            // so deleting it also forces a full MFT crawl rather than a stale delta.
            //
            // The excluded-folders list needs no protection here: it lives NEXT TO this
            // directory, not in it (see ExcludedFoldersPersistence). It used to live
            // inside, saved and restored around this delete — and a delete that threw
            // partway (a still-mapped Lucene segment, anti-virus) destroyed the user's
            // list, which is exactly what made exclusions vanish on every upgrade.
            try
            {
                string indexPath = PathIndex.DefaultIndexPath;
                if (System.IO.Directory.Exists(indexPath))
                    System.IO.Directory.Delete(indexPath, recursive: true);
            }
            catch (Exception ex)
            {
                _buildStatus = $"Failed to clear index: {ex.Message}";
                lock (_stateLock) _rebuilding = false;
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
                        // Lease it too — Count() touches the same Lucene reader a reindex disposes.
                        var statusIndex = AcquireIndex();
                        int count = 0;
                        if (statusIndex != null)
                        {
                            try   { count = statusIndex.Count(); }
                            catch { count = 0; }   // half-open index — report nothing yet
                            finally { ReleaseIndex(); }
                        }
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

                    // Lease the index for the whole search. Reading the reference and then
                    // querying it is not enough on its own: a reindex can dispose the object
                    // between those two steps, or even while the query runs. The lease holds
                    // the rebuild off until this search is done.
                    var index = AcquireIndex();
                    if (!_indexReady || index == null)
                    {
                        if (index != null) ReleaseIndex();
                        PipeProtocol.WriteFrame(pipe,
                            PipeProtocol.MakeBuildingResponse(_buildStatus));
                        return;
                    }

                    try
                    {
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
                        var results = index.Search(q, drive, effectiveLimit, out total);

                        // Apply user-defined folder exclusions at search time — owned by the
                        // library so this host and KitveiHakodeshService behave identically.
                        // Done after the Lucene query so list edits take effect with no rebuild.
                        results = ExcludedFoldersPersistence.Filter(
                            results,
                            ExcludedFoldersPersistence.Load(PathIndex.DefaultIndexPath),
                            ref total);

                        PipeProtocol.WriteFrame(pipe,
                            PipeProtocol.MakeSearchResponse(results, total));
                    }
                    finally
                    {
                        ReleaseIndex();
                    }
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
