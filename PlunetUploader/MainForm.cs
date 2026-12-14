using System.ComponentModel;

namespace PlunetUploader;

public sealed class MainForm : Form
{
    // ------------------------------------------------------------------ state
    internal readonly PlunetClient Client = new();
    internal int PendingTasks => queue.Pending;
    readonly SerialQueue queue = new();
    readonly Settings settings = Settings.Load();
    bool connected, firstConnect = true, rebuildingTabs, reloginPromptOpen;
    string lastLoginError = "";
    List<LocalTab> tabs = [];
    List<Job> allJobs = [];
    readonly Dictionary<string, List<JobFile>> filesCache = new();   // job key -> files in its !_In folder
    readonly Dictionary<string, string> instructionsCache = new();   // job key -> work instructions (from the popup)
    readonly Dictionary<string, string> instructionsErrors = new();

    /// <summary>A tab is a purely local filter over the job list, by job status.</summary>
    sealed record LocalTab(string Key, string Title, Func<Job, bool> Match, int Count)
    {
        public string Label => $"{Title} ({Count})";
    }
    readonly Dictionary<string, int> uploadedCount = new();
    readonly Dictionary<string, int> busyJobs = new();
    readonly Dictionary<string, (string Text, Color Color)> activity = new();
    int listToken;
    volatile string currentDetailsKey = "";
    List<DataGridViewRow> dropHighlight = [];

    // ------------------------------------------------------------------ controls
    readonly ToolStrip tool = new() { GripStyle = ToolStripGripStyle.Hidden };
    readonly ToolStripButton btnConnect = new("Connect");
    readonly ToolStripButton btnRefresh = new("Refresh (F5)");
    readonly ToolStripButton btnUpload = new("Upload files... (Ctrl+U)");
    readonly ToolStripButton btnDeliver = new("Deliver (Ctrl+Shift+D)");
    readonly ToolStripTextBox txtFilter = new() { Width = 220, ToolTipText = "Filter jobs (Ctrl+F)" };
    readonly ToolStripLabel lblAccount = new("Not connected") { Alignment = ToolStripItemAlignment.Right };
    /// <summary>Left column: tabs + job grid above, Activity list below (same width as the grid).</summary>
    readonly SplitContainer splitBottom = new() { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal, FixedPanel = FixedPanel.Panel2 };
    readonly SplitContainer splitMain = new() { Dock = DockStyle.Fill };
    internal readonly TabControl TabStrip = new() { Dock = DockStyle.Top };
    internal readonly DataGridView Grid = new();
    readonly DataGridViewTextBoxColumn colId = new() { HeaderText = "Job ID", Width = 170 };
    readonly DataGridViewTextBoxColumn colName = new() { HeaderText = "Name", AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill, MinimumWidth = 120 };
    readonly DataGridViewTextBoxColumn colDue = new() { HeaderText = "Due date", Width = 135, ValueType = typeof(DateTime) };
    readonly DataGridViewTextBoxColumn colStatus = new() { HeaderText = "Status", Width = 100 };
    readonly DataGridViewTextBoxColumn colActivity = new() { HeaderText = "Activity", Width = 130 };
    internal readonly Label LblTitle = new() { Dock = DockStyle.Fill, AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft };
    internal readonly RichTextBox TxtDescription = new()
    {
        Dock = DockStyle.Fill, ReadOnly = true, DetectUrls = true, ScrollBars = RichTextBoxScrollBars.Vertical,
        BackColor = SystemColors.Window, BorderStyle = BorderStyle.None,
    };

    /// <summary>Only web links from Plunet's text are opened (never file:, javascript: etc.). Null = don't open.</summary>
    internal static string? SafeLink(string? link)
    {
        var s = (link ?? "").Trim().TrimEnd('.', ',', ';', ')', ']', '>', '"', '\'');
        if (s.StartsWith("www.", StringComparison.OrdinalIgnoreCase)) s = "https://" + s;
        return Uri.TryCreate(s, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps)
            ? u.AbsoluteUri : null;
    }

