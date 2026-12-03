# TaskbarNet

Version 1.1.1. A portable Windows 11 network meter, styled like the supplied reference.

The version appears at the top of the right-click menu, in **Connection details…**, in **Copy current stats**, and in the file's Properties.

## Run

Double-click **TaskbarNet.exe**. It shows two rows next to the system tray:

- The top row shows upload in MB/s, total CPU utilization, and physical system RAM use as percentages.
- The bottom row shows download in MB/s, GPU utilization, and main GPU dedicated VRAM use as percentages.

Network speeds are always in MB/s with two decimal places, so slow traffic reads as values like 0.45. Arrows mark upload (↑) and download (↓), and the CPU/GPU/RAM/VRAM labels are dimmed so the numbers stand out. Those four values turn amber from 80% and red from 92%. CPU shows the share of processor time spent working across logical processors. GPU shows the busiest Windows GPU engine on the main graphics card (the adapter with the most dedicated memory, so an integrated GPU is ignored), combining processes that use that engine. A dash means the reading is warming up or unavailable.

RAM is the used share of physical memory reported by Windows. VRAM is the graphics memory in use on the main graphics card (the one with the most memory of its own). NVIDIA cards are read through the NVIDIA driver. Intel and AMD cards are read through Windows, the same figures Task Manager shows. AMD is experimental: it has not been tested on an AMD card yet, and the popup says so. Built-in graphics with less than 1 GB of their own memory borrow system RAM, so for them VRAM is the shared memory in use out of what Windows lets them take, and the popup marks it "shared". GPU temperature is NVIDIA only. A dash means Windows gave no figure for the card.

Updates once per second by default (0.5 s or 2 s in the menu). 1 MB is 1,000,000 bytes. These are current adapter transfer rates, not a bandwidth speed test. Local network traffic is included. The first sample is zero while a baseline is collected.

## Controls

- Drag anywhere inside the meter's rectangle, including the empty space around or between the numbers, to move it horizontally within its empty taskbar gap. It stops before overlapping buttons or the notification area. Its position is saved. The whole rectangle receives mouse input.
- Hover over any value (CPU, GPU, RAM, VRAM, upload or download) for about half a second to see a popup with the top three applications for that resource. CPU and GPU show their share of the total, RAM and VRAM show memory in use (RAM is private working set), and processes with the same name are combined, e.g. `chrome (12)`. VRAM is the dedicated memory reported by Windows for each process, across all GPUs. Upload and download show per-app traffic in MB/s (loopback excluded). Windows only reports that through event tracing that needs administrator rights, so the card asks you to choose **Per-app network: restart as administrator…** from the right-click menu; accept the Windows prompt and the meter restarts elevated. Tracing runs only while you use the popup and stops after 30 idle seconds. **Start with Windows** launches the meter without administrator rights, so repeat the restart after sign-in when you want network details.
- Hovering upload or download also shows the data moved today on the measured adapter, for example `Today: 3.8 GB down, 410 MB up`. It counts only while the meter runs, survives restarts (saved every 5 minutes and on exit), and starts from zero each day. Hovering GPU shows the main NVIDIA GPU's temperature in its title.
- Right-click anywhere inside the meter or its tray icon for the menu (light or dark to match the taskbar, in the Windows 11 style): **Network adapter**; **Display** (which columns to show, update speed of 0.5/1/2 s, text colour including following the Windows taskbar theme, amber/red load warnings, the hover popup, restore defaults); **Position** (lock, reset); **Connection details…**, **Copy current stats**, **Open app folder**; **Start with Windows** (off, normal, or as administrator, which uses a scheduled task and is needed for per-app network details at sign-in); **Restart as administrator…**; and **Exit**.
- Choose **Connection details…** from the right-click menu for details. Clicking or double-clicking the meter does not open a popup.
- If you cannot find it, look for the up/down arrow icon in the system tray overflow menu.

