using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace DiskIoMonitor
{
    static class Program
    {
        [STAThread]
        static void Main()
        {
            NativeMethods.SetProcessDPIAware();
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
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

    sealed class MainForm : Form
    {
        static readonly Color Ink = Color.FromArgb(25, 40, 62);
        static readonly Color Muted = Color.FromArgb(86, 103, 126);
        static readonly Color Blue = Color.FromArgb(36, 94, 220);
        static readonly Color Teal = Color.FromArgb(0, 125, 109);
        static readonly Color Violet = Color.FromArgb(107, 74, 193);
        static readonly Color Line = Color.FromArgb(228, 234, 242);
        static readonly Color Tint = Color.FromArgb(245, 248, 252);
        static readonly string[] Units = { "B", "KiB", "MiB", "GiB", "TiB", "PiB", "EiB" };

        readonly ProcessGrid grid = new ProcessGrid();
        readonly TextBox filterBox = new TextBox();
        readonly NumericUpDown intervalBox = new NumericUpDown();
        readonly Button pauseButton = new Button();
        readonly Timer timer = new Timer();
        readonly List<Row> visible = new List<Row>();
        readonly float scale;
        readonly Font titleFont, numberFont, boldFont;
        Sample sample = new Sample();
        int sortColumn = 2, generation;
        bool descending = true, paused, busy, failed, reset = true;
        double read, write, peak;
        int active, measured;

        int Px(int value) { return (int)Math.Round(value * scale); }

        public MainForm()
        {
            using (var g = Graphics.FromHwnd(IntPtr.Zero)) scale = g.DpiX / 96f;
            AutoScaleMode = AutoScaleMode.None;
            DoubleBuffered = true;
            ResizeRedraw = true;
            Text = "ProcIOWatch  ·  进程 I/O 监视器";
            ShowIcon = false;
            BackColor = Color.White;
            ForeColor = Ink;
            Font = new Font("Microsoft YaHei UI", 9f);
            titleFont = new Font("Segoe UI", 14f, FontStyle.Bold);
            numberFont = new Font("Segoe UI Semibold", 16f);
            boldFont = new Font("Segoe UI Semibold", 10f);
            StartPosition = FormStartPosition.CenterScreen;
            MinimumSize = SizeFromClientSize(new Size(Px(830), Px(380)));
            var area = Screen.FromPoint(Cursor.Position).WorkingArea;
            var frame = SizeFromClientSize(Size.Empty);
            ClientSize = new Size(Math.Min(Px(1040), area.Width - frame.Width),
                Math.Min(Px(604), area.Height - frame.Height));

            filterBox.BorderStyle = BorderStyle.None;
            filterBox.AccessibleName = "搜索进程名或 PID";
            filterBox.HandleCreated += delegate { NativeMethods.SetCue(filterBox.Handle, 0x1501, new IntPtr(1), "搜索进程名或 PID"); };
            filterBox.TextChanged += delegate { UpdateView(true); };
            filterBox.GotFocus += delegate { Invalidate(); };
            filterBox.LostFocus += delegate { Invalidate(); };

            intervalBox.AccessibleName = "刷新间隔（秒）";
            intervalBox.BorderStyle = BorderStyle.None;
            intervalBox.TextAlign = HorizontalAlignment.Center;
            intervalBox.DecimalPlaces = 1;
            intervalBox.Minimum = 0.5M;
            intervalBox.Maximum = 60;
            intervalBox.Increment = 0.5M;
            intervalBox.Value = 1;
            timer.Interval = 1000;
            intervalBox.ValueChanged += delegate { timer.Interval = (int)(intervalBox.Value * 1000); };

            pauseButton.Text = "暂停";
            pauseButton.BackColor = Blue;
            pauseButton.ForeColor = Color.White;
            pauseButton.Cursor = Cursors.Hand;
            pauseButton.FlatStyle = FlatStyle.Flat;
            pauseButton.FlatAppearance.BorderSize = 0;
            pauseButton.Click += delegate { TogglePause(); };

            grid.VirtualMode = true;
            grid.ReadOnly = true;
            grid.AllowUserToAddRows = false;
            grid.AllowUserToDeleteRows = false;
            grid.AllowUserToResizeRows = false;
            grid.MultiSelect = false;
            grid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
            grid.ScrollBars = ScrollBars.Vertical;
            grid.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill;
            grid.RowHeadersVisible = false;
            grid.BorderStyle = BorderStyle.None;
            grid.BackgroundColor = Color.White;
            grid.CellBorderStyle = DataGridViewCellBorderStyle.SingleHorizontal;
            grid.GridColor = Line;
            grid.EnableHeadersVisualStyles = false;
            grid.ColumnHeadersBorderStyle = DataGridViewHeaderBorderStyle.None;
            grid.ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.DisableResizing;
            grid.ColumnHeadersHeight = Px(36);
            grid.RowTemplate.Height = Px(32);
            grid.DefaultCellStyle.ForeColor = Ink;
            grid.DefaultCellStyle.SelectionBackColor = Color.FromArgb(220, 233, 255);
            grid.DefaultCellStyle.SelectionForeColor = Ink;
            grid.ColumnHeadersDefaultCellStyle.BackColor = Tint;
            grid.ColumnHeadersDefaultCellStyle.ForeColor = Muted;
            grid.ColumnHeadersDefaultCellStyle.SelectionBackColor = Tint;
            grid.ColumnHeadersDefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleRight;
            grid.ColumnHeadersDefaultCellStyle.WrapMode = DataGridViewTriState.False;
            AddColumn("进程名称", 220, 140, Ink);
            AddColumn("PID", 76, 70, Muted);
            AddColumn("合计速率", 158, 120, Blue);
            AddColumn("读取速率", 142, 112, Teal);
            AddColumn("写入速率", 142, 112, Violet);
            AddColumn("累计读取", 130, 104, Muted);
            AddColumn("累计写入", 130, 104, Muted);
            grid.Columns[2].DefaultCellStyle.Font = boldFont;
            grid.Columns[sortColumn].HeaderCell.SortGlyphDirection = SortOrder.Descending;
            grid.CellValueNeeded += CellValue;
            grid.CellFormatting += delegate(object sender, DataGridViewCellFormattingEventArgs e)
            {
                if (e.RowIndex >= 0 && e.RowIndex < visible.Count && e.ColumnIndex >= 2 && e.ColumnIndex <= 4)
                {
                    Row row = visible[e.RowIndex];
                    double rate = e.ColumnIndex == 2 ? row.TotalRate : e.ColumnIndex == 3 ? row.ReadRate : row.WriteRate;
                    if (rate == 0) e.CellStyle.ForeColor = Muted;
                }
            };
            grid.CellPainting += PaintRate;
            grid.ColumnHeaderMouseClick += SortByColumn;
            grid.Paint += delegate(object sender, PaintEventArgs e)
            {
                if (visible.Count != 0) return;
                string message = failed ? "采集失败，等待重试" : sample.Time == null ? "正在采集…" :
                    sample.Rows.Count == 0 ? "暂无可读取的进程" : "没有匹配的进程，按 Esc 清空搜索";
                DrawText(e.Graphics, message, Font, Muted, grid.ClientRectangle, TextFormatFlags.HorizontalCenter);
            };

            Controls.AddRange(new Control[] { filterBox, intervalBox, pauseButton, grid });
            timer.Tick += delegate { RefreshData(); };
            Shown += delegate { timer.Start(); RefreshData(); };
        }

        protected override void OnLayout(LayoutEventArgs e)
        {
            base.OnLayout(e);
            if (grid == null || grid.Parent == null) return;
            int w = ClientSize.Width;
            pauseButton.SetBounds(w - Px(106), Px(15), Px(86), Px(34));
            intervalBox.SetBounds(w - Px(212), Px(32) - intervalBox.Height / 2, Px(68), intervalBox.Height);
            int left = Math.Max(Px(310), w - Px(594));
            filterBox.SetBounds(left + Px(34), Px(32) - filterBox.Height / 2, w - Px(354) - left, filterBox.Height);
            grid.SetBounds(0, Px(150), w, ClientSize.Height - Px(184));
        }

        static void DrawText(Graphics g, string text, Font font, Color color, Rectangle rect, TextFormatFlags alignment)
        {
            TextRenderer.DrawText(g, text, font, rect, color, alignment | TextFormatFlags.VerticalCenter |
                TextFormatFlags.SingleLine | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
        }

        void Box(Graphics g, Rectangle rect, Color fill, Color edge, int radius)
        {
            int d = Px(radius * 2);
            using (var path = new GraphicsPath())
            using (var brush = new SolidBrush(fill))
            using (var pen = new Pen(edge, scale))
            {
                path.AddArc(rect.Left, rect.Top, d, d, 180, 90);
                path.AddArc(rect.Right - d, rect.Top, d, d, 270, 90);
                path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);
                path.AddArc(rect.Left, rect.Bottom - d, d, d, 90, 90);
                path.CloseFigure();
                g.FillPath(brush, path);
                g.DrawPath(pen, path);
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            var g = e.Graphics;
            int w = ClientSize.Width, bottom = grid.Bottom;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Box(g, new Rectangle(Px(20), Px(16), Px(32), Px(32)), Blue, Blue, 8);
            using (var pen = new Pen(Color.White, 2 * scale))
                g.DrawLines(pen, new[] { new Point(Px(24), Px(33)), new Point(Px(30), Px(33)),
                    new Point(Px(34), Px(24)), new Point(Px(39), Px(40)), new Point(Px(43), Px(31)), new Point(Px(48), Px(31)) });
            DrawText(g, "ProcIOWatch", titleFont, Ink, new Rectangle(Px(62), 0, Px(128), Px(64)), TextFormatFlags.Left);
            var badge = new Rectangle(Px(196), Px(20), Px(72), Px(24));
            var state = paused ? "已暂停" : failed ? "重试中" : "监测中";
            bool live = !paused && !failed;
            Color bg = live ? Color.FromArgb(226, 247, 239) : Color.FromArgb(255, 242, 214);
            Color fg = live ? Teal : Color.FromArgb(155, 89, 10);
            Box(g, badge, bg, bg, 12);
            using (var dot = new SolidBrush(fg)) g.FillEllipse(dot, Px(206), Px(29), Px(6), Px(6));
            DrawText(g, state, Font, fg, new Rectangle(Px(218), 0, Px(50), Px(64)), TextFormatFlags.Left);

            int x = filterBox.Left - Px(34);
            Box(g, new Rectangle(x, Px(15), filterBox.Width + Px(44), Px(34)), Color.White,
                filterBox.Focused ? Blue : Color.LightSteelBlue, 6);
            using (var pen = new Pen(Muted, scale * 1.5f))
            {
                g.DrawEllipse(pen, x + Px(11), Px(25), Px(11), Px(11));
                g.DrawLine(pen, x + Px(20), Px(35), x + Px(25), Px(40));
            }
            DrawText(g, "刷新间隔", Font, Muted, new Rectangle(w - Px(290), 0, Px(60), Px(64)), TextFormatFlags.Left);
            Box(g, new Rectangle(w - Px(220), Px(15), Px(100), Px(34)), Color.White, Color.LightSteelBlue, 6);
            DrawText(g, "秒", Font, Muted, new Rectangle(w - Px(140), 0, Px(20), Px(64)), TextFormatFlags.Left);
            g.SmoothingMode = SmoothingMode.None;
            using (var pen = new Pen(Line))
            {
                g.DrawLine(pen, 0, Px(64), w, Px(64));
                g.DrawLine(pen, 0, bottom, w, bottom);
                for (int i = 1; i < 4; i++) g.DrawLine(pen, i * w / 4, Px(84), i * w / 4, Px(130));
            }
            Metric(g, 0, "合计速率", measured == 0 ? "—" : FormatRate(read + write), Blue);
            Metric(g, 1, "读取速率", measured == 0 ? "—" : FormatRate(read), Teal);
            Metric(g, 2, "写入速率", measured == 0 ? "—" : FormatRate(write), Violet);
            Metric(g, 3, "活跃进程", measured == 0 ? "—" : active.ToString(), Ink);
            var footer = new Rectangle(Px(20), bottom, w - Px(40), ClientSize.Height - bottom);
            DrawText(g, string.Format("显示 {0} / {1} 个进程     ·     {2} 个无法读取", visible.Count, sample.Rows.Count,
                sample.Denied), Font, Muted, footer, TextFormatFlags.Left);
            DrawText(g, "上次采样   " + (sample.Time ?? "—"), Font, Muted, footer, TextFormatFlags.Right);
        }

        void Metric(Graphics g, int index, string label, string value, Color color)
        {
            int width = ClientSize.Width / 4;
            int left = width * index + Px(20);
            DrawText(g, label, Font, Muted, new Rectangle(left, Px(76), width - Px(30), Px(20)), TextFormatFlags.Left);
            DrawText(g, value, numberFont, color, new Rectangle(left, Px(96), width - Px(30), Px(38)), TextFormatFlags.Left);
        }

        void AddColumn(string title, int weight, int minimum, Color color)
        {
            bool name = grid.Columns.Count == 0;
            var column = new DataGridViewTextBoxColumn
            {
                HeaderText = title, FillWeight = weight, MinimumWidth = Px(minimum),
                SortMode = DataGridViewColumnSortMode.Programmatic
            };
            var alignment = name ? DataGridViewContentAlignment.MiddleLeft : DataGridViewContentAlignment.MiddleRight;
            var padding = new Padding(name ? Px(18) : 0, 0, name ? 0 : Px(12), 0);
            column.HeaderCell.Style.Alignment = column.DefaultCellStyle.Alignment = alignment;
            column.DefaultCellStyle.Padding = padding;
            if (name) column.HeaderCell.Style.Padding = padding;
            column.DefaultCellStyle.ForeColor = color;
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

        void PaintRate(object sender, DataGridViewCellPaintingEventArgs e)
        {
            if (e.ColumnIndex != 2 || e.RowIndex < 0 || e.RowIndex >= visible.Count || peak == 0) return;
            double rate = visible[e.RowIndex].TotalRate;
            if (rate == 0 || (e.State & DataGridViewElementStates.Selected) != 0) return;
            e.PaintBackground(e.ClipBounds, false);
            var bar = Rectangle.Inflate(e.CellBounds, -Px(5), -Px(5));
            bar.Width = Math.Max(Px(2), (int)(bar.Width * rate / peak));
            using (var brush = new SolidBrush(Color.FromArgb(229, 239, 255))) e.Graphics.FillRectangle(brush, bar);
            e.PaintContent(e.ClipBounds);
            e.Handled = true;
        }

        void SortByColumn(object sender, DataGridViewCellMouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left || e.ColumnIndex < 0) return;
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
            read = write = peak = 0;
            measured = active = 0;
            foreach (Row row in sample.Rows.Values)
            {
                if (filter.Length != 0 && row.Name.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0 &&
                    !row.Pid.ToString().Contains(filter)) continue;
                visible.Add(row);
                read += row.ReadRate;
                write += row.WriteRate;
                peak = Math.Max(peak, row.TotalRate);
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
            Invalidate();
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
            pauseButton.Text = paused ? "继续" : "暂停";
            timer.Enabled = !paused;
            reset = true;
            Invalidate();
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
                if (failed) { Invalidate(true); return; }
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
                IoCounters counters;
                long created;
                if (!NativeMethods.TryRead(pid, out counters, out created))
                {
                    result.Denied++;
                    continue;
                }
                string name;
                try { name = process.ProcessName; }
                catch (InvalidOperationException) { continue; }
                var row = new Row
                {
                    Pid = pid, Created = created, Ticks = Stopwatch.GetTimestamp(), Name = name,
                    Read = counters.ReadTransferCount, Write = counters.WriteTransferCount
                };
                Row old;
                if (previous != null && previous.Rows.TryGetValue(pid, out old)) row.Measure(old);
                result.Rows[pid] = row;
            }
            result.Time = DateTime.Now.ToString("HH:mm:ss");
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
                titleFont.Dispose();
                numberFont.Dispose();
                boldFont.Dispose();
            }
            base.Dispose(disposing);
        }

        sealed class Sample
        {
            public readonly Dictionary<int, Row> Rows = new Dictionary<int, Row>();
            public string Time;
            public int Denied;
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

        [DllImport("kernel32.dll")]
        static extern IntPtr OpenProcess(uint processAccess, bool inheritHandle, int processId);

        [DllImport("kernel32.dll")]
        static extern bool GetProcessIoCounters(IntPtr processHandle, out IoCounters ioCounters);

        [DllImport("kernel32.dll")]
        static extern bool GetProcessTimes(IntPtr handle, out long creation, out long exit, out long kernel, out long user);

        [DllImport("kernel32.dll")]
        static extern bool CloseHandle(IntPtr handle);

        public static bool TryRead(int pid, out IoCounters counters, out long created)
        {
            const uint QueryLimitedInformation = 0x1000;
            counters = new IoCounters();
            created = 0;
            IntPtr handle = OpenProcess(QueryLimitedInformation, false, pid);
            if (handle == IntPtr.Zero) return false;
            try
            {
                long exit, kernel, user;
                return GetProcessIoCounters(handle, out counters) &&
                    GetProcessTimes(handle, out created, out exit, out kernel, out user);
            }
            finally { CloseHandle(handle); }
        }
    }
}
