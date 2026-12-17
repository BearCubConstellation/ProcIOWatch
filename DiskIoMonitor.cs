using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace DiskIoMonitor
{
    static class Program
    {
        [STAThread]
        static void Main(string[] args)
        {
            NativeMethods.SetProcessDPIAware();
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            if (args.Length == 2 && args[0] == "--tracker")
            {
                using (var form = new MainForm()) form.RunTracker(args[1]);
                return;
            }
            Application.Run(new MainForm());
        }
    }

    sealed class ProcessGrid : DataGridView
    {
        public ProcessGrid()
        {
            DoubleBuffered = true;
        }
    }

    sealed partial class MainForm : Form
    {
        static readonly string[] Units = { "B", "KiB", "MiB", "GiB", "TiB", "PiB", "EiB" };

        readonly ProcessGrid grid = new ProcessGrid();
        readonly TextBox filterBox = new TextBox();
        readonly NumericUpDown intervalBox = new NumericUpDown();
        readonly Button pauseButton = new Button();
        readonly Timer timer = new Timer();
        readonly List<Row> visible = new List<Row>();
        readonly float scale;
        readonly Label filterLabel = new Label { Text = "筛选", TextAlign = ContentAlignment.MiddleLeft };
        readonly Label intervalLabel = new Label { Text = "刷新间隔", TextAlign = ContentAlignment.MiddleLeft };
        readonly Label secondsLabel = new Label { Text = "秒", TextAlign = ContentAlignment.MiddleLeft };
        readonly StatusStrip status = new StatusStrip();
        readonly ToolStripStatusLabel state = new ToolStripStatusLabel();
        readonly ToolStripStatusLabel counts = new ToolStripStatusLabel { Spring = true };
        readonly ToolStripStatusLabel unreadable = new ToolStripStatusLabel();
        readonly ToolStripStatusLabel totalRate = new ToolStripStatusLabel();
        readonly ToolStripStatusLabel readRate = new ToolStripStatusLabel();
        readonly ToolStripStatusLabel writeRate = new ToolStripStatusLabel();
        Sample sample = new Sample();
        int sortColumn = 5, generation;
        bool descending = true, paused, busy, failed, reset = true;
        double read, write;
        int active, measured;

        int Px(int value) { return (int)Math.Round(value * scale); }

        public MainForm()
        {
            using (var g = Graphics.FromHwnd(IntPtr.Zero)) scale = g.DpiX / 96f;
            AutoScaleMode = AutoScaleMode.None;
            SuspendLayout();
            Text = "ProcIOWatch";
            Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
            Font = new Font("Microsoft YaHei UI", 9f);
            StartPosition = FormStartPosition.CenterScreen;
            MinimumSize = SizeFromClientSize(new Size(Px(830), Px(380)));
            var area = Screen.FromPoint(Cursor.Position).WorkingArea;
            var frame = SizeFromClientSize(Size.Empty);
            ClientSize = new Size(Math.Min(Px(960), area.Width - frame.Width),
                Math.Min(Px(554), area.Height - frame.Height));

            filterBox.AccessibleName = "筛选进程名或 PID";
            filterBox.HandleCreated += delegate { NativeMethods.SetCue(filterBox.Handle, 0x1501, new IntPtr(1), "进程名称或 PID"); };
            filterBox.TextChanged += delegate { UpdateView(true); };

            intervalBox.AccessibleName = "刷新间隔（秒）";
            intervalBox.TextAlign = HorizontalAlignment.Right;
            intervalBox.DecimalPlaces = 1;
            intervalBox.Minimum = 0.5M;
            intervalBox.Maximum = 60;
            intervalBox.Increment = 0.5M;
            intervalBox.Value = 1;
            timer.Interval = 1000;
            intervalBox.ValueChanged += delegate { timer.Interval = (int)(intervalBox.Value * 1000); };

            pauseButton.Text = "暂停 (F6)";
            pauseButton.UseVisualStyleBackColor = true;
            pauseButton.Click += delegate { TogglePause(); };

            status.Font = Font;
            status.RenderMode = ToolStripRenderMode.System;
            status.SizingGrip = false;
            status.Padding = Padding.Empty;
            status.ShowItemToolTips = true;
            unreadable.LinkBehavior = LinkBehavior.HoverUnderline;
            unreadable.LinkColor = SystemColors.HotTrack;
            unreadable.Click += delegate { ShowFailures(); };
            status.Items.AddRange(new ToolStripItem[] { state, counts, unreadable, totalRate, readRate, writeRate });
            foreach (ToolStripStatusLabel item in status.Items)
            {
                item.TextAlign = ContentAlignment.MiddleLeft;
                item.Margin = new Padding(Px(5), Px(3), 0, Px(3));
                if (item != writeRate) item.BorderSides = ToolStripStatusLabelBorderSides.Right;
                if (item == counts || item == unreadable) continue;
                item.AutoSize = false;
                item.Size = new Size(Px(126), Math.Max(Font.Height, Px(18)));
            }
            UpdateStatus();

            ConfigureGrid(grid);
            grid.VirtualMode = true;
            grid.MultiSelect = false;
            grid.ScrollBars = ScrollBars.Vertical;
            AddColumn("进程名称", 220, 132);
            AddColumn("PID", 76, 66);
            AddColumn("合计速率", 134, 108);
            AddColumn("读取速率", 134, 108);
            AddColumn("写入速率", 134, 108);
            AddColumn("累计读取", 122, 104);
            AddColumn("累计写入", 122, 104);
            var action = new DataGridViewButtonColumn
            {
                HeaderText = "操作", Text = "跟踪", UseColumnTextForButtonValue = true,
                SortMode = DataGridViewColumnSortMode.NotSortable,
                AutoSizeMode = DataGridViewAutoSizeColumnMode.None, Width = Px(68),
                Resizable = DataGridViewTriState.False
            };
            action.HeaderCell.Style.Alignment = DataGridViewContentAlignment.MiddleCenter;
            action.DefaultCellStyle.Padding = new Padding(Px(4), 0, Px(4), 0);
            grid.Columns.Add(action);
            grid.Columns[sortColumn].HeaderCell.SortGlyphDirection = SortOrder.Descending;
            grid.CellValueNeeded += CellValue;
            grid.CellToolTipTextNeeded += CellToolTip;
            grid.CellContentClick += delegate(object sender, DataGridViewCellEventArgs e)
            {
                if (e.ColumnIndex != action.Index || e.RowIndex < 0 || e.RowIndex >= visible.Count) return;
                Row target = visible[e.RowIndex];
                ShowFiles(target.Pid, target.Created, false);
            };
            grid.CellFormatting += delegate(object sender, DataGridViewCellFormattingEventArgs e)
            {
                if (e.RowIndex >= 0 && e.RowIndex < visible.Count && e.ColumnIndex >= 2 && e.ColumnIndex <= 4)
                {
                    Row row = visible[e.RowIndex];
                    double rate = e.ColumnIndex == 2 ? row.TotalRate : e.ColumnIndex == 3 ? row.ReadRate : row.WriteRate;
                    if (rate == 0) e.CellStyle.ForeColor = SystemColors.GrayText;
                }
            };
            grid.ColumnHeaderMouseClick += SortByColumn;
            grid.Paint += delegate(object sender, PaintEventArgs e)
            {
                if (visible.Count != 0) return;
                string message = failed ? "采集失败，等待重试" : !sample.TimeUtc.HasValue ? "正在采集…" :
                    sample.Rows.Count == 0 ? "暂无可读取的进程" : "没有匹配的进程，按 Esc 清空搜索";
                TextRenderer.DrawText(e.Graphics, message, Font, grid.ClientRectangle, SystemColors.GrayText,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            };

            Controls.AddRange(new Control[] { filterLabel, filterBox, intervalLabel, intervalBox, secondsLabel, pauseButton, grid, status });
            ResumeLayout(true);
            timer.Tick += delegate { RefreshData(); };
            Shown += delegate { timer.Start(); RefreshData(); };
        }

        protected override void OnLayout(LayoutEventArgs e)
        {
            base.OnLayout(e);
            if (grid == null || grid.Parent == null) return;
            int w = ClientSize.Width;
            int top = Math.Max(Px(40), filterBox.Height + Px(14));
            filterLabel.SetBounds(Px(10), 0, Px(36), top);
            filterBox.SetBounds(Px(46), (top - filterBox.Height) / 2, Px(240), filterBox.Height);
            intervalLabel.SetBounds(w - Px(272), 0, Px(62), top);
            intervalBox.SetBounds(w - Px(210), (top - intervalBox.Height) / 2, Px(64), intervalBox.Height);
            secondsLabel.SetBounds(w - Px(141), 0, Px(24), top);
            pauseButton.SetBounds(w - Px(102), Px(6), Px(92), top - Px(12));
            grid.SetBounds(0, top, w, ClientSize.Height - top - status.Height);
        }

        void UpdateStatus()
        {
            state.Text = (paused ? "已暂停" : failed ? "重试中" : "监测中") + "  " +
                (sample.TimeUtc.HasValue ? sample.TimeUtc.Value.ToLocalTime().ToString("HH:mm:ss") : "—");
            counts.Text = string.Format("进程 {0} / {1}    活跃 {2}", visible.Count,
                sample.Rows.Count, measured == 0 ? "—" : active.ToString());
            unreadable.Text = "无法读取 " + sample.Failures.Count;
            unreadable.IsLink = sample.Failures.Count > 0;
            unreadable.ToolTipText = unreadable.IsLink ? "查看无法读取的进程和失败原因" : "";
            totalRate.Text = "合计 " + (measured == 0 ? "—" : FormatRate(read + write));
            readRate.Text = "读取 " + (measured == 0 ? "—" : FormatRate(read));
            writeRate.Text = "写入 " + (measured == 0 ? "—" : FormatRate(write));
        }

        void ConfigureGrid(ProcessGrid table)
        {
            table.ReadOnly = true;
            table.AllowUserToAddRows = false;
            table.AllowUserToDeleteRows = false;
            table.AllowUserToResizeRows = false;
            table.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
            table.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill;
            table.RowHeadersVisible = false;
            table.BorderStyle = BorderStyle.Fixed3D;
            table.BackgroundColor = SystemColors.Window;
            table.CellBorderStyle = DataGridViewCellBorderStyle.SingleVertical;
            table.GridColor = SystemColors.ControlLight;
            table.ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.DisableResizing;
            table.ColumnHeadersHeight = Math.Max(Px(26), Font.Height + Px(7));
            table.RowTemplate.Height = Math.Max(Px(23), Font.Height + Px(4));
            table.ColumnHeadersDefaultCellStyle.WrapMode = DataGridViewTriState.False;
        }

        void ShowFailures()
        {
            var snapshot = sample;
            if (snapshot.Failures.Count == 0) return;
            using (var dialog = new Form())
            {
                dialog.Text = "无法读取的进程 (" + snapshot.Failures.Count + ")";
                dialog.AutoScaleMode = AutoScaleMode.None;
                dialog.Font = Font;
                dialog.Icon = Icon;
                dialog.ShowInTaskbar = false;
                dialog.StartPosition = FormStartPosition.CenterParent;
                dialog.ClientSize = new Size(Px(490), Px(210));
                dialog.MinimumSize = dialog.Size;
                dialog.ClientSize = new Size(Px(610), Px(360));

                var table = new ProcessGrid { Dock = DockStyle.Fill };
                ConfigureGrid(table);
                table.ClipboardCopyMode = DataGridViewClipboardCopyMode.EnableWithoutHeaderText;
                table.Columns.Add("Name", "进程名称");
                table.Columns.Add("Pid", "PID");
                table.Columns.Add("Reason", "失败原因");
                table.Columns.Add("Error", "错误码");
                table.Columns[0].FillWeight = 160;
                table.Columns[2].FillWeight = 270;
                table.DefaultCellStyle.Padding = new Padding(Px(5), 0, Px(5), 0);
                foreach (int index in new[] { 1, 3 })
                {
                    var column = table.Columns[index];
                    column.ValueType = typeof(int);
                    column.AutoSizeMode = DataGridViewAutoSizeColumnMode.None;
                    column.Width = Px(78);
                    column.HeaderCell.Style.Alignment = column.DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleRight;
                }
                var reasons = new Dictionary<int, string> { { 0, "系统未提供错误信息" } };
                foreach (var failure in snapshot.Failures)
                {
                    string reason;
                    if (!reasons.TryGetValue(failure.Error, out reason))
                        reasons[failure.Error] = reason = new Win32Exception(failure.Error).Message;
                    table.Rows.Add(failure.Name, failure.Pid, reason, failure.Error == 0 ? (int?)null : failure.Error);
                }
                table.Sort(table.Columns[1], ListSortDirection.Ascending);

                var footer = new Panel { Dock = DockStyle.Bottom, Height = Px(42) };
                var close = new Button { Text = "关闭", DialogResult = DialogResult.Cancel, Size = new Size(Px(82), Px(27)) };
                var note = new Label { AutoSize = true, Left = Px(9), Top = (footer.Height - Font.Height) / 2,
                    Text = "采样时间 " + snapshot.TimeUtc.Value.ToLocalTime().ToString("HH:mm:ss") + "    Ctrl+C 复制所选行" };
                dialog.Controls.Add(table);
                dialog.Controls.Add(footer);
                close.Location = new Point(footer.Width - close.Width - Px(8), (footer.Height - close.Height) / 2);
                close.Anchor = AnchorStyles.Top | AnchorStyles.Right;
                footer.Controls.AddRange(new Control[] { note, close });
                dialog.CancelButton = close;
                dialog.ShowDialog(this);
            }
        }

        void AddColumn(string title, int weight, int minimum)
        {
            bool name = grid.Columns.Count == 0;
            var column = new DataGridViewTextBoxColumn
            {
                HeaderText = title, FillWeight = weight, MinimumWidth = Px(minimum),
                SortMode = DataGridViewColumnSortMode.Programmatic
            };
            var alignment = name ? DataGridViewContentAlignment.MiddleLeft : DataGridViewContentAlignment.MiddleRight;
            var padding = new Padding(name ? Px(5) : 0, 0, name ? 0 : Px(11), 0);
            column.HeaderCell.Style.Alignment = column.DefaultCellStyle.Alignment = alignment;
            column.DefaultCellStyle.Padding = padding;
            if (name) column.HeaderCell.Style.Padding = padding;
            grid.Columns.Add(column);
        }

        void CellValue(object sender, DataGridViewCellValueEventArgs e)
        {
            if (e.RowIndex < 0 || e.RowIndex >= visible.Count) return;
            Row row = visible[e.RowIndex];
            switch (e.ColumnIndex)
            {
                case 0: e.Value = row.Name; break;
                case 1: e.Value = row.Pid; break;
                case 2: e.Value = row.Valid ? FormatRate(row.TotalRate) : "—"; break;
                case 3: e.Value = row.Valid ? FormatRate(row.ReadRate) : "—"; break;
                case 4: e.Value = row.Valid ? FormatRate(row.WriteRate) : "—"; break;
                case 5: e.Value = FormatBytes(row.Read); break;
                case 6: e.Value = FormatBytes(row.Write); break;
            }
        }

        void CellToolTip(object sender, DataGridViewCellToolTipTextNeededEventArgs e)
        {
            if ((e.ColumnIndex != 5 && e.ColumnIndex != 6) || e.RowIndex < 0 || e.RowIndex >= visible.Count) return;
            long created = visible[e.RowIndex].Created;
            if (created <= 0 || !sample.TimeUtc.HasValue) return;

            DateTime start = DateTime.FromFileTimeUtc(created);
            TimeSpan elapsed = sample.TimeUtc.Value - start;
            string duration = elapsed < TimeSpan.Zero ? "—" :
                elapsed.TotalDays >= 1 ? string.Format("{0} 天 {1} 小时 {2} 分钟", elapsed.Days, elapsed.Hours, elapsed.Minutes) :
                elapsed.TotalHours >= 1 ? string.Format("{0} 小时 {1} 分钟", elapsed.Hours, elapsed.Minutes) :
                elapsed.TotalMinutes >= 1 ? string.Format("{0} 分钟 {1} 秒", elapsed.Minutes, elapsed.Seconds) :
                elapsed.Seconds + " 秒";
            e.ToolTipText = string.Format("启动时间：{0:yyyy-MM-dd HH:mm:ss}\r\n已运行：{1}", start.ToLocalTime(), duration);
        }

        void SortByColumn(object sender, DataGridViewCellMouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left || e.ColumnIndex < 0 ||
                grid.Columns[e.ColumnIndex].SortMode == DataGridViewColumnSortMode.NotSortable) return;
            grid.Columns[sortColumn].HeaderCell.SortGlyphDirection = SortOrder.None;
            descending = sortColumn == e.ColumnIndex ? !descending : e.ColumnIndex >= 2;
            sortColumn = e.ColumnIndex;
            grid.Columns[sortColumn].HeaderCell.SortGlyphDirection = descending ? SortOrder.Descending : SortOrder.Ascending;
            UpdateView(true);
        }

        int CompareRows(Row a, Row b)
        {
            if (sortColumn >= 2 && sortColumn <= 4 && a.Valid != b.Valid) return a.Valid ? -1 : 1;
            int order;
            switch (sortColumn)
            {
                case 0: order = StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name); break;
                case 1: order = a.Pid.CompareTo(b.Pid); break;
                case 2: order = a.TotalRate.CompareTo(b.TotalRate); break;
                case 3: order = a.ReadRate.CompareTo(b.ReadRate); break;
                case 4: order = a.WriteRate.CompareTo(b.WriteRate); break;
                case 5: order = a.Read.CompareTo(b.Read); break;
                default: order = a.Write.CompareTo(b.Write); break;
            }
            if (order == 0) return a.Pid.CompareTo(b.Pid);
            return descending ? -order : order;
        }

        void UpdateView(bool toTop)
        {
            var cell = grid.CurrentCell;
            Row selected = cell != null && cell.RowIndex < visible.Count ? visible[cell.RowIndex] : null;
            int first = toTop ? 0 : grid.FirstDisplayedScrollingRowIndex;
            string filter = filterBox.Text.Trim();
            visible.Clear();
            read = write = 0;
            measured = active = 0;
            foreach (Row row in sample.Rows.Values)
            {
                if (filter.Length != 0 && row.Name.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0 &&
                    !row.Pid.ToString().Contains(filter)) continue;
                visible.Add(row);
                read += row.ReadRate;
                write += row.WriteRate;
                if (row.Valid) measured++;
                if (row.TotalRate > 0) active++;
            }
            visible.Sort(CompareRows);
            if (grid.RowCount != visible.Count) grid.RowCount = visible.Count;
            int index = selected == null ? -1 : visible.FindIndex(r => r.Pid == selected.Pid && r.Created == selected.Created);
            if ((grid.CurrentCell == null ? -1 : grid.CurrentCell.RowIndex) != index)
                grid.CurrentCell = index < 0 ? null : grid[cell.ColumnIndex, index];
            if (first >= 0 && first < visible.Count && first != grid.FirstDisplayedScrollingRowIndex)
                grid.FirstDisplayedScrollingRowIndex = first;
            grid.Invalidate();
            UpdateStatus();
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (keyData == (Keys.Control | Keys.F)) { filterBox.Focus(); filterBox.SelectAll(); return true; }
            if (keyData == Keys.Escape && filterBox.TextLength > 0) { filterBox.Clear(); return true; }
            if (keyData == Keys.F6) { TogglePause(); return true; }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        void TogglePause()
        {
            paused = !paused;
            generation++;
            pauseButton.Text = paused ? "继续 (F6)" : "暂停 (F6)";
            timer.Enabled = !paused;
            reset = true;
            UpdateStatus();
            if (!paused) RefreshData();
        }

        async void RefreshData()
        {
            if (busy || paused || IsDisposed) return;
            busy = true;
            int version = generation;
            Sample previous = reset ? null : sample;
            try
            {
                Sample next = await Task.Run(() => Collect(previous));
                if (IsDisposed || version != generation) return;
                failed = next == null;
                reset = failed;
                if (failed) { UpdateStatus(); grid.Invalidate(); return; }
                sample = next;
                UpdateView(false);
            }
            finally
            {
                busy = false;
                if (!IsDisposed && !paused && version != generation) RefreshData();
            }
        }

        static Sample Collect(Sample previous)
        {
            Process[] processes;
            try { processes = Process.GetProcesses(); }
            catch (Win32Exception) { return null; }
            catch (InvalidOperationException) { return null; }

            var result = new Sample();
            foreach (var process in processes)
            using (process)
            {
                int pid = process.Id;
                if (pid == 0) continue;
                string name;
                try { name = process.ProcessName; }
                catch (InvalidOperationException) { name = "未知进程"; }
                catch (Win32Exception) { name = "未知进程"; }
                IoCounters counters;
                long created;
                int error;
                if (!NativeMethods.TryRead(pid, out counters, out created, out error))
                {
                    result.Failures.Add(new Failure { Pid = pid, Name = name, Error = error });
                    continue;
                }
                var row = new Row
                {
                    Pid = pid, Created = created, Ticks = Stopwatch.GetTimestamp(), Name = name,
                    Read = counters.ReadTransferCount, Write = counters.WriteTransferCount
                };
                Row old;
                if (previous != null && previous.Rows.TryGetValue(pid, out old)) row.Measure(old);
                result.Rows[pid] = row;
            }
            result.TimeUtc = DateTime.UtcNow;
            return result;
        }

        static string FormatRate(double value)
        {
            if (value == 0) return "0 B/s";
            return value < 1 ? "<1 B/s" : FormatBytes(value) + "/s";
        }

        static string FormatBytes(double value)
        {
            int unit = 0;
            while (value >= 1023.5 && unit < Units.Length - 1)
            {
                value /= 1024;
                unit++;
            }
            return value.ToString(unit == 0 || value >= 100 ? "0" : "0.##") + " " + Units[unit];
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                timer.Dispose();
                DisconnectTracker();
            }
            base.Dispose(disposing);
        }

        sealed class Sample
        {
            public readonly Dictionary<int, Row> Rows = new Dictionary<int, Row>();
            public readonly List<Failure> Failures = new List<Failure>();
            public DateTime? TimeUtc;
        }

        struct Failure
        {
            public int Pid, Error;
            public string Name;
        }

        sealed class Row
        {
            public int Pid;
            public string Name;
            public long Created, Ticks;
            public ulong Read, Write;
            public double ReadRate, WriteRate;
            public bool Valid;
            public double TotalRate { get { return ReadRate + WriteRate; } }

            public void Measure(Row old)
            {
                if (Created != old.Created || Ticks <= old.Ticks || Read < old.Read || Write < old.Write) return;
                double seconds = (Ticks - old.Ticks) / (double)Stopwatch.Frequency;
                ReadRate = (Read - old.Read) / seconds;
                WriteRate = (Write - old.Write) / seconds;
                Valid = true;
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct IoCounters
    {
        public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount;
        public ulong ReadTransferCount, WriteTransferCount, OtherTransferCount;
    }

    static class NativeMethods
    {
        [DllImport("user32.dll")]
        public static extern bool SetProcessDPIAware();

        [DllImport("user32.dll", EntryPoint = "SendMessageW", CharSet = CharSet.Unicode)]
        public static extern IntPtr SetCue(IntPtr handle, int message, IntPtr showOnFocus, string text);

        [DllImport("kernel32.dll", SetLastError = true)]
        internal static extern IntPtr OpenProcess(uint processAccess, bool inheritHandle, int processId);

        [DllImport("kernel32.dll", SetLastError = true)]
        internal static extern bool GetProcessIoCounters(IntPtr processHandle, out IoCounters ioCounters);

        [DllImport("kernel32.dll", SetLastError = true)]
        internal static extern bool GetProcessTimes(IntPtr handle, out long creation, out long exit, out long kernel, out long user);

        [DllImport("kernel32.dll")]
        internal static extern bool CloseHandle(IntPtr handle);

        public static bool TryRead(int pid, out IoCounters counters, out long created, out int error)
        {
            const uint QueryLimitedInformation = 0x1000;
            counters = new IoCounters();
            created = 0;
            error = 0;
            IntPtr handle = OpenProcess(QueryLimitedInformation, false, pid);
            if (handle == IntPtr.Zero)
            {
                error = Marshal.GetLastWin32Error();
                return false;
            }
            try
            {
                long exit, kernel, user;
                if (GetProcessIoCounters(handle, out counters) &&
                    GetProcessTimes(handle, out created, out exit, out kernel, out user)) return true;
                error = Marshal.GetLastWin32Error();
                return false;
            }
            finally { CloseHandle(handle); }
        }
    }
}
