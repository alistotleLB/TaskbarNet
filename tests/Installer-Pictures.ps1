# Pictures of the real installer and uninstaller windows, without showing them: a TEST build of the installer runs
# on a separate, unseen Windows desktop, is clicked through with messages, and each page is copied with PrintWindow.
# Nothing appears on the visible desktop and nothing there loses the keyboard.
#   -Setup   a TEST installer (Build.ps1 -TestId -OutDir <folder>, then <folder>\dist\TaskbarNet-Setup.exe)
#   -Out     where the pictures go
#   -Target  the folder the test installer installs into (it is removed again)
#   -Parts   also save every control of the first page on its own (to see which one draws what)
param([switch]$Parts, [Parameter(Mandatory = $true)][string]$Setup, [string]$Out = (Join-Path $env:TEMP 'TaskbarNet-tests\pictures'), [string]$Target = (Join-Path $env:TEMP 'TaskbarNet-tests\pictures-install\TaskbarNetTest'))
$ErrorActionPreference = 'Stop'
# The real installer asks Windows for administrator permission, and that question always comes to the front. Refuse it.
if ((Get-Item -LiteralPath $Setup).VersionInfo.Comments -notlike 'Test build*') { throw 'This is not a test installer. Build one with: Build.ps1 -TestId -OutDir <folder>' }
if (-not ('Desk' -as [type])) {
Add-Type -ReferencedAssemblies System.Drawing -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
public static class Desk {
    delegate bool EnumProc(IntPtr h, IntPtr l);
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] struct STARTUPINFO { public int cb; public string reserved, desktop, title; public int x, y, xs, ys, xc, yc, fill, flags; public short show, r2; public IntPtr r3, i, o, e; }
    [StructLayout(LayoutKind.Sequential)] struct PROCESS_INFORMATION { public IntPtr process, thread; public int pid, tid; }
    [StructLayout(LayoutKind.Sequential)] struct RECT { public int l, t, r, b; }
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern IntPtr CreateDesktop(string name, IntPtr device, IntPtr mode, int flags, uint access, IntPtr security);
    [DllImport("user32.dll")] static extern bool CloseDesktop(IntPtr desk);
    [DllImport("user32.dll", SetLastError = true)] static extern bool SetThreadDesktop(IntPtr desk);
    [DllImport("user32.dll")] static extern bool EnumDesktopWindows(IntPtr desk, EnumProc f, IntPtr l);
    [DllImport("user32.dll")] static extern bool EnumChildWindows(IntPtr parent, EnumProc f, IntPtr l);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool CreateProcess(string app, StringBuilder command, IntPtr pa, IntPtr ta, bool inherit, uint flags, IntPtr env, string dir, ref STARTUPINFO si, out PROCESS_INFORMATION pi);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
    [DllImport("user32.dll")] static extern bool PrintWindow(IntPtr h, IntPtr dc, uint flags);
    [DllImport("user32.dll")] static extern bool GetClientRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] static extern bool IsWindowEnabled(IntPtr h);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr h, uint m, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] static extern bool PostMessage(IntPtr h, uint m, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] static extern IntPtr GetDlgItem(IntPtr h, int id);
    public static IntPtr Open(string name) { IntPtr d = CreateDesktop(name, IntPtr.Zero, IntPtr.Zero, 0, 0x10000000, IntPtr.Zero); if (d == IntPtr.Zero) throw new System.ComponentModel.Win32Exception(); return d; }
    public static void Close(IntPtr desk) { CloseDesktop(desk); }
    public static int Start(string desktop, string commandLine, string dir) {
        STARTUPINFO si = new STARTUPINFO(); si.cb = Marshal.SizeOf(typeof(STARTUPINFO)); si.desktop = desktop;
        PROCESS_INFORMATION pi;
        if (!CreateProcess(null, new StringBuilder(commandLine), IntPtr.Zero, IntPtr.Zero, false, 0, IntPtr.Zero, dir, ref si, out pi)) throw new System.ComponentModel.Win32Exception();
        CloseHandle(pi.process); CloseHandle(pi.thread);
        return pi.pid;
    }
    static T On<T>(IntPtr desk, Func<T> work) {
        T result = default(T); Exception failed = null;
        Thread t = new Thread(delegate() { try { if (!SetThreadDesktop(desk)) throw new System.ComponentModel.Win32Exception(); result = work(); } catch (Exception e) { failed = e; } });
        t.Start(); t.Join();
        if (failed != null) throw failed;
        return result;
    }
    static string Text(IntPtr h) { StringBuilder s = new StringBuilder(400); GetWindowText(h, s, 400); return s.ToString(); }
    static string Class(IntPtr h) { StringBuilder s = new StringBuilder(200); GetClassName(h, s, 200); return s.ToString(); }
    // The visible top-level window on that desktop whose title starts with the given words (0 when there is none).
    public static IntPtr Find(IntPtr desk, string titleStart) {
        return On(desk, delegate {
            IntPtr found = IntPtr.Zero;
            EnumDesktopWindows(desk, delegate(IntPtr h, IntPtr l) { if (IsWindowVisible(h) && Text(h).StartsWith(titleStart, StringComparison.Ordinal)) { found = h; return false; } return true; }, IntPtr.Zero);
            return found;
        });
    }
    public static string[] Titles(IntPtr desk) {
        return On(desk, delegate {
            List<string> all = new List<string>();
            EnumDesktopWindows(desk, delegate(IntPtr h, IntPtr l) { if (IsWindowVisible(h)) all.Add(Class(h) + " | " + Text(h)); return true; }, IntPtr.Zero);
            return all.ToArray();
        });
    }
    // Every visible control inside a window, as "class | text | enabled".
    public static string[] Controls(IntPtr desk, IntPtr window) {
        return On(desk, delegate {
            List<string> all = new List<string>();
            EnumChildWindows(window, delegate(IntPtr h, IntPtr l) { RECT at, home; GetWindowRect(h, out at); GetWindowRect(window, out home); if (IsWindowVisible(h)) all.Add(Class(h) + " | " + Text(h).Replace("\r\n", " / ") + " | " + (IsWindowEnabled(h) ? "enabled" : "disabled") + " @" + (at.l - home.l) + "," + (at.t - home.t) + " " + (at.r - at.l) + "x" + (at.b - at.t)); return true; }, IntPtr.Zero);
            return all.ToArray();
        });
    }
    public static IntPtr[] Children(IntPtr desk, IntPtr window) {
        return On(desk, delegate { List<IntPtr> all = new List<IntPtr>(); EnumChildWindows(window, delegate(IntPtr h, IntPtr l) { if (IsWindowVisible(h)) all.Add(h); return true; }, IntPtr.Zero); return all.ToArray(); });
    }
    public static bool Shot(IntPtr desk, IntPtr window, string file) {
        return On(desk, delegate {
            RECT r; if (!GetClientRect(window, out r) || r.r <= 0 || r.b <= 0) return false;
            using (Bitmap picture = new Bitmap(r.r, r.b)) {
                using (Graphics g = Graphics.FromImage(picture)) { IntPtr dc = g.GetHdc(); try { PrintWindow(window, dc, 1); } finally { g.ReleaseHdc(dc); } }
                picture.Save(file, System.Drawing.Imaging.ImageFormat.Png);
            }
            return true;
        });
    }
    // Presses a button of an NSIS window by its number: 1 = Next / Install / Finish / Close, 2 = Cancel, 3 = Back.
    public static bool Press(IntPtr desk, IntPtr window, int id) {
        return On(desk, delegate { IntPtr button = GetDlgItem(window, id); if (button == IntPtr.Zero || !IsWindowEnabled(button) || !IsWindowVisible(button)) return false; PostMessage(window, 0x0111, new IntPtr(id), button); return true; });
    }
    public static string ButtonText(IntPtr desk, IntPtr window, int id) { return On(desk, delegate { IntPtr b = GetDlgItem(window, id); return b == IntPtr.Zero ? "" : Text(b) + (IsWindowEnabled(b) ? "" : " (disabled)"); }); }
    // Clears a tick box found by its words (so "Open TaskbarNet" does not start anything during a picture run).
    public static bool Untick(IntPtr desk, IntPtr window, string words) {
        return On(desk, delegate {
            bool done = false;
            EnumChildWindows(window, delegate(IntPtr h, IntPtr l) { if (Class(h) == "Button" && Text(h).Replace("&", "") == words) { SendMessage(h, 0x00F1, IntPtr.Zero, IntPtr.Zero); done = true; return false; } return true; }, IntPtr.Zero);
            return done;
        });
    }
}
'@
}
function Wait-For([scriptblock]$Test, [int]$Seconds = 20) { $sw = [Diagnostics.Stopwatch]::StartNew(); while ($sw.Elapsed.TotalSeconds -lt $Seconds) { $r = & $Test; if ($r) { return $r }; Start-Sleep -Milliseconds 30 }; return $null }
. (Join-Path $PSScriptRoot 'Work-Folder.ps1')
Assert-TestFolder $Target
Use-TestFolder $Out
Enter-TestTurn   # held until this script ends
Get-ChildItem -LiteralPath $Out -Filter *.png | Remove-Item -Force
$name = "TaskbarNetShots$PID"
$desk = [Desk]::Open($name)
$told = New-Object System.Collections.Generic.List[string]
try {
    # ---- installer ----
    $null = [Desk]::Start($name, ('"' + $Setup + '" /D=' + $Target), (Split-Path $Setup))
    $w = Wait-For { $h = [Desk]::Find($desk, 'TaskbarNet Setup'); if ($h -ne [IntPtr]::Zero) { $h } }
    if (-not $w) { throw "The installer window did not appear. Windows there: $([Desk]::Titles($desk) -join '; ')" }
    Start-Sleep -Milliseconds 400
    $null = [Desk]::Shot($desk, $w, (Join-Path $Out '1-welcome.png'))
    if ($Parts) { $n = 0; foreach ($part in [Desk]::Children($desk, $w)) { $n++; $null = [Desk]::Shot($desk, $part, (Join-Path $Out ('1-welcome-part-{0:d2}.png' -f $n))) } }
    $told.Add("welcome: main button '" + [Desk]::ButtonText($desk, $w, 1) + "', other '" + [Desk]::ButtonText($desk, $w, 2) + "'")
    $told.Add('welcome controls: ' + (([Desk]::Controls($desk, $w) | Where-Object { $_ -match '\| .+ \|' }) -join '  ||  '))
    $null = [Desk]::Press($desk, $w, 1)
    $frame = 0
    $finish = Wait-For { $script:frame++; $null = [Desk]::Shot($desk, $w, (Join-Path $Out ('2-installing-{0:d3}.png' -f $script:frame))); if (([Desk]::Controls($desk, $w) -join "`n") -match 'Open TaskbarNet') { $true } } 60
    if (-not $finish) { throw 'The last page did not appear.' }
    Start-Sleep -Milliseconds 300
    $null = [Desk]::Shot($desk, $w, (Join-Path $Out '3-finish.png'))
    Start-Sleep -Milliseconds 1200
    $null = [Desk]::Shot($desk, $w, (Join-Path $Out '3-finish-late.png'))
    $told.Add("finish: main button '" + [Desk]::ButtonText($desk, $w, 1) + "', other '" + [Desk]::ButtonText($desk, $w, 2) + "', frames while installing: $frame")
    $told.Add('finish controls: ' + (([Desk]::Controls($desk, $w) | Where-Object { $_ -match '\| .+ \|' }) -join '  ||  '))
    $told.Add('unticked "Open TaskbarNet" for the picture run: ' + [Desk]::Untick($desk, $w, 'Open TaskbarNet'))
    $null = [Desk]::Press($desk, $w, 1)
    $null = Wait-For { if ([Desk]::Find($desk, 'TaskbarNet Setup') -eq [IntPtr]::Zero) { $true } }
    $told.Add('installed files: ' + ((Get-ChildItem $Target -ErrorAction SilentlyContinue | ForEach-Object Name) -join ', '))
    # ---- uninstaller ----
    $null = [Desk]::Start($name, ('"' + (Join-Path $Target 'Uninstall.exe') + '"'), $env:TEMP)
    $u = Wait-For { $h = [Desk]::Find($desk, 'Remove TaskbarNet'); if ($h -ne [IntPtr]::Zero) { $h } }
    if (-not $u) { throw "The uninstaller window did not appear. Windows there: $([Desk]::Titles($desk) -join '; ')" }
    Start-Sleep -Milliseconds 400
    $null = [Desk]::Shot($desk, $u, (Join-Path $Out '4-remove.png'))
    $told.Add("remove: main button '" + [Desk]::ButtonText($desk, $u, 1) + "', other '" + [Desk]::ButtonText($desk, $u, 2) + "'")
    $told.Add('remove controls: ' + (([Desk]::Controls($desk, $u) | Where-Object { $_ -match '\| .+ \|' }) -join '  ||  '))
    $null = [Desk]::Press($desk, $u, 1)
    $done = Wait-For { if ([Desk]::ButtonText($desk, $u, 1) -match '^&?Close$') { $true } } 60
    if (-not $done) { throw 'The uninstaller did not finish.' }
    Start-Sleep -Milliseconds 300
    $null = [Desk]::Shot($desk, $u, (Join-Path $Out '5-removed.png'))
    $told.Add("removed: main button '" + [Desk]::ButtonText($desk, $u, 1) + "'")
    $null = [Desk]::Press($desk, $u, 1)
    $null = Wait-For { if ([Desk]::Find($desk, 'Remove TaskbarNet') -eq [IntPtr]::Zero) { $true } }
    Start-Sleep -Milliseconds 800
    $told.Add('left after removing: ' + ((Get-ChildItem $Target -ErrorAction SilentlyContinue | ForEach-Object Name) -join ', '))
} finally {
    foreach ($title in 'TaskbarNet Setup', 'Remove TaskbarNet') { $h = [Desk]::Find($desk, $title); if ($h -ne [IntPtr]::Zero) { $null = [Desk]::Press($desk, $h, 2) } }
    Start-Sleep -Milliseconds 300
    [Desk]::Close($desk)
    Exit-TestTurn
}
# Keep only a few of the "installing" frames: the first, the middle and the last.
$frames = @(Get-ChildItem $Out -Filter '2-installing-*.png' | Sort-Object Name)
if ($frames.Count -gt 3) { $keep = @($frames[0].Name, $frames[[int]($frames.Count / 2)].Name, $frames[-1].Name); $frames | Where-Object { $keep -notcontains $_.Name } | Remove-Item -Force }
$told
Get-ChildItem $Out -Filter *.png | ForEach-Object { "$($_.Name) $($_.Length)" }