**Start with Windows ▸ As administrator** creates a scheduled task that runs this executable with full rights at every sign-in. To stop other programs from swapping the executable to gain those rights, the meter then protects its own folder: only administrators can change it, everyone else can read and run it. Use **Install.bat** (below) to update it.

**Start with Windows is off initially.** Enable it from the menu after placing the folder in a permanent location. Disable it before moving or deleting the folder. It uses the current user's Windows startup entry and requires no administrator rights.

Automatic mode chooses one connected physical Ethernet/Wi-Fi adapter with a gateway, preferring Ethernet. This is a heuristic, not a Windows routing-table lookup. If both are connected, or you use a VPN, select the adapter explicitly. All physical adapters mode adds eligible Ethernet/Wi-Fi interfaces; virtual adapters are excluded by type/name heuristics. You can explicitly select a virtual/VPN adapter from the list.

## Windows integration

This is a standalone taskbar **overlay**, not an Explorer deskband. Windows 11 removed the old taskbar customization surface (see https://www.microsoft.com/en-us/windows/windows-11-specifications). It reads the taskbar's accessibility layout in the background every 2.5 seconds (and immediately after shell changes such as a window opening, closing or taking focus) and fits into an empty gap, with a small safety margin around controls. The entire notification area is reserved. It repositions if the layout changes, and hides if no gap fits or Explorer's layout cannot be read. The tray icon remains available for settings. Its background is visually transparent, showing the actual taskbar beneath; text is light by default, with an optional dark-text setting for light taskbars.

Supports horizontal taskbars on every monitor: with **Display ▸ Show on all monitors' taskbars** (on by default) a copy of the meter appears on each additional monitor's taskbar, sharing the same readings and settings, with its own drag position for each monitor. It follows taskbar geometry, hides while the taskbar is off-screen/unavailable, and hides for a fullscreen foreground app on that monitor. Vertical taskbars are unsupported. Auto-hide, fullscreen transitions, and display changes depend on Explorer's window geometry; these paths are implemented but have not all been manually exercised on this machine.

The meter responds immediately to shell window and focus changes, with a short faster stacking check during transitions. Start-menu animations can still briefly cover the overlay. High-rate screen capture caught occasional blank frames even though the meter stayed visible and in place throughout the transition.

The app reads local interface byte counters. It sends no telemetry. The only time it goes online is to ask GitHub whether a newer version exists (shortly after it starts, once a day, and when you press Check for updates in About). Preferences are stored in **settings.xml** beside the executable. If that folder cannot be written (for example the protected install folder while the meter runs without administrator rights), they are kept in `%APPDATA%\TaskbarNet\settings.xml` instead. If saving fails, the meter says so once and keeps your changes until it closes. To remove it, turn off Start with Windows, choose Exit, and delete the folder.

## Source, rebuilding and installing

The development folder (with **TaskbarNet.cs**, the full editable source) is the only place the source lives. The installed app lives in `C:\Portable Program Files\TaskbarNet` and holds just the executable, README and settings.

**Build.ps1** compiles the source using the .NET Framework compiler included with Windows. **Build-and-Test.bat** builds and runs the self-test; it does not touch the meter you are running. Run from PowerShell:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\Build.ps1
```

**Install.bat** puts the build into the install folder: it asks Windows for administrator permission once, closes the running meter, copies the app, protects the folder, and restarts the meter (through the administrator startup task when it exists). Old development files found in the install folder are moved to a dated `old-dev-files_…` subfolder; nothing is deleted. Details go to `install.log`.

No downloaded packages or additional runtime installation are needed on the Windows 11 machine used for validation.

Optional diagnostics:

```powershell
.\TaskbarNet.exe --probe C:\path\to\samples.txt
.\TaskbarNet.exe --self-test C:\path\to\preview.png
.\TaskbarNet.exe --exit
```

The probe records twelve one-second samples and exits. Self-test checks decimal MB/s conversion, elapsed-time handling, and counter reset handling, then renders a preview. Diagnostic output paths must be writable.
