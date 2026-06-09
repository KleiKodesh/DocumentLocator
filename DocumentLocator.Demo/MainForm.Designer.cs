namespace DocumentLocator.Demo
{
    partial class MainForm
    {
        private System.ComponentModel.IContainer components = null;

        protected override void Dispose(bool disposing)
        {
            if (disposing && (components != null)) components.Dispose();
            base.Dispose(disposing);
        }

        private void InitializeComponent()
        {
            this.lblQuery    = new System.Windows.Forms.Label();
            this.txtQuery    = new System.Windows.Forms.TextBox();
            this.lblDrive    = new System.Windows.Forms.Label();
            this.cboDrive    = new System.Windows.Forms.ComboBox();
            this.split       = new System.Windows.Forms.SplitContainer();
            this.lvResults   = new System.Windows.Forms.ListView();
            this.colPath     = new System.Windows.Forms.ColumnHeader();
            this.txtError    = new System.Windows.Forms.TextBox();
            this.btnDismiss  = new System.Windows.Forms.Button();
            this.statusStrip = new System.Windows.Forms.StatusStrip();
            this.lblStatus   = new System.Windows.Forms.ToolStripStatusLabel();
            this.progressBar = new System.Windows.Forms.ToolStripProgressBar();
            this.lblCount    = new System.Windows.Forms.ToolStripStatusLabel();

            ((System.ComponentModel.ISupportInitialize)this.split).BeginInit();
            this.split.Panel1.SuspendLayout();
            this.split.Panel2.SuspendLayout();
            this.split.SuspendLayout();
            this.statusStrip.SuspendLayout();
            this.SuspendLayout();

            // ── top bar ───────────────────────────────────────────────────────────

            this.lblQuery.AutoSize = true;
            this.lblQuery.Location = new System.Drawing.Point(12, 15);
            this.lblQuery.Text     = "Search:";

            this.txtQuery.Location     = new System.Drawing.Point(65, 12);
            this.txtQuery.Size         = new System.Drawing.Size(500, 23);
            this.txtQuery.Anchor       = System.Windows.Forms.AnchorStyles.Top
                                       | System.Windows.Forms.AnchorStyles.Left
                                       | System.Windows.Forms.AnchorStyles.Right;
            this.txtQuery.TextChanged += new System.EventHandler(this.TxtQuery_TextChanged);

            this.lblDrive.AutoSize = true;
            this.lblDrive.Location = new System.Drawing.Point(580, 15);
            this.lblDrive.Anchor   = System.Windows.Forms.AnchorStyles.Top
                                   | System.Windows.Forms.AnchorStyles.Right;
            this.lblDrive.Text     = "Drive:";

            this.cboDrive.DropDownStyle        = System.Windows.Forms.ComboBoxStyle.DropDownList;
            this.cboDrive.Location             = new System.Drawing.Point(620, 12);
            this.cboDrive.Size                 = new System.Drawing.Size(80, 23);
            this.cboDrive.Anchor               = System.Windows.Forms.AnchorStyles.Top
                                               | System.Windows.Forms.AnchorStyles.Right;
            this.cboDrive.SelectedIndexChanged += new System.EventHandler(this.CboDrive_SelectedIndexChanged);

            // ── SplitContainer ────────────────────────────────────────────────────

            this.split.Orientation      = System.Windows.Forms.Orientation.Horizontal;
            this.split.SplitterDistance = 420;
            this.split.Panel2MinSize    = 0;
            this.split.IsSplitterFixed  = false;

            // Panel1 — virtual ListView
            this.colPath.Text  = "Path";
            this.colPath.Width = 900;

            this.lvResults.Dock             = System.Windows.Forms.DockStyle.Fill;
            this.lvResults.View             = System.Windows.Forms.View.Details;
            this.lvResults.VirtualMode      = true;
            this.lvResults.FullRowSelect    = true;
            this.lvResults.HideSelection    = false;
            this.lvResults.MultiSelect      = false;
            this.lvResults.HeaderStyle      = System.Windows.Forms.ColumnHeaderStyle.Nonclickable;
            this.lvResults.Columns.Add(this.colPath);
            this.lvResults.RetrieveVirtualItem += new System.Windows.Forms.RetrieveVirtualItemEventHandler(this.LvResults_RetrieveVirtualItem);
            this.lvResults.DoubleClick         += new System.EventHandler(this.LvResults_DoubleClick);
            this.split.Panel1.Controls.Add(this.lvResults);

            // Panel2 — error textbox
            this.txtError.Dock        = System.Windows.Forms.DockStyle.Fill;
            this.txtError.Multiline   = true;
            this.txtError.ReadOnly    = false;
            this.txtError.ScrollBars  = System.Windows.Forms.ScrollBars.Both;
            this.txtError.WordWrap    = false;
            this.txtError.BackColor   = System.Drawing.Color.FromArgb(255, 240, 240);
            this.txtError.ForeColor   = System.Drawing.Color.DarkRed;
            this.txtError.Font        = new System.Drawing.Font("Consolas", 8.5f);
            this.txtError.BorderStyle = System.Windows.Forms.BorderStyle.None;
            this.txtError.TabStop     = false;

            this.btnDismiss.Text      = "✕  Dismiss";
            this.btnDismiss.Dock      = System.Windows.Forms.DockStyle.Bottom;
            this.btnDismiss.Height    = 26;
            this.btnDismiss.FlatStyle = System.Windows.Forms.FlatStyle.Flat;
            this.btnDismiss.Click    += (s, e) => ShowError(null);

            this.split.Panel2.Controls.Add(this.txtError);
            this.split.Panel2.Controls.Add(this.btnDismiss);
            this.split.Panel2Collapsed = true;

            // ── status strip ──────────────────────────────────────────────────────

            this.lblStatus.Spring    = true;
            this.lblStatus.TextAlign = System.Drawing.ContentAlignment.MiddleLeft;
            this.lblStatus.Text      = "Initialising…";
            this.progressBar.Visible = false;
            this.progressBar.Style   = System.Windows.Forms.ProgressBarStyle.Marquee;
            this.progressBar.Width   = 120;
            this.lblCount.AutoSize   = true;
            this.lblCount.Text       = "";
            this.statusStrip.Items.AddRange(new System.Windows.Forms.ToolStripItem[] {
                this.lblStatus, this.progressBar, this.lblCount });

            // ── form ──────────────────────────────────────────────────────────────

            this.AutoScaleDimensions = new System.Drawing.SizeF(7F, 15F);
            this.AutoScaleMode       = System.Windows.Forms.AutoScaleMode.Font;
            this.ClientSize          = new System.Drawing.Size(714, 580);
            this.MinimumSize         = new System.Drawing.Size(500, 400);
            this.Text                = "DocumentLocator Demo";

            this.Controls.Add(this.split);
            this.Controls.Add(this.lblQuery);
            this.Controls.Add(this.txtQuery);
            this.Controls.Add(this.lblDrive);
            this.Controls.Add(this.cboDrive);
            this.Controls.Add(this.statusStrip);

            this.split.Location = new System.Drawing.Point(0, 42);
            this.split.Size     = new System.Drawing.Size(714,
                this.ClientSize.Height - 42 - this.statusStrip.Height);
            this.split.Anchor   = System.Windows.Forms.AnchorStyles.Top
                                 | System.Windows.Forms.AnchorStyles.Bottom
                                 | System.Windows.Forms.AnchorStyles.Left
                                 | System.Windows.Forms.AnchorStyles.Right;

            ((System.ComponentModel.ISupportInitialize)this.split).EndInit();
            this.split.Panel1.ResumeLayout(false);
            this.split.Panel2.ResumeLayout(false);
            this.split.ResumeLayout(false);
            this.statusStrip.ResumeLayout(false);
            this.statusStrip.PerformLayout();
            this.ResumeLayout(false);
            this.PerformLayout();
        }

        private System.Windows.Forms.Label                 lblQuery;
        private System.Windows.Forms.TextBox               txtQuery;
        private System.Windows.Forms.Label                 lblDrive;
        private System.Windows.Forms.ComboBox              cboDrive;
        private System.Windows.Forms.SplitContainer        split;
        private System.Windows.Forms.ListView              lvResults;
        private System.Windows.Forms.ColumnHeader          colPath;
        private System.Windows.Forms.TextBox               txtError;
        private System.Windows.Forms.Button                btnDismiss;
        private System.Windows.Forms.StatusStrip           statusStrip;
        private System.Windows.Forms.ToolStripStatusLabel  lblStatus;
        private System.Windows.Forms.ToolStripProgressBar  progressBar;
        private System.Windows.Forms.ToolStripStatusLabel  lblCount;
    }
}
