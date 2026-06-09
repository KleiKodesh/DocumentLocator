using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using DocumentLocator.Client;

namespace DocumentLocator.Demo
{
    /// <summary>
    /// WinForms demo for the DocumentLocator Service.
    ///
    /// Uses a virtual-mode ListView so the UI never blocks regardless of how
    /// many results come back — 500k paths render with zero overhead because
    /// only the visible rows are ever touched by the control.
    ///
    /// What it demonstrates:
    ///   1. Auto-install  — ServiceBridge.EnsureInstalled() fires a UAC prompt
    ///                      the first time, never again.
    ///   2. Real-time search — every keystroke cancels the previous query and
    ///                         sends a new one to the service via named pipe.
    ///   3. Status feedback — shows service state, build progress, timing.
    ///   4. Open in Explorer — double-click any result.
    /// </summary>
    public partial class MainForm : Form
    {
        private CancellationTokenSource _searchCts;

        // Backing store for the virtual ListView — only assigned on the UI thread.
        private List<string> _results = new List<string>();

        public MainForm()
        {
            InitializeComponent();
            this.Load += OnLoad;
        }

        // ── Startup ───────────────────────────────────────────────────────────────

        private async void OnLoad(object sender, EventArgs e)
        {
            SetStatus("Checking service…", Color.Gray, busy: false);
            txtQuery.Enabled = false;
            cboDrive.Enabled = false;

            cboDrive.Items.Add("All drives");
            foreach (var d in System.IO.DriveInfo.GetDrives())
                if (d.IsReady && d.DriveFormat == "NTFS")
                    cboDrive.Items.Add(d.Name.TrimEnd('\\'));
            cboDrive.SelectedIndex = 0;

            try
            {
                // If a rebuild happened, stop the stale running service so the
                // fresh binary is used on the next start — no UAC needed.
                await Task.Run(() => ServiceBridge.StopIfStale());

                bool installed = await Task.Run(() => ServiceBridge.EnsureInstalled());

                if (!installed)
                {
                    SetStatus("UAC declined — service not installed.", Color.Red, busy: false);
                    ShowError(
                        "Service not installed — the UAC elevation prompt was declined.\n\n" +
                        "To install manually, run as Administrator:\n" +
                        "    DocumentLocator.Service.exe --install");
                    return;
                }

                SetStatus("Starting service…", Color.SteelBlue, busy: true);
                await Task.Run(() => ServiceBridge.StartService());
                await WaitForIndexAsync();
            }
            catch (Exception ex)
            {
                SetStatus("Startup failed — see details below", Color.Red, busy: false);
                ShowError(FullError(ex));
            }
        }

        private async Task WaitForIndexAsync()
        {
            SetStatus("Starting service…", Color.SteelBlue, busy: true);

            while (true)
            {
                try
                {
                    var status = await ServiceBridge.GetStatusAsync(CancellationToken.None);

                    if (status == null)
                    {
                        SetStatus("Waiting for service…", Color.Gray, busy: true);
                        await Task.Delay(1_000);
                        continue;
                    }

                    switch (status.State)
                    {
                        case "ready":
                            ShowError(null);
                            SetStatus(
                                $"Index ready — {status.Count:N0} paths indexed. Type to search.",
                                Color.DarkGreen, busy: false);
                            txtQuery.Enabled = true;
                            cboDrive.Enabled = true;
                            txtQuery.Focus();
                            return;

                        case "error":
                            SetStatus("Index error — see details below", Color.Red, busy: false);
                            ShowError(status.Message);
                            return;

                        default: // "building"
                            ShowError(null);
                            SetStatus(status.Message ?? "Building index…",
                                Color.DarkOrange, busy: true);
                            await Task.Delay(500);
                            break;
                    }
                }
                catch (Exception ex)
                {
                    if (Unwrap(ex) is TimeoutException)
                    {
                        SetStatus("Waiting for service pipe…", Color.Gray, busy: true);
                        await Task.Delay(1_000);
                        continue;
                    }

                    SetStatus("Service unavailable — see details below", Color.Red, busy: false);
                    ShowError(FullError(ex));
                    return;
                }
            }
        }

        // ── Search ────────────────────────────────────────────────────────────────

        private async void TxtQuery_TextChanged(object sender, EventArgs e)
            => await RunSearchAsync();

        private async void CboDrive_SelectedIndexChanged(object sender, EventArgs e)
            => await RunSearchAsync();