    void OpenLink(string? link)
    {
        var url = SafeLink(link);
        if (url == null)
        {
            SetStatus($"Not opened (only web links are opened): {link}");
            return;
        }
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Exception e) { ShowError($"Could not open {url}", e); }
    }
    internal readonly Dictionary<string, TextBox> Fields = new();
    internal readonly ListView LvMisc = new() { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, HeaderStyle = ColumnHeaderStyle.Nonclickable };
    internal readonly ListView LvFiles = new() { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, HeaderStyle = ColumnHeaderStyle.Nonclickable };
    readonly Button btnDeleteFile = new() { Text = "Delete selected file", AutoSize = true };
    readonly Button btnUploadBig = new() { Text = "Upload files...", Dock = DockStyle.Fill };
    readonly Button btnDeliverBig = new() { Text = "Deliver", Dock = DockStyle.Fill };
    internal const int MiscLines = 5, FileLines = 3;
    internal TableLayoutPanel DetailsTable = null!;
    GroupBox gMisc = null!, gFiles = null!;
    FlowLayoutPanel fileButtons = null!;
    internal readonly ListView LvActivity = new() { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true };
    readonly StatusStrip status = new();
    readonly ToolStripStatusLabel lblStatus = new() { Spring = true, TextAlign = ContentAlignment.MiddleLeft };
    readonly ToolStripStatusLabel lblActivitySummary = new();
    readonly ToolStripStatusLabel lblCount = new();
    readonly System.Windows.Forms.Timer detailsTimer = new() { Interval = 200 };

    public MainForm()
    {
        Notify = (title, text) => MessageBox.Show(this, text, title, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        Text = "Plunet Uploader";
        Size = new Size(1400, 860);
        MinimumSize = new Size(900, 600);
        StartPosition = FormStartPosition.CenterScreen;
        BuildUi();
        RestoreWindow();
        Shown += (_, _) =>
        {
            ApplySplits();
            Connect();
        };
        FormClosing += OnClosing;
    }

    // ================================================================== UI construction
    void BuildUi()
    {
        tool.Items.AddRange([btnConnect, btnRefresh, new ToolStripSeparator(), btnUpload, btnDeliver,
            new ToolStripSeparator(), new ToolStripLabel("Filter:"), txtFilter, lblAccount]);
        btnConnect.Click += (_, _) => Connect(forceDialog: true);
        btnRefresh.Click += (_, _) => RefreshAll();
        btnUpload.Click += (_, _) => UploadForSelection();
        btnDeliver.Click += (_, _) => DeliverSelection();
        txtFilter.TextChanged += (_, _) => ApplyFilter();

        // ---- left: tabs + grid
        Grid.Dock = DockStyle.Fill;
        Grid.ReadOnly = true;
        Grid.AllowUserToAddRows = Grid.AllowUserToDeleteRows = Grid.AllowUserToResizeRows = false;
        Grid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
        Grid.MultiSelect = true;
        Grid.RowHeadersVisible = false;
        Grid.AllowDrop = true;
        Grid.BackgroundColor = SystemColors.Window;
        Grid.BorderStyle = BorderStyle.None;
        Grid.StandardTab = true;
        Grid.Columns.AddRange(colId, colName, colDue, colStatus, colActivity);
        foreach (DataGridViewColumn c in Grid.Columns) c.SortMode = DataGridViewColumnSortMode.Automatic;
        colDue.DefaultCellStyle.Format = "yyyy-MM-dd  HH:mm";
        Grid.SortCompare += GridSortCompare;
        Grid.CellFormatting += GridCellFormatting;
        Grid.SelectionChanged += (_, _) => OnSelectionChanged();
        Grid.CellDoubleClick += (_, e) => { if (e.RowIndex >= 0) LoadDetailsNow(force: true); };
        Grid.CellMouseDown += (_, e) =>
        {
            if (e.Button != MouseButtons.Right || e.RowIndex < 0 || Grid.Rows[e.RowIndex].Selected) return;
            Grid.ClearSelection();
            Grid.Rows[e.RowIndex].Selected = true;
        };
        Grid.ContextMenuStrip = BuildGridMenu();
        Grid.DragEnter += (_, e) => e.Effect = DroppedFiles(e) != null ? DragDropEffects.Copy : DragDropEffects.None;
        Grid.DragOver += GridDragOver;
        Grid.DragLeave += (_, _) => HighlightDrop([]);
        Grid.DragDrop += GridDragDrop;
        TabStrip.SelectedIndexChanged += (_, _) =>
        {
            if (!rebuildingTabs) ShowCurrentTab();
        };
        splitBottom.Panel1.Controls.Add(Grid);
        splitBottom.Panel1.Controls.Add(TabStrip);
        Grid.BringToFront();

        // ---- left, below the grid: activity
        LvActivity.Columns.Add("Time", 65);
        LvActivity.Columns.Add("Action", 60);
        LvActivity.Columns.Add("Job", 150);
        LvActivity.Columns.Add("File", 220);
        LvActivity.Columns.Add("Status", 300);
        var actMenu = new ContextMenuStrip();
        actMenu.Items.Add("Clear finished", null, (_, _) => ClearFinishedTasks());
        LvActivity.ContextMenuStrip = actMenu;
        var actBox = new GroupBox { Text = "Activity (right-click to clear finished)", Dock = DockStyle.Fill };
        actBox.Controls.Add(LvActivity);
        splitBottom.Panel2.Controls.Add(actBox);
        splitMain.Panel1.Controls.Add(splitBottom);

        // ---- right, full height: details
        splitMain.Panel2.Controls.Add(BuildDetails());
        splitMain.Panel2.Padding = new Padding(6, 0, 2, 0);

        status.Items.AddRange([lblStatus, lblActivitySummary, lblCount]);
        Controls.Add(splitMain);
        Controls.Add(status);
        Controls.Add(tool);
        splitMain.BringToFront();
        foreach (var lv in new[] { LvMisc, LvFiles, LvActivity }) lv.Resize += (_, _) => FitListColumns();
        DpiChanged += (_, _) => BeginInvoke(FitDetailRows);

        detailsTimer.Tick += (_, _) =>
        {
            detailsTimer.Stop();
            LoadDetailsNow();
        };
        ShowNoSelection();
        UpdateActions();
    }

    Control BuildDetails()
    {
        // all spare height goes to the description; the two lists get exactly MiscLines / FileLines rows (FitDetailRows)
        var t = DetailsTable = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 6 };
        t.RowStyles.Add(new RowStyle(SizeType.Absolute, 44));   // 0 title
        t.RowStyles.Add(new RowStyle(SizeType.Percent, 100));   // 1 description
        t.RowStyles.Add(new RowStyle(SizeType.AutoSize));       // 2 job fields
        t.RowStyles.Add(new RowStyle(SizeType.Absolute, 120));  // 3 other information
        t.RowStyles.Add(new RowStyle(SizeType.Absolute, 100));  // 4 uploaded files
        t.RowStyles.Add(new RowStyle(SizeType.Absolute, 44));   // 5 buttons

        LblTitle.Font = new Font(Font.FontFamily, Font.Size + 3, FontStyle.Bold);
        t.Controls.Add(LblTitle, 0, 0);

        var gDesc = new GroupBox { Text = "Description", Dock = DockStyle.Fill };
        TxtDescription.LinkClicked += (_, e) => OpenLink(e.LinkText);
        gDesc.Controls.Add(TxtDescription);
        t.Controls.Add(gDesc, 0, 1);

        var gJob = new GroupBox { Text = "Job", Dock = DockStyle.Fill, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink };
        var kt = new TableLayoutPanel { Dock = DockStyle.Top, ColumnCount = 4, RowCount = 3, AutoSize = true, Padding = new Padding(2, 4, 2, 2) };
        kt.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        kt.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        kt.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        kt.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        (string key, string caption, int row, int col)[] layout =
        [
            ("contact", "Contact person", 0, 0), ("status", "Status", 0, 2),
            ("start", "Start date", 1, 0), ("due", "Due date", 1, 2),
            ("net", "Net quantity", 2, 0), ("price", "Final price", 2, 2),
        ];
        foreach (var (key, caption, row, col) in layout)
        {
            kt.Controls.Add(new Label { Text = caption, AutoSize = true, ForeColor = SystemColors.GrayText, Anchor = AnchorStyles.Left, Margin = new Padding(3, 5, 6, 3) }, col, row);
            var tb = new TextBox { ReadOnly = true, BorderStyle = BorderStyle.None, BackColor = SystemColors.Control, Dock = DockStyle.Fill, TabStop = false, Margin = new Padding(3, 5, 12, 3) };
            Fields[key] = tb;
            kt.Controls.Add(tb, col + 1, row);
        }
        gJob.Controls.Add(kt);
        t.Controls.Add(gJob, 0, 2);

        LvMisc.Columns.Add("Field", 170);
        LvMisc.Columns.Add("Value", 300);
        gMisc = new GroupBox { Text = "Other information", Dock = DockStyle.Fill };
        gMisc.Controls.Add(LvMisc);
        t.Controls.Add(gMisc, 0, 3);

        LvFiles.Columns.Add("File", 260);
        LvFiles.Columns.Add("Size", 80, HorizontalAlignment.Right);
        LvFiles.Columns.Add("Uploaded", 130);
        gFiles = new GroupBox { Text = "Uploaded files (job's !_In folder)", Dock = DockStyle.Fill };
        fileButtons = new FlowLayoutPanel { Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft, AutoSize = true };
        fileButtons.Controls.Add(btnDeleteFile);
        btnDeleteFile.Click += (_, _) => DeleteSelectedFiles();
        gFiles.Controls.Add(LvFiles);
        gFiles.Controls.Add(fileButtons);
        LvFiles.BringToFront();
        t.Controls.Add(gFiles, 0, 4);

        var bt = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Margin = Padding.Empty };
        bt.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        bt.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        btnUploadBig.Font = btnDeliverBig.Font = new Font(Font, FontStyle.Bold);
        btnUploadBig.Click += (_, _) => UploadForSelection();
        btnDeliverBig.Click += (_, _) => DeliverSelection();
        bt.Controls.Add(btnUploadBig, 0, 0);
        bt.Controls.Add(btnDeliverBig, 1, 0);
        t.Controls.Add(bt, 0, 5);

        EnableDetailsDrop(t);
        FitDetailRows();
        return t;
    }

    /// <summary>Height of a details-view ListView (incl. border) that shows exactly <paramref name="lines"/> rows
    /// below its header, measured with a throwaway list of the same font so it is right at any DPI.</summary>
    static int ListHeightFor(ListView lv, int lines)
    {
        using var probe = new ListView
        {
            View = View.Details, HeaderStyle = lv.HeaderStyle, Font = lv.Font, BorderStyle = lv.BorderStyle,
            Size = new Size(400, 400), Scrollable = false,
        };
        probe.Columns.Add("x", 100);
        probe.Items.Add("x");
        _ = probe.Handle;
        var r = probe.GetItemRect(0);                       // r.Top = header height
        int border = probe.Height - probe.ClientSize.Height;
        return r.Top + lines * r.Height + border;
    }

    /// <summary>Gives "Other information" room for exactly MiscLines rows and "Uploaded files" exactly FileLines rows
    /// (plus the delete button); everything else goes to the description.</summary>
    internal void FitDetailRows()
    {
        static int Chrome(GroupBox g) => g.Height - g.DisplayRectangle.Height + g.Margin.Vertical;
        DetailsTable.RowStyles[3].Height = ListHeightFor(LvMisc, MiscLines) + Chrome(gMisc);
        DetailsTable.RowStyles[4].Height = ListHeightFor(LvFiles, FileLines) + Chrome(gFiles) +
                                           fileButtons.GetPreferredSize(Size.Empty).Height;
    }

    ContextMenuStrip BuildGridMenu()
    {
        var m = new ContextMenuStrip();
        m.Items.Add("Upload files...", null, (_, _) => UploadForSelection());
        m.Items.Add("Deliver", null, (_, _) => DeliverSelection());
        m.Items.Add(new ToolStripSeparator());
        m.Items.Add("Copy job ID(s)", null, (_, _) =>
        {
            var ids = string.Join(Environment.NewLine, SelectedJobs().Select(j => j.Id));
            if (ids != "") Clipboard.SetText(ids);
        });
        m.Items.Add("Reload details", null, (_, _) => LoadDetailsNow(force: true));
        m.Items.Add(new ToolStripSeparator());
        m.Items.Add("Refresh", null, (_, _) => RefreshAll());
        return m;
    }

    void FitListColumns()
    {
        // the last column fills the width, always leaving room for a vertical scroll bar: otherwise a scroll bar
        // appearing later would add a horizontal one, which hides a row of the short lists
        foreach (var lv in new[] { LvMisc, LvFiles, LvActivity })
            if (lv.Columns.Count > 0 && lv.Width > 50)
            {
                int others = 0;
                for (int i = 0; i < lv.Columns.Count - 1; i++) others += lv.Columns[i].Width;
                int inner = lv.Width - 2 * SystemInformation.Border3DSize.Width -
                            SystemInformation.GetVerticalScrollBarWidthForDpi(lv.DeviceDpi) - 2;
                lv.Columns[^1].Width = Math.Max(80, inner - others);
            }
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        switch (keyData)
        {
            case Keys.F5: RefreshAll(); return true;
            case Keys.Control | Keys.U: UploadForSelection(); return true;
            case Keys.Control | Keys.Shift | Keys.D: DeliverSelection(); return true;
            case Keys.Control | Keys.F:
                txtFilter.Focus();
                txtFilter.SelectAll();
                return true;
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    // ================================================================== window state
    void RestoreWindow()
    {
        if (settings.WindowBounds is [var x, var y, var w, var h] && w > 400 && h > 300)
        {
            var r = new Rectangle(x, y, w, h);
            if (Screen.AllScreens.Any(s => s.WorkingArea.IntersectsWith(r)))
            {
                StartPosition = FormStartPosition.Manual;
                Bounds = r;
            }
        }
        if (settings.Maximized) WindowState = FormWindowState.Maximized;
    }

    void ApplySplits()
    {
        try
        {
            splitBottom.SplitterDistance = settings.BottomSplit > 200 && settings.BottomSplit < splitBottom.Height - 60
                ? settings.BottomSplit : Math.Max(200, splitBottom.Height - 170);
            splitMain.SplitterDistance = settings.MainSplit > 300 && settings.MainSplit < splitMain.Width - 300
                ? settings.MainSplit : (int)(splitMain.Width * 0.55);
        }
        catch (InvalidOperationException) { }
        FitDetailRows();
        FitListColumns();
        FitTabStrip();
    }

    void FitTabStrip()
    {
        if (TabStrip.TabCount > 0 && TabStrip.IsHandleCreated)
            TabStrip.Height = TabStrip.GetTabRect(0).Bottom + 3;
        else
            TabStrip.Height = TabStrip.ItemSize.Height + 6;
    }

    void OnClosing(object? sender, FormClosingEventArgs e)
    {
        if (queue.Pending > 0 &&
            MessageBox.Show(this, $"{queue.Pending} task(s) are still running or queued. Quit anyway?", "Quit",
                MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes)
        {
            e.Cancel = true;
            return;
        }
        settings.Maximized = WindowState == FormWindowState.Maximized;
        var b = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
        settings.WindowBounds = [b.X, b.Y, b.Width, b.Height];
        settings.MainSplit = splitMain.SplitterDistance;
        settings.BottomSplit = splitBottom.SplitterDistance;
        if (CurrentTab() is { } tab) settings.LastTab = tab.Title;
        settings.Save();
        try { Task.Run(() => Client.LogoutAsync()).Wait(3000); }
        catch (Exception) { /* closing anyway */ }
    }

    // ================================================================== helpers
    void SetStatus(string text) => lblStatus.Text = text;

    void ShowError(string title, Exception e)
    {
        Log.Error(title, e);
        SetStatus($"{title}: {e.Message}");
        if (e is NotLoggedInException && !reloginPromptOpen)
        {
            reloginPromptOpen = true;
            connected = false;
            lblAccount.Text = "Session expired";
            UpdateActions();
            var r = MessageBox.Show(this, $"{e.Message}\n\nLog in again?", "Not logged in", MessageBoxButtons.YesNo,
                MessageBoxIcon.Warning);
            reloginPromptOpen = false;
            if (r == DialogResult.Yes) Connect(forceDialog: true);
        }
    }

    LocalTab? CurrentTab() => TabStrip.SelectedIndex >= 0 && TabStrip.SelectedIndex < tabs.Count ? tabs[TabStrip.SelectedIndex] : null;

    internal List<Job> SelectedJobs() =>
        Grid.SelectedRows.Cast<DataGridViewRow>().OrderBy(r => r.Index).Select(r => (Job)r.Tag!).ToList();

    void UpdateActions()
    {
        int n = SelectedJobs().Count;
        btnUpload.Enabled = btnUploadBig.Enabled = connected && n > 0;
        btnDeliver.Enabled = btnDeliverBig.Enabled = connected && n > 0;
        btnRefresh.Enabled = connected;
        btnDeliverBig.Text = n <= 1 ? "Deliver" : $"Deliver {n} jobs";
        btnUploadBig.Text = n <= 1 ? "Upload files..." : $"Upload files to {n} jobs...";
        if (n == 1)
        {
            var d = PlunetClient.BasicDetails(SelectedJobs()[0]);
            btnUploadBig.Enabled &= d.CanUpload;
            btnDeliverBig.Enabled &= d.CanDeliver;
        }
        int shown = Grid.Rows.Cast<DataGridViewRow>().Count(r => r.Visible);
        lblCount.Text = (shown == Grid.Rows.Count ? $"{Grid.Rows.Count} jobs" : $"{shown} of {Grid.Rows.Count} jobs") +
                        (n > 0 ? $", {n} selected" : "");
    }

    void Busy(string key, int delta)
    {
        busyJobs[key] = busyJobs.GetValueOrDefault(key) + delta;
        if (busyJobs[key] <= 0) busyJobs.Remove(key);
    }

    void SetActivity(string key, string text, Color color)
    {
        if (text == "") activity.Remove(key);
        else activity[key] = (text, color);
        foreach (DataGridViewRow r in Grid.Rows)
            if (((Job)r.Tag!).Key == key) r.Cells[colActivity.Index].Value = text;
    }

    static readonly Color Blue = Color.RoyalBlue, Green = Color.ForestGreen, Red = Color.Firebrick, Orange = Color.DarkOrange;

    // ================================================================== connect / tabs / lists
    async void Connect(bool forceDialog = false)
    {
        var url = settings.Url;
        var user = settings.User;
        var pw = settings.Password;
        bool silent = !forceDialog && firstConnect && url != "" && user != "" && pw != "";
        firstConnect = false;
        if (!silent)
        {
            using var dlg = new LoginForm(settings, lastLoginError);
            if (dlg.ShowDialog(this) != DialogResult.OK)
            {
                SetStatus("Not connected");
                return;
            }
            (url, user, pw) = (dlg.Url, dlg.User, dlg.Password);
        }
        SetStatus("Connecting...");
        lblAccount.Text = "Connecting...";
        btnConnect.Enabled = false;
        try
        {
            var who = await queue.Run(() => Client.ConnectAsync(url, user, pw));
            connected = true;
            lastLoginError = "";
            lblAccount.Text = $"Connected as {who}";
            SetStatus("Connected");
            UpdateActions();
            await LoadAllJobs();
        }
        catch (Exception e)
        {
            connected = false;
            lastLoginError = e.Message;
            lblAccount.Text = "Not connected";
            Log.Error("Login failed", e);
            SetStatus($"Login failed: {e.Message}");
            UpdateActions();
            if (!forceDialog || silent) BeginInvoke(() => Connect(forceDialog: true));   // let the user fix it
            else MessageBox.Show(this, e.Message, "Login failed", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally { btnConnect.Enabled = true; }
    }

    static string StatusKey(string status) => status.Trim().ToLowerInvariant();
    static bool IsInProgress(Job j) => StatusKey(j.Status) is "in progress" or "overdue";

    /// <summary>All / In progress (incl. overdue) / Delivered / Approved, plus one tab per any other status present.</summary>
    static List<LocalTab> BuildTabs(List<Job> jobs)
    {
        LocalTab Exact(string key, string title) =>
            new(key, title, j => StatusKey(j.Status) == key, jobs.Count(j => StatusKey(j.Status) == key));
        var res = new List<LocalTab>
        {
            new("all", "All", _ => true, jobs.Count),
            new("in progress", "In progress", IsInProgress, jobs.Count(IsInProgress)),
            Exact("delivered", "Delivered"),
            Exact("approved", "Approved"),
        };
        var known = new HashSet<string> { "in progress", "overdue", "delivered", "approved" };
        foreach (var g in jobs.GroupBy(j => StatusKey(j.Status)).Where(g => g.Key != "" && !known.Contains(g.Key)).OrderBy(g => g.Key))
        {
            var key = g.Key;
            res.Add(new LocalTab(key, g.First().Status.Trim(), j => StatusKey(j.Status) == key, g.Count()));
        }
        return res;
    }

    /// <summary>One request for all jobs; tabs and their counts are computed locally from the job status.</summary>
    async Task LoadAllJobs()
    {
        int token = ++listToken;
        SetStatus("Loading jobs...");
        try
        {
            var jobs = await queue.Run(() => Client.ListAllJobsAsync());
            if (token != listToken) return;
            allJobs = jobs;
            var newTabs = BuildTabs(jobs);
            var currentKey = CurrentTab()?.Key ?? settings.LastTab.Trim().ToLowerInvariant();
            rebuildingTabs = true;
            try
            {
                if (newTabs.Select(t => t.Key).SequenceEqual(tabs.Select(t => t.Key)))
                    for (int i = 0; i < newTabs.Count; i++) TabStrip.TabPages[i].Text = newTabs[i].Label;
                else
                {
                    TabStrip.TabPages.Clear();
                    foreach (var t in newTabs) TabStrip.TabPages.Add(new TabPage(t.Label));
                }
                tabs = newTabs;
                int idx = Math.Max(0, tabs.FindIndex(t => t.Key == currentKey));
                if (TabStrip.SelectedIndex != idx) TabStrip.SelectedIndex = idx;
            }
            finally { rebuildingTabs = false; }
            FitTabStrip();
            ShowCurrentTab();
            SetStatus($"{jobs.Count} jobs loaded at {DateTime.Now:HH:mm}");
        }
        catch (Exception e)
        {
            if (token == listToken) ShowError("Could not load the job list", e);
        }
    }

    void ShowCurrentTab()
    {
        var tab = CurrentTab();
        ShowJobs(tab == null ? allJobs : allJobs.Where(tab.Match).ToList());
    }

    void RefreshAll()
    {
        if (!connected) return;
        filesCache.Clear();
        instructionsCache.Clear();
        instructionsErrors.Clear();
        _ = LoadAllJobs();
    }

    void ShowJobs(List<Job> jobs)
    {
        var keep = SelectedJobs().Select(j => j.Key).ToHashSet();
        var sortCol = Grid.SortedColumn ?? colDue;
        var sortDir = Grid.SortOrder == SortOrder.Descending ? ListSortDirection.Descending : ListSortDirection.Ascending;
        Grid.SuspendLayout();
        Grid.Rows.Clear();
        var rows = new List<DataGridViewRow>(jobs.Count);
        foreach (var j in jobs)
        {
            var r = new DataGridViewRow();
            r.CreateCells(Grid, j.Id, j.Name, (object?)j.Due ?? DBNull.Value, j.Status, activity.GetValueOrDefault(j.Key).Text ?? "");
            r.Tag = j;
            if (!j.DueHasTime) r.Cells[colDue.Index].Style.Format = "yyyy-MM-dd";
            rows.Add(r);
        }
        Grid.Rows.AddRange(rows.ToArray());
        Grid.Sort(sortCol, sortDir);
        colStatus.Visible = jobs.Select(j => j.Status).Distinct().Count() > 1;
        Grid.ClearSelection();
        Grid.CurrentCell = null;
        foreach (DataGridViewRow r in Grid.Rows)
            if (keep.Contains(((Job)r.Tag!).Key)) r.Selected = true;
        Grid.ResumeLayout();
        ApplyFilter();
        OnSelectionChanged();
    }

    void ApplyFilter()
    {
        var f = txtFilter.Text.Trim();
        Grid.CurrentCell = null;
        foreach (DataGridViewRow r in Grid.Rows)
        {
            var j = (Job)r.Tag!;
            r.Visible = f == "" || $"{j.Id} {j.Name} {j.Status} {j.DueDisplay}".Contains(f, StringComparison.OrdinalIgnoreCase);
        }
        UpdateActions();
    }

    void GridSortCompare(object? sender, DataGridViewSortCompareEventArgs e)
    {
        if (e.Column != colDue) return;
        var a = e.CellValue1 as DateTime?;
        var b = e.CellValue2 as DateTime?;
        e.SortResult = (a ?? DateTime.MaxValue).CompareTo(b ?? DateTime.MaxValue);
        e.Handled = true;
    }

    static readonly string[] DoneWords = ["deliver", "approv", "invoic", "complet", "cancel"];

    void GridCellFormatting(object? sender, DataGridViewCellFormattingEventArgs e)
    {
        if (e.RowIndex < 0 || e.CellStyle == null) return;
        var job = (Job)Grid.Rows[e.RowIndex].Tag!;
        if (e.ColumnIndex == colDue.Index && job.Due is { } due &&
            !DoneWords.Any(w => job.Status.Contains(w, StringComparison.OrdinalIgnoreCase)))
        {
            var left = due - DateTime.Now;
            if (left < TimeSpan.Zero) e.CellStyle.ForeColor = Red;
            else if (left < TimeSpan.FromHours(24)) e.CellStyle.ForeColor = Orange;
        }
        else if (e.ColumnIndex == colActivity.Index && activity.TryGetValue(job.Key, out var a))
            e.CellStyle.ForeColor = a.Color;
    }

    // ================================================================== details
    void OnSelectionChanged()
    {
        UpdateActions();
        var jobs = SelectedJobs();
        if (jobs.Count == 0)
        {
            currentDetailsKey = "";
            ShowNoSelection();
        }
        else if (jobs.Count == 1)
        {
            currentDetailsKey = jobs[0].Key;
            ShowDetails(jobs[0]);                        // instant: everything comes from the job list
            if (!filesCache.ContainsKey(jobs[0].Key) || !instructionsCache.ContainsKey(jobs[0].Key))
            {
                detailsTimer.Stop();                     // work instructions + file list need requests
                detailsTimer.Start();
            }
        }
        else
        {
            currentDetailsKey = "";
            ShowMulti(jobs);
        }
    }

    void ClearDetails()
    {
        foreach (var tb in Fields.Values) tb.Text = "";
        LvMisc.Items.Clear();
        LvFiles.Items.Clear();
        btnDeleteFile.Enabled = false;
    }

    void ShowNoSelection()
    {
        ClearDetails();
        LblTitle.Text = "";
        TxtDescription.Text = "Select a job on the left." + Environment.NewLine + Environment.NewLine +
                              "Ctrl/Shift-click to select several jobs, then drop files onto them to upload to all of them.";
    }

    void ShowMulti(List<Job> jobs)
    {
        ClearDetails();
        LblTitle.Text = $"{jobs.Count} jobs selected";
        TxtDescription.Text = string.Join(Environment.NewLine, jobs.Select(j => $"{j.Id}    {j.DueDisplay}    {j.Status}    {j.Name}"));
    }

    internal void ShowDetails(Job job, string? filesError = null)
    {
        if (currentDetailsKey != job.Key) return;
        var d = PlunetClient.BasicDetails(job);
        LblTitle.Text = $"{job.Id}  ·  {job.Name}";
        var text = instructionsCache.TryGetValue(job.Key, out var wi)
            ? (wi != "" ? wi : "(This job has no work instructions.)\n\nDescription: " + d.Description)
            : instructionsErrors.TryGetValue(job.Key, out var we)
                ? $"(Could not read the work instructions: {we})\n\nDescription: {d.Description}"
                : "Loading work instructions...";
        TxtDescription.Text = text.Replace("\r\n", "\n").Replace("\n", Environment.NewLine);
        Fields["contact"].Text = d.ContactPerson;
        Fields["status"].Text = d.Status;
        Fields["start"].Text = d.StartDate;
        Fields["due"].Text = d.DueDate;
        Fields["net"].Text = d.NetQuantity;
        Fields["price"].Text = d.FinalPrice;
        LvMisc.BeginUpdate();
        LvMisc.Items.Clear();
        foreach (var (k, v) in d.Misc) LvMisc.Items.Add(new ListViewItem([k, v]));
        LvMisc.EndUpdate();
        LvFiles.BeginUpdate();
        LvFiles.Items.Clear();
        var files = filesCache.GetValueOrDefault(job.Key);
        if (files != null)
            foreach (var f in files) LvFiles.Items.Add(new ListViewItem([f.Name, HumanSize(f.Size), f.Date]) { Tag = f });
        var note = filesError != null ? "(could not read files: " + filesError + ")"
            : files == null ? "(loading file list...)" : files.Count == 0 ? "(no files uploaded yet)" : null;
        if (note != null) LvFiles.Items.Add(new ListViewItem(note) { ForeColor = SystemColors.GrayText });
        LvFiles.EndUpdate();
        btnDeleteFile.Enabled = files is { Count: > 0 } && d.CanUpload;
        FitListColumns();
        UpdateActions();
    }

    /// <summary>Loads (once per job, then cached) the work instructions and the file list of the selected job.</summary>
    async void LoadDetailsNow(bool force = false)
    {
        var jobs = SelectedJobs();
        if (jobs.Count != 1) return;
        var job = jobs[0];
        currentDetailsKey = job.Key;
        if (force)
        {
            filesCache.Remove(job.Key);
            instructionsCache.Remove(job.Key);
            instructionsErrors.Remove(job.Key);
        }
        ShowDetails(job);
        if (!instructionsCache.ContainsKey(job.Key)) LoadInstructions(job);
        if (filesCache.ContainsKey(job.Key)) return;
        try
        {
            // skipped if the user already moved on to another job while this was queued
            var files = await queue.Run(async () => currentDetailsKey == job.Key ? await Client.ListUploadedFilesAsync(job) : null);
            if (files == null) return;
            filesCache[job.Key] = files;
            ShowDetails(job);
        }
        catch (Exception e)
        {
            ShowDetails(job, e.Message);
            ShowError($"Files of {job.Id}", e);
        }
    }

    async void LoadInstructions(Job job)
    {
        instructionsErrors.Remove(job.Key);
        try
        {
            // skipped if the user already moved on to another job while this was queued
            var text = await queue.Run(async () => currentDetailsKey == job.Key ? await Client.GetWorkInstructionsAsync(job) : null);
            if (text == null) return;
            instructionsCache[job.Key] = text;
        }
        catch (Exception e)
        {
            instructionsErrors[job.Key] = e.Message;
            Log.Error($"Work instructions of {job.Id}", e);
        }
        ShowDetails(job);
    }

    void InvalidateDetails(Job job)
    {
        filesCache.Remove(job.Key);
        if (currentDetailsKey == job.Key) LoadDetailsNow();
    }

    internal static string HumanSize(long? n)
    {
        if (n == null) return "";
        double v = n.Value;
        string[] units = ["B", "KB", "MB", "GB"];
        int u = 0;
        while (v >= 1024 && u < units.Length - 1)
        {
            v /= 1024;
            u++;
        }
        return u == 0 ? $"{v:0} B" : $"{v:0.0} {units[u]}";
    }

    // ================================================================== drag & drop
    static string[]? DroppedFiles(DragEventArgs e) =>
        e.Data?.GetDataPresent(DataFormats.FileDrop) == true ? e.Data.GetData(DataFormats.FileDrop) as string[] : null;

    List<DataGridViewRow> DropRows(DragEventArgs e)
    {
        var p = Grid.PointToClient(new Point(e.X, e.Y));
        var hit = Grid.HitTest(p.X, p.Y);
        var selected = Grid.SelectedRows.Cast<DataGridViewRow>().OrderBy(r => r.Index).ToList();
        if (hit.RowIndex >= 0)
        {
            var row = Grid.Rows[hit.RowIndex];
            return row.Selected ? selected : [row];
        }
        return selected;
    }

    void HighlightDrop(List<DataGridViewRow> rows)
    {
        foreach (var r in dropHighlight) r.DefaultCellStyle.BackColor = Color.Empty;
        dropHighlight = rows.Where(r => !r.Selected).ToList();
        foreach (var r in dropHighlight) r.DefaultCellStyle.BackColor = Color.LightSkyBlue;
    }

    void GridDragOver(object? sender, DragEventArgs e)
    {
        if (DroppedFiles(e) == null)
        {
            e.Effect = DragDropEffects.None;
            return;
        }
        var rows = DropRows(e);
        HighlightDrop(rows);
        e.Effect = rows.Count > 0 ? DragDropEffects.Copy : DragDropEffects.None;
        SetStatus(rows.Count == 0 ? "Drop on a job" : rows.Count == 1
            ? $"Drop to upload to {((Job)rows[0].Tag!).Id}" : $"Drop to upload to {rows.Count} selected jobs");
    }

    void GridDragDrop(object? sender, DragEventArgs e)
    {
        var files = DroppedFiles(e);
        var rows = DropRows(e);
        HighlightDrop([]);
        if (files == null || rows.Count == 0) return;
        if (rows.Count == 1 && !rows[0].Selected)
        {
            Grid.ClearSelection();
            rows[0].Selected = true;
        }
        var jobs = rows.Select(r => (Job)r.Tag!).ToList();
        BeginInvoke(() => StartUpload(files, jobs));   // leave the OLE drop handler before showing dialogs
    }

    void EnableDetailsDrop(Control c)
    {
        c.AllowDrop = true;
        c.DragEnter += (_, e) =>
            e.Effect = DroppedFiles(e) != null && SelectedJobs().Count > 0 ? DragDropEffects.Copy : DragDropEffects.None;
        c.DragDrop += (_, e) =>
        {
            var files = DroppedFiles(e);
            var jobs = SelectedJobs();
            if (files != null && jobs.Count > 0) BeginInvoke(() => StartUpload(files, jobs));
        };
        foreach (Control child in c.Controls) EnableDetailsDrop(child);
    }

    // ================================================================== activity list
    sealed class TaskItem(ListViewItem item)
    {
        public readonly ListViewItem Item = item;
        public bool Finished;
    }

    TaskItem AddTask(string action, string jobId, string file)
    {
        var it = new ListViewItem([DateTime.Now.ToString("HH:mm:ss"), action, jobId, file, "Queued"]) { UseItemStyleForSubItems = false };
        it.SubItems[4].ForeColor = SystemColors.GrayText;
        LvActivity.Items.Add(it);
        it.EnsureVisible();
        var t = new TaskItem(it);
        it.Tag = t;
        UpdateActivitySummary();
        return t;
    }

    void TaskStart(TaskItem t)
    {
        if (t.Finished) return;
        t.Item.SubItems[4].Text = "Running...";
        t.Item.SubItems[4].ForeColor = Blue;
        t.Item.EnsureVisible();
    }

    void TaskProgress(TaskItem t, long sent, long total)
    {
        if (t.Finished || total <= 0) return;
        t.Item.SubItems[4].Text = $"Uploading {100.0 * sent / total:0} %  ({HumanSize(sent)} of {HumanSize(total)})";
    }

    void TaskDone(TaskItem t, bool? ok, string message = "")
    {
        t.Finished = true;
        var (text, color) = ok switch
        {
            true => ("Done", Green), false => ("FAILED", Red), null => ("Skipped", Orange),
        };
        t.Item.SubItems[4].Text = text + (message != "" ? " - " + message : "");
        t.Item.SubItems[4].ForeColor = color;
        UpdateActivitySummary();
    }

    void ClearFinishedTasks()
    {
        foreach (var it in LvActivity.Items.Cast<ListViewItem>().Where(i => ((TaskItem)i.Tag!).Finished).ToList())
            LvActivity.Items.Remove(it);
        UpdateActivitySummary();
    }

    void UpdateActivitySummary()
    {
        var items = LvActivity.Items.Cast<ListViewItem>().Select(i => (TaskItem)i.Tag!).ToList();
        int run = items.Count(t => !t.Finished);
        int failed = items.Count(t => t.Finished && t.Item.SubItems[4].Text.StartsWith("FAILED"));
        lblActivitySummary.Text = (run > 0 ? $"{run} task(s) queued/running" : "") + (failed > 0 ? $"   {failed} FAILED" : "");
        lblActivitySummary.ForeColor = failed > 0 ? Red : SystemColors.ControlText;
    }

    // ================================================================== upload
    void UploadForSelection()
    {
        var jobs = SelectedJobs();
        if (jobs.Count == 0 || !connected) return;
        using var dlg = new OpenFileDialog
        {
            Multiselect = true, Title = $"Files to upload to {jobs.Count} job(s)",
            InitialDirectory = Directory.Exists(settings.LastDir) ? settings.LastDir : "",
        };
        if (dlg.ShowDialog(this) != DialogResult.OK || dlg.FileNames.Length == 0) return;
        settings.LastDir = Path.GetDirectoryName(dlg.FileNames[0]) ?? "";
        StartUpload(dlg.FileNames, jobs);
    }

    static readonly string[] SkipNames = ["thumbs.db", "desktop.ini", ".ds_store"];

    static List<string> ExpandPaths(IEnumerable<string> paths)
    {
        var res = new List<string>();
        foreach (var p in paths)
        {
            IEnumerable<string> files = Directory.Exists(p)
                ? Directory.EnumerateFiles(p, "*", SearchOption.AllDirectories).Order()
                : File.Exists(p) ? [p] : [];
            foreach (var f in files)
            {
                var n = Path.GetFileName(f).ToLowerInvariant();
                if (SkipNames.Contains(n) || n.StartsWith("~$") || res.Contains(f)) continue;
                res.Add(f);
            }
        }
        return res;
    }

    sealed class Batch(List<Job> jobs, bool deliver)
    {
        public readonly List<Job> Jobs = jobs;
        public readonly bool Deliver = deliver;
        public int Remaining;
        public readonly Dictionary<string, (int Total, int Done, int Failed)> PerJob = new();
        public readonly List<Job> Delivered = [], NotDelivered = [];
    }

    /// <summary>Queued/running upload tasks per job. A delivery queued after them checks their outcome.</summary>
    readonly Dictionary<string, List<Task>> pendingUploads = new();

    /// <summary>Shows important messages; replaceable by tests.</summary>
    internal Action<string, string> Notify;

    sealed class DeliverySkippedException() : Exception("not delivered because an upload to this job failed");

    /// <summary>Uploads right away - no confirmation (a wrong file can simply be deleted again).</summary>
    internal void StartUpload(IEnumerable<string> paths, List<Job> jobs)
    {
        if (!connected)
        {
            SetStatus("Connect to Plunet first.");
            return;
        }
        if (jobs.Count == 0)
        {
            SetStatus("Select the job(s) first, or drop the files directly onto a job.");
            return;
        }
        var files = ExpandPaths(paths);
        if (files.Count == 0)
        {
            SetStatus("Nothing to upload - no files in what was dropped.");
            return;
        }
        var batch = new Batch(jobs, false);
        foreach (var j in jobs)
        {
            if (!PlunetClient.BasicDetails(j).CanUpload)
            {
                TaskDone(AddTask("Upload", j.Id, $"{files.Count} file(s)"), null, $"status '{j.Status}' does not allow uploads");
                continue;
            }
            batch.PerJob[j.Key] = (files.Count, 0, 0);
            SetActivity(j.Key, "queued", SystemColors.GrayText);
            var existing = filesCache.GetValueOrDefault(j.Key)?.Select(f => f.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < files.Count; i++)
                QueueUpload(batch, j, files[i], i + 1, existing?.Contains(Path.GetFileName(files[i])) == true);
        }
        if (batch.Remaining > 0)
            SetStatus($"Uploading {files.Count} file(s) to {batch.PerJob.Count} job(s)...");
    }

    void QueueUpload(Batch b, Job job, string file, int idx, bool duplicate)
    {
        var t = AddTask("Upload", job.Id, Path.GetFileName(file));
        Busy(job.Key, +1);
        b.Remaining++;
        int total = b.PerJob[job.Key].Total;
        var progress = new Progress<(long Sent, long Total)>(p => TaskProgress(t, p.Sent, p.Total));
        var task = queue.Run(() => Client.UploadAsync(job, file, progress), onStart: () =>
        {
            TaskStart(t);
            SetActivity(job.Key, $"uploading {idx}/{total}", Blue);
        });
        if (!pendingUploads.TryGetValue(job.Key, out var list)) pendingUploads[job.Key] = list = [];
        list.Add(task);
        _ = FinishUpload(task, b, t, job, file, duplicate);
    }

    async Task FinishUpload(Task task, Batch b, TaskItem t, Job job, string file, bool duplicate)
    {
        Exception? err = null;
        try { await task; }
        catch (Exception e) { err = e; }
        Busy(job.Key, -1);
        if (pendingUploads.TryGetValue(job.Key, out var list) && list.Remove(task) && list.Count == 0)
            pendingUploads.Remove(job.Key);
        var (total, done, failed) = b.PerJob[job.Key];
        if (err != null)
        {
            failed++;
            TaskDone(t, false, err.Message);
            ShowError($"Upload of {Path.GetFileName(file)} to {job.Id} failed", err);
        }
        else
        {
            done++;
            uploadedCount[job.Key] = uploadedCount.GetValueOrDefault(job.Key) + 1;
            TaskDone(t, true, duplicate ? "a file with this name was already there; Plunet keeps both (the new one gets a number, e.g. name.01.ext)" : "");
        }
        b.PerJob[job.Key] = (total, done, failed);
        if (done + failed == total)
        {
            SetActivity(job.Key, failed > 0 ? $"{failed} upload(s) failed" : $"{uploadedCount[job.Key]} uploaded",
                failed > 0 ? Red : Green);
            InvalidateDetails(job);
        }
        BatchStep(b);
    }

    void DeleteSelectedFiles()
    {
        var jobs = SelectedJobs();
        if (jobs.Count != 1) return;
        var job = jobs[0];
        var files = LvFiles.SelectedItems.Cast<ListViewItem>().Select(i => i.Tag).OfType<JobFile>().ToList();
        if (files.Count == 0) return;
        if (MessageBox.Show(this, $"Delete {string.Join(", ", files.Select(f => f.Name))} from job {job.Id}?", "Delete file",
                MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
        foreach (var f in files)
        {
            var t = AddTask("Delete", job.Id, f.Name);
            Busy(job.Key, +1);
            var task = queue.Run(() => Client.DeleteFileAsync(job, f), () => TaskStart(t));
            _ = FinishSimple(task, t, job, $"Could not delete {f.Name}");
        }
    }

    async Task FinishSimple(Task task, TaskItem t, Job job, string errorTitle)
    {
        try
        {
            await task;
            TaskDone(t, true);
        }
        catch (Exception e)
        {
            TaskDone(t, false, e.Message);
            ShowError(errorTitle, e);
        }
        Busy(job.Key, -1);
        InvalidateDetails(job);
    }

    // ================================================================== deliver
    /// <summary>Delivers the selected jobs right away (no confirmation, no delivery comment).</summary>
    internal void DeliverSelection()
    {
        var jobs = SelectedJobs();
        if (jobs.Count == 0 || !connected) return;
        DeliverJobs(jobs);
    }

    readonly HashSet<string> pendingDeliveries = new();

    /// <summary>Queues the final delivery of the jobs (after any of their uploads still in the queue).
    /// Jobs that obviously can't or shouldn't be delivered are skipped and listed in the Activity list.</summary>
    internal void DeliverJobs(List<Job> jobs)
    {
        var batch = new Batch(jobs, true);
        int skipped = 0;
        foreach (var j in jobs)
        {
            string? skip = null;
            if (pendingDeliveries.Contains(j.Key)) skip = "a delivery of this job is already queued";
            else if (!PlunetClient.BasicDetails(j).CanDeliver) skip = $"status '{j.Status}' cannot be delivered";
            else if (!pendingUploads.ContainsKey(j.Key) && uploadedCount.GetValueOrDefault(j.Key) == 0 &&
                     filesCache.TryGetValue(j.Key, out var fl) && fl.Count == 0)
                skip = "no files uploaded to this job";
            if (skip != null)
            {
                TaskDone(AddTask("Deliver", j.Id, ""), null, skip);
                skipped++;
                continue;
            }
            pendingDeliveries.Add(j.Key);
            QueueDeliver(batch, j);
        }
        if (skipped > 0) SetStatus($"{skipped} job(s) not delivered - see the Activity list");
    }

    void QueueDeliver(Batch b, Job job)
    {
        var t = AddTask("Deliver", job.Id, "");
        Busy(job.Key, +1);
        b.Remaining++;
        var uploadsBefore = pendingUploads.GetValueOrDefault(job.Key)?.ToList() ?? [];
        var task = queue.Run(async () =>
        {
            // the queue runs strictly in order, so these uploads have finished by now
            if (uploadsBefore.Any(u => u.IsFaulted)) throw new DeliverySkippedException();
            await Client.DeliverAsync(job, "");
        }, onStart: () =>
        {
            TaskStart(t);
            SetActivity(job.Key, "delivering...", Blue);
        });
        _ = FinishDeliver(task, b, t, job);
    }

    async Task FinishDeliver(Task task, Batch b, TaskItem t, Job job)
    {
        Exception? err = null;
        try { await task; }
        catch (Exception e) { err = e; }
        Busy(job.Key, -1);
        pendingDeliveries.Remove(job.Key);
        filesCache.Remove(job.Key);
        switch (err)
        {
            case null:
                b.Delivered.Add(job);
                TaskDone(t, true);
                SetActivity(job.Key, "delivered", Green);
                break;
            case DeliverySkippedException:
                b.NotDelivered.Add(job);
                TaskDone(t, null, err.Message);
                SetActivity(job.Key, "upload failed - not delivered", Red);
                break;
            default:
                b.NotDelivered.Add(job);
                TaskDone(t, false, err.Message);
                SetActivity(job.Key, "deliver failed", Red);
                ShowError($"Delivery of {job.Id} failed", err);
                break;
        }
        BatchStep(b);
    }

    void BatchStep(Batch b)
    {
        if (--b.Remaining > 0) return;
        var msg = b.Deliver
            ? $"Finished: delivered {b.Delivered.Count} of {b.Jobs.Count} job(s)"
            : $"Finished: uploads OK for {b.PerJob.Values.Count(p => p.Failed == 0)} of {b.PerJob.Count} job(s)";
        SetStatus(msg);
        if (b.Deliver && b.NotDelivered.Count > 0)
            Notify("Some jobs were not delivered", msg + Environment.NewLine + Environment.NewLine + "Not delivered:" +
                Environment.NewLine + string.Join(Environment.NewLine,
                    b.NotDelivered.Select(j => $"  {j.Id}   ({activity.GetValueOrDefault(j.Key).Text})")) +
                Environment.NewLine + Environment.NewLine + "See the Activity list for details.");
        if (b.Delivered.Count > 0) RefreshAll();
    }
}
