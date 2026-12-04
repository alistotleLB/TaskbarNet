# Developing TaskbarNet

This page is for people who want to build TaskbarNet or change it. If you only want to use it, the [README](../README.md) is all you need.

## What it is made of

- **TaskbarNet.cs** is the whole app: one C# file, WinForms for the windows and WPF for drawing the meter's text.
- **Build.ps1** compiles it with the .NET Framework compiler that ships with Windows (`csc.exe`, C# 5). There are no packages to download and nothing to install.
- **app.manifest** holds the version for Windows and the per-screen scaling setting.
- **TaskbarNet.ico** is made by the build. The icon is drawn in code (class `AppIcon`); never edit the file by hand.
- **CHANGELOG.md** is built into the app and is what the "What's new" window shows.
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

The self-test opens no window you can see and takes a few seconds. Exit code `0` means every check passed; any other number names the check that failed (search the source for `return <number>` in the self-test). It also saves a picture of the meter to the path you give it. Code `20` is the installed-or-portable rule, code `21` is downloading an update and "Restart to update". Added in 1.3.0: `22` starting a second copy, `23` the menu (Windows 11 size at each scaling, the keyboard), `24` the hover highlight, `25` the first-run tour, `26` the one-step network window and its tick box, `30` an error inside the test itself (written to `<picture>.error.txt`; the test never opens WinForms' error window). Added in 1.3.2: `28` pointing at a number opens the top-3 popup above every window; `23` also covers a left click opening the menu. The self-test meter and tray icon are invisible and click-through, and the test scripts run at low priority and fail if any test window comes to the front.

Build.ps1 also guards two rules and stops the build if either is broken:

1. No Windows message box. Every message is the app's own dialog (`AppDialog`).
2. No call that changes the permissions or the owner of a file or folder. The app must never do that (see [Installed and portable](#installed-and-portable)).

And it does two more things besides compiling:

1. It asks the fresh build for its icon (`--make-icon`). If the drawing changed, it saves the new `TaskbarNet.ico` and compiles once more.
2. It puts `CHANGELOG.md` inside the app.

If you downloaded the source as a ZIP, Windows may ask before it runs the `.bat` file, because it came from the internet. That is expected.

## Command-line switches

| Switch | What it does |
|--------|--------------|
| `--self-test <picture.png>` | Runs every built-in check and renders a preview. No visible window. |
| `--probe <file.txt>` | Records twelve one-second network samples, then exits. |
| `--vram-probe <file.txt>` | Writes the graphics memory of every card in the PC, read through the meter's own code. |
| `--update-probe <file.txt>` | Runs one real update check (goes online to api.github.com) and writes what the app would show. |
| `--make-icon <file.ico>` | Writes the icon file. Used by Build.ps1. |
| `--make-installer-art <folder>` | Writes the installer's pictures. Used by Build.ps1. |
| `--installed` | Run once by the installer after it has copied the app (see [Installed and portable](#installed-and-portable)). No window. |
| `--remove-tasks` | Run by the uninstaller: removes every person's sign-in task that starts this copy. No window. |
| `--exit` | Asks the running meter to close. The installer and the uninstaller use it. |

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

Where **settings.xml** is saved (`Meter.SettingsFile`):

- A portable copy saves it next to TaskbarNet.exe, or in `%APPDATA%\TaskbarNet` if its folder cannot be written.
- The installed copy saves it in `%APPDATA%\TaskbarNet`. While it runs as administrator it saves it in the install folder instead, one file per person (`settings-<account id>.xml`): a program with full rights must not write into a folder that other programs control, and two people on one PC must not share one file.
- A portable copy running as administrator saves nothing: its folder is one that other programs control.

Settings are read from the newest of these places that can be read, so both ways of running show the same settings. A damaged file never wins over a good older one; a damaged file in the place the copy saves to is kept as `settings.bad.xml`. Each save is forced onto the disk before it replaces the old file. The file has a `Version` field (2 since 1.3.1). New versions only add fields, so an older build can still open a newer file. The uninstaller keeps every settings file.

Unexpected errors are written to `errors.log` beside the settings file (at most 20 per run); the meter keeps running and never shows WinForms' own error window.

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

**The app never changes the permissions of any folder.** Until 1.1.1 it protected whatever folder it was started from, which could have locked somebody's Downloads or Desktop. That code is gone, and Build.ps1 stops the build if such a call comes back.

**The installer** (`installer\TaskbarNet.nsi`):

- always installs to `Program Files\TaskbarNet`. There is no folder page and no "for me / all users" page, and a folder given on the command line is ignored;
- closes a running TaskbarNet first, with the app's own `--exit` (it never kills a program by name);
- records the install for Windows' "Installed apps" list, adds a Start menu shortcut and an uninstaller;
- runs `TaskbarNet.exe --installed` once: if Start with Windows was set up for a copy somewhere else, it now starts the installed copy, and that copy's settings come along if the installed copy has none;
- ends with a ticked "Open TaskbarNet". The app is started as the person using the PC, never with the installer's administrator rights.

**How the installer looks.** The first and the last page are a light Windows page. Across the top is a close-up of a dark taskbar with the meter on it (sample readings), with a thin ice-blue line under it; below are the icon and name, a heading and two sentences. The "Installing" and "Remove" pages have a graphite strip across the top. The main button uses Windows' own dark button style. The pictures are drawn by the app once per Windows scaling (100% to 250%) and the installer unpacks the one for the screen; places and sizes are in dialog units, so the layout grows with the text scaling. The page's labels are made solid on purpose: NSIS makes its own labels see-through, and a picture of the window (`tests\Installer-Pictures.ps1`) can miss those.

**The uninstaller** closes the app, removes it, the shortcut, both kinds of Start with Windows entry and any downloaded update. It keeps every settings file, in `%APPDATA%\TaskbarNet` and in the install folder (the folder then stays, holding only those). It only ever acts on the folder in Program Files that the installer recorded; a copy of it started from somewhere else does nothing.

**Things that run with administrator rights stay out of folders that other programs control.** The startup task's description is written into the install folder (not the temp folder) before Windows reads it; an administrator-run meter saves its settings and its downloaded update in the install folder; and the uninstaller removes a downloaded update from the user's folder by file name only, never a whole folder tree.

## Updates

The app asks `api.github.com` for the latest release of this repository 20 seconds after it starts, once a day, and when **Check for updates** is pressed in About. The release tag is the version; the release text is what "See what's new" shows before updating.

When a newer version exists:

- The **installed** copy downloads `TaskbarNet-Setup.exe` of that release in the background and About shows the percentage. What runs must be exactly what GitHub sent, so (`Updates.GetSetup`): the bytes are fingerprinted (SHA-256) as they arrive; from the first byte on, the file always has one of the app's handles on it, so it cannot be deleted or replaced; the handle that is kept refuses to open while any other program can write to the file; the kept file is fingerprinted again and compared; and its own details must say "TaskbarNet" and exactly the announced version. Only then About offers **Restart to update**. That runs the installer without its windows (`/S /update`), from the place Windows itself reports for the kept file; the installer closes the meter, replaces it and starts it again, and the new version shows "What's new" once.
- A **portable** copy shows **Get the update**, which opens the release page. About says that this copy does not update itself.

Windows asks for permission when the installer starts, as it does for any installer. A meter that already runs as administrator starts it without that question; in that case the download is kept inside the install folder, where only administrators can write.

Downloads are accepted from GitHub's own servers over an encrypted connection only (`github.com` and `*.githubusercontent.com`). Nothing else is sent or fetched.

**For a release** this means: the tag is `vX.Y.Z`, and the two files are attached under exactly these names, without a version number in them: `TaskbarNet-Setup.exe` and `TaskbarNet-Portable.zip`. The app works out the installer's address from the tag, and the README can link to `releases/latest/download/TaskbarNet-Setup.exe`.

Links open through `explorer.exe`, so the browser never inherits administrator rights from the meter.

## Trying an install without touching the real one

`Build.ps1 -TestId -OutDir <folder>` makes a test build of the app and the installer with their own identity, "TaskbarNetTest": their own single-copy lock, startup entries, settings folder and install record. The test installer needs no administrator rights and installs only into the folder given with `/D=`. So a real install, update and uninstall can be run beside a real TaskbarNet without closing or changing it.

A test build also reads a few switches from `HKCU\Software\TaskbarNetTest`. They do not exist in a normal build:

| Value | What it does |
|-------|--------------|
| `Quiet` = `0` | Shows the test meter. Without it a test build never puts anything on screen: the meter draws nothing, lets the mouse through, shows no icon by the clock and no dialogs. |
| `Root` | A folder that counts as protected, standing in for Program Files. |
| `Feed` | A local address used in place of GitHub. It must serve `latest.json` and `TaskbarNet-Setup.exe`. |
| `AutoUpdate` = `1` | Presses "Restart to update" by itself when the download is ready. |
| `Log` | A file that records what the app did. |

Never publish a test build.