        private async Task RunSearchAsync()
        {
            _searchCts?.Cancel();
            _searchCts = new CancellationTokenSource();
            var ct = _searchCts.Token;

            string query = txtQuery.Text.Trim();
            char?  drive = cboDrive.SelectedIndex > 0
                ? cboDrive.SelectedItem.ToString()[0]
                : (char?)null;

            SetResults(null);
            lblCount.Text = "";

            if (string.IsNullOrEmpty(query))
            {
                SetStatus("Type to search…", Color.Gray, busy: false);
                return;
            }

            try
            {
                // Debounce — let fast typists finish a word before hitting the pipe
                await Task.Delay(150, ct);
                ct.ThrowIfCancellationRequested();

                SetStatus("Searching…", Color.SteelBlue, busy: true);

                // Pipe call is fully async — awaiting it keeps the UI thread free
                var sw     = Stopwatch.StartNew();
                var result = await ServiceBridge.SearchAsync(query, drive, ct);
                sw.Stop();

                ct.ThrowIfCancellationRequested();

                switch (result.Status)
                {
                    case "ok":
                        ShowError(null);
                        SetResults(result.Paths);

                        string countLabel = result.Total > result.Paths.Count
                            ? $"{result.Paths.Count:N0} of {result.Total:N0} results"
                            : $"{result.Paths.Count:N0} result(s)";
                        lblCount.Text = countLabel;
                        SetStatus($"✓ {sw.Elapsed.TotalMilliseconds:F0} ms",
                            Color.DarkGreen, busy: false);
                        break;

                    case "building":
                        SetStatus($"⏳ {result.Message}", Color.DarkOrange, busy: true);
                        await Task.Delay(1_500, ct);
                        await RunSearchAsync();
                        break;

                    default:
                        SetStatus("Error — see details below", Color.Red, busy: false);
                        ShowError(result.Message);
                        break;
                }
            }
            catch (OperationCanceledException) { /* superseded by newer keystroke */ }
            catch (Exception ex)
            {
                SetStatus("Error — see details below", Color.Red, busy: false);
                ShowError(FullError(ex));
            }
        }

        // ── Virtual ListView ──────────────────────────────────────────────────────

        // Called by the ListView only for rows that are actually visible.
        private void LvResults_RetrieveVirtualItem(object sender,
            RetrieveVirtualItemEventArgs e)
        {
            e.Item = new ListViewItem(
                e.ItemIndex < _results.Count ? _results[e.ItemIndex] : "");
        }

        // Swap in a new result set in one assignment — no BeginUpdate/EndUpdate loop.
        private void SetResults(List<string> paths)
        {
            _results              = paths ?? new List<string>();
            lvResults.VirtualListSize = _results.Count;
            if (_results.Count > 0) lvResults.EnsureVisible(0);
        }

        // Double-click → open containing folder in Explorer
        private void LvResults_DoubleClick(object sender, EventArgs e)
        {
            if (lvResults.SelectedItems.Count == 0) return;
            string path = lvResults.SelectedItems[0].Text;
            try { Process.Start("explorer.exe", $"/select,\"{path}\""); }
            catch { /* ignore */ }
        }

        // ── Helpers ───────────────────────────────────────────────────────────────

        private void SetStatus(string text, Color color, bool busy)
        {
            if (InvokeRequired) { Invoke((MethodInvoker)(() => SetStatus(text, color, busy))); return; }
            lblStatus.Text      = text;
            lblStatus.ForeColor = color;
            progressBar.Visible = busy;
        }

        private void ShowError(string errorMessage)
        {
            if (InvokeRequired) { Invoke((MethodInvoker)(() => ShowError(errorMessage))); return; }
            bool show = !string.IsNullOrEmpty(errorMessage);
            if (show)
            {
                txtError.Text           = errorMessage;
                split.Panel2Collapsed   = false;
                split.SplitterDistance  = Math.Max(80, split.Height - 180);
            }
            else
            {
                split.Panel2Collapsed = true;
                txtError.Text         = "";
            }
        }

        private static Exception Unwrap(Exception ex)
        {
            while (ex is AggregateException ae && ae.InnerException != null)
                ex = ae.InnerException;
            return ex;
        }

        private static string FullError(Exception ex)
        {
            ex = Unwrap(ex);
            var sb = new System.Text.StringBuilder();
            sb.AppendLine($"{ex.GetType().FullName}: {ex.Message}");
            if (!string.IsNullOrEmpty(ex.StackTrace))
            {
                sb.AppendLine();
                sb.AppendLine(ex.StackTrace);
            }
            for (var inner = ex.InnerException; inner != null; inner = inner.InnerException)
            {
                sb.AppendLine();
                sb.AppendLine($"--- Inner: {inner.GetType().FullName}: {inner.Message}");
                if (!string.IsNullOrEmpty(inner.StackTrace))
                    sb.AppendLine(inner.StackTrace);
            }
            return sb.ToString().TrimEnd();
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            _searchCts?.Cancel();
            base.OnFormClosed(e);
        }
    }
}
