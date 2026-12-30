<p align="center">
  <img src="docs/images/icon.png" width="110" alt="TaskbarNet icon: two rows of small lights on a dark tile">
</p>

<h1 align="center">TaskbarNet</h1>

<p align="center"><b>See how your PC is doing, right on the taskbar.</b></p>

<p align="center">
  A tiny meter for Windows 11 that sits next to the clock and shows your internet speed<br>
  and how busy your processor, graphics card and memory are. Free. No tracking.
</p>

<p align="center">
  <a href="LICENSE"><img alt="MIT license" src="https://img.shields.io/badge/license-MIT-9FD8FF"></a>
  <img alt="Runs on Windows 11" src="https://img.shields.io/badge/runs%20on-Windows%2011-444">
  <a href="https://github.com/alistotleLB/TaskbarNet/releases/latest"><img alt="Latest version" src="https://img.shields.io/github/v/release/alistotleLB/TaskbarNet?label=version&color=FF5A4D"></a>
</p>

<p align="center">
  <a href="https://github.com/alistotleLB/TaskbarNet/releases/latest/download/TaskbarNet-Setup.exe"><img alt="Download TaskbarNet for Windows 11" src="https://img.shields.io/badge/Download-TaskbarNet%20for%20Windows%2011-FF5A4D?style=for-the-badge&logo=windows11&logoColor=white" height="44"></a>
</p>

<p align="center">
  <a href="#how-to-install-it">How to install it</a> ·
  <a href="#how-to-use-it">How to use it</a> ·
  <a href="#questions">Questions</a>
</p>

### How to install it

1. **Click the big Download button** above. Your browser saves a file called **TaskbarNet-Setup.exe**.
2. **Open that file** (it is usually in your **Downloads** folder). If Windows says **"Windows protected your PC"**, choose **More info**, then **Run anyway**. Windows shows this for apps it doesn't know yet.
3. **When Windows asks "Do you want to allow this app to make changes?", choose Yes.** Then choose **Next**, and at the end leave **Open TaskbarNet** ticked and choose **Finish**.
4. **Look next to the clock.** The meter is now on your taskbar, and it keeps itself up to date.

<p align="center">
  <img src="docs/images/taskbar.png" alt="The right-hand end of a Windows 11 taskbar. Next to the clock, TaskbarNet shows upload 0.00 and download 0.01, CPU 2%, GPU 4%, RAM 34% and VRAM 15%">
  <br><sub>TaskbarNet running on a real taskbar (shown at double size).</sub>
</p>

## Download

