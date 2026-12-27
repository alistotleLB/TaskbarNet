# Tests

Everything here runs without putting a window in front of you. To look at the real "Data used by apps" window, a test build opens it full size behind all other windows (`--data-window`; `--news-window` does the same for What's new; see [docs/DEVELOPING.md](../docs/DEVELOPING.md)). In the scripts below nothing is shown, nothing takes the keyboard, and every script watches the foreground window about every 5 ms and reports any test window that got in front. Work files go to `%TEMP%\TaskbarNet-tests`, never into the source folder.

Run them from PowerShell, for example:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\tests\Build-And-SelfTest.ps1 -Runs 3
```

While working, run only what a change affects: `Build-And-SelfTest.ps1 -NoPackage` after any change, `Checks-Can-Fail.ps1 -Code <n>` for a self-test check you added or changed, and `Install-Update-Uninstall.ps1` when the installer, updating or What's new changed. Run all of them once at the end.

| Script | What it does | Takes about |
|--------|--------------|-------------|
| `Build-And-SelfTest.ps1` | Builds the app, the installer and the portable zip into the work folder and runs the app's self-test (`-Runs N` for several runs, `-NoPackage` for the app only). Ends with 1 if the self-test does not pass, a test window comes to the front, the installer is missing, a test build or another version, or the app finds no graphics card on a PC that has one. | 10 s |
| `Install-Update-Uninstall.ps1` | The real thing with a test build: installs an older version silently, starts it, lets it find, download and install the current version by itself, checks that What's new lists every version in between before and after, runs the portable copy, blocks an update to see that the old version and its meter come back, then uninstalls. A small local web server stands in for GitHub. At the end it proves that a real TaskbarNet on the PC was not touched. | 90 s |
| `Checks-Can-Fail.ps1` | Proves the self-test can fail: each case is a copy of the source with one planted mistake, which must end with its own code (or stop the build). `-Part 1 -Of 4` runs a quarter of the cases, so four can run side by side; `-Code 31` runs one check's cases, `-Name 'idle is shown'` those whose name starts that way (several: separated by commas, from a PowerShell window). All the scripts here can run at the same time: the self-tests take turns for the part that needs the one real taskbar, and the install test and the installer's pictures take turns for the one test identity. | 3 to 4 min, or 100 s in six parts with the other scripts beside it |
| `Installer-Pictures.ps1` | Saves a picture of every page of the installer and the uninstaller. They run on a separate, unseen Windows desktop and are clicked through with messages. Needs a **test** installer (`Build.ps1 -TestId`). | 10 s |
| `Foreground.ps1` | The foreground watcher the others share. |  |
| `Work-Folder.ps1` | Shared by the others: a folder named with `-Work`, `-Out` or `-Target` is only emptied when it is new, empty, or marked as one the tests made. |  |

The install test uses a **test build** (`Build.ps1 -TestId`): it has its own name for everything Windows knows the app by, installs without administrator rights into the work folder, and shows nothing on screen. See "Trying an install without touching the real one" in [docs/DEVELOPING.md](../docs/DEVELOPING.md).

What these tests cannot cover: the real installer asks Windows for administrator permission, and that question always comes to the front. Installing into Program Files, taking over a real "start as administrator" task and starting the app through Explorer afterwards have to be tried by hand.
