# Foreground watcher: polls the window in front about every 5 ms on its own thread and remembers every distinct
# window it saw (process, path, class; the title only of test windows: other titles are private). Dot-source this file, then Start-Fg / Stop-Fg.
if (-not ('Fg' -as [type])) {
Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
public static class Fg {
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr h, StringBuilder s, int n);
    [DllImport("winmm.dll")] static extern uint timeBeginPeriod(uint ms);
    [DllImport("winmm.dll")] static extern uint timeEndPeriod(uint ms);
    static volatile bool stop;
    static Thread thread;
    public static int Polls;
    public static double Seconds;
    public static Dictionary<string, int> Seen = new Dictionary<string, int>();
    static Dictionary<uint, string> paths = new Dictionary<uint, string>();
    public static void Start() {
        stop = false; Polls = 0; Seen = new Dictionary<string, int>(); paths = new Dictionary<uint, string>();
        thread = new Thread(Run); thread.IsBackground = true; thread.Start();
    }
    public static void Stop() { stop = true; if (thread != null) thread.Join(2000); }
    static void Run() {
        timeBeginPeriod(1);
        Stopwatch watch = Stopwatch.StartNew();
        StringBuilder text = new StringBuilder(300);
        IntPtr last = new IntPtr(-1); string lastKey = "";
        while (!stop) {
            IntPtr h = GetForegroundWindow();
            Polls++;
            if (h != last) {
                last = h;
                uint pid; GetWindowThreadProcessId(h, out pid);
                string path;
                if (!paths.TryGetValue(pid, out path)) {
                    try { using (Process p = Process.GetProcessById((int)pid)) { try { path = p.MainModule.FileName; } catch (Exception) { path = p.ProcessName; } } } catch (Exception) { path = "?"; }
                    paths[pid] = path;
                }
                text.Length = 0; GetClassName(h, text, 300); string cls = text.ToString();
                string title = "(title not noted)";
                if (System.Text.RegularExpressions.Regex.IsMatch(path, @"TaskbarNet|~nsu|\\(Un_[A-Z]|Au_)\.exe$", System.Text.RegularExpressions.RegexOptions.IgnoreCase)) { text.Length = 0; GetWindowText(h, text, 300); title = text.ToString(); }
                lastKey = path + " | " + cls + " | " + title;
            }
            int n; Seen.TryGetValue(lastKey, out n); Seen[lastKey] = n + 1;
            // Windows may stretch a short sleep to 15 ms, which would miss a window that is in front only briefly.
            // So the wait is measured: sleep while there is time to spare, then give way in tiny steps.
            long next = watch.ElapsedTicks + Stopwatch.Frequency * 48 / 10000;
            while (watch.ElapsedTicks < next) Thread.Sleep(next - watch.ElapsedTicks > Stopwatch.Frequency * 20 / 1000 ? 1 : 0);
        }
        Seconds = watch.Elapsed.TotalSeconds;
        timeEndPeriod(1);
    }
}
'@
}
function Start-Fg { [Fg]::Start() }
# Stops the watcher and returns the windows that were in front and belong to the test: any program that lives under
# one of the given folders, or NSIS' temporary uninstaller copies (Un_A.exe, Au_.exe).
function Stop-Fg([string[]]$TestFolders) {
    [Fg]::Stop()
    $bad = @()
    foreach ($key in [Fg]::Seen.Keys) {
        $path = ($key -split ' \| ')[0]
        $mine = $false
        foreach ($folder in $TestFolders) { if ($folder -and $path.StartsWith($folder, [StringComparison]::OrdinalIgnoreCase)) { $mine = $true } }
        if ($path -match '\\(Un_[A-Z]|Au_)\.exe$' -or $path -match '~nsu') { $mine = $true }
        if ($mine) { $bad += "$key  (x$([Fg]::Seen[$key]))" }
    }
    $ms = if ([Fg]::Polls -gt 0) { [Math]::Round([Fg]::Seconds * 1000 / [Fg]::Polls, 1) } else { 0 }
    "foreground: $([Fg]::Polls) polls in $([Math]::Round([Fg]::Seconds, 1)) s (one every $ms ms), $([Fg]::Seen.Count) different windows in front, $($bad.Count) of them test windows"
    $bad | ForEach-Object { "  TEST WINDOW IN FRONT: $_" }
    $global:FgBad = $bad.Count   # the scripts fail the run when any test window came to the front
}
