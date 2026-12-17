using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Pipes;
using System.Threading.Tasks;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;

namespace DiskIoMonitor
{
    sealed partial class MainForm
    {
        NamedPipeServerStream tracker;
        Process trackerOwner;
        bool tracking;

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool GetNamedPipeServerProcessId(Microsoft.Win32.SafeHandles.SafePipeHandle pipe, out int pid);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool GetNamedPipeClientProcessId(Microsoft.Win32.SafeHandles.SafePipeHandle pipe, out int pid);

        internal void RunTracker(string name)
        {
            Guid token;
            if (!Guid.TryParseExact(name, "N", out token)) return;
            try
            {
                using (var pipe = new NamedPipeClientStream(".", "ProcIOWatch-" + name, PipeDirection.InOut,
                    PipeOptions.None, System.Security.Principal.TokenImpersonationLevel.Anonymous))
                {
                    pipe.Connect(5000);
                    int ownerId;
                    if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out ownerId)) return;
                    using (trackerOwner = Process.GetProcessById(ownerId))
                    using (var input = new BinaryReader(pipe))
                    {
                        if (!string.Equals(trackerOwner.MainModule.FileName, Application.ExecutablePath,
                            StringComparison.OrdinalIgnoreCase)) return;
                        while (!trackerOwner.HasExited)
                        {
                            int pid = input.ReadInt32();
                            long created = input.ReadInt64();
                            if (pid <= 0 || created <= 0 || trackerOwner.HasExited) return;
                            ShowFiles(pid, created, true);
                            pipe.WriteByte(1);
                        }
                    }
                }
            }
            catch (IOException) { }
            catch (TimeoutException) { }
            catch (ArgumentException) { }
            catch (InvalidOperationException) { }
            catch (Win32Exception) { }
            catch (UnauthorizedAccessException) { }
        }

        void DisconnectTracker()
        {
            if (tracker != null) tracker.Dispose();
            tracker = null;
        }

        async void RequestTracking(int pid, long created)
        {
            if (tracking)
            {
                MessageBox.Show(this, "请先关闭已打开的文件读写窗口。", Text);
                return;
            }
            tracking = true;
            try
            {
                if (tracker == null)
                {
                    string token = Guid.NewGuid().ToString("N");
                    tracker = new NamedPipeServerStream("ProcIOWatch-" + token, PipeDirection.InOut, 1,
                        PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                    using (var child = Process.Start(new ProcessStartInfo(Application.ExecutablePath,
                        "--tracker " + token) { Verb = "runas", UseShellExecute = true }))
                    {
                        var connection = Task.Factory.FromAsync(tracker.BeginWaitForConnection, tracker.EndWaitForConnection, null);
                        if (await Task.WhenAny(connection, Task.Delay(10000)) != connection)
                            throw new IOException("跟踪进程连接超时。");
                        await connection;
                        int clientId;
                        if (tracker == null || !GetNamedPipeClientProcessId(tracker.SafePipeHandle, out clientId) ||
                            child == null || clientId != child.Id) throw new IOException("无法确认跟踪进程。");
                    }
                }
                // 通道只传递 PID、启动时间和窗口关闭回执。
                var output = new BinaryWriter(tracker, Encoding.UTF8, true);
                output.Write(pid);
                output.Write(created);
                output.Flush();
                var reply = new byte[1];
                if (await tracker.ReadAsync(reply, 0, 1) != 1 || reply[0] != 1)
                    throw new IOException("跟踪进程已退出，请重新点击跟踪。");
            }
            catch (Exception ex)
            {
                DisconnectTracker();
                var native = ex as Win32Exception;
                if (!IsDisposed && (native == null || native.NativeErrorCode != 1223))
                    MessageBox.Show(this, ex.Message, "无法连接跟踪进程");
            }
            finally { tracking = false; }
        }

        void ShowFiles(int pid, long created, bool standalone)
        {
            if (!standalone && tracker != null) { RequestTracking(pid, created); return; }
            IWin32Window parent = standalone ? null : this;
            try
            {
                using (var process = Process.GetProcessById(pid))
                using (var trace = new FileTrace(pid, created))
                {
                    if (process.HasExited || process.StartTime.ToFileTime() != created)
                        throw new InvalidOperationException();
                    string name = process.ProcessName;
                    trace.Start();
                    using (var window = new FileWindow(this, trace, name))
                    {
                        if (standalone) window.StartPosition = FormStartPosition.CenterScreen;
                        window.ShowDialog(parent);
                    }
                }
            }
            catch (ArgumentException) { MessageBox.Show(parent, "该进程已退出。", Text); }
            catch (InvalidOperationException) { MessageBox.Show(parent, "进程已退出或无法确认其身份。", Text); }
            catch (Win32Exception ex)
            {
                if (!standalone && (ex.NativeErrorCode == 5 || ex.NativeErrorCode == 1314))
                {
                    RequestTracking(pid, created);
                    return;
                }
                MessageBox.Show(parent, ex.Message + "\r\n错误码 " + ex.NativeErrorCode, "无法启动文件监测",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
        }

        sealed class FileWindow : Form
        {
            readonly FileTrace trace;
            readonly Process ownerProcess;
            readonly ProcessGrid table = new ProcessGrid();
            readonly TextBox search = new TextBox();
            readonly ComboBox mode = new ComboBox();
            readonly Button freeze = new Button();
            readonly Label info = new Label();
            readonly Timer tick = new Timer { Interval = 1000 };
            readonly List<FileStat> rows = new List<FileStat>();
            readonly Stopwatch clock = Stopwatch.StartNew();
            bool frozen, ended;
            int sort = 5;
            bool reverse = true;
            string warning = "";

            public FileWindow(MainForm owner, FileTrace source, string name)
            {
                trace = source;
                ownerProcess = owner.trackerOwner;
                Text = "文件读写 - " + name + "（PID " + trace.Pid + "）";
                Icon = owner.Icon;
                AutoScaleMode = AutoScaleMode.None;
                Font = owner.Font;
                StartPosition = FormStartPosition.CenterParent;
                Func<int, int> px = owner.Px;
                MinimumSize = SizeFromClientSize(new Size(px(790), px(330)));
                ClientSize = new Size(Math.Min(px(980), owner.ClientSize.Width), Math.Min(px(525), owner.ClientSize.Height));
                var top = new Panel { Dock = DockStyle.Top, Height = px(40) };
                top.Width = ClientSize.Width;
                mode.DropDownStyle = ComboBoxStyle.DropDownList;
                mode.Items.AddRange(new[] { "全部文件", "正在读写", "历史文件" });
                mode.SelectedIndex = 0;
                mode.SetBounds(px(8), (top.Height - mode.Height) / 2, px(106), mode.Height);
                search.SetBounds(px(124), (top.Height - search.Height) / 2, px(280), search.Height);
                search.AccessibleName = "筛选文件路径";
                search.HandleCreated += delegate { NativeMethods.SetCue(search.Handle, 0x1501, new IntPtr(1), "筛选文件路径或名称"); };
                var clear = new Button { Text = "清空" };
                freeze.Text = "暂停显示";
                freeze.SetBounds(top.Width - px(198), px(6), px(98), px(28));
                clear.SetBounds(top.Width - px(92), px(6), px(84), px(28));
                clear.Anchor = freeze.Anchor = AnchorStyles.Top | AnchorStyles.Right;
                top.Controls.AddRange(new Control[] { mode, search, freeze, clear });
                info.Dock = DockStyle.Bottom;
                info.Height = Math.Max(px(25), Font.Height + px(6));
                info.Padding = new Padding(px(7), 0, 0, 0);
                info.TextAlign = ContentAlignment.MiddleLeft;
                info.AutoEllipsis = true;
                table.Dock = DockStyle.Fill;
                owner.ConfigureGrid(table);
                table.VirtualMode = true;
                table.MultiSelect = false;
                string[] titles = { "文件路径", "读取速率", "写入速率", "累计读取", "累计写入", "最后活动时间" };
                for (int i = 0; i < titles.Length; i++)
                {
                    var col = new DataGridViewTextBoxColumn { HeaderText = titles[i], SortMode = DataGridViewColumnSortMode.Programmatic };
                    col.DefaultCellStyle.Padding = new Padding(px(4), 0, px(6), 0);
                    if (i != 0)
                    {
                        col.AutoSizeMode = DataGridViewAutoSizeColumnMode.None;
                        col.Width = px(i == 5 ? 110 : 108);
                        col.DefaultCellStyle.Alignment = col.HeaderCell.Style.Alignment = DataGridViewContentAlignment.MiddleRight;
                    }
                    table.Columns.Add(col);
                }
                table.CellValueNeeded += Cell;
                table.ColumnHeaderMouseClick += delegate(object sender, DataGridViewCellMouseEventArgs e)
                {
                    if (e.ColumnIndex < 0 || e.Button != MouseButtons.Left) return;
                    table.Columns[sort].HeaderCell.SortGlyphDirection = SortOrder.None;
                    reverse = sort == e.ColumnIndex ? !reverse : e.ColumnIndex > 0;
                    sort = e.ColumnIndex;
                    Display(true);
                };
                table.Paint += delegate(object sender, PaintEventArgs e)
                {
                    if (rows.Count != 0) return;
                    TextRenderer.DrawText(e.Graphics, EmptyMessage(), Font, table.ClientRectangle, SystemColors.GrayText,
                        TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
                };
                var menu = new ContextMenuStrip();
                menu.Items.Add("复制完整路径", null, delegate { CopyPath(); });
                table.ContextMenuStrip = menu;
                table.CellMouseDown += delegate(object sender, DataGridViewCellMouseEventArgs e)
                {
                    if (e.Button == MouseButtons.Right && e.RowIndex >= 0) table.CurrentCell = table[0, e.RowIndex];
                };
                menu.Opening += delegate(object sender, CancelEventArgs e) { e.Cancel = Current() == null || Current().Path == FileTrace.Unknown; };
                table.Disposed += delegate { menu.Dispose(); };
                Controls.AddRange(new Control[] { table, info, top });
                search.TextChanged += delegate { Display(true); };
                mode.SelectedIndexChanged += delegate { Display(true); };
                freeze.Click += delegate
                {
                    frozen = !frozen;
                    freeze.Text = frozen ? "继续显示" : "暂停显示";
                    if (!frozen) RefreshFiles(); else Display(false);
                };
                clear.Click += delegate
                {
                    trace.Clear();
                    clock.Restart();
                    warning = "";
                    Display(true);
                };
                tick.Tick += delegate
                {
                    if (ownerProcess != null && ownerProcess.HasExited) { Close(); return; }
                    if (!ended) RefreshFiles();
                };
                Shown += delegate { Display(true); tick.Start(); };
            }

            string EmptyMessage()
            {
                if (mode.SelectedIndex != 0 || search.Text.Trim().Length != 0) return "没有匹配的文件，请检查路径和活动筛选";
                if (ended) return "跟踪已结束，未记录到文件读写";
                if (frozen) return "已暂停显示";
                return "尚未捕获 PID " + trace.Pid + " 的文件读写请求\r\n进程总 I/O 还包括管道、网络和设备活动，无法从总量确定具体来源。";
            }


            FileStat Current()
            {
                int index = table.CurrentCell == null ? -1 : table.CurrentCell.RowIndex;
                return index >= 0 && index < rows.Count ? rows[index] : null;
            }

            void CopyPath()
            {
                var file = Current();
                if (file == null || file.Path == FileTrace.Unknown) return;
                try { Clipboard.SetText(file.Path); }
                catch (ExternalException) { MessageBox.Show(this, "剪贴板正忙，请稍后重试。"); }
            }

            protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
            {
                if (keyData == Keys.Escape) { Close(); return true; }
                if (keyData == (Keys.Control | Keys.F)) { search.Focus(); search.SelectAll(); return true; }
                if (keyData == (Keys.Control | Keys.C) && table.Focused) { CopyPath(); return true; }
                return base.ProcessCmdKey(ref msg, keyData);
            }

            void RefreshFiles()
            {
                trace.CheckProcess();
                ended = trace.Exited || trace.Finished;
                if (ended)
                {
                    if (ownerProcess == null) tick.Stop();
                    trace.Dispose();
                    frozen = false;
                    freeze.Enabled = false;
                }
                if (frozen || table.ContextMenuStrip.Visible && !ended) return;
                double seconds = Math.Max(0.001, clock.Elapsed.TotalSeconds);
                clock.Restart();
                warning = trace.Update(seconds, ended);
                Display(false);
            }

            void Display(bool reset)
            {
                FileStat selected = Current();
                int first = reset ? 0 : table.FirstDisplayedScrollingRowIndex;
                string filter = search.Text.Trim();
                rows.Clear();
                double fileRead = 0, fileWrite = 0;
                foreach (var file in trace.Files)
                {
                    fileRead += file.ReadRate;
                    fileWrite += file.WriteRate;
                    bool active = file.ReadRate > 0 || file.WriteRate > 0;
                    if (mode.SelectedIndex == 1 && !active || mode.SelectedIndex == 2 && active) continue;
                    if (filter.Length == 0 || file.Path.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0) rows.Add(file);
                }
                rows.Sort(Compare);
                table.Columns[sort].HeaderCell.SortGlyphDirection = reverse ? SortOrder.Descending : SortOrder.Ascending;
                if (table.RowCount != rows.Count) table.RowCount = rows.Count;
                int index = selected == null ? -1 : rows.IndexOf(selected);
                if (table.CurrentCell != null && index < 0) table.CurrentCell = null;
                if (index >= 0 && table.CurrentCell != null && index != table.CurrentCell.RowIndex)
                    table.CurrentCell = table[table.CurrentCell.ColumnIndex, index];
                if (first >= 0 && first < rows.Count && first != table.FirstDisplayedScrollingRowIndex)
                    table.FirstDisplayedScrollingRowIndex = first;
                table.Invalidate();
                string state = ended ? (trace.Exited ? "进程已退出" : "跟踪已停止") : frozen ? "暂停显示" : "监测中";
                string count = rows.Count == trace.Files.Count ? rows.Count.ToString() : rows.Count + " / " + trace.Files.Count;
                info.Text = state + "      记录 " + count + "      读取 " + FormatRate(fileRead) + "      写入 " + FormatRate(fileWrite)
                    + (warning.Length == 0 ? "" : "      " + warning);
            }

            int Compare(FileStat a, FileStat b)
            {
                int result;
                switch (sort)
                {
                    case 1: result = a.ReadRate.CompareTo(b.ReadRate); break;
                    case 2: result = a.WriteRate.CompareTo(b.WriteRate); break;
                    case 3: result = a.Read.CompareTo(b.Read); break;
                    case 4: result = a.Write.CompareTo(b.Write); break;
                    case 5: result = a.Last.CompareTo(b.Last); break;
                    default: result = 0; break;
                }
                if (result == 0) result = StringComparer.OrdinalIgnoreCase.Compare(a.Path, b.Path);
                return reverse ? -result : result;
            }

            void Cell(object sender, DataGridViewCellValueEventArgs e)
            {
                if (e.RowIndex < 0 || e.RowIndex >= rows.Count) return;
                var f = rows[e.RowIndex];
                switch (e.ColumnIndex)
                {
                    case 0: e.Value = f.Path; break;
                    case 1: e.Value = FormatRate(f.ReadRate); break;
                    case 2: e.Value = FormatRate(f.WriteRate); break;
                    case 3: e.Value = FormatBytes(f.Read); break;
                    case 4: e.Value = FormatBytes(f.Write); break;
                    case 5: e.Value = DateTime.FromFileTime(f.Last).ToString("HH:mm:ss"); break;
                }
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing) tick.Dispose();
                base.Dispose(disposing);
            }
        }
    }

    sealed class FileStat
    {
        public string Path;
        public ulong Read, Write, IncomingRead, IncomingWrite;
        public long Last, IncomingLast;
        public double ReadRate, WriteRate;
    }

    sealed class FileTrace : IDisposable
    {
        public const string Unknown = "（路径未解析）";
        const int MaxFiles = 20000, MaxNames = 32768;
        public readonly int Pid;
        public readonly long Created;
        public bool Exited { get; private set; }
        IntPtr processHandle;
        readonly Dictionary<string, FileStat> paths = new Dictionary<string, FileStat>(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<ulong, string> names = new Dictionary<ulong, string>();
        readonly Dictionary<ulong, string> objects = new Dictionary<ulong, string>();
        readonly Dictionary<string, string> drives = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        readonly List<FileStat> pending = new List<FileStat>();
        public readonly List<FileStat> Files = new List<FileStat>();
        long cutoff;
        bool full, incomplete;
        volatile int failure;
        public volatile bool Finished;
        ulong session, reader;
        readonly EventCallback callback;
        System.Threading.Thread worker;
        Properties properties;
        static readonly Guid Provider = new Guid("edd08927-9cc4-4e65-b970-c2560fb5c289");

        public FileTrace(int target, long created)
        {
            Pid = target;
            Created = created;
            callback = OnEvent;
        }

        public void CheckProcess()
        {
            if (processHandle == IntPtr.Zero) return;
            long created, exit, kernel, user;
            if (!NativeMethods.GetProcessTimes(processHandle, out created, out exit, out kernel, out user))
            {
                failure = Marshal.GetLastWin32Error();
                Finished = true;
                return;
            }
            Exited = created != Created || exit != 0;
        }

        public void Start()
        {
            processHandle = NativeMethods.OpenProcess(0x1000, false, Pid);
            if (processHandle == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
            CheckProcess();
            if (Exited) throw new InvalidOperationException();
            if (failure != 0) throw new Win32Exception(failure);
            var name = "ProcIOWatch-" + Guid.NewGuid().ToString("N");
            properties.Size = Marshal.SizeOf(typeof(Properties));
            properties.NameOffset = properties.Size - 512;
            properties.Flags = 0x20000; // WNODE_FLAG_TRACED_GUID
            properties.Clock = 1;
            properties.Mode = 0x100; // EVENT_TRACE_REAL_TIME_MODE
            properties.Flush = 1;
            properties.BufferKB = 64;
            properties.MinBuffers = 4;
            properties.MaxBuffers = 32;
            ulong handle;
            int error = StartTraceW(out handle, name, ref properties);
            if (error != 0) throw new Win32Exception(error);
            session = handle;
            var drive = new StringBuilder(1024);
            foreach (string root in Environment.GetLogicalDrives())
            {
                string letter = root.Substring(0, 2);
                if (QueryDosDeviceW(letter, drive, drive.Capacity) != 0) drives[drive.ToString()] = letter;
            }
            var log = new LogFile { Name = name, Mode = 0x10000100, Callback = Marshal.GetFunctionPointerForDelegate(callback) };
            handle = OpenTraceW(ref log);
            if (handle == ulong.MaxValue || handle == uint.MaxValue) throw new Win32Exception(Marshal.GetLastWin32Error());
            reader = handle;
            Guid provider = Provider;
            // FileName, FileIO (Close), Create, Read, Write
            error = EnableTraceEx2(session, ref provider, 1, 5, 0x3b0, 0, 3000, IntPtr.Zero);
            if (error != 0) throw new Win32Exception(error);
            worker = new System.Threading.Thread(Consume) { IsBackground = true };
            worker.Start();
        }

        void Consume()
        {
            ulong id = reader;
            int error = ProcessTrace(ref id, 1, IntPtr.Zero, IntPtr.Zero);
            if (error != 0 && error != 1223) failure = error;
            Finished = true;
        }

        string FileName(IntPtr data, int offset, int length)
        {
            int chars = (length - offset) / 2;
            if (chars <= 0 || chars > 4096) return Unknown;
            string path = Marshal.PtrToStringUni(IntPtr.Add(data, offset), chars).TrimEnd('\0');
            if (path.Length == 0) return Unknown;
            if (path.StartsWith(@"\Device\Mup\", StringComparison.OrdinalIgnoreCase)) return @"\\" + path.Substring(12);
            if (path.StartsWith(@"\??\", StringComparison.Ordinal)) return path.Substring(4);
            int split = path.IndexOf('\\', 8 < path.Length ? 8 : path.Length);
            string letter;
            return split > 0 && drives.TryGetValue(path.Substring(0, split), out letter) ? letter + path.Substring(split) : path;
        }

        static ulong Pointer(IntPtr data, int offset, int size)
        {
            return size == 8 ? (ulong)Marshal.ReadInt64(data, offset) : (uint)Marshal.ReadInt32(data, offset);
        }

        void OnEvent(ref Record ev)
        {
            if (ev.Pid != Pid || ev.Timestamp < Created || ev.Provider != Provider || ev.Data == IntPtr.Zero) return;
            int id = ev.Id;
            if (id != 10 && id != 11 && id != 12 && id != 14 && id != 15 && id != 16) return;
            int p = (ev.Flags & 0x20) != 0 ? 4 : 8;
            IntPtr data = ev.Data;
            if (ev.Length < p || ev.Version > 1) { incomplete = true; return; }
            if (id == 10 || id == 11)
            {
                ulong key = Pointer(data, 0, p);
                if (id == 11) { names.Remove(key); return; }
                if (names.Count >= MaxNames) names.Clear();
                names[key] = FileName(data, p, ev.Length);
                return;
            }
            // v0 在 FileObject 前有线程指针，v1 将线程 ID 移到了指针组之后。
            int obj = ev.Version == 0 ? p * 2 : p;
            if (id == 12 || id == 14)
            {
                if (ev.Length < obj + p) return;
                ulong key = Pointer(data, obj, p);
                if (id == 14) { objects.Remove(key); return; }
                if (objects.Count >= MaxNames) objects.Clear();
                objects[key] = FileName(data, obj + p + (ev.Version == 0 ? 12 : 16), ev.Length);
                return;
            }
            obj += 8;
            int size = obj + 2 * p + (ev.Version == 0 ? 0 : 4);
            if (ev.Length < size + 4) { incomplete = true; return; }
            string path;
            if (!names.TryGetValue(Pointer(data, obj + p, p), out path) &&
                !objects.TryGetValue(Pointer(data, obj, p), out path)) path = Unknown;
            uint bytes = (uint)Marshal.ReadInt32(data, size);
            if (bytes == 0) return;
            lock (pending)
            {
                if (ev.Timestamp <= cutoff) return;
                FileStat stat;
                if (!paths.TryGetValue(path, out stat))
                {
                    if (paths.Count >= MaxFiles) { full = true; return; }
                    paths[path] = stat = new FileStat { Path = path };
                }
                if (stat.IncomingLast == 0) pending.Add(stat);
                if (id == 15) stat.IncomingRead += bytes; else stat.IncomingWrite += bytes;
                stat.IncomingLast = Math.Max(stat.IncomingLast, ev.Timestamp);
            }
        }

        public void Clear()
        {
            lock (pending)
            {
                cutoff = DateTime.UtcNow.ToFileTimeUtc();
                paths.Clear();
                pending.Clear();
                Files.Clear();
                full = false;
            }
        }

        public string Update(double seconds, bool ended)
        {
            int queryError = session != 0 ? ControlTraceW(session, null, ref properties, 0) : 0;
            foreach (var f in Files) f.ReadRate = f.WriteRate = 0;
            lock (pending)
            {
                foreach (var f in pending)
                {
                    if (f.Last == 0) Files.Add(f);
                    f.Read += f.IncomingRead;
                    f.Write += f.IncomingWrite;
                    f.Last = Math.Max(f.Last, f.IncomingLast);
                    if (!ended)
                    {
                        f.ReadRate = f.IncomingRead / seconds;
                        f.WriteRate = f.IncomingWrite / seconds;
                    }
                    f.IncomingRead = f.IncomingWrite = 0;
                    f.IncomingLast = 0;
                }
                pending.Clear();
            }
            if (failure != 0) return "跟踪错误 " + failure;
            if (queryError != 0) return "查询跟踪状态失败 " + queryError;
            if (full) return "已达文件数量上限，部分记录未计入，请清空后继续";
            if (incomplete || properties.Lost != 0 || properties.LostBuffers != 0) return "存在丢失或无法解析的事件，统计可能不完整";
            return "";
        }

        public void Dispose()
        {
            if (session != 0)
            {
                int code = ControlTraceW(session, null, ref properties, 1);
                if (code != 0 && code != 4201) failure = code;
                session = 0;
            }
            if (reader != 0)
            {
                if (worker != null && worker.IsAlive) worker.Join(1500);
                CloseTrace(reader);
                reader = 0;
            }
            if (processHandle != IntPtr.Zero)
            {
                NativeMethods.CloseHandle(processHandle);
                processHandle = IntPtr.Zero;
            }
        }

        // 只映射需要的 ETW 字段，保留系统结构体的原始布局。
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct Properties
        {
            public int Size, ProviderId;
            public long Context, Timestamp;
            public Guid Guid;
            public int Clock, Flags, BufferKB, MinBuffers, MaxBuffers, MaxFileSize, Mode, Flush, Enable, Age;
            public int Count, Free, Lost, Written, LogLost, LostBuffers;
            public IntPtr LoggerThread;
            public int FileOffset, NameOffset;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string Name;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct LogFile
        {
            public IntPtr File;
            [MarshalAs(UnmanagedType.LPWStr)] public string Name;
            public long CurrentTime;
            public int BuffersRead, Mode;
            public TraceEvent Current;
            public TraceHeader Header;
            public IntPtr BufferCallback;
            public int BufferSize, Filled, Lost;
            public IntPtr Callback;
            public int Kernel;
            public IntPtr Context;
        }

        [StructLayout(LayoutKind.Sequential, Size = 88)]
        struct TraceEvent { public long Header; }

        [StructLayout(LayoutKind.Sequential)]
        struct TraceHeader
        {
            [StructLayout(LayoutKind.Sequential, Size = 56)] public struct Info { public long Start; }
            [StructLayout(LayoutKind.Sequential, Size = 172)] public struct Zone { public int Bias; }
            public Info Header;
            public IntPtr Name, File;
            public Zone TimeZone;
            public long BootTime, Frequency, StartTime;
            public int Reserved, Lost;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct Record
        {
            public ushort Size, Type, Flags, Property;
            public int Thread, Pid;
            public long Timestamp;
            public Guid Provider;
            public ushort Id;
            public byte Version, Channel, Level, Opcode;
            public ushort Task;
            public long Keyword, Cpu;
            public Guid Activity;
            public int Buffer;
            public ushort ExtendedCount, Length;
            public IntPtr Extended, Data, Context;
        }

        delegate void EventCallback(ref Record ev);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        static extern int StartTraceW(out ulong session, string name, ref Properties properties);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        static extern int ControlTraceW(ulong session, string name, ref Properties properties, int code);
        [DllImport("advapi32.dll")]
        static extern int EnableTraceEx2(ulong session, ref Guid provider, int control, byte level, ulong any, ulong all, int timeout, IntPtr parameters);
        [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
        static extern ulong OpenTraceW(ref LogFile log);
        [DllImport("advapi32.dll")]
        static extern int ProcessTrace(ref ulong reader, int count, IntPtr start, IntPtr end);
        [DllImport("advapi32.dll")]
        static extern int CloseTrace(ulong reader);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        static extern int QueryDosDeviceW(string drive, StringBuilder result, int size);
    }
}
