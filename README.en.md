# ProcIOWatch

[简体中文](README.md) | **English**

[Download ProcIOWatch for Windows](https://github.com/BearCubConstellation/ProcIOWatch/releases/latest/download/ProcIOWatch.exe) · [Release notes and SHA-256 checksum](https://github.com/BearCubConstellation/ProcIOWatch/releases/latest)

Run `ProcIOWatch.exe` directly. No installation is required. You need Windows with .NET Framework 4.5 or later.

ProcIOWatch shows which processes are reading and writing data, their current transfer rates, and how much each has transferred since it started. It uses WinForms and Windows process counters, with no third-party libraries or background service.

![ProcIOWatch showing processes sorted by total bytes read, highest first](.screenshot/home.png)

The interface is in Simplified Chinese. This guide includes the Chinese labels so you can find each control. Screenshots use sample data. The processes you can see depend on your system and permissions.

## Quick start

- **Find busy processes.** The list starts with the processes that have read the most data since launch. Click **合计速率** (combined rate) to see which processes are busiest now. Zero rates appear in gray.
- **Check the time span.** Hover over a value in **累计读取** (total read) or **累计写入** (total written) to see the local start time and elapsed runtime as of the latest sample. Pausing freezes the displayed runtime.
- **Sort the list.** Click a data column heading to sort, then click again to reverse the order. Rates and totals sort by their numeric values. The sort order persists across refreshes.
- **Search.** Press `Ctrl+F` and enter part of a process name or PID. Names are case-insensitive. Press `Esc` to clear the search. The status bar shows rates and the active count for matching processes only.
- **Pause sampling.** Click **暂停** or press `F6`. You can still search and sort while paused. Press `F6` again to resume.
- **Adjust the interval.** Use **刷新间隔** to set the interval from 0.5 to 60 seconds. The default is one second. A longer interval reduces sampling overhead.

In this example, searching for `msedge` while paused shows five matching processes. Two were active during the last sampling interval.

![Filtered process list and status bar while sampling is paused](.screenshot/filtered.png)

## Trace file activity for one process

Click **跟踪** (Trace) in the rightmost **操作** (Actions) column. Clicking a process name only selects the row. If tracing requires more privileges, Windows prompts for administrator approval. You can cancel and keep using the main window.

After approval, the main window retains its original privileges. Closing the file window stops collection. The elevated helper stays idle so you can trace another PID without a second prompt. It exits with ProcIOWatch. Windows may prompt again the next time you run the app.

![File paths, read and write rates, cumulative request sizes, and last activity times for one process](.screenshot/files.png)

The window title shows the selected PID. ProcIOWatch checks the process start time and excludes other processes with the same name. To switch targets, close the file window and click **跟踪** on another row.

Each path appears once. Rates refresh every second and drop to zero when activity stops. Totals remain visible. History begins when tracing starts.

- **全部文件** (All files) shows every recorded path. **正在读写** (Active files) shows paths with requests during the most recent refresh interval. **历史文件** (Inactive files) shows the remaining paths.
- Press `Ctrl+F` to filter by name or path. Click a column heading to sort. Select a row and press `Ctrl+C` or use the right-click menu to copy the full path.
- **暂停显示** (Pause display) freezes the table while collection continues. On resume, the rates reflect the average over the pause. **清空** (Clear) discards the current history and starts new totals.
- When the target exits, tracing stops and the records remain available. Relaunching the same application does not restart tracing. Press `Esc` or close the window to finish.

ProcIOWatch uses Event Tracing for Windows (ETW) to match file requests to paths for the selected process. It keeps statistics in memory, reads no file contents, and writes no trace logs. The status bar warns when the table reaches its limit of 20,000 entries. Clear the table to start over.

The file status bar shows the trace state, record count, and file read and write rates. When a filter hides rows, the count shows visible entries / total entries. Rates still include all captured file requests.

**Why can the file list be empty while the process shows I/O?** The main window includes network, device, and interprocess pipe activity. The file window counts only file requests captured during tracing. The two measurements differ in scope and timing, so subtracting one from the other cannot reliably estimate network traffic.

Files opened before tracing began may lack path information. Their requests appear together under **（路径未解析）** (unresolved path). Under heavy load, ETW may drop events. The status bar reports detected losses.

## Inspect processes with unavailable counters

Click **无法读取** (Unavailable) in the main status bar to see process names, PIDs, Windows error messages, and error codes. The label becomes plain text when the count is zero.

![Processes with unavailable I/O counters sorted by PID](.screenshot/failures.png)

This window shows all failures from the latest successful sample when you opened it, regardless of the main filter. Click a column heading to sort. Select one or more rows and press `Ctrl+C` to copy. Press `Esc` to close.

Opening the window does not trigger a scan or change the sampling state. The snapshot stays fixed at the time shown at the bottom. Close and reopen the window to see a newer sample.

## Understand the numbers

Windows process I/O counters include file, network, and device transfers. They do not directly measure physical disk throughput. Process totals start at process launch. Units scale by powers of 1024.

- **Rates** use the change in bytes between consecutive valid samples divided by elapsed seconds. The app displays `—` until it has a new baseline and a second valid sample. This happens at startup, after resuming, when a process restarts, or when a counter decreases. A measured zero appears as `0 B/s`.
- **Active processes** are matching processes that read or wrote data during the last sampling interval.
- **The main status bar** shows the sampling state, last successful sample time, matching and readable process counts, active and unavailable counts, and combined, read, and write rates. Protected processes, restricted permissions, or a process exiting during collection can make counters unavailable. Those processes are excluded from totals.

## Build and run

On Windows with .NET Framework 4.5 or later, open PowerShell in the project directory and run the following commands.

```powershell
$csc = "$env:WINDIR\Microsoft.NET\Framework\v4.0.30319\csc.exe"
& $csc /nologo /target:winexe /optimize+ /codepage:65001 /win32icon:icon.ico /r:System.Windows.Forms.dll /r:System.Drawing.dll DiskIoMonitor.cs FileMonitor.cs
.\DiskIoMonitor.exe
```

The compiler embeds `icon.ico` in the executable. The source image is `icon.png`. To run your local build on another compatible computer, copy only `DiskIoMonitor.exe`.
