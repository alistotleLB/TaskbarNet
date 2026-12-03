# Developing TaskbarNet

This page is for people who want to build TaskbarNet or change it. If you only want to use it, the [README](../README.md) is all you need.

## What it is made of

- **TaskbarNet.cs** is the whole app: one C# file, WinForms for the windows and WPF for drawing the meter's text.
- **Build.ps1** compiles it with the .NET Framework compiler that ships with Windows (`csc.exe`, C# 5). There are no packages to download and nothing to install.
- **app.manifest** holds the version for Windows and the per-screen scaling setting.
- **TaskbarNet.ico** is made by the build. The icon is drawn in code (class `AppIcon`); never edit the file by hand.
- **CHANGELOG.md** is built into the app and is what the "What's new" window shows.

Because the compiler is C# 5, the source cannot use `$"..."`, `?.`, `out var` or `=>` members.

## Build and test

Double-click **Build-and-Test.bat**, or run:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\Build.ps1
```

```powershell
Start-Process .\TaskbarNet.exe -ArgumentList '--self-test', "$PWD\preview.png" -Wait -PassThru | ForEach-Object ExitCode
```

The self-test opens no window you can see and takes a few seconds. Exit code `0` means every check passed; any other number names the check that failed (search the source for `return <number>` in the self-test). It also saves a picture of the meter to the path you give it.

Build.ps1 does three things besides compiling:

1. It stops if the source contains a Windows message box call. Every message is the app's own dialog (`AppDialog`).
2. It asks the fresh build for its icon (`--make-icon`). If the drawing changed, it saves the new `TaskbarNet.ico` and compiles once more.
3. It puts `CHANGELOG.md` inside the app.

If you downloaded the source as a ZIP, Windows may ask before it runs the `.bat` file, because it came from the internet. That is expected.

## Command-line switches

| Switch | What it does |
|--------|--------------|
| `--self-test <picture.png>` | Runs every built-in check and renders a preview. No visible window. |
| `--probe <file.txt>` | Records twelve one-second network samples, then exits. |
| `--vram-probe <file.txt>` | Writes the graphics memory of every card in the PC, read through the meter's own code. |
| `--update-probe <file.txt>` | Runs one real update check (goes online to api.github.com) and writes what the app would show. |
| `--make-icon <file.ico>` | Writes the icon file. Used by Build.ps1. |
| `--exit` | Asks the running meter to close. |

Output paths must be writable.

## Version number

The version lives in two places that must match: `Program.Version` in TaskbarNet.cs and `assemblyIdentity` in app.manifest. It is MAJOR.MINOR.PATCH: fixes raise PATCH, features raise MINOR. Add a `CHANGELOG.md` entry with every version, written for the people who use the app.

## How it fits on the taskbar

TaskbarNet is a standalone **overlay** window, not an Explorer deskband: Windows 11 removed deskbands.

- It reads the taskbar's layout through UI Automation every 2.5 seconds, and at once after shell changes such as a window opening, closing or taking focus. It then fits itself into an empty gap, with a small safety margin around the buttons. The whole notification area is kept free.
- If no gap fits, or Explorer's layout cannot be read, it hides. The icon by the clock stays, and its tooltip says why.
- The window is owned by the taskbar (`Shell_TrayWnd`) and uses the always-on-top window style. It never takes the keyboard.
- With **Display ▸ Show on every screen's taskbar**, each extra screen gets its own copy with its own drag position.
- It hides while a full-screen app is in front on that screen, and while the taskbar itself is hidden.
- Side (vertical) taskbars are not supported.

Auto-hide taskbars, full-screen transitions and display changes depend on Explorer's window geometry. These paths are written but have not all been tried by hand.

## Where the numbers come from

- **Upload and download:** the byte counters of the chosen network connection, sampled once per update. 1 MB is 1,000,000 bytes. The first sample is zero while a baseline is collected. Local network traffic is included.
- **Automatic connection:** one connected physical Ethernet or Wi-Fi adapter that has a gateway, Ethernet first. This is a rule of thumb, not a routing-table lookup. With a VPN, or with both connected, pick the connection yourself in the menu. Virtual adapters are left out of "All connections added together" but can be picked by name.
- **CPU:** the share of processor time spent working, across all logical processors.
- **GPU:** the busiest engine on the main graphics card, as Task Manager counts it. The main card is the one with the most memory of its own.
- **RAM:** the used share of physical memory.
- **VRAM:** NVIDIA cards are read through the NVIDIA driver (NVML). Other cards, and NVIDIA when the driver does not answer, are read through Windows' "GPU Adapter Memory" counters, the same figures Task Manager shows. A card with less than 1 GB of its own memory is treated as built-in graphics: it shows shared memory in use out of what Windows lets it borrow, and the popup says "shared".
- **Top three apps:** processes with the same name are added together. RAM is private working set. Per-app network speed comes from Windows event tracing (ETW), which needs administrator rights; it runs only while the popup is in use and stops after 30 idle seconds. Loopback traffic is left out.
- **Today's data:** counted on the measured connection while the meter runs, saved every 5 minutes and on exit, and reset each day.

## Settings

Preferences are saved in **settings.xml** next to TaskbarNet.exe. If that folder cannot be written, they go to `%APPDATA%\TaskbarNet\settings.xml` instead. New versions only add fields, so an older build can still open a newer file.

## Start with Windows and the folder lock

- **Start with Windows ▸ On** adds an entry to the current user's Windows startup list. No administrator rights are needed.
- **Start with Windows ▸ As administrator** creates a scheduled task that starts the app with full rights at every sign-in. That is what makes per-app network speed work from the moment you sign in.

A program that starts with full rights must not be replaceable by other programs. So when the administrator option is on, the app **protects the folder it sits in**: administrators and Windows keep full control, everyone else can only read and run it.

**Be careful with this while developing.** The lock applies to whatever folder TaskbarNet.exe is in. Do not turn the administrator option on for a copy that sits in your source folder, Downloads, Documents or the Desktop. Put the app in a folder of its own first. An installer that always uses the app's own folder is planned for version 1.2.0.

**Install.bat** does that for you: it copies the build into `C:\Portable Program Files\TaskbarNet` (change `-Destination` in Install.ps1 for another place), protects that folder and restarts the meter. It asks for administrator permission once and writes what it did to `install.log`.

## Updates

The app asks `api.github.com` for the latest release of this repository 20 seconds after it starts, once a day, and when **Check for updates** is pressed in About. The release tag is the version; the release text is what "See what's new" shows before updating. Nothing else is sent or fetched.

Links open through `explorer.exe`, so the browser never inherits administrator rights from the meter.
