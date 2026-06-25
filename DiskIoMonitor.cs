using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace DiskIoMonitor
{
    static class Program
    {
        [STAThread]
        static void Main()
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new MainForm());
        }
    }

    sealed class MainForm : Form
    {
        readonly DataGridView grid = new DataGridView();
        readonly TextBox filterBox = new TextBox();
        readonly NumericUpDown intervalBox = new NumericUpDown();
        readonly Button pauseButton = new Button();
        readonly Label statusLabel = new Label();
        readonly Timer timer = new Timer();
        readonly Dictionary<int, Snapshot> previous = new Dictionary<int, Snapshot>();
        bool paused;

        public MainForm()
        {
            Text = "进程逻辑磁盘 I/O 监视器";
            Width = 1080;
            Height = 680;
            MinimumSize = new Size(820, 480);
            StartPosition = FormStartPosition.CenterScreen;

            var top = new Panel { Dock = DockStyle.Top, Height = 46, Padding = new Padding(10, 8, 10, 8) };
            var filterLabel = new Label { Text = "过滤", AutoSize = true, Left = 10, Top = 14 };
            filterBox.Left = 48;
            filterBox.Top = 10;
            filterBox.Width = 220;
            filterBox.Anchor = AnchorStyles.Left | AnchorStyles.Top;
            filterBox.TextChanged += delegate { RefreshData(); };

            var intervalLabel = new Label { Text = "刷新(秒)", AutoSize = true, Left = 286, Top = 14 };
            intervalBox.Left = 350;
            intervalBox.Top = 9;
            intervalBox.Width = 70;
            intervalBox.DecimalPlaces = 1;
            intervalBox.Minimum = 0.5M;
            intervalBox.Maximum = 60;
            intervalBox.Increment = 0.5M;
            intervalBox.Value = 1;
            intervalBox.ValueChanged += delegate { timer.Interval = (int)(intervalBox.Value * 1000); };

            pauseButton.Left = 438;
            pauseButton.Top = 8;
            pauseButton.Width = 82;
            pauseButton.Height = 28;
            pauseButton.Text = "暂停";
            pauseButton.Click += delegate
            {
                paused = !paused;
                pauseButton.Text = paused ? "继续" : "暂停";
            };

            statusLabel.AutoSize = false;
            statusLabel.Left = 540;
            statusLabel.Top = 13;
            statusLabel.Width = 500;
            statusLabel.Anchor = AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Top;

            top.Controls.Add(filterLabel);
            top.Controls.Add(filterBox);
            top.Controls.Add(intervalLabel);
            top.Controls.Add(intervalBox);
            top.Controls.Add(pauseButton);
            top.Controls.Add(statusLabel);

            grid.Dock = DockStyle.Fill;
            grid.ReadOnly = true;
            grid.AllowUserToAddRows = false;
            grid.AllowUserToDeleteRows = false;
            grid.AllowUserToResizeRows = false;
            grid.MultiSelect = false;
            grid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
            grid.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill;
            grid.RowHeadersVisible = false;

            AddColumn("Pid", "PID", 70);
            AddColumn("Name", "进程", 170);
            AddColumn("ReadTotal", "累计读取", 140);
            AddColumn("WriteTotal", "累计写入", 140);
            AddColumn("ReadRate", "读取/秒", 120);
            AddColumn("WriteRate", "写入/秒", 120);
            AddColumn("TotalRate", "合计/秒", 120);
            AddColumn("UpdatedAt", "更新时间", 100);

            Controls.Add(grid);
            Controls.Add(top);

            timer.Interval = 1000;
            timer.Tick += delegate { if (!paused) RefreshData(); };
            Shown += delegate { RefreshData(); timer.Start(); };
        }

        void AddColumn(string name, string text, int width)
        {
            var column = new DataGridViewTextBoxColumn();
            column.Name = name;
            column.HeaderText = text;
            column.FillWeight = width;
            column.SortMode = DataGridViewColumnSortMode.Automatic;
            grid.Columns.Add(column);
        }

        void RefreshData()
        {
            var now = DateTime.UtcNow;
            var rows = new List<Row>();
            var filter = filterBox.Text.Trim();
            int denied = 0;

            foreach (var process in Process.GetProcesses())
            {
                using (process)
                {
                    if (!string.IsNullOrEmpty(filter) &&
                        process.ProcessName.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0 &&
                        process.Id.ToString().IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0)
                    {
                        continue;
                    }

                    IoCounters counters;
                    if (!NativeMethods.TryGetIoCounters(process.Id, out counters))
                    {
                        denied++;
                        continue;
                    }

                    var current = new Snapshot(now, counters.ReadTransferCount, counters.WriteTransferCount);
                    Snapshot old;
                    previous.TryGetValue(process.Id, out old);
                    previous[process.Id] = current;

                    double seconds = old.Time == DateTime.MinValue ? 0 : Math.Max((now - old.Time).TotalSeconds, 0.001);
                    ulong readDelta = current.Read >= old.Read ? current.Read - old.Read : 0;
                    ulong writeDelta = current.Write >= old.Write ? current.Write - old.Write : 0;

                    rows.Add(new Row
                    {
                        Pid = process.Id,
                        Name = process.ProcessName,
                        ReadTotal = current.Read,
                        WriteTotal = current.Write,
                        ReadRate = old.Time == DateTime.MinValue ? 0 : readDelta / seconds,
                        WriteRate = old.Time == DateTime.MinValue ? 0 : writeDelta / seconds,
                        UpdatedAt = DateTime.Now
                    });
                }
            }

            rows.Sort((a, b) => b.TotalRate.CompareTo(a.TotalRate));
            grid.Rows.Clear();
            foreach (var row in rows)
            {
                grid.Rows.Add(
                    row.Pid,
                    row.Name,
                    FormatBytes(row.ReadTotal),
                    FormatBytes(row.WriteTotal),
                    FormatBytesPerSecond(row.ReadRate),
                    FormatBytesPerSecond(row.WriteRate),
                    FormatBytesPerSecond(row.TotalRate),
                    row.UpdatedAt.ToString("HH:mm:ss"));
            }

            statusLabel.Text = string.Format("显示 {0} 个进程，无法读取 {1} 个。累计值为进程启动以来的逻辑 I/O 字节。", rows.Count, denied);
        }

        static string FormatBytes(ulong value)
        {
            return FormatBytes((double)value);
        }

        static string FormatBytesPerSecond(double value)
        {
            return FormatBytes(value) + "/s";
        }

        static string FormatBytes(double value)
        {
            string[] units = { "B", "KB", "MB", "GB", "TB" };
            int unit = 0;
            while (value >= 1024 && unit < units.Length - 1)
            {
                value /= 1024;
                unit++;
            }
            return string.Format(unit == 0 ? "{0:0} {1}" : "{0:0.##} {1}", value, units[unit]);
        }

        struct Snapshot
        {
            public readonly DateTime Time;
            public readonly ulong Read;
            public readonly ulong Write;

            public Snapshot(DateTime time, ulong read, ulong write)
            {
                Time = time;
                Read = read;
                Write = write;
            }
        }

        sealed class Row
        {
            public int Pid;
            public string Name;
            public ulong ReadTotal;
            public ulong WriteTotal;
            public double ReadRate;
            public double WriteRate;
            public DateTime UpdatedAt;
            public double TotalRate { get { return ReadRate + WriteRate; } }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct IoCounters
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    static class NativeMethods
    {
        const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
        const uint PROCESS_QUERY_INFORMATION = 0x0400;

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern IntPtr OpenProcess(uint processAccess, bool inheritHandle, int processId);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool GetProcessIoCounters(IntPtr processHandle, out IoCounters ioCounters);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool CloseHandle(IntPtr handle);

        public static bool TryGetIoCounters(int pid, out IoCounters counters)
        {
            counters = new IoCounters();
            IntPtr handle = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (handle == IntPtr.Zero)
            {
                handle = OpenProcess(PROCESS_QUERY_INFORMATION, false, pid);
            }
            if (handle == IntPtr.Zero)
            {
                return false;
            }

            try
            {
                return GetProcessIoCounters(handle, out counters);
            }
            finally
            {
                CloseHandle(handle);
            }
        }
    }
}
