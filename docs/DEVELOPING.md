# Developing TaskbarNet

This page is for people who want to build TaskbarNet or change it. If you only want to use it, the [README](../README.md) is all you need.

## What it is made of

- **TaskbarNet.cs** is the whole app: one C# file, WinForms for the windows and WPF for drawing the meter's text.
- **Build.ps1** compiles it with the .NET Framework compiler that ships with Windows (`csc.exe`, C# 5). There are no packages to download and nothing to install.
- **app.manifest** holds the version for Windows and the per-screen scaling setting.
- **TaskbarNet.ico** is made by the build. The icon is drawn in code (class `AppIcon`); never edit the file by hand.
- **CHANGELOG.md** is built into the app and is what the "What's new" window shows, after an update and (read from GitHub) before one. Keep its shape: `## 1.2.0 (date)`, then one `- ` line for each change; a change must fit on one line of the file.
- **installer\TaskbarNet.nsi** is the installer (NSIS, Modern UI 2). **installer\Look.nsh** and **installer\LookPages.nsh** hold its look; its pictures are drawn by the app (`--make-installer-art`, class `InstallerArt`), like the icon. **installer\Portable - read me.txt** goes into the portable zip.
- **tests\\** holds the test scripts; see [tests/README.md](../tests/README.md).

Because the compiler is C# 5, the source cannot use `$"..."`, `?.`, `out var` or `=>` members.

## Build and test

Double-click **Build-and-Test.bat**, or run:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\Build.ps1
```

```powershell
Start-Process .\TaskbarNet.exe -ArgumentList '--self-test', "$PWD\preview.png" -Wait -PassThru | ForEach-Object ExitCode
```

One build makes three things:

| File | What it is |
|------|------------|
| `TaskbarNet.exe` | The app. |
| `dist\TaskbarNet-Setup.exe` | The installer. |
| `dist\TaskbarNet-Portable.zip` | The portable copy: the same `TaskbarNet.exe`, the licence and a short note. |

The installer needs **NSIS** (`makensis.exe`). Build.ps1 looks for an installed NSIS first, then for the copy that electron-builder keeps in `%LOCALAPPDATA%\electron-builder\Cache`. Without NSIS the app and the zip are still built, and the build says that the installer is missing (`winget install NSIS.NSIS`). It uses the newest NSIS it finds and refuses anything older than 3.09, which has a known hole when the installer runs as administrator (CVE-2023-37378); `-AllowOldNsis` builds one anyway for local tests only.

Useful switches of Build.ps1:

- `-OutDir <folder>` puts the app and `dist\` somewhere else. Use it while the meter is running from the source folder: Windows will not let a running program be replaced, and the build says so.
- `-NoPackage` builds only the app.
- `-TestId` makes a test build (see [Trying an install without touching the real one](#trying-an-install-without-touching-the-real-one)).

The self-test opens no window you can see and takes a few seconds. Exit code `0` means every check passed; any other number names the check that failed (search the source for `return <number>` in the self-test). It also saves a picture of the meter to the path you give it. Code `20` is the installed-or-portable rule, code `21` is downloading an update and "Restart to update". Added in 1.3.0: `22` starting a second copy, `23` the menu (Windows 11 size at each scaling, the keyboard), `24` the hover highlight, `25` the first-run tour, `26` the one-step network window and its tick box, `30` an error inside the test itself (written to `<picture>.error.txt`; the test never opens WinForms' error window). Added in 1.3.2: `28` pointing at a number opens the top-3 popup above every window; `23` also covers what a left click opens: "Data used by apps" on upload and download (the other numbers are code `38`). Added in 1.6.0: `38` a click on CPU, GPU, RAM, VRAM or a disk picks its page in a made-up Task Manager, and only the newest of several clicks counts. Added in 1.4.0: `29` the daily per-app figures (sums, both top threes, names, the seven days kept, the file, the free hours); `29` also reads and keeps days from made-up answers in Windows' place (`DataRecord.Ask`, `DataRecord.Now`): incomplete, empty and failed answers, midnight, another PC's file; `31` the "Data used by apps" window (scale, a click and the arrow keys, a day that can't be read, midnight while it is open, free hours, a small screen, what a screen reader is told, the meter staying usable beside it); `32` no turn at the taskbar within three minutes. Added in 1.4.1: `33` What's new covers every version since the one the user has or had (which versions and in what order, the general line once at the end, the version it was updated from, the list from GitHub and what stands in for it, the limits on reading, and the list scrolling by wheel and keys). Added in 1.4.4: `34` the meter hides for a full-screen app on its own screen and for nothing else; `2` also covers which counter is upload and which is download; `21` also presses every button in About; `26` also follows the tick box to what the restarted copy is told; `27` also covers which of two good settings files wins; `28` also covers today's total arriving in the popup, and network events counting for the right direction. Also added in 1.4.4: `40` going easy on Explorer's taskbar (raising the meter leaves the taskbar where it is, how often the layout is asked for, late and missing answers, a new window when Windows refuses to tie the old one to the taskbar). Added in 1.5.0: `35` Restart Explorer (every step is a stand-in; a test never touches the real Explorer). Run the self-test on a normal build: a test build (`-TestId`) ends with `23` by design, because it never takes the keyboard. The self-test meter and tray icon are invisible and click-through, and the test scripts run at low priority and fail if any test window comes to the front. `36` disk activity, power use and the processor's temperature (made-up figures, every mix of columns, the menu, and one real reading of a disk). Added in 1.5.1: `37` what the audit of 1.5.0 found: graphics use per app, taskbars that hide by themselves, which adapter and which disks are used, Start with Windows (switched off in Task Manager, a switched-off task, no answer from Task Scheduler), removing files safely, private files, saving on a slow disk, a drag that Windows ends, midnight in the data window, and a failed update being told once. The self-test reads and writes nobody's settings.

Build.ps1 also guards two rules and stops the build if either is broken:

1. No Windows message box. Every message is the app's own dialog (`AppDialog`).
2. No call that changes the permissions or the owner of a file or folder, with one exception: the class `PrivateFile`, which limits TaskbarNet's own files to their owner and administrators. Inside it, folder calls and owner changes still stop the build (see [Installed and portable](#installed-and-portable)).

And it does two more things besides compiling:

1. It asks the fresh build for its icon (`--make-icon`). If the drawing changed, it saves the new `TaskbarNet.ico` and compiles once more.
2. It puts `CHANGELOG.md` inside the app.

If you downloaded the source as a ZIP, Windows may ask before it runs the `.bat` file, because it came from the internet. That is expected.

## Command-line switches

| Switch | What it does |
|--------|--------------|
| `--self-test <picture.png>` | Runs every built-in check and renders a preview. No visible window. |
| `--probe <file.txt>` | Records twelve one-second network samples, then exits. |
| `--data-probe <file.txt> [23-7]` | Writes the top three apps each way for today and the seven days before, read through the app's own code, and with hours given also the part moved in them. Saves nothing. |
| `--sensor-probe <file.txt>` | Writes fifteen readings of disks, power and processor temperature, a second apart, the names of the disks, and the apps that read and write most. Read through the meter's own code. |
| `--cooler-boost <file.txt>` | Test builds only. Turns the real Cooler Boost over for about 8 seconds and back, and writes what the laptop answered and how fast the fans ran. Run it as administrator, and never without the word of the person at the PC. Ends with 2 when nothing was touched (no rights, another laptop), with 1 when something went wrong. |
| `--task-manager <file.txt>` | Test builds only. Opens the real Task Manager and pushes it below every other window (it can be in front for a moment), goes to every number's page through the app's own code and writes what it showed. Run it as administrator; without those rights every line says `OutOfReach`. Ends with 1 when a page was not right, and with 2, having done nothing, when Task Manager is open already. |
| `--vram-probe <file.txt>` | Writes the graphics memory of every card in the PC, read through the meter's own code. |
| `--update-probe <file.txt>` | Runs one real update check (goes online to api.github.com) and writes what the app would show. |
| `--make-icon <file.ico>` | Writes the icon file. Used by Build.ps1. |
| `--make-installer-art <folder>` | Writes the installer's pictures. Used by Build.ps1. |
| `--installed` | Run once by the installer after it has copied the app (see [Installed and portable](#installed-and-portable)). No window. |
| `--uninstall` | Run by the uninstaller: removes every person's sign-in task that starts this copy, and the signed-in person's startup entry, data per app and downloaded updates. Settings stay. No window. |
| `--launch` | Run by the installer: starts the meter as the person whose taskbar it is, also when another account gave the administrator rights. |
| `--exit` | Asks the running meter to close. The installer and the uninstaller use it. |

Output paths must be writable.

## Version number

The version lives in two places that must match: `Program.Version` in TaskbarNet.cs and `assemblyIdentity` in app.manifest. It is MAJOR.MINOR.PATCH: fixes raise PATCH, features raise MINOR. Add a `CHANGELOG.md` entry with every version, written for the people who use the app.

## How it fits on the taskbar

TaskbarNet is a standalone **overlay** window, not an Explorer deskband: Windows 11 removed deskbands.

- It reads the taskbar's layout through UI Automation every 2.5 seconds, and sooner after shell changes such as a window opening, closing or taking focus, but never more than twice a second per taskbar, and not at all while an auto-hidden taskbar is off the screen (`TaskbarLayout`). Explorer answers on the thread that runs its taskbar, so while it gives no answer shell changes no longer count and it is asked every 2.5 seconds at most. The last layout stays in use for 30 seconds of silence; after that the meter hides until Explorer answers again. It then fits itself into an empty gap, with a small safety margin around the buttons. The whole notification area is kept free.
- If no gap fits, or Explorer's layout cannot be read, it hides. The icon by the clock stays, and its tooltip says why.
- The window is owned by the taskbar (`Shell_TrayWnd`) and uses the always-on-top window style. It never takes the keyboard. Raise it only with `Native.Raise`: raising an owned window normally raises its owner too, which here is Explorer's taskbar.
- If Explorer ends while Start is open, Windows leaves the meter in Start's window layer without an owner and refuses to tie it to the new taskbar. When that lasts two seconds the meter makes itself a new window (`Attachment`), at most once every 30 seconds.
- **Restart Explorer** in the menu (`ShellRestart`) asks first, then has Windows' Restart Manager close Explorer and start it again, as installers do: Explorer can save its settings, and no crash is recorded. An Explorer that refuses, hangs or stays is ended with exit code 1, after which Windows starts a new one by itself. The app starts one only when the old one is gone and no other is on its way, because a second Explorer would just open a folder window. It is done when a new Explorer has kept a taskbar for a second; after 40 seconds without one, a message says how to start it by hand. Exit, "Restart to update" and "Restart as administrator" wait until it is done.
- Windows keeps Explorer's "there is a new taskbar" message from programs with administrator rights. The meter asks for it (`Native.HearNewTaskbar`), or its icon by the clock would stay away after a restart.
- With **Display ▸ Show on every screen's taskbar**, each extra screen gets its own copy with its own drag position.
- It hides while a full-screen app is in front on that screen, and while the taskbar itself is hidden. (The see-through test meters ignore the full-screen app, so a test ends the same whatever is open on the PC.)
- Side (vertical) taskbars are not supported.

Auto-hide taskbars, full-screen transitions and display changes depend on Explorer's window geometry. These paths are written but have not all been tried by hand.

## A click on a number: Task Manager

Windows has no switch or link that opens Task Manager on a page. So `TaskManager` starts it the ordinary way (one that is open already comes to the front) and then picks the Performance tab and the page through UI Automation, by the inner names of the buttons. Those are the same in every language: `PerformanceItem`, `dashSidebarCpuButton`, `dashSidebarMemoryButton`, `disk_entry_<Windows' disk number>` and `gpu_entry_<part>_<high>_<low>`, the card's id in decimal (seen on Windows 11 build 26300, December 2026). VRAM is on the card's page.

- **Rights:** with an administrator account Windows always starts Task Manager with administrator rights, and keeps a program without them out of its windows (starting it as the ordinary user doesn't help: it restarts itself with the rights). So the page is picked when the meter runs as administrator, or on a standard account. Otherwise, and when a future Task Manager has other names, a note above the meter says which page to choose.
- **Waiting:** no new step after 20 seconds, in the background (one answer from Windows can take longer). A newer click takes over; closing or minimizing Task Manager or choosing another tab ends it, so it never pulls anyone back.
- **Only the real one:** any program can name its window like Task Manager's, so the window must belong to `Taskmgr.exe` in Windows' own folder.
- **Known limit:** on a PC with two NVIDIA cards of the same size, the VRAM number and the page can belong to different ones, because the driver and Windows list them in their own order.

## The Cooler Boost button

`CoolerBoost` turns the fans of some MSI laptops to full speed and back. The switch is bit 7 of address 0x98 in the laptop's fan controller, reached through the firmware's own WMI class (`root\WMI`, `MSI_ACPI`, methods `Get_Data` and `Set_Data`, 32 bytes each way: the address, then the value; the first byte of an answer is 0 when it was refused). MSI Center uses the same switch, and so does the Linux driver [msi-ec](https://github.com/BeardOverflow/msi-ec).

- **Which laptops:** only those in `CoolerBoost.Boards`, by the mainboard name Windows reports. Everybody else sees no button and no menu line. Add a board only after `--cooler-boost` was run on it: a wrong write to a fan controller can do harm.
- **Writing:** the byte is read, only bit 7 is changed, and it is read back. What it says then is what the button shows. The firmware has no call for a single bit, so a change that another program makes to the other bits in those 20 ms could be undone; MSI Center works the same way.
- **One call at a time:** the firmware doesn't expect two at once. Clicks during a call are kept, and the last one wins. This also holds between two copies of the app (a named mutex). A call that takes more than five seconds counts as failed and the fan shows a question mark; the next call waits for it to come back, and one given up before it was sent is never sent.
- **Changes from elsewhere** (MSI Center, a key): the switch is read every ten seconds while the button is shown, and when it is pointed at. One look takes about 20 ms, in the background.
- **Test builds** never reach the real fans, except with `--cooler-boost`.
- **Rights:** Windows lets only administrators in. Without them the button offers to restart TaskbarNet with them.
- **When TaskbarNet closes** the fans stay as they are.

## Where the numbers come from

- **Upload and download:** the byte counters of the chosen network connection, sampled once per update. 1 MB is 1,000,000 bytes. The first sample is zero while a baseline is collected. Local network traffic is included.
- **Automatic connection:** one connected physical Ethernet or Wi-Fi adapter that has a gateway, Ethernet first. This is a rule of thumb, not a routing-table lookup. With a VPN, or with both connected, pick the connection yourself in the menu. Virtual adapters are left out of "All connections added together" but can be picked by name.
- **CPU:** the share of processor time spent working, across all logical processors.
- **Processor temperature** (CPU popup): the counter `Thermal Zone Information`, tenths of a kelvin. Read every ten seconds, and at every update while CPU is pointed at. Which part of the PC a zone belongs to is up to its maker, and many boards report one that never moves. So it shows only when there is a single zone or one with "CPU" in its name, between 1 and 125 °C, and after three different values from the same zone (`HeatSensor`). On the PC it was built on it follows the processor: 59 °C at 15 W, 72 °C at 42 W.
- **Disk activity:** 100 minus `PhysicalDisk(*)\% Idle Time`, as "Active time" in Task Manager. A disk is remembered by its first drive letter, because Windows' own disk numbers can change; a disk without a letter is not offered. Names are looked up only when the list of disks is opened, because that can wake a sleeping disk. The popup's top three come from the processes' `IO Read/Write Bytes`, which cover all disks and also other devices: per disk needs administrator rights.
- **Power:** the counter `Energy Meter(RAPL_Package…_PKG)\Power`, milliwatts for the whole processor (the `_Total` line stays 0), and `nvmlDeviceGetPowerUsage` for an NVIDIA card. Disks and power are only read while they are shown, on a turn of their own (`RefreshSensors`), so a slow answer never holds up the other numbers. With several NVIDIA cards the watts, like VRAM and the temperature, are those of the card with the most memory.
- **GPU:** the busiest engine on the main graphics card, as Task Manager counts it. The main card is the one with the most memory of its own.
- **RAM:** the used share of physical memory.
- **VRAM:** NVIDIA cards are read through the NVIDIA driver (NVML). Other cards, and NVIDIA when the driver does not answer, are read through Windows' "GPU Adapter Memory" counters, the same figures Task Manager shows. A card with less than 1 GB of its own memory is treated as built-in graphics: it shows shared memory in use out of what Windows lets it borrow, and the popup says "shared".
- **Top three apps:** processes with the same name are added together. RAM is private working set. Per-app network speed comes from Windows event tracing (ETW), which needs administrator rights; it runs only while the popup is in use and stops after 30 idle seconds. Loopback traffic is left out.
- **The popup's top apps:** the difference between two readings at least 0.4 s apart (`ProcessUsage.Gap`). The first is taken as soon as the pointer rests on a number, so the popup opens with figures in it; if they take longer than 0.7 s it opens with "Measuring…". It fades in over 150 ms and out over 100 ms (`HoverCard.FadeStep`), and not at all when "Animation effects" is off in Windows' settings. For the network, `NetworkTrace.Flush` asks Windows for the events so far, which it otherwise hands over once a second.
- **Data used by apps, and today's data:** Windows' own record of what each app moved (`ConnectionProfile.GetAttributedNetworkUsageAsync`, the figures behind Settings > Network > Data usage), read by class `DataRecord`. It needs no administrator rights, also covers the time TaskbarNet was closed, and is about a minute behind. Today is read again every 5 minutes, and every minute while an upload or download popup or the window is open. The window closes when another window gets the keyboard (`DataWindow.IsLeftFor`); its own menus don't count. The meter never takes the keyboard, so a click there closes it directly.
  - **Opening the window:** Windows takes about a second to answer for one day, and 4 to 14 seconds for a week that is not kept yet (measured 2026-12-20). So the window opens with what is in memory (`DataRecord.Known`, which never waits for a reading that is under way), then shows the fresh figures, and days that had to be asked for one by one. "Last updated" is when Windows was last asked for today (`DayUse.ReadAt`); a refresh that fails leaves the old time.
  - **Days:** local midnight to midnight. Windows keeps its record exact to the minute for about a day and then squeezes it into blocks of about an hour, and a block that crosses midnight falls whole on one side. So each day is read once, shortly after it ends, and kept in `data-use.xml` beside the settings (`data-use-<account id>.xml` for an administrator-run installed copy): the totals and every app that moved a kilobyte or more, for seven days, with the name of the PC, so that a portable copy on a USB stick never shows another PC's days. An installed copy run both ways takes over the other file's days; the administrator-run copy then deletes the normal one's file, once every day in it is safe in its own. The other way round Windows does not allow it, so that file stays, with its old days, until the app next runs as administrator or is uninstalled. Days from before TaskbarNet was installed, or that it only reads much later, can be off by up to an hour around midnight.
  - **Bad answers:** a day is kept only when every connection answered. An answer that misses one shows as "may be incomplete" and is asked for again; one that fails, or that is incomplete or empty and lower, never replaces figures that are already there. An empty answer counts as "no data" only if Windows reported traffic in the last ten minutes or has some for the whole week; otherwise it is "no record". A total that misses a connection is used in the popups only if it is higher than the meter's own count. One question gets 15 seconds in all, and 2 seconds for a minute after one that ran out.
  - **Names:** the product name in the program file, or the Store app's name. Programs with the same name count as one app, and so does an older, deleted version of an app that keeps its versions in numbered folders. Traffic that Windows puts no name to is in the day's total but never in the lists.
  - **Connections:** all of them, local network included. Cable, Wi-Fi and mobile broadband count, also when the adapter has been unplugged since. Traffic through a VPN or virtual switch is counted for the app, but only once in the day's total.
  - **Left-out apps** (`LeftOut` in settings.xml, by name): Windows' record has no addresses, so traffic inside the home can't be told apart from internet traffic; what can be left out is an app. Days are read, compared and kept whole, and `DayUse.Without` takes the apps out only when showing them: from the totals, the lists, the free part, the chart and today's total in the popups. From the total goes only the app's share of it (`OfDown`, `OfUp`), not what it moved through a VPN. The live speeds and the top three by speed still show everything. The meter's own count can't leave anything out, so with a left-out app it is labelled "Today, all apps".
  - **Free hours** (off by default; `FreeOn`, `FreeFrom`, `FreeUntil` in settings.xml): the part of each day moved in those hours, for plans that don't count it. Asked from Windows as separate stretches ("23-7" is midnight to 7:00 and 23:00 to midnight of the same day) and kept with the day. In the chart it is the paler far end of each bar, so the data that counts starts at the line. Changing the hours asks again for all eight days, about 5 to 10 seconds; for days gone by the split follows Windows' hourly blocks.
  - Until the record has been read, where Windows keeps none, or when it has not answered for a quarter of an hour and the meter counted more, the popups fall back on the meter's own count for today (saved in settings.xml every 5 minutes).
- **The level meter** (classes `DayChart` and `DataWindow`): one scale for both directions in steps of 1, 2 or 5 (and zeros), five segments to a step, the last segment lit only as far as the amount reaches. The window is an ordinary one, not a dialog, so the meter stays usable beside it. On a screen too low for it, the segments get shorter first and then the whole window is drawn smaller, down to 100%.

## Settings

Where **settings.xml** is saved (`Meter.SettingsFile`):

- A portable copy saves it next to TaskbarNet.exe, or in `%APPDATA%\TaskbarNet` if its folder cannot be written.
- The installed copy saves it in `%APPDATA%\TaskbarNet`. While it runs as administrator it saves it in the install folder instead, one file per person (`settings-<account id>.xml`): a program with full rights must not write into a folder that other programs control, and two people on one PC must not share one file.
- A portable copy running as administrator saves nothing: its folder is one that other programs control.

Settings are read from the newest of these places that can be read, so both ways of running show the same settings. A damaged file never wins over a good older one; a damaged file in the place the copy saves to is kept as `settings.bad.xml`. Each save is forced onto the disk before it replaces the old file. The file has a `Version` field (2 since 1.3.1). New versions only add fields, so an older build can still open a newer file. The uninstaller keeps every settings file.

Unexpected errors are written to `errors.log` beside the settings file (at most five a day from one place, so one repeated error can't fill the file or hide another); the meter keeps running and never shows WinForms' own error window.

## Installed and portable

The same `TaskbarNet.exe` is in the installer and in the portable zip. Where it runs from decides how it behaves (class `Install`):

- **Installed** means two things are true at once: the app sits exactly where the installer recorded (`InstallLocation` under `HKLM\...\Uninstall\TaskbarNet`, which only administrators can write), and that place is inside Program Files.
- **Portable** is every other copy: one from the zip, one you built yourself, one somebody copied to the Desktop.

| | Installed | Portable |
|---|---|---|
| Start with Windows ▸ On | yes | yes |
| Show which apps use the network ▸ "Keep it this way each time I sign in" | yes (ticked to begin with) | no: it explains why and offers the installer |
| Updates | downloads the new version and offers "Restart to update" | says a new version exists and opens the download page |
| Settings | `%APPDATA%\TaskbarNet` (the install folder while running as administrator) | next to the app |

**Why the administrator start is for the installed copy only.** Since 1.3.0 it is set up in one step: "Show which apps use the network..." restarts the app as administrator with `--relaunch --keep-admin`, and the new copy (which has the rights) makes the startup task, but only when it is the installed copy and really runs as administrator (`Meter.MakeTaskOnStart`). "Start with Windows" offers only Off and On; On keeps the administrator start for an installed copy that runs as administrator. The scheduled task starts the app with full rights at every sign-in, which is what makes per-app network speed work from the moment you sign in. A program that starts with full rights must not be replaceable by other programs. Windows already guarantees that for Program Files: ordinary programs cannot change files there, and cannot swap the folder for another one either.

**One task per person.** Since 1.3.1 each person's task is named `TaskbarNet (account name)` (`Meter.TaskName`), so on a PC with two people neither replaces nor removes the other's. The task from before, named just `TaskbarNet`, is moved to the person's own name the next time the installed copy runs as administrator for them, or at the next install. The per-app network trace is per Windows session too. A meter started with another account's administrator rights (a password typed for someone else) says so and closes: it belongs to the person signed in.

**Programs are always started by their full path** (`%WINDIR%\System32\schtasks.exe`, `%WINDIR%\explorer.exe`, in the app and in the installer). Started by name only, Windows would look first in the starting program's own folder, which for an installer is Downloads or the update folder.

**The app never changes the permissions of any folder.** The only files it limits are its own (settings, data per app and errors.log, in its own folder), to their owner and administrators. Until 1.1.1 it protected whatever folder it was started from, which could have locked somebody's Downloads or Desktop. That code is gone, and Build.ps1 stops the build if such a call comes back.

**The installer** (`installer\TaskbarNet.nsi`):

- always installs to `Program Files\TaskbarNet`. There is no folder page and no "for me / all users" page, and a folder given on the command line is ignored;
- closes a running TaskbarNet first, with the app's own `--exit` (it never kills a program by name). It uses the new version's `--exit` before the installed one's: Windows can lift the meter into the Start menu's layer, which `EnumWindows` leaves out, and up to 1.3.2 `--exit` did not find it there (`Native.TopWindows` now looks in every layer);
- writes the new files beside the old ones first and swaps them at the end. If any step fails, it ends with code 2 and puts back the old version, its record in Windows and its meter; the next start then says once that the update didn't finish;
- records the install for Windows' "Installed apps" list, adds a Start menu shortcut and an uninstaller;
- runs `TaskbarNet.exe --installed` once: if Start with Windows was set up for a copy somewhere else, it now starts the installed copy, and that copy's settings come along if the installed copy has none;
- ends with a ticked "Open TaskbarNet". The app is started (`--launch`) as the person whose taskbar it is, never with the installer's administrator rights, also when another account gave those rights.

**How the installer looks.** The first and the last page are a light Windows page. Across the top is a close-up of a dark taskbar with the meter on it (sample readings), with a thin ice-blue line under it; below are the icon and name, a heading and two sentences. The "Installing" and "Remove" pages have a graphite strip across the top. The main button uses Windows' own dark button style. The pictures are drawn by the app once per Windows scaling (100% to 250%) and the installer unpacks the one for the screen; places and sizes are in dialog units, so the layout grows with the text scaling. The page's labels are made solid on purpose: NSIS makes its own labels see-through, and a picture of the window (`tests\Installer-Pictures.ps1`) can miss those.

**The uninstaller** closes the app, removes it, the shortcut, both kinds of Start with Windows entry and any downloaded update. It keeps every settings file, in `%APPDATA%\TaskbarNet` and in the install folder (the folder then stays, holding only those). The record of data used by apps is not a setting and is removed: from the install folder for everyone, and from `%APPDATA%` for the Windows account that runs the uninstaller. Windows does not let it find the files of other accounts (also the user's own, when someone else's administrator password was typed), so those stay. It only ever acts on the folder in Program Files that the installer recorded; a copy of it started from somewhere else does nothing.

**Things that run with administrator rights stay out of folders that other programs control.** The startup task's description is written into the install folder (not the temp folder) before Windows reads it; an administrator-run meter saves its settings and its downloaded update in the install folder; and the uninstaller removes a downloaded update from the user's folder by file name only, never a whole folder tree.

## Updates

The app asks `api.github.com` for the latest release of this repository 20 seconds after it starts, once a day, and when **Check for updates** is pressed in About. The release tag is the version.

When a newer version exists:

- The **installed** copy downloads `TaskbarNet-Setup.exe` of that release in the background and About shows the percentage. What runs must be exactly what GitHub sent, so (`Updates.GetSetup`): the bytes are fingerprinted (SHA-256) as they arrive; from the first byte on, the file always has one of the app's handles on it, so it cannot be deleted or replaced; the handle that is kept refuses to open while any other program can write to the file; the kept file is fingerprinted again and compared; and its own details must say "TaskbarNet" and exactly the announced version. Only then About offers **Restart to update**. That runs the installer without its windows (`/S /update`), from the place Windows itself reports for the kept file; the installer closes the meter, replaces it and starts it again, and the new version shows "What's new" once.
- A **portable** copy shows **Get the update**, which opens the release page. About says that this copy does not update itself.

Windows asks for permission when the installer starts, as it does for any installer. A meter that already runs as administrator starts it without that question; in that case the download is kept inside the install folder, where only administrators can write.

Downloads are accepted from GitHub's own servers over an encrypted connection only (`github.com` and `*.githubusercontent.com`). Nothing else is sent or fetched.

### What's new

Both What's new windows list **every version after the one the user has**, newest first, each under its own heading (`Changelog.Since`, `Say.WhatsNew`). Versions that never had a release of their own are in it too. A version with nothing but "General performance and stability improvements." gets no heading; that line shows once, at the very end. A single version shows without a heading, as the window's title names it.

- **After an update** it comes from the `CHANGELOG.md` inside the app. `settings.xml` keeps `LastVersion` (the version that ran last); when a newer one starts, that becomes `NewsFrom`, the window shows once, and "See what's new" in About opens the same list again. Nothing shows on a fresh install, over the first-run tour, or after going back to an older version. Settings without a readable version come from before 1.2.0, so their list starts after 1.1.1.
- **Before an update** it comes from the new version's own `CHANGELOG.md`, read at its release tag from `raw.githubusercontent.com` as soon as a newer version is found (`Updates.ReadNews`). It is read once per version, in at most 20 seconds and at most a million characters. When it cannot be read, or does not name the new version, the release text stands in and shows the newest version only; the next check tries again. With neither, the link opens the release page.

The list scrolls when it would make the window taller than 420 px of text or than the screen: by mouse wheel, arrow keys, Page Up, Page Down, Home, End, or the scroll bar (`DialogNews`).

**For a release** this means: the tag is `vX.Y.Z`, `CHANGELOG.md` at that tag has a heading for exactly that version, and the two files are attached under exactly these names, without a version number in them: `TaskbarNet-Setup.exe` and `TaskbarNet-Portable.zip`. The app works out the installer's address from the tag, and the README can link to `releases/latest/download/TaskbarNet-Setup.exe`.

Links open through `explorer.exe`, so the browser never inherits administrator rights from the meter.

## Trying an install without touching the real one

`Build.ps1 -TestId -OutDir <folder>` makes a test build of the app and the installer with their own identity, "TaskbarNetTest": their own single-copy lock, startup entries, settings folder and install record. The test installer needs no administrator rights and installs only into the folder given with `/D=`. So a real install, update and uninstall can be run beside a real TaskbarNet without closing or changing it.

A test build also reads a few switches from `HKCU\Software\TaskbarNetTest`. They do not exist in a normal build:

| Value | What it does |
|-------|--------------|
| `Quiet` = `0` | Shows the test meter. Without it a test build never puts anything on screen: the meter draws nothing, lets the mouse through, shows no icon by the clock and no dialogs. |
| `Root` | A folder that counts as protected, standing in for Program Files. |
| `Feed` | A local address used in place of GitHub. It must serve `latest.json` and `TaskbarNet-Setup.exe`, and `CHANGELOG.md` for the full list of changes. |
| `AutoUpdate` = `1` | Presses "Restart to update" by itself when the download is ready (it does what the button in About does). |
| `Log` | A file that records what the app did. |

A test build also has switches for looking at the "Data used by apps" window and at What's new:

| Switch | What it does |
|--------|--------------|
| `--data-window real` or `--data-window sample` (add `light` for the light look, `free` for free hours from 11 pm to 7 am) | Opens only that window, full size but **behind every other window and without taking the keyboard**, so it can be looked at and tried while someone works on the PC. Closing it ends the program. |
| `--data-pictures <folder> <scale>` | Saves a picture of each of its states (full, long names, empty, unreadable or incomplete day, low screen...) in dark and light, with made-up data and no window. |
| `--news-window <version>` (add `light` for the light look) | Opens What's new as after an update from that version, **behind every other window and without taking the keyboard**. For a long list: `--news-window 1.0.0`. |
| `--news-pictures <folder> <scale>` | Saves a picture of each of its states (one version, fixes only, two versions, a long list at its top, middle and end, a low screen) in dark and light, with no window. |

And one that really does it: `--restart-explorer <file.txt>` restarts Explorer through the app's own code and writes the steps, the times and the number of folder windows before and after. Folder windows close and a file copy stops, so ask the person at the PC first.

Never publish a test build.