| File | What it is |
|------|------------|
| [**TaskbarNet-Setup.exe**](https://github.com/alistotleLB/TaskbarNet/releases/latest/download/TaskbarNet-Setup.exe) | **The installer. Best for most people.** Installs TaskbarNet and keeps it up to date. |
| [**TaskbarNet-Portable.zip**](https://github.com/alistotleLB/TaskbarNet/releases/latest/download/TaskbarNet-Portable.zip) | No installer. Right-click the zip, choose **Extract All**, then double-click **TaskbarNet.exe**. It tells you when there is a new version but doesn't update itself. |

TaskbarNet isn't signed yet, so Windows may say **"Windows protected your PC"**. Choose **More info**, then **Run anyway**.

Older versions and the list of changes are on the [Releases page](https://github.com/alistotleLB/TaskbarNet/releases).

## Why TaskbarNet

When your PC feels slow, or a download crawls, you want to know why, now. Task Manager can tell you, but you have to open it, find the right tab, and keep it on screen.

TaskbarNet puts the six numbers that answer most of those questions where you can always see them: next to the clock. Point at a number and it names the three apps responsible. That is all it does, and it stays out of your way while doing it.

## How to use it

1. **Start TaskbarNet.** Two rows of numbers appear in the empty part of the taskbar, next to the clock. The first time, a short tour shows you around.
2. **Read the numbers.** Top row: upload speed, CPU, RAM. Bottom row: download speed, GPU, VRAM. A number turns amber when it is high (80% or more) and red when it is very high (92% or more).
3. **Point at a number** for a moment. A small popup shows the three apps using the most of it.
4. **Drag the meter** left or right to move it. It will not cover your taskbar buttons.
5. **Right-click the meter** for the menu: what to show, the text colour, starting with Windows, and About.
6. **Click the upload or download number** to see how much data your apps used, today and over the past week. Click anywhere else to close that window.
7. **Click CPU, GPU, RAM, VRAM or a disk** to open Task Manager on that page. Windows only lets TaskbarNet choose the page when it has the same rights as Task Manager; if not, Task Manager still opens and a short note tells you which page to pick.

Can't find it? Look for the small TaskbarNet icon by the clock (it may be under the **^** arrow). Point at it to see the numbers, or to read why the meter is hidden.

## What you can do

**See who is using what.** Point at CPU, GPU, RAM or VRAM to see the top three apps. Apps with many parts are added together, so a browser shows as one line, like `chrome ×18`.

<p align="center">
  <img src="docs/images/popups.png" alt="Six popups. CPU 42% at 65 °C: Resolve 31.2%, chrome 6.4%, obs64 3.1%. GPU 93% on an RTX 5080 Laptop GPU at 71 °C. RAM 48%, 30.6 GB of 63.7 GB. VRAM 34%, 5.4 GB of 15.9 GB. Download 12.48 MB/s: chrome 11.90 MB/s, OneDrive 0.41, svchost 0.12, over Wi-Fi, and today's total of 3.8 GB down, 410 MB up. Disk C: 42% busy, reading 12.3 MB/s, writing 0.4 MB/s: Resolve 8.1 MB/s, chrome 2.9, MsMpEng 1.2">
  <br><sub>The popups you get when you point at a number.</sub>
</p>

- **Find the app eating your internet.** Point at upload or download to see the top three apps by speed. Windows only shares this with administrators, so right-click the meter and choose **Show which apps use the network...** once. Tick the box to keep it that way every time you sign in.
- **See which apps used the most data.** Click the upload or download number, or choose **Data used by apps...** in the menu. It shows the three apps that downloaded the most and the three that uploaded the most, and how much each used: today since midnight, and each of the seven days before. This needs no administrator rights.
- **Keep free data apart.** Some internet plans don't count data at certain hours, for example from 11 pm to 7 am. Choose **Set free hours...** in that window, and data from those hours shows in a paler colour with its own total.
- **See today's data.** The upload and download popups also show how much you have downloaded and uploaded today.
- **Check the heat.** Point at GPU to see the card's name and, on NVIDIA cards, how hot it is. Point at CPU to see how hot the processor is, if your PC reports it.
- **Watch your disks.** Right-click the meter, choose **Display**, then **Show disk activity**, and tick one or two disks. The meter shows how busy each one is. Point at it to see how fast it reads and writes.
- **See how much power your PC's main parts use.** Choose **Display**, then **Show power use**. The watts appear behind CPU and GPU.
- **Cool an MSI laptop with one click.** On the MSI Vector 16 HX AI, a fan sits at the end of the meter. Click it to turn on Cooler Boost, which runs the fans at full speed. Click it again to stop. See [the picture below](#cooler-boost-on-an-msi-laptop).
- **Works with any graphics card.** VRAM (graphics memory) shows on NVIDIA, Intel and AMD. AMD is experimental: it has not been tried on a real AMD card yet, and the popup says so.
- **Fits your taskbar.** The text turns light or dark to match your taskbar, and the meter shows on every screen's taskbar if you have more than one.
- **Show only what you want.** Turn each group of numbers on or off, and pick how often the numbers update (every 0.5, 1 or 2 seconds).
- **Start it with Windows,** so it is always there.
- **Fix a misbehaving taskbar.** Right-click the meter and choose **Restart Explorer**. It restarts the taskbar and the desktop, so you don't have to restart the PC. It asks first, because open folder windows can close.
- **Stay up to date.** **About TaskbarNet...** shows which version you have, checks for a newer one, and shows what's new. It can also show the tour again.

<p align="center">
  <img src="docs/images/data.png" width="520" alt="The window Data used by apps: a level meter with one column per day and a numbered scale in GB, downloads above the line and uploads below it. Under it, today: 6.8 GB down, 2.1 GB up. Downloaded most: Google Chrome 3.9 GB, Steam 1.6 GB, OneDrive 640 MB. Uploaded most: OneDrive 1.4 GB, Google Chrome 310 MB, Zoom 180 MB">
  <br><sub>Your week at a glance. Click a day to see which apps used the data.</sub>
</p>

### Cooler Boost on an MSI laptop

<p align="center">
  <img src="docs/images/cooler-boost.png" width="480" alt="The meter twice. Above, the fan at the right end is grey: Cooler Boost is off. Below, the fan is lit in a coloured tile, and a popup says: Cooler Boost, On. The fans run at full speed. Click to turn it off">
  <br><sub>Above: off. Below: on, with the popup you get when you point at the fan.</sub>
</p>

- The fan lights up while Cooler Boost is on, also when you turned it on in MSI Center.
- It needs administrator rights. If TaskbarNet doesn't have them yet, a click on the fan offers to restart it with them.
- **It only appears on the MSI Vector 16 HX AI (A2XW) for now,** because that is the only laptop it has been tried on. On every other PC there is no fan button.
- Don't want it? Right-click the meter, choose **Display**, and untick **Show the Cooler Boost button**.

### Screenshots

<table>
  <tr>
    <td width="50%" align="center"><img src="docs/images/meter-dark.png" alt="The meter on a dark taskbar: upload 0.00, download 0.01, CPU 42%, GPU 93% in red, RAM 48%, VRAM 34%"><br><sub><b>Dark taskbar.</b> GPU is red because it is very busy.</sub></td>
    <td width="50%" align="center"><img src="docs/images/meter-light.png" alt="The same meter with dark text on a light taskbar"><br><sub><b>Light taskbar.</b> The text follows your Windows colours.</sub></td>
  </tr>
  <tr>
    <td colspan="2" align="center"><img src="docs/images/meter-more.png" alt="The meter with power use and two disks turned on: CPU 42% and 35 W, GPU 93% and 128 W, disk C: 6%, disk D: 0%"><br><sub><b>With power use and two disks turned on.</b> Both are off until you tick them.</sub></td>
  </tr>
  <tr>
    <td width="50%" align="center"><img src="docs/images/menu.png" alt="The right-click menu: Network connection, Display, Position, Data used by apps, Restart Explorer, Start with Windows, Show which apps use the network, About TaskbarNet, Exit. Beside it, the Display list with its tick boxes"><br><sub><b>Right-click menu.</b> Everything you can change, in plain words.</sub></td>
    <td width="50%" align="center"><img src="docs/images/about.png" alt="The About window: the icon, TaskbarNet, the version, Created by Ali Chehade Farhat, the line You have the latest version, a Check for updates button, and links to what's new and the tour"><br><sub><b>About.</b> Your version, updates, what's new and the tour.</sub></td>
  </tr>
  <tr>
    <td width="50%" align="center"><img src="docs/images/tour.png" alt="A small card above the taskbar: Point at any number to see the top three apps using it. Skip tour, five step dots, Back and Next"><br><sub><b>First-run tour.</b> A few short steps the first time you start it.</sub></td>
    <td width="50%" align="center"><img src="docs/images/network.png" alt="The window Show which apps use the network, with a ticked box Keep it this way each time I sign in, and the buttons Restart as administrator and Cancel"><br><sub><b>Network apps in one step.</b> One window, one permission question.</sub></td>
  </tr>
</table>

## What you need

- **Windows 11.** It has not been tested on Windows 10.
- **The normal Windows 11 taskbar along the bottom of the screen.** Taskbars on the side are not supported.
- Nothing else. TaskbarNet is one small file and installs no extra software.

## Your privacy

TaskbarNet reads the numbers from Windows on your own PC and shows them. It collects nothing and sends nothing. To show your week, it keeps a small file on your own PC with how much data each app used on each of the last seven days; older days are deleted as new ones come in. Uninstalling removes it. Two files can stay behind for longer: if you stop running TaskbarNet as administrator, the file from that time stays until you uninstall; and on a shared PC, the files of other Windows accounts stay after you uninstall.

The only time it goes online is to ask GitHub whether a newer version exists: shortly after it starts, once a day, and when you press **Check for updates**. If there is one, it also reads from GitHub what's new in it, and the installed version downloads it, so that you can update with one click.

## Questions

**Is it free?**
Yes. It is free and open source, under the MIT license.

**What do the numbers mean?**
- **↑ and ↓** are upload and download speed, in megabytes per second (MB/s). A 100 Mbps internet line downloads at up to about 12.5 MB/s.
- **CPU** is how busy the processor is. **GPU** is how busy the graphics card is.
- **RAM** is how much of the PC's memory is in use. **VRAM** is how much of the graphics card's own memory is in use.
- **C:** or another drive letter (if you turned disks on) is how much of the time that disk is busy.
- **W** (if you turned power use on) is watts: how much power the processor or the graphics card uses right now.

**Is this an internet speed test?**
No. It shows how fast data is moving right now, not the fastest your line can go. If nothing is downloading, the number is close to zero.

**Why does a number show a dash (—)?**
The meter has just started and is still measuring, or Windows gave no figure for that part. Point at it and the popup says which.

**An app shows far more data than I expected. Why?**
**Data used by apps** counts everything an app sends and receives, also inside your own home. A media server playing a film on your TV shows up as upload, for example, although it never touched your internet line. If you don't want to count it, right-click it in that window and choose **Leave out**, or use **Leave out apps...** at the bottom. It then goes from the lists, the daily totals and today's total in the popups, for the past week too. You can bring it back at any time. Windows doesn't record where an app's data went, so an app is left out as a whole.

**The meter disappeared. Where did it go?**
It hides when a full-screen app or game is in front, and when there is no empty space left on the taskbar. Point at the TaskbarNet icon by the clock: it says why. It comes back by itself.

**Why does it want administrator rights to show which app is downloading right now?**
Windows only tells administrators which app is using the network at this moment. Everything else works without it, including **Data used by apps**. If you never ask, it never asks.

**My laptop has Intel graphics and VRAM shows a very low number. Is that wrong?**
No. Built-in graphics borrow memory from the PC instead of having their own, and Windows lets them borrow a lot, so the share in use is usually small. The popup marks it "shared".

**I have another MSI laptop. Why is there no fan button?**
Laptop models can control their fans in different ways, and a wrong command could do harm. So the button only appears on a model it has been tried on. If you would like yours added, [tell me which model you have](https://github.com/alistotleLB/TaskbarNet/issues).

**How do I remove it?**
If you used the installer: open Windows **Settings**, then **Apps**, then **Installed apps**, find TaskbarNet and choose **Uninstall**. If you run a copy without an installer: right-click the meter, set **Start with Windows** to **Off**, choose **Exit**, then delete its folder.

## Known limits

- GPU temperature and GPU watts show on NVIDIA cards only.
- If you close TaskbarNet while Cooler Boost is on, the fans keep running at full speed. Turn it off first, or use MSI Center.
- MSI Center's own screen may not follow at once when you use the fan button.
- Not every PC reports the processor's temperature or watts to Windows. Then the temperature is left out and the watts show a dash. On some PCs the only heat sensor sits near the processor, not in it, so take the temperature as a good guide. The temperature appears about half a minute after TaskbarNet starts.
- The disk popup lists the apps that read and write the most on all disks together, and it can include some network use. Windows doesn't say which disk an app is using.
- AMD graphics memory is experimental until someone has tried it on an AMD card. If you have one, [tell me how it goes](https://github.com/alistotleLB/TaskbarNet/issues).
- When the Start menu opens, its animation can cover the meter for a moment.
- Keeping administrator rights each time you sign in (the tick box under **Show which apps use the network...**) is only offered by the installed version, which lives in a folder that Windows protects. A copy without an installer (the portable one, or one you built yourself) can still restart as administrator until you sign out, and does not update itself.

## Build it yourself

You need Windows 11 and nothing else: the compiler is part of Windows.

1. On this page choose **Code**, then **Download ZIP**, and unzip it into a folder of its own.
2. Double-click **Build-and-Test.bat**. After a few seconds **TaskbarNet.exe** appears in the same folder.
3. Double-click **TaskbarNet.exe**.

The details are in [docs/DEVELOPING.md](docs/DEVELOPING.md).

## License and credits

Created by Ali Chehade Farhat. Free to use and change under the [MIT license](LICENSE).

What changed in each version: [CHANGELOG.md](CHANGELOG.md).
