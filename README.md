# ProcIOWatch

ProcIOWatch is a small Windows desktop utility for watching per-process I/O activity in real time.

![ProcIOWatch home screen](.screenshot/home.png)

## Features

- Shows process ID, process name, total read/write bytes, and current read/write rates.
- Sorts processes by total I/O rate so the busiest processes are easy to spot.
- Supports filtering by process name or PID.
- Lets you adjust the refresh interval and pause live updates.

## Requirements

- Windows
- .NET Framework with Windows Forms support

## Build

Compile the source file with the C# compiler:

```powershell
csc /target:winexe /r:System.Windows.Forms.dll /r:System.Drawing.dll DiskIoMonitor.cs
```

## Notes

Some system or protected processes may not expose I/O counters to the current user. ProcIOWatch skips those processes and shows the denied count in the status bar.
