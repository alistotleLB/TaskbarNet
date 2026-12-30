using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Management;
using System.Reflection;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Threading;
using System.Windows.Forms;
using System.Xml.Serialization;
using Microsoft.Win32;
using Media = System.Windows.Media;
using Wpf = System.Windows;
using Connectivity = Windows.Networking.Connectivity;

[assembly: System.Reflection.AssemblyTitle("TaskbarNet")]
[assembly: System.Reflection.AssemblyProduct("TaskbarNet")]
[assembly: System.Reflection.AssemblyDescription("Network, processor and memory meter for the Windows taskbar")]
[assembly: System.Reflection.AssemblyCompany(Program.Author)]
[assembly: System.Reflection.AssemblyCopyright("Copyright © 2026 " + Program.Author)]
[assembly: System.Reflection.AssemblyVersion(Program.Version + ".0")]
[assembly: System.Reflection.AssemblyFileVersion(Program.Version + ".0")]
[assembly: System.Reflection.AssemblyInformationalVersion(Program.Version)]
// Native libraries named in [DllImport] load only from System32, never from the app folder,
// so a planted copy beside the executable cannot run with the meter's (possibly administrator) rights.
[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]

public static class TaskbarSpace {
    // Subtract occupied intervals, then fit the whole meter into a remaining gap.
    public static int Fit(Rectangle bar, int y, int height, int width, int desired, IEnumerable<Rectangle> occupied, int? stayInGap) {
        List<Rectangle> blocks = occupied.Where(r => r.Bottom > y && r.Top < y + height && r.Right > bar.Left && r.Left < bar.Right)
            .Select(r => Rectangle.FromLTRB(Math.Max(bar.Left, r.Left - 3), bar.Top, Math.Min(bar.Right, r.Right + 3), bar.Bottom)).OrderBy(r => r.Left).ToList();
        List<int[]> gaps = new List<int[]>();
        int left = bar.Left + 4;
        foreach (Rectangle block in blocks) { if (block.Left - left >= width) gaps.Add(new[] { left, block.Left - width }); left = Math.Max(left, block.Right); }
        if (bar.Right - 4 - left >= width) gaps.Add(new[] { left, bar.Right - 4 - width });
        if (gaps.Count == 0) return int.MinValue;
        if (stayInGap.HasValue) { int[] current = gaps.FirstOrDefault(g => stayInGap.Value >= g[0] && stayInGap.Value <= g[1]); if (current != null) return Math.Max(current[0], Math.Min(current[1], desired)); }
        return gaps.Select(g => Math.Max(g[0], Math.Min(g[1], desired))).OrderBy(x => Math.Abs((long)x - desired)).First();
    }
}

// What is known about one taskbar's buttons, and when Explorer may be asked again. Explorer answers on the thread that
// runs its taskbar, so it is asked sparingly: every 2.5 s when nothing happens, at most twice a second per taskbar when
// windows open and close or the taskbar moves, and down to every 2.5 s again while it gives no answer, whatever happens.
// Times are in milliseconds, handed in by the caller.
public sealed class TaskbarLayout {
    internal const long Idle = 2500, Gap = 500, Stale = 30000;
    readonly object gate = new object();
    IntPtr current;
    Rectangle bounds, askedFor;
    Rectangle[] controls;
    long asked = long.MinValue, readAt;
    int failures, round = 1;
    bool busy, wanted;
    public void Want() { lock (gate) wanted = true; }
    public bool Known { get { lock (gate) return controls != null; } }
    public Rectangle[] Latest { get { lock (gate) return controls; } }
    // The taskbar went away: nothing known about it may be used again, nor an answer that is still on its way.
    public void Forget() { lock (gate) ForgetLocked(); }
    void ForgetLocked() { round++; controls = null; busy = false; failures = 0; current = IntPtr.Zero; }
    // The number to hand to End when Explorer should be asked now; 0 = not now.
    public int Begin(IntPtr taskbar, Rectangle bar, long now) {
        lock (gate) {
            if (taskbar != current) { ForgetLocked(); current = taskbar; }
            if (bar != askedFor) { askedFor = bar; wanted = true; }   // an auto-hidden taskbar slides in, or the screen changes
            if (busy) return 0;
            long wait = failures > 0 ? Math.Min(Idle, Gap << Math.Min(failures, 4)) : wanted || controls == null ? Gap : Idle;
            if (asked != long.MinValue && now - asked < wait) return 0;
            wanted = false; asked = now; busy = true;
            return round;
        }
    }
    // Explorer's answer; null or empty = none. An answer about a taskbar that is gone by now is dropped.
    public void End(int scan, Rectangle bar, Rectangle[] found, long now) {
        lock (gate) {
            if (scan != round) return;
            busy = false;
            if (found == null || found.Length == 0) { failures++; return; }
            failures = 0; controls = found; bounds = bar; readAt = now;
        }
    }
    // Explorer can stop answering while one of its menus is open, so the last answer stays in use for a while.
    public Rectangle[] For(IntPtr taskbar, Rectangle bar, long now) {
        lock (gate) {
            if (controls == null || taskbar != current || bar != bounds) return null;
            bool silent = failures >= 3 || (busy && now - asked > Stale);   // no answers, or one question hanging
            return silent && now - readAt > Stale ? null : controls;
        }
    }
}
// When the meter's window must be made again. If Explorer ends while Start is open, Windows leaves the meter in Start's
// window layer without an owner, and refuses to tie that window to the new taskbar: only a new window can be. One refusal
// proves nothing (the taskbar changes layers whenever Start opens), so it has to last, and it is not tried without end.
public sealed class Attachment {
    internal const long Lasting = 2000, Pause = 30000;
    long since = long.MinValue, last = long.MinValue;
    public bool Renew(bool attached, long now) {
        if (attached) { since = long.MinValue; return false; }
        if (since == long.MinValue) since = now;
        if (now - since < Lasting || (last != long.MinValue && now - last < Pause)) return false;
        last = now; since = long.MinValue;
        return true;
    }
}

// Restarts Windows Explorer, the program that draws the taskbar and the desktop. Explorer is asked to close the way
// installers ask it (Windows' Restart Manager), so it can save its own settings first and Windows doesn't record a crash.
// One that refuses, hangs or stays is ended. From then on it watches until a new Explorer keeps a taskbar, and starts one
// itself only when the old one is really gone and no other is on its way: a second one would just open a folder window.
public static class ShellRestart {
    internal const int Slow = 10000;        // it said it would close: this long before it is ended after all
    internal const int Patience = 5000;     // nothing at all is running or starting: then the app starts one, again each time
    internal const int Starting = 15000;    // one is starting but shows no taskbar
    internal const int Steady = 1000;       // a new taskbar counts once it has stayed this long
    internal const int Limit = 40000;
    // True: a new Explorer runs the taskbar.
    internal static bool Run(ShellSteps steps) {
        long began = steps.Now();   // before asking: Windows can take most of a minute over that, and the person waits all the while
        uint old = steps.Shell(), fresh = 0;
        bool held = old == 0 || steps.Hold(old), startedOne = false;
        bool agreed = old != 0 && steps.Ask(old), ended = false;
        long asked = steps.Now(), quiet = asked, since = 0, until = Limit;
        while (true) {
            long now = steps.Now();
            uint shell = steps.Shell();
            if (shell != 0 && shell != old) {
                if (shell != fresh) { fresh = shell; since = now; }
                if (now - since >= Steady) return true;
                quiet = now;
            } else {
                fresh = 0;
                if (old != 0 && (shell == old || steps.Running())) {
                    quiet = now;
                    // Never as the last thing before giving up: after it there is always time for a new one to come.
                    if (held && !ended && (!agreed || now - asked >= Slow) && now - began < Limit) { ended = true; until = Math.Max(Limit, now - began + Starting + Patience); steps.End(); }
                } else if (now - quiet >= (steps.Coming(old) ? Starting : Patience) && (held || !startedOne)) { quiet = now; startedOne = true; steps.Start(); }   // an old one that can't be watched may still be there: then one new one, never several
            }
            if (now - began >= until) return false;
            steps.Wait(100);
        }
    }
}
// What ShellRestart sees and does. The self-test has its own, with a made-up Explorer and clock.
public class ShellSteps {
    internal static bool AllowInTest;       // only for the test build's --restart-explorer
    readonly DateTime begun = DateTime.Now;
    readonly Stopwatch clock = Stopwatch.StartNew();
    Process held;   // the old Explorer. While it is held, Windows gives its number to no other program.
    public virtual long Now() { return clock.ElapsedMilliseconds; }
    public virtual void Wait(int milliseconds) { Thread.Sleep(milliseconds); }
    // The Explorer that owns the taskbar and answers; 0 when there is none, or when another program stands in for it.
    public virtual uint Shell() {
        IntPtr bar = Native.FindWindow("Shell_TrayWnd", null);
        uint pid = 0;
        if (bar == IntPtr.Zero || Native.GetWindowThreadProcessId(bar, out pid) == 0) return 0;
        try { using (Process process = Process.GetProcessById((int)pid)) return IsExplorer(process) && (held == null || (uint)held.Id == pid || !IsHungAppWindow(bar)) ? pid : 0; }
        catch (Exception) { return 0; }   // it closed in between
    }
    static bool IsExplorer(Process process) { return string.Equals(process.ProcessName, "explorer", StringComparison.OrdinalIgnoreCase); }
    // False: Windows doesn't let the app watch this one.
    public virtual bool Hold(uint pid) {
        try { Process process = Process.GetProcessById((int)pid); if (process.Handle != IntPtr.Zero && IsExplorer(process)) held = process; } catch (Exception) { }
        return held != null;
    }
    public virtual bool Running() { try { return held != null && !held.HasExited; } catch (Exception) { return false; } }
    // A new Explorer has the desktop already, or was started since: its taskbar can still be on the way.
    public virtual bool Coming(uint old) {
        uint pid;
        IntPtr desktop = GetShellWindow();
        if (desktop != IntPtr.Zero && Native.GetWindowThreadProcessId(desktop, out pid) != 0 && pid != old) return true;
        bool found = false;
        using (Process me = Process.GetCurrentProcess()) foreach (Process process in Process.GetProcessesByName("explorer")) using (process) {
            try { if ((uint)process.Id != old && process.SessionId == me.SessionId && process.StartTime >= begun) found = true; } catch (Exception) { }
        }
        return found;
    }
    static void Real() { if (!AllowInTest && (Program.SelfTest || Program.TestQuiet)) throw new InvalidOperationException("A test must not restart the real Explorer."); }
    // True: Windows says that it closed and that a new one was started.
    public virtual bool Ask(uint pid) {
        Real();
        if (held == null || IsHungAppWindow(Native.FindWindow("Shell_TrayWnd", null))) return false;   // it would only be waited for
        uint session;
        if (RmStartSession(out session, 0, new System.Text.StringBuilder(64)) != 0) return false;
        try {
            UniqueProcess[] one = new UniqueProcess[1];
            one[0].Pid = held.Id; one[0].Started = held.StartTime.ToFileTimeUtc();
            if (RmRegisterResources(session, 0, null, 1, one, 0, null) != 0) return false;
            int closed = RmShutdown(session, 0, IntPtr.Zero);
            int started = RmRestart(session, 0, IntPtr.Zero);   // also after a refusal: it undoes what was half done
            Program.TestLog("restart Explorer: closed=" + closed + " started=" + started);
            return closed == 0;
        } catch (Exception) { return false; }
        finally { RmEndSession(session); }
    }
    public virtual void End() {
        Real();
        // Exit code 1, as Task Manager gives: Windows then starts a new Explorer with the person's own rights.
        try { if (held != null) Native.TerminateProcess(held.Handle, 1); } catch (Exception) { }
    }
    public virtual void Start() {
        Real();
        try { Process opened = Process.Start(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe")); if (opened != null) opened.Dispose(); } catch (Exception) { }
    }
    [StructLayout(LayoutKind.Sequential, Pack = 4)] struct UniqueProcess { public int Pid; public long Started; }
    [DllImport("user32.dll")] static extern IntPtr GetShellWindow();
    [DllImport("user32.dll")] static extern bool IsHungAppWindow(IntPtr window);
    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)] static extern int RmStartSession(out uint session, int flags, System.Text.StringBuilder key);
    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)] static extern int RmRegisterResources(uint session, uint files, string[] fileNames, uint processes, UniqueProcess[] which, uint services, string[] serviceNames);
    [DllImport("rstrtmgr.dll")] static extern int RmShutdown(uint session, uint flags, IntPtr progress);
    [DllImport("rstrtmgr.dll")] static extern int RmRestart(uint session, int flags, IntPtr progress);
    [DllImport("rstrtmgr.dll")] static extern int RmEndSession(uint session);
}

// Opens Task Manager on the page of one number (a left click on it). Windows has no way to ask for a page, so the app opens
// Task Manager the ordinary way and then picks the page in it through Windows' UI Automation, by the names its buttons have
// inside. Those are the same in every language: a disk goes by Windows' number for it, a graphics card by its id. In a Task
// Manager without them (an older Windows, a replacement) nothing is picked and it stays on the page it opened with.
// Cooler Boost: MSI laptops can run their fans at full speed. The switch is bit 7 of address 0x98 in the laptop's fan
// controller; MSI Center flips the same bit, and leaves the other seven alone, as here. Windows reaches it through the
// firmware's own WMI class (root\WMI, MSI_ACPI), for administrators only. Only on laptops where it was tried (Boards).
public static class CoolerBoost {
    public enum State { Unknown, Off, On }
    const byte Address = 0x98, Bit = 0x80;
    // The mainboard names Windows reports. Add one only after the switch was tried on that laptop.
    static readonly string[] Boards = { "MS-15M3" };   // Vector 16 HX AI A2XW, tried 2026-12-30
    internal static bool Fits(string maker, string board) {
        return (maker ?? "").StartsWith("Micro-Star", StringComparison.OrdinalIgnoreCase) && Boards.Contains((board ?? "").Trim(), StringComparer.OrdinalIgnoreCase);
    }
    static readonly Lazy<bool> fits = new Lazy<bool>(delegate {
        try { using (RegistryKey key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\BIOS")) return key != null && Fits(key.GetValue("BaseBoardManufacturer") as string, key.GetValue("BaseBoardProduct") as string); }
        catch (Exception) { return false; }
    });
    internal static bool? Pretend;   // a test says whether this laptop has it
    public static bool Supported { get { return Pretend ?? (!Program.SelfTest && fits.Value); } }

    static readonly object gate = new object();   // the fields below
    static readonly object turn = new object();   // one call at a time: the firmware doesn't expect two
    static volatile State now = State.Unknown;
    static bool working, looking, silent;
    static State from;   // what the button showed at the first of a row of clicks
    static int flips;    // and how many clicks there were
    static int wishes, newest, version;
    static long lookedAt;
    static Action<bool, bool> tell;
    public static State Now { get { return now; } }
    public static bool Busy { get { lock (gate) return working; } }
    public static bool Silent { get { lock (gate) return silent; } }   // it was asked and didn't answer: the button must not look as if it were off
    internal static bool IsNewest(int click) { lock (gate) return newest == click; }
    // Something else on the meter was clicked: how an older click ended isn't told any more. The switch itself still happens.
    public static void Forget() { lock (gate) newest++; }
    // Changes with every click and every end of one: a picture drawn before that no longer says what a click means.
    internal static int Version { get { lock (gate) return version; } }
    internal static Func<long> Clock = Stopwatch.GetTimestamp;   // a test lets time pass here
    internal static Action<Exception> Note = delegate(Exception e) { Program.Trouble("cooler boost", e); };   // and counts its made-up failures here
    internal static int Answered;   // clicks that were told how they ended (self-test)
    static State StateOf(byte value) { return (value & Bit) != 0 ? State.On : State.Off; }

    // Reads the switch in the background, at most once in so many seconds: MSI Center and the keyboard can change it too.
    // An answer that was on its way while somebody clicked is dropped.
    public static void Look(int every) {
        int mine;
        lock (gate) {
            long time = Clock();
            if (working || looking || (lookedAt != 0 && time - lookedAt < Stopwatch.Frequency * every)) return;
            looking = true; lookedAt = time; mine = wishes;
        }
        ThreadPool.QueueUserWorkItem(delegate {
            State found = State.Unknown;
            try { lock (turn) found = StateOf(Read()); } catch (Exception e) { Note(e); }
            if (Looked != null) Looked(false);
            lock (gate) { looking = false; if (!working && mine == wishes) { now = found; silent = found == State.Unknown; } }
            if (Looked != null) Looked(true);
        });
    }
    internal static Action<bool> Looked;   // a test holds an answer back here (false), and hears when it was used or dropped (true)
    // Turns over what the button shows (shown, drawn at that Version; else the last look); when that is nothing, what the controller says. A click while the last one is
    // still on its way turns that one round; the newest wish wins. done(turned on or off, worked) is called once, from the
    // background, when the controller has it. Returns the number of this click (see IsNewest).
    public static int Toggle(Action<bool, bool> done, State? shown = null, int drawn = 0) {
        int click;
        lock (gate) {
            wishes++; click = ++newest; tell = done;
            if (working) { flips++; return click; }
            working = true; flips = 1; from = shown.HasValue && drawn == version ? shown.Value : now; version++;
        }
        ThreadPool.QueueUserWorkItem(delegate {
            State start; lock (gate) start = from;
            while (true) {
                bool on; int mine;
                State found = State.Unknown;
                Exception trouble = null;
                if (start == State.Unknown) try { lock (turn) start = StateOf(Read()); } catch (Exception e) { trouble = e; }
                lock (gate) { on = (start == State.On) == (flips % 2 == 0); mine = wishes; }
                try { if (trouble != null) throw trouble; found = Switch(on); } catch (Exception e) { Note(e); }
                Action<bool, bool> then;
                lock (gate) {
                    if (mine != wishes) continue;
                    now = found; silent = found == State.Unknown; working = false; version++; then = tell; tell = null;
                }
                if (then != null) then(on, found == (on ? State.On : State.Off));
                Interlocked.Increment(ref Answered);
                return;
            }
        });
        return click;
    }
    // Changes the one bit and nothing else, then reads it back: what comes back is what it is. The firmware has no call for a
    // single bit, so between the look and the write (about 20 ms) another program's change to the others could be undone; MSI Center works the same way.
    internal static State Switch(bool on) {
        lock (turn) {
            byte was = Read(), next = (byte)(on ? was | Bit : was & ~Bit);
            if (next != was) Write(next);
            State found = StateOf(Read());
            for (int i = 0; i < 5 && found != (on ? State.On : State.Off); i++) { Thread.Sleep(100); found = StateOf(Read()); }
            return found;
        }
    }
    static byte Read() { return Ask("Get_Data", Address)[1]; }
    static void Write(byte value) { Ask("Set_Data", Address, value); }
    internal static bool AllowInTest;
    internal static Func<string, byte[], byte[]> Send = Firmware;   // a test puts a made-up laptop here
    internal static Func<WaitHandle, bool> Wait = delegate(WaitHandle back) { return back.WaitOne(5000); };
    static string Door { get { return @"Global\TaskbarNet.CoolerBoost" + (Program.SelfTest ? ".SelfTest" + Process.GetCurrentProcess().Id.ToString(CultureInfo.InvariantCulture) : ""); } }
    // One call to the firmware: 32 bytes there, 32 back; the first one back is 0 when it refused. .NET has no working time limit
    // for such a call, so it runs beside this one. While one hangs the next waits for it at the door, as long as somebody waits
    // for its answer: a call given up before it was sent is never sent. One that comes back late makes the meter look again.
    internal static byte[] Ask(string method, params byte[] sent) {
        byte[] bytes = sent.Length > 0 ? new byte[32] : null, got = null;
        if (bytes != null) sent.CopyTo(bytes, 0);
        const int waiting = 0, under = 1, givenUp = 2, late = 3;
        int stage = waiting;
        Exception trouble = null;
        ManualResetEvent back = new ManualResetEvent(false);   // not disposed here: a late answer still sets it
        Thread work = new Thread(delegate() {
            try {
                using (Mutex door = new Mutex(false, Door)) {
                    bool mine;
                    try { mine = door.WaitOne(20000); } catch (AbandonedMutexException) { mine = true; }
                    if (mine) try { if (Interlocked.CompareExchange(ref stage, under, waiting) == waiting) got = Send(method, bytes); } finally { door.ReleaseMutex(); }
                }
            } catch (Exception e) { trouble = e; }
            back.Set();
            if (Thread.VolatileRead(ref stage) == late) lock (gate) lookedAt = 0;
        });
        work.IsBackground = true; work.Start();
        if (!Wait(back)) {
            if (Interlocked.CompareExchange(ref stage, givenUp, waiting) != waiting) Interlocked.Exchange(ref stage, late);
            throw new TimeoutException("The laptop's firmware didn't answer " + method + ".");
        }
        if (trouble != null) throw new IOException(trouble.Message, trouble);
        if (got == null || got.Length < 2 || got[0] == 0) throw new IOException("The laptop's firmware refused " + method + ".");
        return got;
    }
    internal static bool Barred(bool selfTest, bool testBuild) { return selfTest || testBuild; }
    static byte[] Firmware(string method, byte[] bytes) {
        if (!AllowInTest && Barred(Program.SelfTest, Program.TestBuild)) throw new InvalidOperationException("A test must not touch the real fans.");
        using (ManagementObject firmware = new ManagementObject(@"root\WMI", @"MSI_ACPI.InstanceName='ACPI\PNP0C14\0_0'", null))
        using (ManagementClass shape = new ManagementClass(@"root\WMI", "Package_32", null))
        using (ManagementObject package = shape.CreateInstance())
        using (ManagementBaseObject question = bytes == null ? null : firmware.GetMethodParameters(method)) {
            if (question != null) { package["Bytes"] = bytes; question["Data"] = package; }
            using (ManagementBaseObject answer = firmware.InvokeMethod(method, question, null))
            using (ManagementBaseObject said = answer == null ? null : answer["Data"] as ManagementBaseObject) return said == null ? null : said["Bytes"] as byte[];
        }
    }
    // For the self-test: as if the app had just started.
    internal static void Reset() { lock (gate) { now = State.Unknown; working = looking = silent = false; lookedAt = 0; wishes++; version++; tell = null; } }
}
public static class TaskManager {
    public enum Answer { Reached, OutOfReach, NotFound, NotOpened, Dropped }
    public const string Processor = "dashSidebarCpuButton", Memory = "dashSidebarMemoryButton";
    internal const int Patience = 20000;   // a busy PC can take this long to get Task Manager ready
    internal static string Disk(int number) { return number < 0 ? "" : "disk_entry_" + number.ToString(CultureInfo.InvariantCulture); }
    // From the counters' name for a card ("luid_0x00000000_0x00014222") to Task Manager's ("gpu_entry_0_0_82466").
    internal static string Graphics(string key) {
        string[] parts = (key ?? "").Split('_');
        int high; uint low;
        if (parts.Length != 3 || !Hex(parts[1], out low)) return "";
        high = unchecked((int)low);
        return Hex(parts[2], out low) ? "gpu_entry_0_" + high.ToString(CultureInfo.InvariantCulture) + "_" + low.ToString(CultureInfo.InvariantCulture) : "";
    }
    static bool Hex(string text, out uint value) { value = 0; return text.StartsWith("0x", StringComparison.OrdinalIgnoreCase) && uint.TryParse(text.Substring(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value); }
    internal static Func<TaskManagerSteps> NewSteps = delegate { return new TaskManagerSteps(); };   // a test puts a stand-in here
    static int newest;
    static readonly object turn = new object();   // held for one look or action at a time, so an older click can't act after a newer one
    // Something else on the meter was clicked: what is still on its way for an older click ends.
    public static void Forget() { Interlocked.Increment(ref newest); }
    internal static bool IsNewest(int click) { return Thread.VolatileRead(ref newest) == click; }
    // In the background: Task Manager can take seconds. The newest click wins; an older one that is still waiting gives up.
    public static int Show(string page, Action<Answer> done) {
        int mine = Interlocked.Increment(ref newest);
        TaskManagerSteps steps = NewSteps();
        Thread work = new Thread(delegate() {
            Answer answer = Answer.NotOpened;
            try { using (steps) answer = Run(steps, page, delegate { return IsNewest(mine); }); } catch (Exception) { }
            done(answer);
        });
        work.IsBackground = true; work.Start();
        return mine;
    }
    // page "" = nobody knows which one: only the Performance tab, and the person hears what to choose. It stays with the window
    // it found; when that is closed or minimized, or the person chooses another tab, it is left alone.
    internal static Answer Run(TaskManagerSteps steps, string page, Func<bool> wanted) {
        long began = steps.Now();
        Func<bool> go = delegate { return wanted() && steps.Now() - began < Patience; };
        lock (turn) {
            if (!wanted()) return Answer.Dropped;
            Answer opened = steps.Open();
            if (opened != Answer.Reached) return opened;
            began = steps.Now();   // Windows may have asked the person something first
        }
        IntPtr window = IntPtr.Zero;
        bool chosen = false;
        while (go()) {
            lock (turn) if (go()) try {
                IntPtr now = steps.Window();
                if (window != IntPtr.Zero && now != window) return Answer.Dropped;
                window = now;
                if (window != IntPtr.Zero) {
                    if (!steps.InReach(window)) return Answer.OutOfReach;
                    bool there = steps.Performance(window, !chosen, go);
                    if (chosen && !there) return Answer.Dropped;
                    chosen = there;
                    if (chosen && page.Length == 0) return Answer.NotFound;
                    if (chosen && go() && steps.Press(window, page, go)) return Answer.Reached;
                }
            } catch (Exception) { }   // still starting, or too busy to answer: look again
            steps.Wait(50);
        }
        return !wanted() ? Answer.Dropped : window == IntPtr.Zero ? Answer.NotOpened : Answer.NotFound;
    }
}
// What TaskManager does to the real Task Manager; a test has its own.
public class TaskManagerSteps : IDisposable {
    [ComImport, Guid("ff48dba4-60ef-4201-aa87-54103eef594e")] class CUIAutomation { }
    // Only the methods called are typed; the other entries keep the COM method order intact.
    [ComImport, Guid("30cbe57d-d9d0-452a-ab13-7ac5ac4825ee"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IUIAutomation {
        void CompareElements(); void CompareRuntimeIds(); void GetRootElement();
        IUIAutomationElement ElementFromHandle(IntPtr window);
        void ElementFromPoint(); void GetFocusedElement(); void GetRootElementBuildCache(); void ElementFromHandleBuildCache();
        void ElementFromPointBuildCache(); void GetFocusedElementBuildCache(); void CreateTreeWalker(); void ControlViewWalker();
        void ContentViewWalker(); void RawViewWalker(); void RawViewCondition(); void ControlViewCondition(); void ContentViewCondition();
        void CreateCacheRequest(); void CreateTrueCondition(); void CreateFalseCondition();
        IUIAutomationCondition CreatePropertyCondition(int property, [MarshalAs(UnmanagedType.Struct)] object value);
    }
    [ComImport, Guid("d22108aa-8ac5-49a5-837b-37bbb3d7591e"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IUIAutomationElement {
        void SetFocus(); void GetRuntimeId();
        IUIAutomationElement FindFirst(int scope, IUIAutomationCondition condition);
        void FindAll(); void FindFirstBuildCache(); void FindAllBuildCache(); void BuildUpdatedCache();
        [return: MarshalAs(UnmanagedType.Struct)] object GetCurrentPropertyValue(int property);
        void GetCurrentPropertyValueEx(); void GetCachedPropertyValue(); void GetCachedPropertyValueEx(); void GetCurrentPatternAs(); void GetCachedPatternAs();
        [return: MarshalAs(UnmanagedType.IUnknown)] object GetCurrentPattern(int pattern);
    }
    [ComImport, Guid("352ffba8-0973-437c-a61f-f64cafd81df9"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IUIAutomationCondition { }
    [ComImport, Guid("fb377fbe-8ea6-46d5-9c73-6499642d3059"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IUIAutomationInvokePattern { void Invoke(); }
    [ComImport, Guid("a8efa66a-0fda-421a-9194-38021f3578ea"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IUIAutomationSelectionItemPattern { void Select(); void AddToSelection(); void RemoveFromSelection(); int IsSelected(); }
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr window);
    [DllImport("kernel32.dll")] static extern IntPtr OpenProcess(uint access, bool inherit, uint id);
    [DllImport("advapi32.dll")] static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);
    [DllImport("advapi32.dll")] static extern bool GetTokenInformation(IntPtr token, int kind, out int value, int size, out int written);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool QueryFullProcessImageNameW(IntPtr process, int flags, System.Text.StringBuilder path, ref int length);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr handle);
    internal static bool AllowInTest;
    static string RealOne { get { return Path.Combine(Environment.SystemDirectory, "Taskmgr.exe"); } }
    readonly Stopwatch clock = Stopwatch.StartNew();
    IUIAutomation automation;
    public virtual long Now() { return clock.ElapsedMilliseconds; }
    public virtual void Wait(int milliseconds) { Thread.Sleep(milliseconds); }
    // One that is open already comes to the front, also from the taskbar or the icon by the clock.
    public virtual TaskManager.Answer Open() {
        if (!AllowInTest && (Program.SelfTest || Program.TestQuiet)) throw new InvalidOperationException("A test must not open the real Task Manager.");
        ProcessStartInfo start = new ProcessStartInfo(RealOne);
        start.WorkingDirectory = Environment.SystemDirectory;   // not the app's own folder: Task Manager would keep that from being removed
        try { using (Process opened = Process.Start(start)) { } return TaskManager.Answer.Reached; }
        catch (System.ComponentModel.Win32Exception error) { return error.NativeErrorCode == 1223 ? TaskManager.Answer.Dropped : TaskManager.Answer.NotOpened; }   // 1223: the person said no to Windows' question
    }
    public virtual IntPtr Window() {
        IntPtr window = IntPtr.Zero;
        for (int i = 0; i < 50 && (window = Native.FindWindowEx(IntPtr.Zero, window, "TaskManagerWindow", null)) != IntPtr.Zero; i++)
            if (IsWindowVisible(window) && !IsIconic(window) && IsGenuine(window, RealOne)) return window;
        return IntPtr.Zero;
    }
    // Any program can give its window that name. The meter often runs as administrator, so it only deals with this one file.
    internal static bool IsGenuine(IntPtr window, string program) {
        uint pid;
        Native.GetWindowThreadProcessId(window, out pid);
        IntPtr process = OpenProcess(0x1000, false, pid);   // PROCESS_QUERY_LIMITED_INFORMATION
        if (process == IntPtr.Zero) return false;
        try {
            System.Text.StringBuilder path = new System.Text.StringBuilder(1024); int length = path.Capacity;
            return QueryFullProcessImageNameW(process, 0, path, ref length) && string.Equals(path.ToString(), program, StringComparison.OrdinalIgnoreCase);
        } finally { CloseHandle(process); }
    }
    // Windows keeps a program without administrator rights out of the windows of one that has them.
    public virtual bool InReach(IntPtr window) {
        if (Meter.IsAdmin()) return true;
        uint pid; int elevated, written;
        IntPtr process = IntPtr.Zero, token = IntPtr.Zero;
        Native.GetWindowThreadProcessId(window, out pid);
        try {
            process = OpenProcess(0x1000, false, pid);   // PROCESS_QUERY_LIMITED_INFORMATION
            return process != IntPtr.Zero && OpenProcessToken(process, 0x0008, out token) && GetTokenInformation(token, 20, out elevated, 4, out written) && elevated == 0;   // TOKEN_QUERY, TokenElevation
        } finally { if (token != IntPtr.Zero) CloseHandle(token); if (process != IntPtr.Zero) CloseHandle(process); }
    }
    // Finds one part of the window by its inner name and hands it over; false when it isn't there (yet).
    internal bool With(IntPtr window, string name, Func<IUIAutomationElement, bool> use) {
        if (automation == null) automation = (IUIAutomation)new CUIAutomation();
        IUIAutomationElement root = null, found = null; IUIAutomationCondition named = null;
        try {
            root = automation.ElementFromHandle(window);
            named = automation.CreatePropertyCondition(30011, name);   // AutomationId
            found = root.FindFirst(4, named);                          // anywhere below the window
            return found != null && use(found);
        } finally {
            if (found != null) Marshal.ReleaseComObject(found);
            if (named != null) Marshal.ReleaseComObject(named);
            if (root != null) Marshal.ReleaseComObject(root);
        }
    }
    // Whether the Performance tab is showing. choose: go there first. go is asked again right before anything is pressed,
    // because finding the button can take a while.
    public virtual bool Performance(IntPtr window, bool choose, Func<bool> go) {
        return With(window, "PerformanceItem", delegate(IUIAutomationElement tab) {
            IUIAutomationSelectionItemPattern item = (IUIAutomationSelectionItemPattern)tab.GetCurrentPattern(10010);
            try {
                if (choose && item.IsSelected() == 0 && go()) item.Select();
                return item.IsSelected() != 0;
            } finally { Marshal.ReleaseComObject(item); }
        });
    }
    public virtual bool Press(IntPtr window, string page, Func<bool> go) {
        return With(window, page, delegate(IUIAutomationElement button) {
            IUIAutomationInvokePattern press = (IUIAutomationInvokePattern)button.GetCurrentPattern(10000);
            try { if (!go()) return false; press.Invoke(); return true; } finally { Marshal.ReleaseComObject(press); }
        });
    }
    public void Dispose() { if (automation != null) Marshal.ReleaseComObject(automation); automation = null; }
}

// Rectangles of the taskbar's buttons and boxes, read through Windows' native UI Automation (COM) interface.
// The managed System.Windows.Automation client leaked native memory on every scan (about 20 MB an hour,
// 2 GB after four days; measured 2026-11-21), and neither a cache request nor forced garbage collection
// stopped it. This reads only the three cached properties it needs and releases every COM object at once.
public static class TaskbarScan {
    const int BoundingRectangle = 30001, ProcessId = 30002, ControlTypeId = 30003, IsOffscreen = 30022;
    const int TreeScopeDescendants = 4, ElementModeNone = 0;
    // Button, CheckBox, ComboBox, Edit and Hyperlink control types.
    static readonly int[] ControlTypes = { 50000, 50002, 50003, 50004, 50005 };
    [ComImport, Guid("ff48dba4-60ef-4201-aa87-54103eef594e")] class CUIAutomation { }
    // Only the methods called are typed; the other entries keep the COM method order intact.
    [ComImport, Guid("30cbe57d-d9d0-452a-ab13-7ac5ac4825ee"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IUIAutomation {
        void CompareElements(); void CompareRuntimeIds(); void GetRootElement();
        IUIAutomationElement ElementFromHandle(IntPtr window);
        void ElementFromPoint(); void GetFocusedElement(); void GetRootElementBuildCache(); void ElementFromHandleBuildCache();
        void ElementFromPointBuildCache(); void GetFocusedElementBuildCache(); void CreateTreeWalker(); void ControlViewWalker();
        void ContentViewWalker(); void RawViewWalker(); void RawViewCondition(); void ControlViewCondition(); void ContentViewCondition();
        IUIAutomationCacheRequest CreateCacheRequest();
        void CreateTrueCondition(); void CreateFalseCondition();
        IUIAutomationCondition CreatePropertyCondition(int property, [MarshalAs(UnmanagedType.Struct)] object value);
        void CreatePropertyConditionEx(); void CreateAndCondition(); void CreateAndConditionFromArray(); void CreateAndConditionFromNativeArray();
        IUIAutomationCondition CreateOrCondition(IUIAutomationCondition first, IUIAutomationCondition second);
    }
    [ComImport, Guid("d22108aa-8ac5-49a5-837b-37bbb3d7591e"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IUIAutomationElement {
        void SetFocus(); void GetRuntimeId(); void FindFirst(); void FindAll(); void FindFirstBuildCache();
        IUIAutomationElementArray FindAllBuildCache(int scope, IUIAutomationCondition condition, IUIAutomationCacheRequest request);
        void BuildUpdatedCache(); void GetCurrentPropertyValue(); void GetCurrentPropertyValueEx();
        [return: MarshalAs(UnmanagedType.Struct)] object GetCachedPropertyValue(int property);
    }
    [ComImport, Guid("14314595-b4bc-4055-95f2-58f2e42c9855"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IUIAutomationElementArray { int Length(); IUIAutomationElement GetElement(int index); }
    [ComImport, Guid("352ffba8-0973-437c-a61f-f64cafd81df9"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IUIAutomationCondition { }
    [ComImport, Guid("b32a92b5-bc25-4078-9c08-d7ee95c48e03"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IUIAutomationCacheRequest {
        void AddProperty(int property); void AddPattern(); void Clone(); void GetTreeScope(); void SetTreeScope(int scope);
        void GetTreeFilter(); void SetTreeFilter(IUIAutomationCondition filter); void GetElementMode(); void SetElementMode(int mode);
    }
    static readonly object gate = new object();
    static IUIAutomation automation;
    static IUIAutomationCondition condition;
    static IUIAutomationCacheRequest request;
    static void Prepare() {
        if (automation != null) return;
        IUIAutomation created = (IUIAutomation)new CUIAutomation();
        try {
            IUIAutomationCondition any = null;
            foreach (int type in ControlTypes) {
                IUIAutomationCondition one = created.CreatePropertyCondition(ControlTypeId, type);
                any = any == null ? one : created.CreateOrCondition(any, one);
            }
            IUIAutomationCacheRequest cache = created.CreateCacheRequest();
            cache.AddProperty(BoundingRectangle); cache.AddProperty(ProcessId); cache.AddProperty(IsOffscreen);
            cache.SetElementMode(ElementModeNone);   // a snapshot only: no live link back to Explorer's elements
            condition = any; request = cache; automation = created;
        } catch (Exception) {
            Marshal.ReleaseComObject(created);   // Windows failed part-way: keep nothing half-made, try again next scan
            throw;
        }
    }
    public static List<Rectangle> Controls(IntPtr taskbar, int ownPid) {
        lock (gate) {
            Prepare();
            List<Rectangle> rects = new List<Rectangle>();
            IUIAutomationElement bar = null;
            IUIAutomationElementArray found = null;
            try {
                bar = automation.ElementFromHandle(taskbar);
                found = bar.FindAllBuildCache(TreeScopeDescendants, condition, request);
                int count = found == null ? 0 : found.Length();
                for (int i = 0; i < count; i++) {
                    IUIAutomationElement element = found.GetElement(i);
                    try {
                        object offscreen = element.GetCachedPropertyValue(IsOffscreen), process = element.GetCachedPropertyValue(ProcessId);
                        double[] box = element.GetCachedPropertyValue(BoundingRectangle) as double[];   // left, top, width, height
                        if ((offscreen is bool && (bool)offscreen) || (process is int && (int)process == ownPid)) continue;
                        if (box == null || box.Length < 4 || box[2] <= 0 || box[3] <= 0) continue;
                        rects.Add(Rectangle.FromLTRB((int)Math.Floor(box[0]), (int)Math.Floor(box[1]), (int)Math.Ceiling(box[0] + box[2]), (int)Math.Ceiling(box[1] + box[3])));
                    } finally { Marshal.ReleaseComObject(element); }
                }
            } finally {
                if (found != null) Marshal.ReleaseComObject(found);
                if (bar != null) Marshal.ReleaseComObject(bar);
            }
            return rects;
        }
    }
}
public class Settings {
    // The settings file's own format: 2 since 1.3.1 (files from before have no such field and read as 0). New versions
    // only add fields, so an older build still opens a newer file.
    public int Version = Meter.SettingsFormat;
    public string Adapter = "auto";
    public int Offset = 0;
    public bool Light = false;
    public bool Locked = false;
    public bool AutoTheme = false;      // follow the Windows taskbar theme for text colour
    public bool ColorAlerts = true;     // amber/red values at high load
    public bool HoverDetails = true;    // top-3 popup
    public bool ShowNetwork = true, ShowCpuGpu = true, ShowMemory = true;
    public bool ShowPower = false;      // watts behind CPU and GPU (this and Disks added in 1.5.0)
    public List<string> Disks = new List<string>();   // up to two disks on the meter, each by its first drive letter ("C:"); none = no disk column. Replaced, never changed in place
    public bool ShowCoolerBoost = true; // the fan button, on laptops that have Cooler Boost (added in 1.7.0)
    public int Interval = 1000;         // milliseconds: 500, 1000 or 2000
    public bool AllTaskbars = true;     // also show on taskbars of other monitors
    public int SecondaryOffset = 0;     // drag offset for other monitors without their own entry (settings from before 1.1.0)
    public List<MonitorOffset> MonitorOffsets = new List<MonitorOffset>();   // drag offset per extra monitor
    public string UsageDate = "";       // the day the data totals below belong to (yyyy-MM-dd, local time)
    public long UsageUp, UsageDown;     // bytes uploaded / downloaded that day on the measured adapter
    public string LastVersion = "";     // the version that last ran with these settings; a change means the app was just updated (added in 1.2.0)
    public string NewsFrom = "";        // the version this one was updated from, so About can open the same What's new again; "" = never updated (added in 1.4.1)
    public string UpdatingTo = "";      // the version whose installer was started last; if another one runs after that, the update failed (added in 1.5.1)
    public bool TourSeen = false;       // the first-run tour has been shown (added in 1.3.0)
    public bool FreeOn = false;         // "Data used by apps" shows the hours with free data in a paler colour (these three added in 1.4.0)
    public int FreeFrom = 23, FreeUntil = 7;   // those hours, 0 to 23; they may run across midnight
    public List<string> LeftOut = new List<string>();   // apps that "Data used by apps" and today's total leave out, by name (added in 1.4.0); replaced, never changed in place
}
public class MonitorOffset { public string Monitor = ""; public int Offset; }
// Puts the settings on disk away from the window's thread: one save at a time, always the newest, and none when nothing
// changed since the last one.
public sealed class SettingsKeeper {
    internal Action<string, byte[]> Write = Meter.WriteFile;   // a test has a slow disk
    readonly object gate = new object(), disk = new object();
    byte[] last, next;   // what was asked for last; what still has to be written
    bool busy;
    internal bool Idle { get { lock (gate) return !busy; } }
    // failed hears of an error, on another thread. After one the same settings count as not saved.
    public void Save(string path, byte[] content, Action<Exception> failed) {
        lock (gate) {
            if (last != null && last.SequenceEqual(content)) return;
            last = next = content;
            if (busy) return;   // the one under way takes this one along
            busy = true;
        }
        ThreadPool.QueueUserWorkItem(delegate {
            while (true) {
                Exception error = null;
                lock (disk) {   // taken before looking what is next, so nothing older can follow what SaveNow writes
                    byte[] now;
                    lock (gate) { now = next; next = null; if (now == null) { busy = false; return; } }
                    try { Write(path, now); } catch (Exception e) { error = e; lock (gate) if (last == now) last = null; }
                }
                if (error != null) try { failed(error); } catch (Exception) { }
            }
        });
    }
    // Before the app ends: waits for the one under way and writes the last word itself.
    public void SaveNow(string path, byte[] content) {
        lock (disk) {
            lock (gate) { if (next == null && last != null && last.SequenceEqual(content)) return; next = null; last = content; }   // it is on the disk already
            Write(path, content);
        }
    }
}
public class Rate {
    public double Up, Down;
    public long BytesUp, BytesDown;     // bytes moved since the previous reading (for the daily total)
    public string Name = "No connected adapter";
    public string Error = "";
}
public class Counter {
    public long Sent, Received;
    public Counter(long sent, long received) { Sent = sent; Received = received; }
}
public class Sampler {
    readonly Dictionary<string, Counter> previous = new Dictionary<string, Counter>();
    readonly Stopwatch clock = Stopwatch.StartNew();
    double last;
    readonly object gate = new object();
    public static double Speed(long before, long after, double seconds) {
        return seconds <= 0 || after < before ? 0 : (after - before) / seconds / 1000000.0;
    }
    public void Reset() { lock (gate) { previous.Clear(); last = clock.Elapsed.TotalSeconds; listedAt = double.MinValue; } }
    public static NetworkInterface[] Interfaces() { return NetworkInterface.GetAllNetworkInterfaces(); }
    // Listing adapters (and their gateways) is the slow part of a reading, so the chosen adapters are kept
    // for 10 s, or until Windows reports a network change. Their byte counters are still read fresh each time.
    NetworkInterface[] chosenCache;
    string chosenFor;
    double listedAt = double.MinValue;
    volatile bool networkChanged;
    public Sampler() {
        try { NetworkChange.NetworkAddressChanged += delegate { networkChanged = true; }; NetworkChange.NetworkAvailabilityChanged += delegate { networkChanged = true; }; }
        catch (Exception) { }
    }
    internal static bool Physical(NetworkInterface n) {
        return Rank(n.NetworkInterfaceType) < 3 && !NamedVirtual(n.Name + " " + n.Description);
    }
    // The order in which "Automatic" prefers connections: cable, Wi-Fi, mobile broadband (a SIM card in the PC or a USB stick); 3 = not a real one.
    internal static int Rank(NetworkInterfaceType type) { return type == NetworkInterfaceType.Ethernet ? 0 : type == NetworkInterfaceType.Wireless80211 ? 1 : type == NetworkInterfaceType.Wwanpp || type == NetworkInterfaceType.Wwanpp2 ? 2 : 3; }
    // A chosen adapter that isn't in this PC (its driver was installed again, a USB adapter is unplugged, a VPN is off): the
    // automatic choice until it is back, in place of zeros for good.
    internal static string Existing(string selected, IEnumerable<string> ids) { return selected == "auto" || selected == "physical" || ids.Contains(selected) ? selected : "auto"; }
    internal static bool NamedVirtual(string name) {
        string s = name.ToLowerInvariant();
        return new string[] { "virtual", "vethernet", "hyper-v", "vmware", "virtualbox", "tap-", "tunnel", "vpn", "wintun" }.Any(s.Contains);
    }
    public Rate Read(string selected) { lock (gate) return ReadCore(selected); }
    internal static Counter Counted(IPInterfaceStatistics stats) { return new Counter(stats.BytesSent, stats.BytesReceived); }
    // Adds what one adapter moved between two readings.
    internal static void Add(Rate result, Counter old, Counter current, double elapsed) {
        result.Up += Speed(old.Sent, current.Sent, elapsed);
        result.Down += Speed(old.Received, current.Received, elapsed);
        if (current.Sent >= old.Sent) result.BytesUp += current.Sent - old.Sent;
        if (current.Received >= old.Received) result.BytesDown += current.Received - old.Received;
    }
    Rate ReadCore(string selected) {
        Rate result = new Rate();
        double now = clock.Elapsed.TotalSeconds, elapsed = now - last;
        last = now;
        HashSet<string> seen = new HashSet<string>();
        try {
            if (chosenCache == null || networkChanged || selected != chosenFor || now - listedAt > 10) {
                networkChanged = false;
                NetworkInterface[] every = Interfaces();
                string use = Existing(selected, every.Select(n => n.Id));
                NetworkInterface[] up = every.Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback).ToArray();
                IEnumerable<NetworkInterface> list;
                if (use == "auto") {
                    // Prefer a connected physical adapter with a gateway; a single adapter avoids VPN double counting.
                    NetworkInterface[] physical = up.Where(Physical).OrderBy(n => Rank(n.NetworkInterfaceType)).ThenBy(n => n.Id).ToArray();
                    NetworkInterface primary = physical.FirstOrDefault(n => n.GetIPProperties().GatewayAddresses.Any(g => !g.Address.Equals(System.Net.IPAddress.Any) && !g.Address.Equals(System.Net.IPAddress.IPv6Any))) ?? physical.FirstOrDefault();
                    list = primary == null ? new NetworkInterface[0] : new[] { primary };
                } else if (use == "physical") list = up.Where(Physical);
                else list = up.Where(n => n.Id == use);
                chosenCache = list.ToArray(); chosenFor = selected; listedAt = now;
            }
            IEnumerable<NetworkInterface> chosen = chosenCache;
            List<string> names = new List<string>();
            foreach (NetworkInterface n in chosen) {
                try {
                    Counter current = Counted(n.GetIPStatistics()), old;
                    if (previous.TryGetValue(n.Id, out old)) Add(result, old, current, elapsed);
                    previous[n.Id] = current;
                    seen.Add(n.Id); names.Add(n.Name);
                } catch (NetworkInformationException) { result.Error = "Adapter counters unavailable"; chosenCache = null; }
            }
            foreach (string id in previous.Keys.Where(id => !seen.Contains(id)).ToArray()) previous.Remove(id);
            if (names.Count > 0) result.Name = string.Join(" + ", names);
        } catch (Exception e) { result.Error = e.Message; previous.Clear(); chosenCache = null; }
        return result;
    }
}
static class Native {
    public delegate void WinEventCallback(IntPtr hook, uint eventType, IntPtr window, int objectId, int childId, uint thread, uint time);
    [DllImport("user32.dll")] public static extern IntPtr SetWinEventHook(uint minimum, uint maximum, IntPtr module, WinEventCallback callback, uint process, uint thread, uint flags);
    [DllImport("user32.dll")] public static extern bool UnhookWinEvent(IntPtr hook);
    [StructLayout(LayoutKind.Sequential)] public struct Rect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr FindWindow(string cls, string name);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string cls, string name);
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr window, out Rect r);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] public static extern bool IsZoomed(IntPtr window);
    [DllImport("user32.dll")] public static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll")] public static extern bool IsWindow(IntPtr window);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern uint RegisterWindowMessage(string name);
    [DllImport("user32.dll")] static extern bool ChangeWindowMessageFilter(uint message, uint action);
    // Explorer tells every program when it has made a new taskbar, and the icon by the clock is put back on that word.
    // Windows keeps it from a program with administrator rights unless the program asks for it.
    public static void HearNewTaskbar() { try { ChangeWindowMessageFilter(RegisterWindowMessage("TaskbarCreated"), 1); } catch (Exception) { } }
    [DllImport("user32.dll")] public static extern bool ChangeWindowMessageFilterEx(IntPtr window, uint message, uint action, IntPtr info);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern bool SetProp(IntPtr window, string name, IntPtr data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr GetProp(IntPtr window, string name);
    // Every top-level window, in whatever layer Windows keeps it. EnumWindows leaves out the layers above the ordinary
    // one, and the meter can be in one of those: it belongs to the taskbar, which Windows lifts together with Start.
    public static List<IntPtr> TopWindows() {
        return Walk(delegate(IntPtr after) {
            IntPtr next = FindWindowEx(IntPtr.Zero, after, null, null);
            return next == IntPtr.Zero && after != IntPtr.Zero && !IsWindow(after) ? Gone : next;
        });
    }
    internal static readonly IntPtr Gone = new IntPtr(-1);
    // Goes from window to window. Windows close and change places meanwhile, so it starts again when the one it stood on
    // is gone, and ends only when a whole round brought nothing new.
    internal static List<IntPtr> Walk(Func<IntPtr, IntPtr> next) {
        List<IntPtr> all = new List<IntPtr>(); HashSet<IntPtr> seen = new HashSet<IntPtr>();
        for (int round = 0; round < 10; round++) {
            int before = all.Count; IntPtr window = IntPtr.Zero;
            for (int step = 0; step < 20000; step++) {
                window = next(window);
                if (window == IntPtr.Zero || window == Gone) break;
                if (seen.Add(window)) all.Add(window);
            }
            if (window == IntPtr.Zero && all.Count == before) break;
        }
        return all;
    }
    // The windows of every running meter of this kind (one per screen), also of one running as administrator.
    public static List<IntPtr> Meters() { return TopWindows().FindAll(delegate(IntPtr window) { return GetProp(window, MeterProperty) != IntPtr.Zero; }); }
    // A private message (instead of WM_CLOSE) plus a window property identify the meter without relying on its title.
    public static readonly uint ExitMessage = RegisterWindowMessage(Program.Id + ".Exit.v1");
    public const string MeterProperty = Program.Id + ".Meter.v1";
    [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int w, int h, uint flags);
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("kernel32.dll")] public static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll")] public static extern bool TerminateProcess(IntPtr process, uint code);
    [StructLayout(LayoutKind.Sequential)] public struct NotifyIconId { public int Size; public IntPtr Window; public uint Id; public Guid Item; }
    [DllImport("shell32.dll")] public static extern int Shell_NotifyIconGetRect(ref NotifyIconId icon, out Rect where);
    // When this copy's meter window was made (Environment.TickCount), so a second copy can tell a start by hand from a double start at sign-in.
    public const string StartedProperty = Program.Id + ".Started.v1";
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] public static extern int GetWindowLong(IntPtr window, int index);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetClassName(IntPtr window, System.Text.StringBuilder name, int capacity);
    [DllImport("user32.dll")] public static extern uint GetDpiForWindow(IntPtr window);
    [DllImport("user32.dll")] public static extern bool SetLayeredWindowAttributes(IntPtr window, uint key, byte alpha, uint flags);
    [DllImport("user32.dll")] public static extern bool SystemParametersInfoW(uint action, uint size, ref int value, uint change);
    [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);
    [DllImport("user32.dll")] public static extern bool SetProcessDpiAwarenessContext(IntPtr context);
    [DllImport("user32.dll")] public static extern IntPtr GetWindow(IntPtr window, uint command);
    [DllImport("user32.dll", EntryPoint="SetWindowLongPtrW", SetLastError=true)] static extern IntPtr SetWindowLongPtr64(IntPtr window, int index, IntPtr value);
    [DllImport("user32.dll", EntryPoint="SetWindowLongW", SetLastError=true)] static extern int SetWindowLong32(IntPtr window, int index, int value);
    public static void SetOwner(IntPtr window, IntPtr owner) {
        if (IntPtr.Size == 8) SetWindowLongPtr64(window, -8, owner);
        else SetWindowLong32(window, -8, owner.ToInt32());
    }
    // Ties the window to its owner if it isn't yet. False = Windows refused.
    public static bool Attach(IntPtr window, IntPtr owner) {
        if (GetWindow(window, 4) == owner) return true;
        SetOwner(window, owner);
        return GetWindow(window, 4) == owner;
    }
    // On top of everything, without moving, sizing or activating it. 0x0200 (no owner z-order) matters: the meter's owner is
    // Explorer's taskbar, and without it every raise pulled the taskbar to the front as well.
    public static void Raise(IntPtr window) { SetWindowPos(window, new IntPtr(-1), 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010 | 0x0200 | 0x0400); }
    [StructLayout(LayoutKind.Sequential)] public struct Position { public int X, Y; public Position(int x, int y) { X=x; Y=y; } }
    [StructLayout(LayoutKind.Sequential)] public struct Dimensions { public int Width, Height; public Dimensions(int w, int h) { Width=w; Height=h; } }
    [StructLayout(LayoutKind.Sequential, Pack=1)] public struct Blend { public byte Operation, Flags, Alpha, Format; }
    [DllImport("user32.dll")] public static extern IntPtr GetDC(IntPtr window);
    [DllImport("user32.dll")] public static extern int ReleaseDC(IntPtr window, IntPtr dc);
    [DllImport("gdi32.dll")] public static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] public static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
    [DllImport("gdi32.dll")] public static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")] public static extern bool DeleteDC(IntPtr dc);
    [StructLayout(LayoutKind.Sequential)] public struct BitmapInfoHeader {
        public int Size, Width, Height; public short Planes, BitCount; public int Compression, SizeImage, XPels, YPels, ClrUsed, ClrImportant;
    }
    [DllImport("gdi32.dll")] public static extern IntPtr CreateDIBSection(IntPtr dc, ref BitmapInfoHeader info, uint usage, out IntPtr bits, IntPtr section, uint offset);
    [DllImport("gdi32.dll")] public static extern bool GdiFlush();
    [DllImport("user32.dll", SetLastError=true)] public static extern bool UpdateLayeredWindow(IntPtr window, IntPtr dst, ref Position position, ref Dimensions size, IntPtr src, ref Position origin, uint key, ref Blend blend, uint flags);
}
// Lists the PC's graphics adapters and picks the main one: the adapter with the most memory of its own
// (the same one NVML reports VRAM for), so GPU and VRAM figures can ignore an integrated GPU beside a real card.
public static class GpuAdapter {
    public sealed class Info {
        public string Key, Name;
        public uint Vendor;
        public ulong Dedicated, Shared;
        public bool IsNvidia { get { return Vendor == 0x10DE; } }
        public bool IsAmd { get { return Vendor == 0x1002 || Vendor == 0x1022; } }
        // Integrated graphics have little or no memory of their own and borrow system RAM, so their "VRAM"
        // is everything they hold against everything they may take (Task Manager's "GPU memory" line).
        public bool UsesShared { get { return Dedicated < SharedBelow; } }
        public ulong Total { get { return UsesShared ? Dedicated + Shared : Dedicated; } }
    }
    public const ulong SharedBelow = 1UL << 30;   // under 1 GB of its own memory = integrated graphics
    static volatile List<Info> all = new List<Info>();   // replaced, never changed in place
    static volatile Info main;
    public static Info Main { get { Detect(); return main; } }
    public static Info[] All { get { Detect(); return all.ToArray(); } }
    // Test hook (--vram-probe and the screenshot helper): read another adapter through the meter's own code.
    public static void Use(Info adapter) { Detect(); main = adapter; }
    public static Info Pick(IEnumerable<Info> adapters) {
        Info best = null;
        foreach (Info a in adapters)
            if (best == null || a.Dedicated > best.Dedicated || (a.Dedicated == best.Dedicated && a.Shared > best.Shared)) best = a;
        return best;
    }
    public static string CleanName(string description) {
        string text = (description ?? "").Replace("(R)", "").Replace("(TM)", "").Replace("(tm)", "").Replace("NVIDIA GeForce ", "").Replace("NVIDIA ", "").Replace("AMD Radeon", "Radeon");
        while (text.Contains("  ")) text = text.Replace("  ", " ");
        return text.Trim();
    }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] struct Desc1 {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Description;
        public uint VendorId, DeviceId, SubSysId, Revision;
        public UIntPtr DedicatedVideoMemory, DedicatedSystemMemory, SharedSystemMemory;
        public uint LuidLow; public int LuidHigh;
        public uint Flags;
    }
    // Only GetDesc1/EnumAdapters1 are called; the other entries keep the COM method order intact.
    [ComImport, Guid("29038f61-3839-4626-91fd-086879011a05"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAdapter1 {
        void SetPrivateData(); void SetPrivateDataInterface(); void GetPrivateData(); void GetParent();
        void EnumOutputs(); void GetDesc(); void CheckInterfaceSupport();
        [PreserveSig] int GetDesc1(out Desc1 desc);
    }
    [ComImport, Guid("770aae78-f26f-4dba-a829-253c83d1b387"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IFactory1 {
        void SetPrivateData(); void SetPrivateDataInterface(); void GetPrivateData(); void GetParent();
        void EnumAdapters(); void MakeWindowAssociation(); void GetWindowAssociation(); void CreateSwapChain(); void CreateSoftwareAdapter();
        [PreserveSig] int EnumAdapters1(uint index, out IAdapter1 adapter);
    }
    [DllImport("dxgi.dll")] static extern int CreateDXGIFactory1(ref Guid id, out IntPtr factory);
    static readonly object gate = new object();
    static volatile bool detected;
    // Performance-counter instance names identify adapters as "luid_0xHIGH_0xLOW".
    public static string Format(int high, uint low) { return "luid_0x" + high.ToString("X8", CultureInfo.InvariantCulture) + "_0x" + low.ToString("X8", CultureInfo.InvariantCulture); }
    public static string Key { get { Info adapter = Main; return adapter != null ? adapter.Key : null; } }
    public static string ShortName { get { Info adapter = Main; return adapter != null && adapter.Name.Length > 0 ? adapter.Name : null; } }
    // Only the very first look waits for Windows. While the list is read again the meter goes on with the one it has.
    static void Detect() { if (detected) return; lock (gate) { if (detected) return; try { Enumerate(); } finally { detected = true; } } }
    // A graphics driver restart or update gives the adapters new ids, so the list can be read again.
    public static void Redetect() { lock (gate) { try { Enumerate(); } finally { detected = true; } } }
    // Leaves the previous list in place if Windows cannot be asked.
    static void Enumerate() {
        {
            List<Info> found = new List<Info>();
            IFactory1 factory = null;
            try {
                Guid id = typeof(IFactory1).GUID;
                IntPtr raw;
                if (CreateDXGIFactory1(ref id, out raw) != 0 || raw == IntPtr.Zero) return;
                factory = (IFactory1)Marshal.GetObjectForIUnknown(raw);
                Marshal.Release(raw);
                for (uint index = 0; index < 16; index++) {
                    IAdapter1 adapter;
                    if (factory.EnumAdapters1(index, out adapter) != 0 || adapter == null) break;
                    try {
                        Desc1 desc;
                        // Flag 2 marks a software adapter (Microsoft Basic Render Driver), which is not a graphics card.
                        if (adapter.GetDesc1(out desc) == 0 && (desc.Flags & 2) == 0) {
                            Info info = new Info();
                            info.Key = Format(desc.LuidHigh, desc.LuidLow);
                            info.Name = CleanName(desc.Description);
                            info.Vendor = desc.VendorId;
                            // Memory that is the card's alone: its own chips plus any RAM set aside for it at start-up.
                            info.Dedicated = desc.DedicatedVideoMemory.ToUInt64() + desc.DedicatedSystemMemory.ToUInt64();
                            info.Shared = desc.SharedSystemMemory.ToUInt64();
                            found.Add(info);
                        }
                    } finally { Marshal.ReleaseComObject(adapter); }
                }
            } catch (Exception) { return; }
            finally { if (factory != null) Marshal.ReleaseComObject(factory); }
            all = found; main = Pick(found);
        }
    }
}
public sealed class HardwareUsage {
    [StructLayout(LayoutKind.Sequential)] struct MemoryStatus {
        public uint Length, Load;
        public ulong TotalPhysical, AvailablePhysical, TotalPageFile, AvailablePageFile, TotalVirtual, AvailableVirtual, AvailableExtendedVirtual;
    }
    [StructLayout(LayoutKind.Sequential)] struct GpuMemory { public ulong Total, Free, Used; }
    [DllImport("kernel32.dll")] static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);
    [DllImport("nvml.dll", CallingConvention=CallingConvention.Cdecl)] static extern int nvmlInit_v2();
    [DllImport("nvml.dll", CallingConvention=CallingConvention.Cdecl)] static extern int nvmlDeviceGetCount_v2(out uint count);
    [DllImport("nvml.dll", CallingConvention=CallingConvention.Cdecl)] static extern int nvmlDeviceGetHandleByIndex_v2(uint index, out IntPtr device);
    [DllImport("nvml.dll", CallingConvention=CallingConvention.Cdecl)] static extern int nvmlDeviceGetMemoryInfo(IntPtr device, out GpuMemory memory);
    [DllImport("nvml.dll", CallingConvention=CallingConvention.Cdecl)] static extern int nvmlDeviceGetTemperature(IntPtr device, int sensor, out uint celsius);
    [DllImport("nvml.dll", CallingConvention=CallingConvention.Cdecl)] static extern int nvmlDeviceGetPowerUsage(IntPtr device, out uint milliwatts);
    [DllImport("nvml.dll", CallingConvention=CallingConvention.Cdecl)] static extern int nvmlShutdown();
    bool nvmlReady, nvmlMissing, nvmlLoaded;
    long nvmlRetryAt;   // after a failure the driver library is asked again at most once a minute (it is a heavy call)
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern IntPtr LoadLibraryExW(string path, IntPtr file, uint flags);
    // Load the driver's own nvml.dll by full path first, so a stray copy beside the executable is never used.
    static bool LoadNvml() {
        string[] candidates = {
            Path.Combine(Environment.SystemDirectory, "nvml.dll"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"NVIDIA Corporation\NVSMI\nvml.dll") };
        foreach (string path in candidates)
            if (File.Exists(path) && LoadLibraryExW(path, IntPtr.Zero, 0x00000008) != IntPtr.Zero) return true;
        return false;
    }
    [DllImport("pdh.dll", CharSet = CharSet.Unicode)] static extern uint PdhOpenQueryW(string source, IntPtr user, out IntPtr query);
    [DllImport("pdh.dll", CharSet = CharSet.Unicode)] static extern uint PdhAddEnglishCounterW(IntPtr query, string path, IntPtr user, out IntPtr counter);
    [DllImport("pdh.dll")] static extern uint PdhCollectQueryData(IntPtr query);
    [DllImport("pdh.dll", CharSet = CharSet.Unicode)] static extern uint PdhGetFormattedCounterArrayW(IntPtr counter, uint format, ref uint size, out uint count, IntPtr items);
    [DllImport("pdh.dll")] static extern uint PdhCloseQuery(IntPtr query);

    // Reads every instance of a wildcard counter as doubles (PDH_FMT_DOUBLE | PDH_FMT_NOCAP100).
    static Dictionary<string, double> ReadCounterArray(IntPtr counter) {
        Dictionary<string, double> result = new Dictionary<string, double>();
        uint size = 0, count;
        if (PdhGetFormattedCounterArrayW(counter, 0x8200, ref size, out count, IntPtr.Zero) != 0x800007D2 || size == 0) return result;
        lock (CounterGate) {
            if (size > CounterBufferSize) {
                if (CounterBuffer != IntPtr.Zero) Marshal.FreeHGlobal(CounterBuffer);
                CounterBuffer = IntPtr.Zero; CounterBufferSize = 0;
                CounterBuffer = Marshal.AllocHGlobal((int)size); CounterBufferSize = size;
            }
            IntPtr buffer = CounterBuffer;
            if (PdhGetFormattedCounterArrayW(counter, 0x8200, ref size, out count, buffer) != 0) return result;
            for (int i = 0; i < count; i++) {
                // PDH_FMT_COUNTERVALUE_ITEM_W: name pointer, then CStatus at 8 and the double at 16 (24 bytes per item).
                IntPtr item = IntPtr.Add(buffer, i * 24);
                uint status = (uint)Marshal.ReadInt32(item, 8);
                if (status != 0 && status != 1) continue;
                string instance = Marshal.PtrToStringUni(Marshal.ReadIntPtr(item, 0));
                if (instance != null) result[instance] = BitConverter.Int64BitsToDouble(Marshal.ReadInt64(item, 16));
            }
        }
        return result;
    }
    // A few of Windows' own counters that are read together. When they can't be opened (missing on this PC, or not ready
    // right after sign-in) they are tried again once a minute.
    sealed class Counters {
        readonly string[] paths;
        readonly IntPtr[] handles;
        IntPtr query;
        long retryAt;
        int failed;
        public bool Open { get { return query != IntPtr.Zero; } }
        // Also when nobody looks at them any more: a rate would otherwise be the average since the last look.
        public void Close() {
            if (query != IntPtr.Zero) PdhCloseQuery(query);
            query = IntPtr.Zero; retryAt = 0; failed = 0;
        }
        public Counters(params string[] what) { paths = what; handles = new IntPtr[what.Length]; }
        // One dictionary (instance -> value) per path; null when there is nothing to read.
        public Dictionary<string, double>[] Read() {
            if (query == IntPtr.Zero) {
                if (retryAt != 0 && Stopwatch.GetTimestamp() < retryAt) return null;
                retryAt = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 60;
                IntPtr opened;
                if (PdhOpenQueryW(null, IntPtr.Zero, out opened) != 0) return null;
                for (int i = 0; i < paths.Length; i++) if (PdhAddEnglishCounterW(opened, paths[i], IntPtr.Zero, out handles[i]) != 0) { PdhCloseQuery(opened); return null; }
                query = opened;
            }
            if (PdhCollectQueryData(query) == 0) {
                Dictionary<string, double>[] values = handles.Select(handle => ReadCounterArray(handle)).ToArray();
                if (values.Any(value => value.Count > 0)) { failed = 0; return values; }   // read, but nothing in it: that counts as a miss too
            }
            if (++failed >= 5) { Close(); retryAt = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 60; }   // start afresh a minute later
            return null;
        }
    }
    // ---- Disk activity: how much of the time a disk was busy, as Task Manager's "Active time" ----
    readonly Counters disks = new Counters(@"\PhysicalDisk(*)\% Idle Time", @"\PhysicalDisk(*)\Disk Read Bytes/sec", @"\PhysicalDisk(*)\Disk Write Bytes/sec");
    public volatile string[] DiskKeys = new string[0];             // which disks to read; set by the meter
    public volatile DiskUse[] Disks = new DiskUse[0];              // the same disks, in the same order
    public volatile string[] DoubleDisks;                          // two drive letters that turned out to be the same disk (see DiskList.Double)
    internal static DiskUse[] DisksFrom(string[] keys, Dictionary<string, double> idle, Dictionary<string, double> read, Dictionary<string, double> written) {
        return keys.Select(delegate(string key) {
            DiskUse use = new DiskUse(); use.Key = key;
            foreach (KeyValuePair<string, double> entry in idle) if (DiskList.IsOn(entry.Key, key)) {
                // A drive that is spread over several disks shows the busiest of them.
                double busy = 100 - entry.Value, value;
                if (use.Busy == "—" || busy > use.Share) { use.Share = busy; use.Busy = Percent(busy); use.Number = DiskList.Number(entry.Key); }
                use.Read += read.TryGetValue(entry.Key, out value) ? value : double.NaN;   // one unknown part makes the whole unknown
                use.Written += written.TryGetValue(entry.Key, out value) ? value : double.NaN;
            }
            return use;
        }).ToArray();
    }
    void ReadDisks() {
        string[] keys = DiskKeys;
        if (keys.Length == 0) { disks.Close(); Disks = new DiskUse[0]; return; }
        Dictionary<string, double> none = new Dictionary<string, double>();
        Dictionary<string, double>[] values = disks.Read() ?? new[] { none, none, none };
        if (DiskList.Double(keys, values[0].Keys).Length > 0) DoubleDisks = keys;
        Disks = DisksFrom(keys, values[0], values[1], values[2]);
    }
    // ---- Power: the processor through Windows' energy meter (Intel's and AMD's own count, "RAPL"), an NVIDIA card through its driver ----
    readonly Counters energy = new Counters(@"\Energy Meter(*)\Power");
    public volatile bool WantPower;                                // set by the meter
    public volatile string CpuPower = "—", GpuPower = "—";
    internal static string Watts(double milliwatts) {
        double watts = Math.Round(milliwatts / 1000);
        return milliwatts <= 0 || watts > 5000 ? "—" : watts.ToString(CultureInfo.InvariantCulture) + " W";
    }
    // "PKG" is the whole processor; the other lines are parts of it. A PC with two processors has two.
    internal static string ProcessorPower(Dictionary<string, double> meters) {
        return Watts(meters.Where(entry => entry.Key.EndsWith("_PKG", StringComparison.OrdinalIgnoreCase)).Sum(entry => entry.Value));
    }
    void ReadCpuPower() {
        if (!WantPower) { energy.Close(); CpuPower = "—"; return; }
        Dictionary<string, double>[] values = energy.Read();
        CpuPower = values == null ? "—" : ProcessorPower(values[0]);
    }
    // ---- Processor temperature: the heat sensor that the PC itself reports to Windows, in tenths of a kelvin ----
    readonly Counters heat = new Counters(@"\Thermal Zone Information(*)\High Precision Temperature");
    readonly HeatSensor sensor = new HeatSensor();
    long heatAt;
    public volatile bool WantHeat = true;                          // off when the popups are off
    public volatile bool WatchHeat;                                // the CPU popup is open: every reading, not every ten seconds
    public volatile int CpuTemperature = -1;                       // degrees Celsius, -1 when unknown
    void ReadHeat() {
        if (!WantHeat) { CpuTemperature = -1; return; }
        if (heatAt != 0 && !WatchHeat && Stopwatch.GetTimestamp() - heatAt < Stopwatch.Frequency * 10) return;
        heatAt = Stopwatch.GetTimestamp();
        Dictionary<string, double>[] values = heat.Read();
        string zone = null;
        int celsius = values == null ? -1 : HeatSensor.Processor(values[0], out zone);
        CpuTemperature = sensor.Believe(zone, celsius);
    }
    static readonly object CounterGate = new object();
    static IntPtr CounterBuffer;
    static uint CounterBufferSize;
    // GPU engine use through the counter alone; the slower way is only for the minutes in which that can't be opened.
    readonly Counters gpuEngines = new Counters(@"\GPU Engine(*)\Utilization Percentage");
    string ReadGpu() {
        string adapterKey = GpuAdapter.Key;
        Dictionary<string, double>[] read = gpuEngines.Read();
        if (read == null) return gpuEngines.Open ? "—" : ReadGpuCategory(adapterKey);
        Dictionary<string, double> values = read[0];
        var engines = new Dictionary<string, double>();
        foreach (KeyValuePair<string, double> entry in values) {
            string name = entry.Key;
            if (adapterKey != null && name.IndexOf(adapterKey, StringComparison.OrdinalIgnoreCase) < 0) continue;
            int adapter = name.IndexOf("_luid_", StringComparison.OrdinalIgnoreCase);
            int type = name.IndexOf("_engtype_", StringComparison.OrdinalIgnoreCase);
            if (adapter < 0 || type <= adapter) continue;
            string engine = name.Substring(adapter, type - adapter);
            double usage;
            engines.TryGetValue(engine, out usage);
            engines[engine] = usage + entry.Value;
        }
        if (engines.Count == 0 && adapterKey != null) AdapterMissed(ref engineMisses);
        else if (engines.Count > 0) engineMisses = 0;   // "five in a row", not "five ever"
        if (adapterKey == null) NoMainCard();
        return engines.Count == 0 ? "—" : Percent(engines.Values.Max());
    }
    [DllImport("kernel32.dll")]
    static extern bool GetSystemTimes(out long idle, out long kernel, out long user);
    long lastIdle, lastTotal;
    Dictionary<string, CounterSample> lastGpu = new Dictionary<string, CounterSample>();
    int busy;
    public volatile string Cpu = "—", Gpu = "—", Ram = "—", Vram = "—";
    public ulong VramUsed, VramTotal, RamUsed, RamTotal;
    public volatile int GpuTemperature = -1;   // degrees Celsius of the main NVIDIA GPU, -1 when unknown

    string ReadRam() {
        var status = new MemoryStatus();
        status.Length = (uint)Marshal.SizeOf(typeof(MemoryStatus));
        if (!GlobalMemoryStatusEx(ref status) || status.TotalPhysical == 0) return "—";
        RamTotal = status.TotalPhysical; RamUsed = status.TotalPhysical - status.AvailablePhysical;
        return Percent(100.0 * RamUsed / RamTotal);
    }
    readonly Counters gpuMemory = new Counters(@"\GPU Adapter Memory(*)\Dedicated Usage", @"\GPU Adapter Memory(*)\Shared Usage");
    long redetectAt;
    int engineMisses, memoryMisses;   // each reading counts its own, so one that works never hides that the other finds nothing
    // Five readings in a row found nothing for the main card: its id has probably changed (driver restarted
    // or updated), so find the cards again. At most once a minute.
    void AdapterMissed(ref int misses) {
        if (++misses < 5 || Stopwatch.GetTimestamp() < redetectAt) return;
        misses = 0; redetectAt = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 60;
        GpuAdapter.Redetect();
    }
    // Windows could not list the graphics cards (for example right after sign-in): ask again, at most once a minute,
    // instead of leaving GPU and VRAM on a dash until the app restarts.
    void NoMainCard() {
        if (Stopwatch.GetTimestamp() < redetectAt) return;
        redetectAt = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 60;
        if (GpuAdapter.Main == null) GpuAdapter.Redetect();
    }
    // Adds up the counter instances that belong to one adapter ("luid_0x…_0x…_phys_N").
    public static double SumFor(Dictionary<string, double> values, string adapterKey, out bool found) {
        double sum = 0; found = false;
        foreach (KeyValuePair<string, double> entry in values)
            if (entry.Key.IndexOf(adapterKey, StringComparison.OrdinalIgnoreCase) >= 0) { sum += entry.Value; found = true; }
        return sum;
    }
    // Graphics memory for any brand, from Windows' own "GPU Adapter Memory" counters (what Task Manager shows).
    bool ReadVramWindows(GpuAdapter.Info adapter, out ulong used, out ulong total) {
        used = 0; total = 0;
        if (adapter == null || adapter.Key == null || adapter.Total == 0) return false;
        Dictionary<string, double>[] read = gpuMemory.Read();
        if (read == null) return false;
        bool found, foundShared = false;
        double own = SumFor(read[0], adapter.Key, out found);
        double borrowed = adapter.UsesShared ? SumFor(read[1], adapter.Key, out foundShared) : 0;
        if (!found && !foundShared) { AdapterMissed(ref memoryMisses); return false; }
        memoryMisses = 0;
        total = adapter.Total;
        used = Math.Min((ulong)Math.Max(0, own + borrowed), total);
        return true;
    }
    public volatile bool VramShared;   // the VRAM figures are memory shared with RAM (integrated graphics)
    public string ReadVramNow(bool windowsOnly) { return ReadVram(windowsOnly); }
    // NVIDIA cards keep their own driver's figures (and temperature); every other card, and an NVIDIA
    // card whose driver library cannot be used, goes through Windows.
    string ReadVram(bool windowsOnly) {
        GpuAdapter.Info adapter = GpuAdapter.Main;
        if (!windowsOnly && !nvmlMissing && (adapter == null || adapter.IsNvidia)) {
            string value = "—";
            try { value = ReadVramNvidia(); }
            catch (DllNotFoundException) { nvmlMissing = true; }
            catch (EntryPointNotFoundException) { nvmlMissing = true; }
            catch (BadImageFormatException) { nvmlMissing = true; }
            catch (Exception) { }
            if (value != "—") { VramShared = false; return value; }
        }
        GpuTemperature = -1; GpuPower = "—";
        ulong used, total;
        if (!ReadVramWindows(adapter, out used, out total)) return "—";
        VramUsed = used; VramTotal = total; VramShared = adapter.UsesShared;
        return Percent(100.0 * used / total);
    }
    bool noGpuPower;   // a driver without this question keeps its other readings
    string ReadGpuPower(IntPtr card) {
        uint milliwatts;
        try { return !noGpuPower && nvmlDeviceGetPowerUsage(card, out milliwatts) == 0 ? Watts(milliwatts) : "—"; }
        catch (EntryPointNotFoundException) { noGpuPower = true; return "—"; }
    }
    string ReadVramNvidia() {
        if (!nvmlReady) {
            if (!nvmlLoaded) {
                if (!LoadNvml()) { nvmlMissing = true; return "—"; }
                nvmlLoaded = true;
            }
            if (Stopwatch.GetTimestamp() < nvmlRetryAt) return "—";
            if (nvmlInit_v2() != 0) { nvmlRetryAt = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 60; return "—"; }
            nvmlReady = true;
        }
        uint count;
        if (nvmlDeviceGetCount_v2(out count) != 0) { NvmlLost(); return "—"; }
        GpuMemory largest = new GpuMemory();
        IntPtr main = IntPtr.Zero;
        for (uint index = 0; index < count; index++) {
            IntPtr device;
            GpuMemory memory;
            if (nvmlDeviceGetHandleByIndex_v2(index, out device) == 0 && nvmlDeviceGetMemoryInfo(device, out memory) == 0 && memory.Total > largest.Total) {
                largest = memory;
                main = device;
            }
        }
        if (largest.Total == 0) { NvmlLost(); return "—"; }
        uint celsius;   // sensor 0 = NVML_TEMPERATURE_GPU (the GPU core)
        GpuTemperature = nvmlDeviceGetTemperature(main, 0, out celsius) == 0 ? (int)celsius : -1;
        GpuPower = WantPower ? ReadGpuPower(main) : "—";
        VramUsed = largest.Used; VramTotal = largest.Total;
        return Percent(100.0 * largest.Used / largest.Total);
    }
    // The driver stopped answering (a driver update or restart): let go of it and start it again a minute later,
    // so VRAM and the temperature come back without restarting the app.
    void NvmlLost() {
        try { nvmlShutdown(); } catch (Exception) { }
        nvmlReady = false;
        nvmlRetryAt = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 60;
    }

    static string Percent(double value) {
        return Math.Round(Math.Max(0, Math.Min(100, value))).ToString(CultureInfo.InvariantCulture) + "%";
    }
    string ReadCpu() {
        long idle, kernel, user;
        if (!GetSystemTimes(out idle, out kernel, out user)) return "—";
        long total = kernel + user;
        long interval = total - lastTotal;
        string value = lastTotal == 0 || interval <= 0 ? "—" : Percent(100.0 * (interval - (idle - lastIdle)) / interval);
        lastTotal = total;
        lastIdle = idle;
        return value;
    }
    // Fallback when PDH cannot be used.
    string ReadGpuCategory(string adapterKey) {
        InstanceDataCollection counters = new PerformanceCounterCategory("GPU Engine").ReadCategory()["Utilization Percentage"];
        var next = new Dictionary<string, CounterSample>();
        var engines = new Dictionary<string, double>();
        foreach (InstanceData counter in counters.Values) {
            string name = counter.InstanceName;
            int adapter = name.IndexOf("_luid_", StringComparison.OrdinalIgnoreCase);
            int type = name.IndexOf("_engtype_", StringComparison.OrdinalIgnoreCase);
            if (adapter < 0 || type <= adapter) continue;
            if (adapterKey != null && name.IndexOf(adapterKey, StringComparison.OrdinalIgnoreCase) < 0) continue;
            next[name] = counter.Sample;
            CounterSample previous;
            if (!lastGpu.TryGetValue(name, out previous) || counter.Sample.RawValue < previous.RawValue) continue;
            string engine = name.Substring(adapter, type - adapter);
            double usage;
            engines.TryGetValue(engine, out usage);
            engines[engine] = usage + CounterSample.Calculate(previous, counter.Sample);
        }
        lastGpu = next;
        return engines.Count == 0 ? "—" : Percent(engines.Values.Max());
    }
    // A test stops the readings, puts its own figures in and lets them go again.
    internal bool Hold(bool on) {
        if (!on) { Interlocked.Exchange(ref busy, 0); Interlocked.Exchange(ref sensing, 0); return true; }
        return SpinWait.SpinUntil(() => Interlocked.CompareExchange(ref busy, 1, 0) == 0, 20000) && SpinWait.SpinUntil(() => Interlocked.CompareExchange(ref sensing, 1, 0) == 0, 20000);
    }
    int sensing;
    // On a turn of its own, so that a slow answer here never holds up CPU, GPU, RAM and VRAM.
    void RefreshSensors() {
        if (Interlocked.CompareExchange(ref sensing, 1, 0) != 0) return;
        ThreadPool.QueueUserWorkItem(delegate {
            try {
                try { ReadDisks(); } catch (Exception) { Disks = new DiskUse[0]; }
                try { ReadCpuPower(); } catch (Exception) { CpuPower = "—"; }
                try { ReadHeat(); } catch (Exception) { CpuTemperature = -1; }
            } finally { Interlocked.Exchange(ref sensing, 0); }
        });
    }
    public void Refresh() {
        RefreshSensors();
        if (Interlocked.CompareExchange(ref busy, 1, 0) != 0) return;
        ThreadPool.QueueUserWorkItem(delegate {
            // An unhandled exception on a thread-pool thread would end the whole process,
            // so every reading is isolated and falls back to a dash.
            try {
                try { Cpu = ReadCpu(); } catch (Exception) { Cpu = "—"; lastTotal = 0; }
                try { Ram = ReadRam(); } catch (Exception) { Ram = "—"; }
                try { Vram = ReadVram(false); } catch (Exception) { Vram = "—"; }
                try { Gpu = ReadGpu(); } catch (Exception) { Gpu = "—"; lastGpu.Clear(); }
            } catch (Exception) { }
            finally { Interlocked.Exchange(ref busy, 0); }
        });
    }
}
// What one disk was doing between two readings. Busy: how much of the time, as shown; Read and Written: bytes per second, NaN when unknown.
public sealed class DiskUse {
    public string Key = "", Busy = "—";
    public double Share, Read, Written;
    public int Number = -1;   // Windows' own number for the disk, as Task Manager shows it; -1 = unknown
}
// The PC's disks as a person knows them: by drive letter and name. Windows' counters call them "0 C:", or "1 D: E:" when
// one disk holds two drives. A disk without a letter is left out: there is nothing to recognise it by.
public static class DiskList {
    public const int Most = 2;
    public sealed class Entry {
        public string Key = "", Name = ""; public string[] Letters = new string[0];
        public bool In(List<string> keys) { return Letters.Any(keys.Contains); }   // chosen under any of its letters: the first one can change
    }
    public static volatile Entry[] Known = new Entry[0];
    static int reading;
    static bool IsLetter(string text) { return text != null && text.Length == 2 && text[1] == ':' && text[0] >= 'A' && text[0] <= 'Z'; }
    static string[] Letters(string instance) { return instance.ToUpperInvariant().Split(' ').Skip(1).Where(IsLetter).ToArray(); }
    internal static bool IsOn(string instance, string key) { return Letters(instance).Contains(key); }
    internal static int Number(string instance) { int number; return int.TryParse(instance.Split(' ')[0], NumberStyles.None, CultureInfo.InvariantCulture, out number) ? number : -1; }
    // A second drive letter of the same disk, when both are on the meter ("" = none): the same figures twice.
    internal static string Double(string[] keys, IEnumerable<string> instances) {
        for (int i = 1; i < keys.Length; i++) for (int before = 0; before < i; before++)
            if (instances.Any(instance => IsOn(instance, keys[i])) && instances.All(instance => IsOn(instance, keys[i]) == IsOn(instance, keys[before]))) return keys[i];
        return "";
    }
    // What the settings file may hold: at most two different drive letters, in order.
    internal static List<string> Tidy(IEnumerable<string> keys) {
        return (keys ?? new string[0]).Select(key => (key ?? "").Trim().ToUpperInvariant()).Where(IsLetter).Distinct().Take(Most).OrderBy(key => key, StringComparer.Ordinal).ToList();
    }
    internal static List<string> With(List<string> keys, Entry disk) { return disk.In(keys) ? keys.Where(key => !disk.Letters.Contains(key)).ToList() : Tidy(keys.Concat(new[] { disk.Key })); }
    // One entry per disk, named by all its drives. describe: a drive letter -> its name.
    internal static Entry[] From(IEnumerable<string> instances, Func<string, string> describe) {
        List<Entry> found = new List<Entry>(); HashSet<string> seen = new HashSet<string>();
        foreach (string[] letters in instances.Select(Letters).Where(letters => letters.Length > 0).OrderBy(letters => letters[0], StringComparer.Ordinal)) {
            if (!seen.Add(letters[0])) continue;   // one drive spread over several disks
            Entry entry = new Entry(); entry.Key = letters[0]; entry.Letters = letters; entry.Name = string.Join(", ", letters.Select(describe).ToArray());
            found.Add(entry);
        }
        return found.ToArray();
    }
    // As File Explorer names a drive, with its size: "Local Disk (C:) · 1.8 TB".
    static string Describe(string letter) {
        string name = "", size = "";
        try {
            DriveInfo drive = new DriveInfo(letter);
            if (drive.IsReady) { name = drive.VolumeLabel; size = " · " + Size(drive.TotalSize); }
        } catch (Exception) { }   // locked, or taken out in between: the letter alone
        return (string.IsNullOrEmpty(name) ? "Local Disk" : name) + " (" + letter + ")" + size;
    }
    internal static string Size(double bytes) {
        double gigabytes = bytes / 1073741824.0;
        return gigabytes >= 1000 ? (gigabytes / 1024).ToString("0.0", CultureInfo.InvariantCulture) + " TB" : gigabytes.ToString("0", CultureInfo.InvariantCulture) + " GB";
    }
    // In the background, and only when somebody opens the list of disks: asking for names can wake a sleeping disk.
    public static bool Read;                                     // has been read at least once
    public static void Refresh(Action done) {
        if (Interlocked.CompareExchange(ref reading, 1, 0) != 0) return;
        ThreadPool.QueueUserWorkItem(delegate {
            try { Known = From(new PerformanceCounterCategory("PhysicalDisk").GetInstanceNames(), Describe); }
            catch (Exception) { }
            Read = true; Interlocked.Exchange(ref reading, 0);
            try { done(); } catch (InvalidOperationException) { }   // the meter closed meanwhile
        });
    }
}
// Which of the PC's heat sensors is the processor's, and whether to believe it. Many desktop boards report one that never
// moves (28 degrees all day), so a sensor counts only after it has shown three different temperatures.
public sealed class HeatSensor {
    readonly HashSet<int> seen = new HashSet<int>();
    string trusted;
    internal int Believe(string zone, int celsius) {
        if (celsius < 0) return -1;
        if (zone != trusted) { trusted = zone; seen.Clear(); }   // another sensor has to show it again
        if (seen.Count < 3) seen.Add(celsius);
        return seen.Count >= 3 ? celsius : -1;
    }
    // The one that is named after the processor, or the only one there is; with several unnamed ones nobody can tell. -1 = unknown.
    internal static int Processor(Dictionary<string, double> zones, out string zone) {
        zone = null;
        List<string> named = zones.Keys.Where(name => name.IndexOf("CPU", StringComparison.OrdinalIgnoreCase) >= 0).ToList();
        if (named.Count == 0 && zones.Count == 1) named = zones.Keys.ToList();
        if (named.Count == 0) return -1;
        zone = named.OrderByDescending(name => zones[name]).First();   // several: the hottest
        int celsius = (int)Math.Round(zones[zone] / 10 - 273.15);
        if (named.Count > 1) zone = "several";
        return celsius > 0 && celsius < 126 ? celsius : -1;
    }
}
// Per-application network totals from the Windows kernel network event provider.
// Needs administrator rights; runs only while the popup is being used.
public sealed class NetworkTrace {
    // One trace per Windows session: two people signed in at once each get their own, and one starting never stops
    // the other's. (Until 1.3.0 the name was the same for the whole PC: OldSessionName.)
    static readonly string SessionName = Program.Id + "Network-" + CurrentSession();
    const string OldSessionName = Program.Id + "Network";
    static int CurrentSession() { using (Process p = Process.GetCurrentProcess()) return p.SessionId; }
    static readonly Guid Provider = new Guid("7DD42A49-5329-4832-8DFD-43D979153A88");
    static readonly long Stale = 4 * Stopwatch.Frequency;
    delegate void RecordCallback(IntPtr record);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)] static extern uint StartTraceW(out ulong handle, string name, IntPtr properties);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)] static extern uint ControlTraceW(ulong handle, string name, IntPtr properties, uint code);
    [DllImport("advapi32.dll")] static extern uint EnableTraceEx2(ulong handle, ref Guid provider, uint code, byte level, ulong matchAny, ulong matchAll, uint timeout, IntPtr parameters);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)] static extern ulong OpenTraceW(IntPtr logfile);
    [DllImport("advapi32.dll")] static extern uint ProcessTrace(ulong[] handles, uint count, IntPtr start, IntPtr end);
    [DllImport("advapi32.dll")] static extern uint CloseTrace(ulong handle);

    readonly object gate = new object(), totalsLock = new object(), queryGate = new object();
    readonly Dictionary<int, long[]> totals = new Dictionary<int, long[]>();   // pid -> { bytes sent, bytes received }
    Dictionary<int, long[]> lastSnapshot;
    long lastSnapshotAt;
    RecordCallback callback;
    ulong session, trace;
    IntPtr logfile, namePtr;
    Thread thread;
    volatile bool running;
    int generation;   // which Start() the reading thread belongs to
    static readonly List<RecordCallback> StillCalled = new List<RecordCallback>();
    public long LastUse;
    public bool Running { get { return running; } }

    static void Zero(IntPtr pointer, int bytes) { for (int i = 0; i < bytes; i++) Marshal.WriteByte(pointer, i, 0); }
    static IntPtr BuildProperties() { return BuildProperties(SessionName); }
    static IntPtr BuildProperties(string sessionName) {
        // EVENT_TRACE_PROPERTIES (64-bit layout) followed by the session name.
        int propertiesSize = 120, total = propertiesSize + (sessionName.Length + 1) * 2;
        IntPtr p = Marshal.AllocHGlobal(total);
        Zero(p, total);
        Marshal.WriteInt32(p, 0, total);            // Wnode.BufferSize
        Marshal.WriteInt32(p, 40, 1);               // Wnode.ClientContext: QueryPerformanceCounter
        Marshal.WriteInt32(p, 44, 0x00020000);      // Wnode.Flags: WNODE_FLAG_TRACED_GUID
        Marshal.WriteInt32(p, 48, 64);              // BufferSize (KB)
        Marshal.WriteInt32(p, 64, 0x100);           // LogFileMode: EVENT_TRACE_REAL_TIME_MODE
        Marshal.WriteInt32(p, 68, 1);               // FlushTimer (seconds)
        Marshal.WriteInt32(p, 116, propertiesSize); // LoggerNameOffset
        byte[] name = System.Text.Encoding.Unicode.GetBytes(sessionName);
        Marshal.Copy(name, 0, IntPtr.Add(p, propertiesSize), name.Length);
        return p;
    }
    internal static bool IsLoopback(int id, IntPtr data, int length) {
        if ((id == 10 || id == 11 || id == 42 || id == 43) && length >= 12) return Marshal.ReadByte(data, 8) == 127;
        if (length >= 24) {
            // ::ffff:127.x.x.x (an IPv4 loopback address written the IPv6 way)
            bool mapped = Marshal.ReadByte(data, 18) == 0xFF && Marshal.ReadByte(data, 19) == 0xFF && Marshal.ReadByte(data, 20) == 127;
            for (int i = 8; i < 18; i++) if (Marshal.ReadByte(data, i) != 0) return false;
            if (mapped) return true;
            for (int i = 18; i < 23; i++) if (Marshal.ReadByte(data, i) != 0) return false;
            return Marshal.ReadByte(data, 23) == 1;   // ::1
        }
        return false;
    }
    internal void OnRecord(IntPtr record) {
        try {
            // Kernel-Network events: 10/26 TCP send, 11/27 TCP receive, 42/58 UDP send, 43/59 UDP receive (IPv4/IPv6).
            int id = (ushort)Marshal.ReadInt16(record, 40);
            bool send = id == 10 || id == 26 || id == 42 || id == 58;
            bool receive = id == 11 || id == 27 || id == 43 || id == 59;
            if (!send && !receive) return;
            int length = (ushort)Marshal.ReadInt16(record, 86);
            if (length < 8) return;
            IntPtr data = Marshal.ReadIntPtr(record, 96);
            int pid = Marshal.ReadInt32(data, 0), size = Marshal.ReadInt32(data, 4);
            if (size <= 0 || IsLoopback(id, data, length)) return;
            lock (totalsLock) {
                long[] entry;
                if (!totals.TryGetValue(pid, out entry)) { entry = new long[2]; totals[pid] = entry; }
                entry[send ? 0 : 1] += size;
            }
        } catch (Exception) { }
    }
    // Returns null when tracing is running, otherwise a short reason.
    public string Start() {
        lock (gate) {
            LastUse = Stopwatch.GetTimestamp();
            if (closed) return "TaskbarNet is closing.";
            if (running) return null;
            if (session != 0 || trace != 0 || thread != null) StopLocked();   // the last one ended by itself: close what it left
            if (IntPtr.Size != 8) return "Per-app network needs 64-bit Windows";
            callback = OnRecord;
            IntPtr properties = BuildProperties();
            uint result = StartTraceW(out session, SessionName, properties);
            if (result == 183) {
                // A session from a previous run is still registered; stop it and try again.
                ControlTraceW(0, SessionName, properties, 1);
                Marshal.FreeHGlobal(properties); properties = BuildProperties();
                result = StartTraceW(out session, SessionName, properties);
            }
            Marshal.FreeHGlobal(properties);
            if (result != 0) { session = 0; return result == 5 ? "Per-app network needs administrator rights" : "Couldn't start per-app tracking (Windows error " + result.ToString(CultureInfo.InvariantCulture) + ")."; }
            Guid provider = Provider;
            result = EnableTraceEx2(session, ref provider, 1, 4, ulong.MaxValue, 0, 0, IntPtr.Zero);
            if (result != 0) { StopLocked(); return "Couldn't start per-app tracking (Windows error " + result.ToString(CultureInfo.InvariantCulture) + ")."; }
            logfile = Marshal.AllocHGlobal(448);
            Zero(logfile, 448);
            namePtr = Marshal.StringToHGlobalUni(SessionName);
            Marshal.WriteIntPtr(logfile, 8, namePtr);                 // LoggerName
            Marshal.WriteInt32(logfile, 28, 0x10000100);              // PROCESS_TRACE_MODE_REAL_TIME | PROCESS_TRACE_MODE_EVENT_RECORD
            Marshal.WriteIntPtr(logfile, 424, Marshal.GetFunctionPointerForDelegate(callback)); // EventRecordCallback
            trace = OpenTraceW(logfile);
            if (trace == ulong.MaxValue || trace == 0) { trace = 0; StopLocked(); return "Network tracing could not be opened"; }
            lock (totalsLock) totals.Clear();
            lastSnapshot = null;
            ulong handle = trace;
            int mine = Interlocked.Increment(ref generation);
            thread = new Thread(delegate() {
                try { ProcessTrace(new ulong[] { handle }, 1, IntPtr.Zero, IntPtr.Zero); } catch (Exception) { }
                // The trace ended by itself (stopped from outside): say so, so the next use starts it again.
                if (Thread.VolatileRead(ref generation) == mine) running = false;
            });
            thread.IsBackground = true;
            running = true;   // before the thread starts, so a thread that ends at once can say so
            thread.Start();
            return null;
        }
    }
    public void Stop() { lock (gate) StopLocked(); }
    // The app ends: a popup that was still on its way must not start the trace again.
    bool closed;
    public void Close() { lock (gate) { closed = true; StopLocked(); } }
    // A session left behind by a crash or forced exit keeps running until stopped; clear it at start-up.
    public static void StopLeftover() {
        foreach (string name in new[] { SessionName, OldSessionName }) {
            IntPtr properties = BuildProperties(name);
            try { ControlTraceW(0, name, properties, 1); } finally { Marshal.FreeHGlobal(properties); }
        }
    }
    void StopLocked() {
        running = false;
        if (session != 0) {
            IntPtr properties = BuildProperties();
            ControlTraceW(session, null, properties, 1);              // EVENT_TRACE_CONTROL_STOP
            Marshal.FreeHGlobal(properties);
            session = 0;
        }
        bool ended = true;
        if (thread != null) { ended = thread.Join(2000); thread = null; }
        if (trace != 0) { CloseTrace(trace); trace = 0; }
        // Memory the reading thread may still be using is only freed once that thread has ended.
        if (ended && logfile != IntPtr.Zero) Marshal.FreeHGlobal(logfile);
        if (ended && namePtr != IntPtr.Zero) Marshal.FreeHGlobal(namePtr);
        if (!ended && callback != null) StillCalled.Add(callback);   // Windows may still call it; never let it be collected
        logfile = IntPtr.Zero; namePtr = IntPtr.Zero;
    }
    Dictionary<int, long[]> Snapshot() {
        Dictionary<int, long[]> copy = new Dictionary<int, long[]>();
        lock (totalsLock) foreach (KeyValuePair<int, long[]> entry in totals) copy[entry.Key] = new long[] { entry.Value[0], entry.Value[1] };
        return copy;
    }
    // Windows hands the events over once a second (FlushTimer can't be shorter). This asks for the ones so far, now.
    bool Flush() {
        lock (gate) {
            if (session == 0) return false;
            IntPtr properties = BuildProperties();
            try { uint result = ControlTraceW(session, null, properties, 3); return result == 0 || result == 234; }   // EVENT_TRACE_CONTROL_FLUSH; 234 = done, but not every name fitted in the answer
            finally { Marshal.FreeHGlobal(properties); }
        }
    }
    internal Func<bool> Flusher;   // a test stands in for Windows
    internal void Count(int pid, long sent, long received) { lock (totalsLock) { long[] entry; if (!totals.TryGetValue(pid, out entry)) { entry = new long[2]; totals[pid] = entry; } entry[0] += sent; entry[1] += received; } }   // self-test
    const int Arrive = 50;   // ms for the events to come in after asking for them
    static bool Grew(Dictionary<int, long[]> before, Dictionary<int, long[]> now, int index) {
        long[] old;
        return now.Any(entry => entry.Value[index] > (before.TryGetValue(entry.Key, out old) ? old[index] : 0));
    }
    // Bytes per second for each process id since the previous call. The first call measures for ProcessUsage.Gap; for a whole
    // second if Windows doesn't hand the events over sooner, or if nothing has come in by then.
    public Dictionary<int, double> Rate(bool upload) {
        lock (queryGate) {
            LastUse = Stopwatch.GetTimestamp();
            Dictionary<int, long[]> before = lastSnapshot;
            long beforeAt = lastSnapshotAt;
            int index = upload ? 0 : 1;
            Func<bool> flush = Flusher ?? Flush;
            bool first = before == null || Stopwatch.GetTimestamp() - beforeAt > Stale;
            if (first) {
                if (flush()) ProcessUsage.Pause(Arrive);
                before = Snapshot(); beforeAt = Stopwatch.GetTimestamp();
            }
            ProcessUsage.WaitSince(beforeAt);
            bool handed = flush();
            if (handed) ProcessUsage.Pause(Arrive);
            Dictionary<int, long[]> now = Snapshot();
            if (first) for (int waited = ProcessUsage.Gap; waited < 1000 && !(handed && Grew(before, now, index)); waited += 150) {
                ProcessUsage.Pause(150);
                handed = flush();
                now = Snapshot();
            }
            long nowAt = Stopwatch.GetTimestamp();
            lastSnapshot = now; lastSnapshotAt = nowAt;
            double seconds = (nowAt - beforeAt) / (double)Stopwatch.Frequency;
            if (seconds <= 0) seconds = 1;
            Dictionary<int, double> rates = new Dictionary<int, double>();
            foreach (KeyValuePair<int, long[]> entry in now) {
                long[] old;
                long previous = before.TryGetValue(entry.Key, out old) ? old[index] : 0;
                if (entry.Value[index] > previous) rates[entry.Key] = (entry.Value[index] - previous) / seconds;
            }
            return rates;
        }
    }
}

public class UsageRow { public string Name, Value; public double Fraction; }

// Per-application usage for the hover popup. Processes with the same name are combined.
public sealed class ProcessUsage {
    internal class Group { public double Sum; public int Count; }
    readonly object gate = new object();
    Dictionary<int, CounterSample> lastCpu;
    long lastCpuAt;
    Dictionary<string, CounterSample> lastGpu;
    long lastGpuAt;
    static readonly long Stale = 4 * Stopwatch.Frequency;
    // Use is the difference between two readings. They are at least this many ms apart: long enough for the biggest apps to
    // stand out, short enough that the popup opens with figures in it (Meter.HoverTick).
    internal const int Gap = 400;
    internal static Action<int> Pause = Thread.Sleep;   // a test counts the waiting instead
    internal static void WaitSince(long reading) {
        long passed = (Stopwatch.GetTimestamp() - reading) * 1000 / Stopwatch.Frequency;
        if (passed < Gap) Pause((int)(Gap - passed));
    }
    // The first reading in a program takes Windows more than a second. Done ahead, so that the first popup doesn't wait for it.
    internal static void WarmUp() {
        ReadProcess("% Processor Time", new Dictionary<int, string>());
        try { ReadGpuEngines(); } catch (Exception) { }   // no such counters without a graphics card
    }

    static string BaseName(string instance) { int hash = instance.IndexOf('#'); return hash > 0 ? instance.Substring(0, hash) : instance; }
    static string PidName(int pid, Dictionary<int, string> cache) {
        string name;
        if (cache.TryGetValue(pid, out name)) return name;
        try { using (Process process = Process.GetProcessById(pid)) name = process.ProcessName; }
        catch (Exception) { name = "PID " + pid.ToString(CultureInfo.InvariantCulture); }
        cache[pid] = name;
        return name;
    }
    internal static int PidOf(string instance) {
        // GPU counter instances look like "pid_1234_luid_0x..._phys_0...".
        if (!instance.StartsWith("pid_", StringComparison.OrdinalIgnoreCase)) return -1;
        int end = instance.IndexOf('_', 4);
        int pid;
        return end > 4 && int.TryParse(instance.Substring(4, end - 4), NumberStyles.Integer, CultureInfo.InvariantCulture, out pid) ? pid : -1;
    }
    public static string Bytes(double bytes) {
        return bytes >= 1073741824.0
            ? (bytes / 1073741824.0).ToString("0.0", CultureInfo.InvariantCulture) + " GB"
            : (bytes / 1048576.0).ToString("0", CultureInfo.InvariantCulture) + " MB";
    }
    internal static string Percent1(double value) { return value.ToString("0.0", CultureInfo.InvariantCulture) + "%"; }
    internal static void Add(Dictionary<string, Group> groups, string name, double value) {
        Group group;
        if (!groups.TryGetValue(name, out group)) { group = new Group(); groups[name] = group; }
        group.Sum += value; group.Count++;
    }
    internal static List<UsageRow> Top(Dictionary<string, Group> groups, Func<double, string> format, double fullScale, double minimum) {
        List<UsageRow> rows = new List<UsageRow>();
        foreach (KeyValuePair<string, Group> entry in groups.Where(g => g.Value.Sum >= minimum).OrderByDescending(g => g.Value.Sum).Take(3)) {
            UsageRow row = new UsageRow();
            // "chrome ×18" = 18 processes; "chrome (18)" was read as 18%.
            row.Name = entry.Value.Count > 1 ? entry.Key + " ×" + entry.Value.Count.ToString(CultureInfo.InvariantCulture) : entry.Key;
            row.Value = format(entry.Value.Sum);
            row.Fraction = fullScale > 0 ? Math.Max(0, Math.Min(1, entry.Value.Sum / fullScale)) : 0;
            rows.Add(row);
        }
        return rows;
    }
    // Reads one counter for every process, keyed by process id (instance names such as "chrome#3" can be renumbered).
    static Dictionary<int, CounterSample> ReadProcess(string counter, Dictionary<int, string> names) {
        InstanceDataCollectionCollection all = new PerformanceCounterCategory("Process").ReadCategory();
        InstanceDataCollection values = all[counter], ids = all["ID Process"];
        Dictionary<int, CounterSample> result = new Dictionary<int, CounterSample>();
        foreach (InstanceData data in values.Values) {
            string instance = data.InstanceName;
            if (instance == "_Total" || instance == "Idle" || !ids.Contains(instance)) continue;
            int pid = (int)ids[instance].RawValue;
            result[pid] = data.Sample;
            names[pid] = BaseName(instance);
        }
        return result;
    }
    public List<UsageRow> Cpu() {
        lock (gate) {
            Dictionary<int, string> names = new Dictionary<int, string>();
            if (lastCpu == null || Stopwatch.GetTimestamp() - lastCpuAt > Stale) { lastCpu = ReadProcess("% Processor Time", names); lastCpuAt = Stopwatch.GetTimestamp(); }
            WaitSince(lastCpuAt);
            names.Clear();
            Dictionary<int, CounterSample> now = ReadProcess("% Processor Time", names);
            Dictionary<string, Group> groups = new Dictionary<string, Group>();
            foreach (KeyValuePair<int, CounterSample> entry in now) {
                CounterSample before;
                if (!lastCpu.TryGetValue(entry.Key, out before) || entry.Value.RawValue < before.RawValue) continue;
                Add(groups, names[entry.Key], CounterSample.Calculate(before, entry.Value) / Environment.ProcessorCount);
            }
            lastCpu = now; lastCpuAt = Stopwatch.GetTimestamp();
            return Top(groups, Percent1, 100, 0.05);
        }
    }
    public List<UsageRow> Memory(double totalBytes) {
        Dictionary<int, string> names = new Dictionary<int, string>();
        Dictionary<int, CounterSample> now = ReadProcess("Working Set - Private", names);
        Dictionary<string, Group> groups = new Dictionary<string, Group>();
        foreach (KeyValuePair<int, CounterSample> entry in now) Add(groups, names[entry.Key], entry.Value.RawValue);
        return Top(groups, Bytes, totalBytes, 1048576);
    }
    static Dictionary<string, CounterSample> ReadGpuEngines() {
        Dictionary<string, CounterSample> result = new Dictionary<string, CounterSample>();
        foreach (InstanceData data in new PerformanceCounterCategory("GPU Engine").ReadCategory()["Utilization Percentage"].Values) result[data.InstanceName] = data.Sample;
        return result;
    }
    public List<UsageRow> Gpu() {
        lock (gate) {
            if (lastGpu == null || Stopwatch.GetTimestamp() - lastGpuAt > Stale) { lastGpu = ReadGpuEngines(); lastGpuAt = Stopwatch.GetTimestamp(); }
            WaitSince(lastGpuAt);
            Dictionary<string, CounterSample> now = ReadGpuEngines();
            Dictionary<string, double> moved = new Dictionary<string, double>();
            string adapterKey = GpuAdapter.Key;
            foreach (KeyValuePair<string, CounterSample> entry in now) {
                CounterSample before;
                if (adapterKey != null && entry.Key.IndexOf(adapterKey, StringComparison.OrdinalIgnoreCase) < 0) continue;
                int pid = PidOf(entry.Key);
                if (pid < 0 || !lastGpu.TryGetValue(entry.Key, out before) || entry.Value.RawValue < before.RawValue) continue;
                moved[entry.Key] = CounterSample.Calculate(before, entry.Value);
            }
            lastGpu = now; lastGpuAt = Stopwatch.GetTimestamp();
            Dictionary<int, string> cache = new Dictionary<int, string>();
            return Top(GpuByApp(moved, delegate(int pid) { return PidName(pid, cache); }), Percent1, 100, 0.05);
        }
    }
    // An app's GPU use is its busiest engine, like Task Manager. Its processes share each engine, so theirs are added up per
    // engine first: two of them at 60% on different engines are 60%, not 120%.
    internal static Dictionary<string, Group> GpuByApp(Dictionary<string, double> instances, Func<int, string> nameOf) {
        Dictionary<string, Dictionary<string, double>> apps = new Dictionary<string, Dictionary<string, double>>();
        Dictionary<string, HashSet<int>> pids = new Dictionary<string, HashSet<int>>();
        foreach (KeyValuePair<string, double> entry in instances) {
            int pid = PidOf(entry.Key), engine = entry.Key.IndexOf("_luid_", StringComparison.OrdinalIgnoreCase);
            if (pid < 0 || engine < 0 || entry.Value <= 0) continue;
            string app = nameOf(pid), part = entry.Key.Substring(engine);
            if (!apps.ContainsKey(app)) { apps[app] = new Dictionary<string, double>(); pids[app] = new HashSet<int>(); }
            double had;
            apps[app].TryGetValue(part, out had);
            apps[app][part] = had + entry.Value; pids[app].Add(pid);
        }
        Dictionary<string, Group> groups = new Dictionary<string, Group>();
        foreach (KeyValuePair<string, Dictionary<string, double>> app in apps) { Group group = new Group(); group.Sum = Math.Min(100, app.Value.Values.Max()); group.Count = pids[app.Key].Count; groups[app.Key] = group; }
        return groups;
    }
    // What each app read and wrote. Windows counts all disks together, and what an app reads and writes through other
    // devices too; the disk alone needs administrator rights. The popup says so.
    Dictionary<int, long> lastIo;
    long lastIoAt;
    static Dictionary<int, long> ReadIo(Dictionary<int, string> names) {
        InstanceDataCollectionCollection all = new PerformanceCounterCategory("Process").ReadCategory();
        InstanceDataCollection read = all["IO Read Bytes/sec"], written = all["IO Write Bytes/sec"], ids = all["ID Process"];
        Dictionary<int, long> result = new Dictionary<int, long>();
        foreach (InstanceData data in read.Values) {
            string instance = data.InstanceName;
            if (instance == "_Total" || instance == "Idle" || !ids.Contains(instance) || !written.Contains(instance)) continue;
            int pid = (int)ids[instance].RawValue;
            result[pid] = data.RawValue + written[instance].RawValue;
            names[pid] = BaseName(instance);
        }
        return result;
    }
    public List<UsageRow> Disk() {
        lock (gate) {
            Dictionary<int, string> names = new Dictionary<int, string>();
            if (lastIo == null || Stopwatch.GetTimestamp() - lastIoAt > Stale) { lastIo = ReadIo(names); lastIoAt = Stopwatch.GetTimestamp(); }
            WaitSince(lastIoAt);
            names.Clear();
            Dictionary<int, long> now = ReadIo(names);
            long at = Stopwatch.GetTimestamp();
            Dictionary<string, Group> groups = new Dictionary<string, Group>();
            foreach (KeyValuePair<int, long> entry in now) {
                long before;
                if (lastIo.TryGetValue(entry.Key, out before) && entry.Value >= before) Add(groups, names[entry.Key], (entry.Value - before) * (double)Stopwatch.Frequency / (at - lastIoAt));
            }
            lastIo = now; lastIoAt = at;
            return Top(groups, DiskSpeed, groups.Values.Sum(g => g.Sum), 50000);
        }
    }
    internal static string DiskSpeed(double bytes) { return double.IsNaN(bytes) ? "—" : (bytes / 1000000).ToString("0.0", CultureInfo.InvariantCulture) + " MB/s"; }
    static string MegabytesPerSecond(double value) { return value.ToString("0.00", CultureInfo.InvariantCulture) + " MB/s"; }
    public List<UsageRow> Network(NetworkTrace trace, bool upload, double totalMegabytes) {
        Dictionary<int, double> rates = trace.Rate(upload);
        Dictionary<int, string> cache = new Dictionary<int, string>();
        Dictionary<string, Group> groups = new Dictionary<string, Group>();
        foreach (KeyValuePair<int, double> entry in rates) Add(groups, PidName(entry.Key, cache), entry.Value / 1000000.0);
        // Bars are each app's share of the whole speed shown in the title (never less than the apps add up to).
        double whole = Math.Max(totalMegabytes, groups.Values.Sum(g => g.Sum));
        return Top(groups, MegabytesPerSecond, whole, 0.005);
    }
    public List<UsageRow> Vram(double totalBytes, double usedBytes) {
        Dictionary<int, double> perProcess = new Dictionary<int, double>();
        // "Local Usage" is memory actually resident in video memory (what Task Manager shows).
        // "Dedicated Usage" counts allocations, which can be many times the physical size (dwm.exe especially).
        InstanceDataCollectionCollection all = new PerformanceCounterCategory("GPU Process Memory").ReadCategory();
        InstanceDataCollection source = all.Contains("Local Usage") ? all["Local Usage"] : all["Dedicated Usage"];
        // Only count the GPU the VRAM total comes from, not an integrated GPU (whose "local" memory is system RAM).
        string adapterKey = GpuAdapter.Key;
        foreach (InstanceData data in source.Values) {
            if (adapterKey != null && data.InstanceName.IndexOf(adapterKey, StringComparison.OrdinalIgnoreCase) < 0) continue;
            int pid = PidOf(data.InstanceName);
            if (pid < 0) continue;
            double current;
            perProcess.TryGetValue(pid, out current);
            perProcess[pid] = current + data.Sample.RawValue;
        }
        // Per-app figures can never add up to more than the card holds; if they do, scale them to the real used amount.
        double sum = perProcess.Values.Sum();
        if (totalBytes > 0 && usedBytes > 0 && sum > totalBytes) {
            double factor = usedBytes / sum;
            foreach (int pid in perProcess.Keys.ToList()) perProcess[pid] *= factor;
        }
        Dictionary<int, string> cache = new Dictionary<int, string>();
        Dictionary<string, Group> groups = new Dictionary<string, Group>();
        foreach (KeyValuePair<int, double> entry in perProcess) Add(groups, PidName(entry.Key, cache), entry.Value);
        return Top(groups, Bytes, totalBytes, 1048576);
    }
}

// One app and what it moved in one day, and one day as a whole (both directions, bytes).
public sealed class AppUse {
    [XmlAttribute] public string Name = "";
    [XmlAttribute] public long Down, Up;
    [XmlAttribute] public long OfDown, OfUp;        // its share of the day's total: less than Down and Up when some went through a VPN, which the total counts only once
    [XmlAttribute] public long FreeDown, FreeUp;    // the part of that share that was moved in the free hours
}
public sealed class DayUse {
    public string Day = "";             // yyyy-MM-dd, local time
    public long Down, Up;               // everything that day, on every connection, named app or not
    public List<AppUse> Apps = new List<AppUse>();   // every app that moved a kilobyte or more, so that any of them can be left out later
    [XmlIgnore] public List<AppUse> MostDown = new List<AppUse>(), MostUp = new List<AppUse>();   // at most three each, biggest first
    public string FreeHours = "";       // the hours that FreeDown and FreeUp are about, such as "23-7"; "" = not looked at
    public long FreeDown, FreeUp;       // the part of Down and Up that was moved in those hours
    [XmlIgnore] public DateTime ReadAt; // today only: when Windows was asked for these figures
    [XmlIgnore] public bool Partial;    // not every connection answered: shown as such, asked for again, never saved
    internal void Pick() {
        MostDown = Apps.Where(a => a.Down >= 1000).OrderByDescending(a => a.Down).ThenBy(a => a.Name, StringComparer.Ordinal).Take(3).ToList();
        MostUp = Apps.Where(a => a.Up >= 1000).OrderByDescending(a => a.Up).ThenBy(a => a.Name, StringComparer.Ordinal).Take(3).ToList();
    }
    // A day of which the end is missing.
    internal DayUse CutOff() { DayUse copy = (DayUse)MemberwiseClone(); copy.Partial = true; return copy; }
    // The same day as if these apps had moved nothing. The day itself stays whole: that is what is kept and compared, so an
    // app can be brought back at any time. A day on which none of them moved anything comes back as it is.
    internal DayUse Without(ICollection<string> names) {
        List<AppUse> gone = names.Count == 0 ? new List<AppUse>() : Apps.Where(a => names.Contains(a.Name)).ToList();
        if (gone.Count == 0) return this;
        string hours = FreeHours;
        DayUse rest = new DayUse();
        rest.Day = Day; rest.Partial = Partial; rest.ReadAt = ReadAt;
        rest.Down = Math.Max(0, Down - gone.Sum(a => a.OfDown)); rest.Up = Math.Max(0, Up - gone.Sum(a => a.OfUp));
        rest.FreeDown = Math.Min(rest.Down, Math.Max(0, FreeDown - gone.Sum(a => a.FreeDown))); rest.FreeUp = Math.Min(rest.Up, Math.Max(0, FreeUp - gone.Sum(a => a.FreeUp)));
        rest.FreeHours = FreeHours == hours ? hours : "";   // the free part was being changed meanwhile: not known yet
        rest.Apps = Apps.Except(gone).ToList(); rest.Pick();
        return rest;
    }
}
public sealed class DayUseFile {
    public int Version = 2;             // 1 (only in trial builds of 1.4.0) had no more than three apps each way
    public string Pc = "";              // the PC these days were counted on: a copy on a USB stick must not show one PC's days on another
    public List<DayUse> Days = new List<DayUse>();
}
// Which apps used the most data, per day: today since midnight, and the seven days before it.
// Windows itself records how much every app downloads and uploads (the figures under Settings > Network > Data usage),
// also while TaskbarNet is closed, and hands them out without administrator rights; new traffic shows up there within
// about a minute. But after a day or so Windows squeezes its record into blocks of about an hour, and a block that runs
// across midnight falls whole on one side of it (seen 2026-12-20: 30 GB in one such block). So each day is read once
// soon after it ends, while the record is still exact to the minute, and kept in data-use.xml beside the settings.
// Days from before TaskbarNet was there come from Windows' blocks and can be off by up to an hour around midnight.
public static class DataRecord {
    public const int PastDays = 7;
    internal sealed class Raw { public string Id = ""; public long Down, Up; public bool Virtual; }
    internal sealed class Reading { public List<Raw> Rows = new List<Raw>(); public bool Complete; }   // Complete: every connection answered
    internal static Func<DateTime, DateTime, Reading> Ask = AskWindows;     // a test answers in Windows' place
    internal static Func<DateTime> Now = delegate { return DateTime.Now; };
    internal static string Pc = Environment.MachineName;
    static readonly object gate = new object();
    static readonly XmlSerializer Xml = new XmlSerializer(typeof(DayUseFile));
    static readonly Dictionary<string, string> names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    static List<DayUse> kept;
    static volatile DayUse[] shelf = new DayUse[0];   // what "kept" holds, to be read without waiting for a reading that is under way
    static bool unsaved;      // something in "kept" is not in this copy's own file yet
    static long trafficAt, silentAt;   // when Windows last reported any traffic, and when it last had none for a whole week
    static volatile DayUse today;
    static long todayAt, missedAt;
    internal static string Key(DateTime day) { return day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture); }

    static bool Within(long stamp, int seconds) { return stamp != 0 && Stopwatch.GetTimestamp() - stamp < Stopwatch.Frequency * seconds; }
    // Asks Windows. An answer without any traffic is believed only if Windows reported some within the last ten minutes or
    // has some for the whole week: just after sign-in, or with Windows' recording switched off, all connections answer with nothing.
    static List<Raw> Asked(DateTime from, DateTime to, out bool complete) {
        Reading reading = Ask(from, to);
        if (reading.Rows.Any(r => r.Down + r.Up > 0)) trafficAt = Stopwatch.GetTimestamp();
        else if (!Within(trafficAt, 600)) {
            DateTime now = Now();
            if (Within(silentAt, 30) || !Ask(now.Date.AddDays(-PastDays), now).Rows.Any(r => r.Down + r.Up > 0)) {
                if (!Within(silentAt, 30)) silentAt = Stopwatch.GetTimestamp();
                throw new InvalidOperationException("Windows' record is empty.");
            }
            trafficAt = Stopwatch.GetTimestamp();
        }
        complete = reading.Complete;
        return reading.Rows;
    }
    // A day only grows: an incomplete or empty answer with less in it than is known already is not an improvement.
    // Nor is an incomplete one in which an app has less than before, even if the total grew: that app may be one of those shown.
    internal static bool Worse(DayUse fresh, DayUse known) {
        return known != null && (fresh.Partial || fresh.Down + fresh.Up == 0) && (fresh.Down < known.Down || fresh.Up < known.Up
            || known.Apps.Any(had => { AppUse has = fresh.Apps.FirstOrDefault(a => a.Name == had.Name); return has == null || has.Down < had.Down || has.Up < had.Up; }));
    }
    // Today's figures, if they have been read and it is still the same day.
    public static DayUse Today { get { DayUse t = today; return t != null && t.Day == Key(Now()) ? t : null; } }
    // How old today's figures are, in seconds.
    internal static double TodayAge { get { return (Stopwatch.GetTimestamp() - Interlocked.Read(ref todayAt)) / (double)Stopwatch.Frequency; } }
    // Reads today again if the last reading is older than this many seconds. Takes about 0.2 s: never on the window's thread.
    public static DayUse ReadToday(double olderThan) {
        lock (gate) {
            DayUse known = Today;
            if (known != null && TodayAge < olderThan && (freeHours.Length == 0 || known.FreeHours == freeHours)) return known;
            DateTime now = Now();
            DayUse fresh = Read(now.Date, now);
            if (Worse(fresh, known)) return known;
            AddFree(fresh, now.Date, now);
            fresh.ReadAt = now;
            today = fresh; Interlocked.Exchange(ref todayAt, Stopwatch.GetTimestamp());
            return fresh;
        }
    }
    // The hours of the day in which data is free on the user's internet plan, such as "23-7"; "" = not used.
    static volatile string freeHours = "";
    internal static string FreeHours { get { return freeHours; } set { freeHours = value; } }
    internal static string HoursKey(int from, int until) { return from < 0 || from > 23 || until < 0 || until > 23 || from == until ? "" : from.ToString(CultureInfo.InvariantCulture) + "-" + until.ToString(CultureInfo.InvariantCulture); }
    // The stretches of one day that fall in those hours, up to its end: for "23-7" from midnight to 7:00, and from 23:00 to midnight.
    internal static List<DateTime[]> FreeParts(DateTime day, DateTime end, string hours) {
        List<DateTime[]> parts = new List<DateTime[]>();
        string[] two = hours.Split('-');
        int from, until;
        if (two.Length != 2 || !int.TryParse(two[0], out from) || !int.TryParse(two[1], out until)) return parts;
        foreach (int[] span in from < until ? new[] { new[] { from, until } } : new[] { new[] { 0, until }, new[] { from, 24 } }) {
            DateTime a = day.Date.AddHours(span[0]), b = day.Date.AddHours(span[1]);
            if (b > end) b = end;
            if (b > a) parts.Add(new[] { a, b });
        }
        return parts;
    }
    internal static void SetFree(DayUse day, string hours, long down, long up, IEnumerable<DayUse> stretches = null) {
        day.FreeHours = "";   // the window may be drawing this day: never half old, half new
        if (stretches != null) foreach (AppUse app in day.Apps) {
            List<AppUse> then = stretches.SelectMany(part => part.Apps).Where(a => a.Name == app.Name).ToList();
            app.FreeDown = Math.Min(app.OfDown, then.Sum(a => a.OfDown)); app.FreeUp = Math.Min(app.OfUp, then.Sum(a => a.OfUp));
        }
        day.FreeDown = Math.Min(down, day.Down); day.FreeUp = Math.Min(up, day.Up);
        day.FreeHours = hours;
    }
    // What was moved in a stretch of time that is over never changes, so it is asked for only once.
    static readonly Dictionary<string, DayUse> finished = new Dictionary<string, DayUse>();
    // Adds the free part to a day that does not have it for these hours yet. True = the day changed.
    static bool AddFree(DayUse day, DateTime date, DateTime end) {
        string hours = freeHours;
        if (hours.Length == 0 || day == null || day.FreeHours == hours) return false;
        try {
            List<DayUse> stretches = new List<DayUse>();
            foreach (DateTime[] part in FreeParts(date, end, hours)) {
                string key = part[0].Ticks + "-" + part[1].Ticks;
                DayUse moved;
                if (!finished.TryGetValue(key, out moved)) {
                    DateTime asked = Now();
                    bool complete;
                    moved = Build(date, Asked(part[0], part[1], out complete), NameOf);
                    if (!complete && !day.Partial) return false;   // a day that is kept never gets a free part that is too small
                    if (finished.Count > 100) finished.Clear();
                    if (complete && asked >= part[1].AddMinutes(3)) finished[key] = moved;
                }
                stretches.Add(moved);
            }
            SetFree(day, hours, stretches.Sum(s => s.Down), stretches.Sum(s => s.Up), stretches);
            return true;
        } catch (Exception) { return false; }   // the day is shown without it, and asked for again next time
    }
    // A day can be read for good once it is over and Windows has had a moment to write down its last minutes.
    internal static bool Over(DateTime day, DateTime now) { return now >= day.Date.AddDays(1).AddMinutes(3); }
    // What is in memory already, today last: at once, also while Windows is being asked. A day that is not there is null.
    internal static DayUse[] Known(DateTime newest) {
        DayUse[] have = shelf, days = new DayUse[PastDays + 1];
        for (int i = 0; i < PastDays; i++) days[i] = have.FirstOrDefault(d => d.Day == Key(newest.Date.AddDays(i - PastDays)));
        DayUse now = Today;
        if (now != null && now.Day == Key(newest)) days[PastDays] = now;
        return days;
    }
    // Opens the saved days, if that has not been done yet. Doesn't wait: whoever holds the gate is doing it already.
    internal static void Open(string saveTo, IEnumerable<string> places) {
        if (!Monitor.TryEnter(gate)) return;
        try { LoadKept(saveTo, places); } finally { Monitor.Exit(gate); }
    }
    static void LoadKept(string saveTo, IEnumerable<string> places) {
        if (kept == null) { kept = Load(places); unsaved = kept.Count > Load(new[] { saveTo }).Count; }   // days that only the other way of running had saved
        shelf = kept.ToArray();
    }
    // The seven days before "newest" (today), newest first; a day that could not be read is null. Days not kept yet are read,
    // and saved once they are over and every connection answered. "each" hears of every day that had to be asked for, as soon as
    // it is there: a whole week takes Windows several seconds.
    public static DayUse[] Past(string saveTo, IEnumerable<string> places, DateTime newest, Action<DayUse[]> each = null) {
        lock (gate) {
            DateTime now = Now();
            LoadKept(saveTo, places);
            bool missed = false;
            DayUse[] result = new DayUse[PastDays];
            for (int i = 0; i < PastDays; i++) {
                DateTime day = newest.Date.AddDays(-1 - i);
                DayUse found = kept.FirstOrDefault(d => d.Day == Key(day));
                bool asked = false;
                if (found == null) {
                    try { found = Read(day, day.AddDays(1)); } catch (Exception) { }
                    if (found != null && !found.Partial && Over(day, now)) { kept.Add(found); unsaved = true; }
                    asked = found != null;
                }
                bool isKept = found != null && kept.Contains(found);
                if (AddFree(found, day, day.AddDays(1))) { asked = true; if (isKept) unsaved = true; }
                if (Over(day, now) && (!isKept || (freeHours.Length > 0 && found.FreeHours != freeHours))) missed = true;
                result[i] = found;
                if (asked && each != null) each((DayUse[])result.Clone());
            }
            if (Prune(kept, now)) unsaved = true;
            shelf = kept.ToArray();
            if (unsaved && Save(saveTo, kept)) unsaved = false;
            missedAt = missed ? Stopwatch.GetTimestamp() : 0;
            return result;
        }
    }
    // A day could not be read for good in the last half hour: the background leaves it alone for a while, an open window does not.
    internal static bool MissedLately { get { lock (gate) return missedAt != 0 && Stopwatch.GetTimestamp() - missedAt < Stopwatch.Frequency * 1800; } }
    // The installed app run normally and as administrator each has its own file. Once this copy's file holds every day of the
    // other one, that one is removed, so that no old days stay behind in it. (Without administrator rights Windows may refuse
    // that.) A file that can't be opened just now, or that is another PC's, is left alone; one that is damaged goes.
    internal static void DropOthers(string saveTo, IEnumerable<string> places) {
        lock (gate) {
            if (saveTo.Length == 0 || kept == null || unsaved || !File.Exists(saveTo)) return;
            foreach (string place in places)
                if (!string.Equals(place, saveTo, StringComparison.OrdinalIgnoreCase)) try {
                    if (!File.Exists(place)) continue;
                    try {
                        DayUseFile content = ReadFile(place);
                        string first = Key(Now().Date.AddDays(-PastDays));
                        if (!ThisPc(content) || content.Days.Any(d => d != null && string.CompareOrdinal(d.Day, first) >= 0 && !kept.Any(k => k.Day == d.Day))) continue;
                    } catch (InvalidOperationException) { }   // damaged: nothing in it can be read
                    SureDelete.Remove(place);   // the other place can be a folder that other programs control
                } catch (Exception) { }
        }
    }
    // Self-test: as if the app had just started.
    internal static void Forget() { lock (gate) { kept = null; shelf = new DayUse[0]; unsaved = false; trafficAt = silentAt = 0; today = null; missedAt = 0; finished.Clear(); } }
    internal static bool Prune(List<DayUse> days, DateTime now) {
        string first = Key(now.Date.AddDays(-PastDays)), last = Key(now.Date.AddDays(-1));
        return days.RemoveAll(d => string.CompareOrdinal(d.Day, first) < 0 || string.CompareOrdinal(d.Day, last) > 0) > 0;
    }
    // settings.xml -> data-use.xml, settings-<account id>.xml -> data-use-<account id>.xml, in the same folder; "" stays "".
    internal static string FileFor(string settingsFile) {
        if (settingsFile.Length == 0) return "";
        string name = Path.GetFileName(settingsFile);
        return Path.Combine(Path.GetDirectoryName(settingsFile), "data-use" + (name.StartsWith("settings", StringComparison.OrdinalIgnoreCase) ? name.Substring(8) : ".xml"));
    }
    // Every place is read (the normal and the administrator way of running each have their own); the first one that has a day wins.
    // A damaged file, or one from another PC, is skipped: its days are read from Windows again.
    static DayUseFile ReadFile(string file) { using (FileStream stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) return (DayUseFile)Xml.Deserialize(stream); }
    static bool ThisPc(DayUseFile content) { return string.Equals(content.Pc, Pc, StringComparison.OrdinalIgnoreCase); }
    internal static List<DayUse> Load(IEnumerable<string> places) {
        List<DayUse> days = new List<DayUse>();
        foreach (string place in places) {
            try {
                if (!File.Exists(place)) continue;
                DayUseFile content = ReadFile(place);
                if (!ThisPc(content) || content.Version < 2) continue;
                foreach (DayUse day in content.Days) {
                    DateTime date;
                    if (day == null || !DateTime.TryParseExact(day.Day, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date) || days.Any(d => d.Day == day.Day)) continue;
                    day.Apps = (day.Apps ?? new List<AppUse>()).Where(a => a != null && !string.IsNullOrEmpty(a.Name)).ToList(); day.Pick();
                    days.Add(day);
                }
            } catch (Exception) { }
        }
        return days;
    }
    // True = saved, or this copy saves nothing. A save that failed is tried again at the next look.
    internal static bool Save(string file, List<DayUse> days) {
        if (string.IsNullOrEmpty(file)) return true;
        string temporary = file + ".tmp";
        try {
            DayUseFile content = new DayUseFile();
            content.Pc = Pc;
            content.Days = days.OrderByDescending(d => d.Day, StringComparer.Ordinal).ToList();
            using (FileStream stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None)) { PrivateFile.Keep(temporary); Xml.Serialize(stream, content); stream.Flush(true); }
            PrivateFile.Keep(file);
            if (File.Exists(file)) File.Replace(temporary, file, null); else File.Move(temporary, file);
            return true;
        } catch (Exception) { try { File.Delete(temporary); } catch (Exception) { } return false; }   // nothing lost: Windows still has the days
    }

    static DayUse Read(DateTime from, DateTime to) {
        bool complete;
        DayUse day = Build(from, Asked(from, to, out complete), NameOf);
        day.Partial = !complete;
        return day;
    }
    // Adds the connections together, joins the parts of one app (versions, helpers with the same name) and picks both top threes.
    internal static DayUse Build(DateTime day, List<Raw> raw, Func<string, string> nameOf) {
        DayUse result = new DayUse();
        result.Day = Key(day);
        // Traffic through a VPN or a virtual switch is counted there and again on the real connection it leaves by.
        bool real = raw.Any(r => !r.Virtual && r.Down + r.Up > 0);
        foreach (Raw r in raw) if (!real || !r.Virtual) { result.Down += r.Down; result.Up += r.Up; }
        Dictionary<string, AppUse> apps = new Dictionary<string, AppUse>(StringComparer.Ordinal);
        foreach (Raw r in raw) {
            if (r.Id.Length == 0) continue;   // traffic Windows does not put a name to: part of the day's total, but not an app
            string name = nameOf(r.Id);
            AppUse app;
            if (!apps.TryGetValue(name, out app)) { app = new AppUse(); app.Name = name; apps[name] = app; }
            app.Down += r.Down; app.Up += r.Up;
            if (!real || !r.Virtual) { app.OfDown += r.Down; app.OfUp += r.Up; }
        }
        result.Apps = apps.Values.Where(a => a.Down + a.Up >= 1000).OrderByDescending(a => a.Down + a.Up).ThenBy(a => a.Name, StringComparer.Ordinal).ToList();
        result.Pick();
        return result;
    }
    // Whether a connection's traffic is counted again on the real connection it leaves by. Cable (6), Wi-Fi (71) and mobile
    // broadband (243, 244) are real, also when the adapter is unplugged by now; VPN programs and virtual machines that
    // pass for a cable give themselves away by their name.
    internal static bool IsVirtual(uint kind, string name) { return (kind != 6 && kind != 71 && kind != 243 && kind != 244) || Sampler.NamedVirtual(name); }
    static T Wait<T>(Windows.Foundation.IAsyncOperation<T> work, int milliseconds) {
        ManualResetEvent done = new ManualResetEvent(false);   // not disposed: a late answer may still set it
        work.Completed = delegate { done.Set(); };
        if (!done.WaitOne(Math.Max(0, milliseconds))) { try { work.Cancel(); } catch (Exception) { } throw new TimeoutException("Windows did not answer in time."); }
        return work.GetResults();   // throws if Windows reported an error
    }
    // One question to Windows gets 15 seconds in all. After one that ran out, the next ones get 2 seconds each for a
    // minute, so that a Windows that has stopped answering holds nobody up for long.
    const int Patience = 15000, ShortPatience = 2000;
    static long ranOutAt;
    static Reading AskWindows(DateTime from, DateTime to) {
        long before = Interlocked.Read(ref ranOutAt);
        int allowed = before != 0 && Stopwatch.GetTimestamp() - before < Stopwatch.Frequency * 60 ? ShortPatience : Patience;
        Stopwatch clock = Stopwatch.StartNew();
        Connectivity.NetworkUsageStates every = new Connectivity.NetworkUsageStates();
        every.Roaming = Connectivity.TriStates.DoNotCare; every.Shared = Connectivity.TriStates.DoNotCare;
        Dictionary<string, string> adapters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (NetworkInterface n in Sampler.Interfaces()) adapters[n.Id.Trim('{', '}')] = n.Name + " " + n.Description;
        Reading reading = new Reading();
        int asked = 0;
        Exception trouble = null;
        // All connections are asked at once and then waited for: one takes about 0.2 s, and there can be many saved ones.
        List<KeyValuePair<bool, Windows.Foundation.IAsyncOperation<IReadOnlyList<Connectivity.AttributedNetworkUsage>>>> asking = new List<KeyValuePair<bool, Windows.Foundation.IAsyncOperation<IReadOnlyList<Connectivity.AttributedNetworkUsage>>>>();
        foreach (Connectivity.ConnectionProfile profile in Connectivity.NetworkInformation.GetConnectionProfiles()) {
            try {
                string name = null;
                uint kind = profile.IsWlanConnectionProfile ? 71u : profile.IsWwanConnectionProfile ? 243u : 0u;
                if (profile.NetworkAdapter != null) { kind = profile.NetworkAdapter.IanaInterfaceType; adapters.TryGetValue(profile.NetworkAdapter.NetworkAdapterId.ToString(), out name); }
                asking.Add(new KeyValuePair<bool, Windows.Foundation.IAsyncOperation<IReadOnlyList<Connectivity.AttributedNetworkUsage>>>(IsVirtual(kind, name ?? ""), profile.GetAttributedNetworkUsageAsync(new DateTimeOffset(from), new DateTimeOffset(to), every)));
            } catch (Exception e) { trouble = e; }
        }
        foreach (KeyValuePair<bool, Windows.Foundation.IAsyncOperation<IReadOnlyList<Connectivity.AttributedNetworkUsage>>> one in asking) {
            try {
                foreach (Connectivity.AttributedNetworkUsage use in Wait(one.Value, allowed - (int)clock.ElapsedMilliseconds)) {
                    Raw raw = new Raw();
                    raw.Id = use.AttributionId ?? ""; raw.Virtual = one.Key;
                    raw.Down = (long)use.BytesReceived; raw.Up = (long)use.BytesSent;
                    reading.Rows.Add(raw);
                }
                asked++;
            } catch (Exception e) { trouble = e; if (e is TimeoutException && allowed == Patience) Interlocked.Exchange(ref ranOutAt, Stopwatch.GetTimestamp()); }
        }
        if (asked == 0) throw trouble ?? new InvalidOperationException("Windows named no connection.");   // nothing could be read: not the same as "nothing was used"
        reading.Complete = trouble == null;
        return reading;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern uint QueryDosDeviceW(string device, System.Text.StringBuilder target, int size);
    // Windows names a desktop app by \device\harddiskvolume3\folder\app.exe, a Store app by its family name, and itself by "System".
    static string NameOf(string id) {
        lock (names) {
            string name;
            if (names.TryGetValue(id, out name)) return name;
            try { name = id.StartsWith(@"\", StringComparison.Ordinal) ? FileName(id) : PackageName(id); } catch (Exception) { name = ""; }
            if (string.IsNullOrEmpty(name)) name = PlainName(id);
            names[id] = name;
            return name;
        }
    }
    // The name without asking Windows: "fdm" for ...\fdm.exe, "WhatsAppDesktop" for 5319275A.WhatsAppDesktop_cv1g1gvanyjgm.
    internal static string PlainName(string id) {
        if (id.Equals("System", StringComparison.OrdinalIgnoreCase) || id.StartsWith(@"System\", StringComparison.OrdinalIgnoreCase)) return "Windows";
        string last = id.Substring(id.LastIndexOf('\\') + 1);
        if (id.StartsWith(@"\", StringComparison.Ordinal)) return last.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && last.Length > 4 ? last.Substring(0, last.Length - 4) : last;
        int under = last.LastIndexOf('_');
        if (under > 0) last = last.Substring(0, under);
        return last.Substring(last.LastIndexOf('.') + 1);
    }
    static string FileName(string id) {
        string family = StoreFamily(id), store = family.Length > 0 ? PackageName(family) : "";
        if (store.Length > 0) return store;
        string file = null;
        foreach (string drive in Environment.GetLogicalDrives()) {
            System.Text.StringBuilder target = new System.Text.StringBuilder(260);
            if (QueryDosDeviceW(drive.Substring(0, 2), target, 260) == 0) continue;
            if (id.StartsWith(target + @"\", StringComparison.OrdinalIgnoreCase)) { file = drive.Substring(0, 2) + id.Substring(target.Length); break; }
        }
        if (file != null && !File.Exists(file)) file = NewerCopy(file);
        if (file == null) return "";
        FileVersionInfo info = FileVersionInfo.GetVersionInfo(file);
        return BestName(file, info.ProductName, info.FileDescription, Environment.GetFolderPath(Environment.SpecialFolder.Windows));
    }
    // Apps that update themselves often live in a folder named after their version, and the old one is deleted: for
    // ...\claude-code\2.1.3\a1b2\claude.exe this finds ...\claude-code\2.2.0\c3d4\claude.exe, so both count as one app.
    static readonly System.Text.RegularExpressions.Regex VersionFolder = new System.Text.RegularExpressions.Regex(@"^[A-Za-z-]*\d+\.\d+");
    internal static string NewerCopy(string file) {
        string name = Path.GetFileName(file);
        string folder = Path.GetDirectoryName(file);
        while (folder != null && Path.GetDirectoryName(folder) != null && !VersionFolder.IsMatch(Path.GetFileName(folder))) folder = Path.GetDirectoryName(folder);
        string above = folder == null ? null : Path.GetDirectoryName(folder);
        if (above == null || !Directory.Exists(above)) return null;
        string inside = file.Substring(folder.Length + 1);
        foreach (string other in Directory.EnumerateDirectories(above).Where(d => VersionFolder.IsMatch(Path.GetFileName(d))).Take(50)) {
            if (File.Exists(Path.Combine(other, inside))) return Path.Combine(other, inside);
            string deeper = Directory.EnumerateDirectories(other).Take(20).Select(d => Path.Combine(d, name)).FirstOrDefault(File.Exists);
            if (deeper != null) return deeper;
        }
        return null;
    }
    // ...\WindowsApps\OpenAI.Codex_26.1_x64__2p2nqsd0c76g0\app\codex.exe is a part of the Store app OpenAI.Codex_2p2nqsd0c76g0.
    internal static string StoreFamily(string path) {
        string[] parts = path.Split('\\');
        int at = Array.FindIndex(parts, part => part.Equals("WindowsApps", StringComparison.OrdinalIgnoreCase));
        if (at < 0 || at + 2 >= parts.Length) return "";
        string[] full = parts[at + 1].Split('_');
        return full.Length == 5 ? full[0] + "_" + full[4] : "";
    }
    // The product's name ("Android Studio"), except for Windows' own programs, which all carry the name of Windows itself.
    internal static string BestName(string file, string product, string description, string windows) {
        product = (product ?? "").Trim(); description = (description ?? "").Trim();
        if (Path.GetFileName(file).Equals("svchost.exe", StringComparison.OrdinalIgnoreCase)) return "Windows services";
        bool ofWindows = file.StartsWith(windows.TrimEnd('\\') + @"\", StringComparison.OrdinalIgnoreCase) || product.IndexOf("Windows®", StringComparison.OrdinalIgnoreCase) >= 0;
        string name = ofWindows || product.Length == 0 ? description : product;
        return name.Length == 0 || name.Length > 60 ? Path.GetFileNameWithoutExtension(file) : name;
    }
    static string PackageName(string family) {
        if (family.IndexOf('_') < 0) return "";
        foreach (Windows.ApplicationModel.Package package in new Windows.Management.Deployment.PackageManager().FindPackagesForUser("", family))
            if (!string.IsNullOrEmpty(package.DisplayName)) return package.DisplayName;
        return "";
    }
}

// Windows 11 look for the menu and hover card: the flyout colours Windows uses, the user's accent colour,
// and window corners rounded by Windows itself (smooth, unlike a clipped Region). On Windows 10 the
// corner and border calls are ignored and the windows stay square.
static class Fluent {
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);
    public static Color Back(bool dark) { return dark ? Color.FromArgb(44, 44, 44) : Color.FromArgb(249, 249, 249); }
    public static Color Hover(bool dark) { return dark ? Color.FromArgb(58, 58, 58) : Color.FromArgb(234, 234, 234); }
    public static Color Ink(bool dark) { return dark ? Color.White : Color.FromArgb(26, 26, 26); }
    public static Color Dim(bool dark) { return dark ? Color.FromArgb(160, 160, 160) : Color.FromArgb(100, 100, 100); }
    public static Color Line(bool dark) { return dark ? Color.FromArgb(64, 64, 64) : Color.FromArgb(222, 222, 222); }
    // The Windows accent colour, lightened on dark surfaces so it stays readable (as Windows does).
    public static Color Accent(bool dark) {
        Color accent = dark ? Color.FromArgb(96, 205, 255) : Color.FromArgb(0, 95, 184);
        int? abgr = AccentValue();
        if (abgr.HasValue) {
            accent = Color.FromArgb(abgr.Value & 0xFF, (abgr.Value >> 8) & 0xFF, (abgr.Value >> 16) & 0xFF);
            if (dark) accent = Color.FromArgb((accent.R + 255 * 2) / 3, (accent.G + 255 * 2) / 3, (accent.B + 255 * 2) / 3);
        }
        return accent;
    }
    // The registry is read at most every 2 seconds, not on every paint and every ticked menu row.
    static int? accentValue;
    static long accentReadAt;
    static int? AccentValue() {
        long now = Stopwatch.GetTimestamp();
        if (accentReadAt != 0 && now - accentReadAt < Stopwatch.Frequency * 2) return accentValue;
        int? found = null;
        try {
            using (RegistryKey key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\DWM")) {
                object value = key == null ? null : key.GetValue("AccentColor");
                if (value is int) found = (int)value;
            }
        } catch (Exception) { }
        accentValue = found; accentReadAt = now;
        return found;
    }
    // DWMWA_WINDOW_CORNER_PREFERENCE = 33 (2 = round), DWMWA_BORDER_COLOR = 34 (COLORREF).
    public static void Round(IntPtr window, Color border) {
        if (window == IntPtr.Zero) return;
        try {
            int round = 2, colour = border.R | (border.G << 8) | (border.B << 16);
            DwmSetWindowAttribute(window, 33, ref round, 4);
            DwmSetWindowAttribute(window, 34, ref colour, 4);
        } catch (Exception) { }
    }
    public static Color Mix(Color a, Color b, float t) { return Color.FromArgb((int)Math.Round(a.R + (b.R - a.R) * t), (int)Math.Round(a.G + (b.G - a.G) * t), (int)Math.Round(a.B + (b.B - a.B) * t)); }
    static double Light(int channel) { double v = channel / 255.0; return v <= 0.03928 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4); }
    // Contrast between two colours as WCAG measures it (4.5 = the minimum for text).
    public static double Contrast(Color a, Color b) {
        double x = 0.2126 * Light(a.R) + 0.7152 * Light(a.G) + 0.0722 * Light(a.B), y = 0.2126 * Light(b.R) + 0.7152 * Light(b.G) + 0.0722 * Light(b.B);
        return (Math.Max(x, y) + 0.05) / (Math.Min(x, y) + 0.05);
    }
    // Text on a filled button: white where it is readable (as Windows does on a deep accent), black on a pale fill.
    public static Color On(Color fill) { return Contrast(fill, Color.White) >= 4.5 ? Color.White : Color.Black; }
    // The accent colour for text on the surface, nudged until it is readable there.
    public static Color AccentText(bool dark) {
        Color c = Accent(dark);
        for (int i = 0; i < 12 && Contrast(c, Back(dark)) < 4.5; i++) c = Mix(c, dark ? Color.White : Color.Black, 0.15f);
        return c;
    }
    // Outline of a quiet button (3:1 against the surface) and the inset box behind details.
    public static Color Outline(bool dark) { return dark ? Color.FromArgb(118, 118, 118) : Color.FromArgb(137, 137, 137); }
    public static Color Well(bool dark) { return dark ? Color.FromArgb(32, 32, 32) : Color.FromArgb(240, 240, 240); }
    // The Windows 11 text face, or Segoe UI where it is missing.
    public static Font Text(float px, FontStyle style) {
        Font font = new Font("Segoe UI Variable Text", px, style, GraphicsUnit.Pixel);
        if (font.Name.StartsWith("Segoe UI Variable", StringComparison.Ordinal)) return font;
        font.Dispose();
        return new Font("Segoe UI", px, style, GraphicsUnit.Pixel);
    }
    [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)] static extern int SetWindowTheme(IntPtr window, string app, string ids);
    public static void DarkScrollbars(IntPtr window, bool dark) { try { if (dark) SetWindowTheme(window, "DarkMode_Explorer", null); } catch (Exception) { } }
    public static GraphicsPath Rounded(RectangleF r, float radius) {
        float d = radius * 2;
        GraphicsPath path = new GraphicsPath();
        path.AddArc(r.X, r.Y, d, d, 180, 90); path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90); path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }
}
// The right-click menu drawn like a Windows 11 menu: flat surface, rounded highlight inset from the edges,
// accent-coloured check marks, no grey icon gutter. Light or dark follows the taskbar text setting.
sealed class FluentMenuRenderer : ToolStripRenderer {
    public bool Dark = true;
    public float Scale = 1f;   // the scaling of the taskbar the menu opened from
    protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e) {
        using (SolidBrush brush = new SolidBrush(Fluent.Back(Dark))) e.Graphics.FillRectangle(brush, e.AffectedBounds);
    }
    protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e) { }   // Windows draws the rounded border
    protected override void OnRenderImageMargin(ToolStripRenderEventArgs e) { }
    protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e) {
        if (!e.Item.Selected || !e.Item.Enabled) return;
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        float inset = 4 * Scale;
        using (GraphicsPath path = Fluent.Rounded(new RectangleF(inset, Scale, e.Item.Width - inset * 2, e.Item.Height - Scale * 2), 4 * Scale))
        using (SolidBrush brush = new SolidBrush(Fluent.Hover(Dark))) e.Graphics.FillPath(brush, path);
    }
    // Centred on the whole row, like the arrows and ticks. WinForms' own text box sat about 6 px high in a 32 px row,
    // so every divider looked closer to the row below it than to the row above.
    protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e) {
        Rectangle row = new Rectangle(e.TextRectangle.X, 0, e.TextRectangle.Width, e.Item.Height);
        TextFormatFlags flags = (e.TextFormat & ~(TextFormatFlags.Top | TextFormatFlags.Bottom)) | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine;
        TextRenderer.DrawText(e.Graphics, e.Text, e.TextFont, row, e.Item.Enabled ? Fluent.Ink(Dark) : Fluent.Dim(Dark), flags);
    }
    protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e) { e.ArrowColor = Fluent.Dim(Dark); base.OnRenderArrow(e); }
    protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e) {
        int y = e.Item.Height / 2;
        using (Pen pen = new Pen(Fluent.Line(Dark), Math.Max(1f, (float)Math.Round(Scale)))) e.Graphics.DrawLine(pen, 4 * Scale, y, e.Item.Width - 4 * Scale, y);
    }
    protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e) {
        Rectangle r = e.ImageRectangle;
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        if (Meter.PickOne.Equals(e.Item.Tag)) {
            float d = r.Height * 0.38f;
            using (SolidBrush dot = new SolidBrush(Fluent.Accent(Dark))) e.Graphics.FillEllipse(dot, r.X + (r.Width - d) / 2f, r.Y + (r.Height - d) / 2f, d, d);
            return;
        }
        using (Pen pen = new Pen(Fluent.Accent(Dark), Math.Max(1.5f, r.Height / 9f))) {
            pen.StartCap = LineCap.Round; pen.EndCap = LineCap.Round; pen.LineJoin = LineJoin.Round;
            e.Graphics.DrawLines(pen, new[] { new PointF(r.X + r.Width * 0.2f, r.Y + r.Height * 0.52f), new PointF(r.X + r.Width * 0.42f, r.Y + r.Height * 0.74f), new PointF(r.X + r.Width * 0.82f, r.Y + r.Height * 0.3f) });
        }
    }
}
// Small non-activating popup that lists the top applications for the hovered meter value.
public sealed class HoverCard : Form {
    string title = "", detail = "", note = "", footer = "";
    bool notice;
    public bool NoteBright;   // a note that tells you what to do is drawn at normal brightness; a status such as "Measuring…" stays grey
    List<UsageRow> rows = new List<UsageRow>();
    Font font, bold;
    float fontPx;
    bool light;
    int pad = 10, rowHeight = 20, headGap = 4, valueWidth, radius = 8;
    public HoverCard() {
        FormBorderStyle = FormBorderStyle.None; ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual; AutoScaleMode = AutoScaleMode.None; DoubleBuffered = true;
        fade.Interval = 10; fade.Tick += delegate { FadeStep(); };
    }
    protected override bool ShowWithoutActivation { get { return true; } }
    // A quick fade in and out (Ali, 2026-12-22), like the panels at the right end of the taskbar. The window is always a
    // see-through one (0x00080000) and only its strength changes: Form.Opacity would switch that style on and off.
    const int FadeInMs = 150, FadeOutMs = 100;
    readonly System.Windows.Forms.Timer fade = new System.Windows.Forms.Timer();
    readonly Stopwatch fading = new Stopwatch();
    bool leaving, unseen;
    float level, fadeFrom;
    // Off when "Animation effects" is off in Windows' settings (SPI_GETCLIENTAREAANIMATION).
    internal static Func<bool> Animate = delegate { int on = 1; return !Native.SystemParametersInfoW(0x1042, 0, ref on, 0) || on != 0; };
    internal bool Open { get { return Visible && !leaving; } }   // not when it is on its way out
    internal float Level { get { return level; } }
    void SetLevel(float value) {
        level = value;
        if (IsHandleCreated) Native.SetLayeredWindowAttributes(Handle, 0, (byte)(unseen ? 0 : Math.Round(value * 255)), 2);
    }
    void StartFade() {
        fadeFrom = level;   // turned round halfway, it goes on from there
        fading.Restart();
        if (Animate()) fade.Start(); else FadeTo(1);
    }
    void FadeStep() { FadeTo(Math.Min(1f, fading.ElapsedMilliseconds / (float)(leaving ? FadeOutMs : FadeInMs))); }
    void FadeTo(float part) {
        float eased = 1 - (1 - part) * (1 - part);
        SetLevel(fadeFrom + ((leaving ? 0 : 1) - fadeFrom) * eased);
        if (part < 1) return;
        fade.Stop();
        if (leaving) { leaving = false; Hide(); }
    }
    public void FadeOut() {
        if (!Open) return;
        leaving = true; StartFade();
    }
    // Always on top comes from the window style (0x8), not from Form.TopMost: with TopMost set, WinForms activates the
    // window when it is created and gives it the keyboard each time it is shown, taking both from whoever is working.
    internal static bool Quiet;   // a self-test shows the popup see-through and click-through
    protected override CreateParams CreateParams { get { CreateParams c = base.CreateParams; c.ExStyle |= 0x08000000 | 0x80 | 0x8 | 0x00080000 | (Quiet ? 0x20 : 0); return c; } }
    protected override void OnHandleCreated(EventArgs e) { base.OnHandleCreated(e); unseen = Quiet; SetLevel(level); rounded = false; ApplyCorners(); }
    bool roundedFor, rounded;
    // Shows the popup above every window. The always-on-top style alone was not enough: Windows can file a hidden window
    // far down among ordinary windows (seen 2026-12-04: 215th, under a maximised app) and showing it does not move it,
    // so the popup opened behind the app in front and nobody saw it. Raise it to the top each time it is shown.
    public void ShowOnTop() {
        if (!Open) {
            if (!Visible) SetLevel(0);
            leaving = false;
            if (!Visible) Show();
            StartFade();   // after Show: the first time that takes long enough to skip half the fade
        }
        Native.SetWindowPos(Handle, new IntPtr(-1), 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010 | 0x0400);   // HWND_TOPMOST; no move, size or activation
    }
    internal string Title { get { return title; } }   // self-test
    internal string Shown { get { return rows.Count > 0 ? rows[0].Name : note; } }   // self-test
    // True when every window above the popup is also always on top (it is not hidden under an ordinary window).
    internal bool OnTop() {
        for (IntPtr above = Native.GetWindow(Handle, 3); above != IntPtr.Zero; above = Native.GetWindow(above, 3))
            if ((Native.GetWindowLong(above, -20) & 0x8) == 0) return false;
        return true;
    }
    void ApplyCorners() {
        if (!IsHandleCreated || (rounded && roundedFor == light)) return;
        Fluent.Round(Handle, Fluent.Line(!light)); rounded = true; roundedFor = light;
    }
    protected override void Dispose(bool disposing) {
        if (disposing) { fade.Dispose(); if (font != null) font.Dispose(); if (bold != null) bold.Dispose(); }
        base.Dispose(disposing);
    }
    const TextFormatFlags Plain = TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix;   // an "&" in a name is an "&"
    public void SetContent(string titleText, List<UsageRow> usageRows, string noteText, string footerText, float px, bool lightTheme, float scale) {
        int cut = titleText.IndexOf('\n');
        title = cut < 0 ? titleText : titleText.Substring(0, cut); detail = cut < 0 ? "" : " · " + titleText.Substring(cut + 1);
        notice = false; rows = usageRows; note = noteText; footer = footerText ?? ""; light = lightTheme;
        ApplyCorners();
        if (font == null || Math.Abs(px - fontPx) > 0.1f) {
            if (font != null) { font.Dispose(); bold.Dispose(); }
            font = new Font("Segoe UI Variable Small", px, FontStyle.Regular, GraphicsUnit.Pixel);
            bold = new Font("Segoe UI Variable Small", px, FontStyle.Bold, GraphicsUnit.Pixel);
            fontPx = px;
        }
        pad = Math.Max(6, (int)(10 * scale)); rowHeight = (int)Math.Round(px * 2.0); headGap = (int)(4 * scale); radius = Math.Max(4, (int)(8 * scale));
        TextFormatFlags flags = Plain;
        int valueW = 0, nameW = 0;
        foreach (UsageRow row in rows) {
            valueW = Math.Max(valueW, TextRenderer.MeasureText(row.Value, font, Size.Empty, flags).Width);
            nameW = Math.Max(nameW, TextRenderer.MeasureText(row.Name, font, Size.Empty, flags).Width);
        }
        nameW = Math.Min(nameW, (int)(220 * scale));
        valueWidth = valueW;
        int titleW = TextRenderer.MeasureText(title, bold, Size.Empty, flags).Width + (detail.Length > 0 ? TextRenderer.MeasureText(detail, font, Size.Empty, flags).Width : 0);
        string[] noteLines = note.Split('\n');
        int noteW = rows.Count == 0 ? noteLines.Max(line => TextRenderer.MeasureText(line, font, Size.Empty, flags).Width) : 0;
        if (footer.Length > 0) noteW = Math.Max(noteW, TextRenderer.MeasureText(footer, font, Size.Empty, flags).Width);
        int content = Math.Max(Math.Max(titleW, nameW + (int)(18 * scale) + valueW), Math.Max(noteW, (int)(170 * scale)));
        int lines = BodyLines;
        int width = content + pad * 2, height = pad + rowHeight + headGap + lines * rowHeight + (footer.Length > 0 ? headGap + rowHeight : 0) + pad;
        if (width != Width || height != Height) Size = new Size(width, height);
    }
    // One short line and nothing else, for a confirmation such as "Copied".
    public void SetNotice(string text, float px, bool lightTheme, float scale) {
        SetContent(text, new List<UsageRow>(), "", "", px, lightTheme, scale);
        notice = true;
        Size = new Size(TextRenderer.MeasureText(title, bold, Size.Empty, Plain).Width + pad * 2, rowHeight + pad);
    }
    protected override void OnPaint(PaintEventArgs e) {
        if (font == null) return;
        Graphics g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        bool dark = !light;
        Color back = Fluent.Back(dark), ink = Fluent.Ink(dark), dim = Fluent.Dim(dark), accent = Fluent.Accent(dark);
        using (SolidBrush brush = new SolidBrush(back)) g.FillRectangle(brush, ClientRectangle);
        TextFormatFlags left = Plain | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis;
        TextFormatFlags right = Plain | TextFormatFlags.VerticalCenter | TextFormatFlags.Right;
        int inner = Width - pad * 2;
        if (notice) { TextRenderer.DrawText(g, title, bold, ClientRectangle, ink, Plain | TextFormatFlags.VerticalCenter | TextFormatFlags.HorizontalCenter); return; }
        TextRenderer.DrawText(g, title, bold, new Rectangle(pad, pad, inner, rowHeight), ink, left);
        if (detail.Length > 0) {
            int lead = TextRenderer.MeasureText(g, title, bold, Size.Empty, Plain).Width;
            TextRenderer.DrawText(g, detail, font, new Rectangle(pad + lead, pad, Math.Max(0, inner - lead), rowHeight), dim, left);
        }
        int top = pad + rowHeight + headGap;
        using (Pen line = new Pen(Fluent.Line(dark))) g.DrawLine(line, pad, top - headGap / 2, Width - pad, top - headGap / 2);
        if (rows.Count == 0) {
            string[] noteLines = note.Split('\n');
            for (int i = 0; i < noteLines.Length; i++) TextRenderer.DrawText(g, noteLines[i], font, new Rectangle(pad, top + i * rowHeight, inner, rowHeight), NoteBright ? ink : dim, left);
        }
        for (int i = 0; i < rows.Count; i++) {
            UsageRow row = rows[i];
            int y = top + i * rowHeight;
            int barWidth = (int)Math.Round(inner * row.Fraction);
            if (barWidth > 0)
                using (GraphicsPath bar = Fluent.Rounded(new RectangleF(pad, y + 2, Math.Max(barWidth, 6), rowHeight - 4), 3))
                using (SolidBrush fill = new SolidBrush(Color.FromArgb(light ? 46 : 70, accent))) g.FillPath(fill, bar);
            TextRenderer.DrawText(g, row.Name, font, new Rectangle(pad + 4, y, Math.Max(10, inner - valueWidth - 14), rowHeight), ink, left);
            TextRenderer.DrawText(g, row.Value, font, new Rectangle(pad, y, inner - 4, rowHeight), ink, right);
        }
        if (footer.Length > 0) TextRenderer.DrawText(g, footer, font, new Rectangle(pad, FooterTop, inner, rowHeight), dim, left);
    }
    // Rows of the list, or lines of the note when there is no list (the same count SetContent sizes the window by).
    internal int BodyLines { get { return rows.Count > 0 ? rows.Count : Math.Max(1, note.Split('\n').Length); } }
    // The footer sits below the last row or the last note line, never on top of it.
    internal int FooterTop { get { return pad + rowHeight + headGap + BodyLines * rowHeight + headGap; } }
}
// The app's icon, drawn in code: an LED level meter (two rows of rounded segments) on a graphite tile,
// ice-blue lit segments running to white, one coral segment at the end of the top row. The same mark
// without the tile, in one colour, is the tray icon. At the sizes Windows asks for, every segment sits
// on whole pixels (the tables below), so nothing is blurred at 16 px. Build.ps1 asks the built app for
// TaskbarNet.ico (--make-icon) and builds it into the file.
public static class AppIcon {
    public static readonly int[] Sizes = { 16, 20, 24, 32, 48, 64, 256 };
    public static readonly Color Tile = Color.FromArgb(30, 34, 39), Ice = Color.FromArgb(159, 216, 255), Coral = Color.FromArgb(255, 90, 77), Unlit = Color.FromArgb(66, 72, 81);
    static readonly Color TileTop = Color.FromArgb(46, 51, 59);
    internal struct Grid { public int Count, W, H, Gap, Rows, Lit, X, Y; }
    // size, segments per row, segment width, segment height, gap between segments, space between the rows, lit segments in the bottom row
    static readonly int[][] TileGrids = { new[] { 16, 3, 4, 3, 1, 2, 1 }, new[] { 20, 3, 4, 3, 2, 2, 1 }, new[] { 24, 3, 6, 4, 1, 4, 1 }, new[] { 32, 4, 5, 3, 2, 4, 2 }, new[] { 48, 5, 6, 4, 2, 6, 2 }, new[] { 64, 6, 7, 5, 2, 8, 2 }, new[] { 256, 6, 28, 18, 6, 28, 2 } };
    static readonly int[][] MarkGrids = { new[] { 16, 3, 4, 4, 2, 2, 1 }, new[] { 20, 3, 6, 4, 1, 2, 1 }, new[] { 24, 3, 6, 4, 2, 4, 1 }, new[] { 32, 4, 6, 4, 2, 4, 2 } };
    internal static Grid Layout(int size, bool tile) {
        Grid g = new Grid();
        foreach (int[] row in tile ? TileGrids : MarkGrids)
            if (row[0] == size) { g.Count = row[1]; g.W = row[2]; g.H = row[3]; g.Gap = row[4]; g.Rows = row[5]; g.Lit = row[6]; }
        if (g.Count == 0) {   // any other size: the same proportions, rounded to whole pixels
            g.Count = size < 28 ? 3 : size < 44 ? 4 : size < 56 ? 5 : 6;
            g.Gap = Math.Max(1, (int)Math.Round(size * (g.Count == 6 ? 0.03 : g.Count == 5 ? 0.04 : 0.06)));
            g.W = Math.Max(2, (int)((size * (tile ? 0.8 : 1.0) - g.Gap * (g.Count - 1)) / g.Count));
            g.H = Math.Max(2, (int)Math.Round(g.W * 0.64));
            g.Rows = Math.Max(2, (int)Math.Round(g.H * 1.5));
            g.Lit = g.Count == 3 ? 1 : 2;
        }
        g.X = (size - g.Count * g.W - (g.Count - 1) * g.Gap) / 2; g.Y = (size - 2 * g.H - g.Rows) / 2;
        return g;
    }
    static float Corner(int h) { return h >= 8 ? h / 2f : h >= 5 ? 1.5f : 1f; }
    static RectangleF Segment(Grid grid, int row, int i) { return new RectangleF(grid.X + i * (grid.W + grid.Gap), grid.Y + row * (grid.H + grid.Rows), grid.W, grid.H); }
    // Lit segments run from ice blue to white along a row; the last one of the top row is coral.
    static Color Lit(Grid grid, int row, int i) {
        if (row == 0 && i == grid.Count - 1) return Coral;
        if (row == 1 && i >= grid.Lit) return Unlit;
        return Fluent.Mix(Ice, Color.White, grid.Count <= 2 ? 0f : i / (float)(grid.Count - 2));
    }
    // The full-colour icon at any size.
    public static Bitmap Draw(int size) {
        Bitmap bitmap = new Bitmap(size, size, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        Grid grid = Layout(size, true);
        using (Graphics g = Graphics.FromImage(bitmap)) {
            g.SmoothingMode = SmoothingMode.AntiAlias; g.PixelOffsetMode = PixelOffsetMode.Half;
            g.Clear(Color.Transparent);
            RectangleF all = new RectangleF(0, 0, size, size);
            using (GraphicsPath tile = Fluent.Rounded(all, (float)Math.Round(size * 0.22))) {
                using (LinearGradientBrush fill = new LinearGradientBrush(new PointF(0, -1), new PointF(0, size + 1), size >= 32 ? TileTop : Fluent.Mix(Tile, TileTop, 0.5f), Tile)) g.FillPath(fill, tile);
                // A faint lighter rim, strongest at the top, so the tile keeps its shape on a dark background.
                if (size >= 32) {
                    RectangleF inside = all; inside.Inflate(-0.5f, -0.5f);
                    using (GraphicsPath rim = Fluent.Rounded(inside, (float)Math.Round(size * 0.22) - 0.5f))
                    using (LinearGradientBrush fade = new LinearGradientBrush(new PointF(0, -1), new PointF(0, size + 1), Color.FromArgb(44, 255, 255, 255), Color.FromArgb(10, 255, 255, 255)))
                    using (Pen pen = new Pen(fade, 1f)) g.DrawPath(pen, rim);
                }
                // Glow only where there is room for it; small sizes stay crisp.
                int glow = size >= 64 ? size / 21 : 0, layers = Math.Min(glow, 8);
                if (glow > 0) {
                    g.SetClip(tile);
                    for (int row = 0; row < 2; row++) for (int i = 0; i < grid.Count; i++) {
                        Color lit = Lit(grid, row, i);
                        if (lit == Unlit) continue;
                        for (int k = layers; k >= 1; k--) {
                            float spread = glow * k / (float)layers;
                            RectangleF halo = Segment(grid, row, i); halo.Inflate(spread, spread);
                            using (GraphicsPath path = Fluent.Rounded(halo, halo.Height / 2f))
                            using (SolidBrush brush = new SolidBrush(Color.FromArgb(9, lit))) g.FillPath(brush, path);
                        }
                    }
                    g.ResetClip();
                }
            }
            for (int row = 0; row < 2; row++) for (int i = 0; i < grid.Count; i++)
                using (GraphicsPath path = Fluent.Rounded(Segment(grid, row, i), Corner(grid.H)))
                using (SolidBrush brush = new SolidBrush(Lit(grid, row, i))) g.FillPath(brush, path);
        }
        return bitmap;
    }
    // The same mark in one colour, without the tile and without the unlit segments: the tray icon.
    public static Bitmap DrawMark(int size, Color ink) {
        Bitmap bitmap = new Bitmap(size, size, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        Grid grid = Layout(size, false);
        using (Graphics g = Graphics.FromImage(bitmap)) {
            g.SmoothingMode = SmoothingMode.AntiAlias; g.PixelOffsetMode = PixelOffsetMode.Half;
            g.Clear(Color.Transparent);
            using (SolidBrush brush = new SolidBrush(ink))
                for (int row = 0; row < 2; row++) for (int i = 0; i < (row == 0 ? grid.Count : grid.Lit); i++)
                    using (GraphicsPath path = Fluent.Rounded(Segment(grid, row, i), Corner(grid.H))) g.FillPath(brush, path);
        }
        return bitmap;
    }
    [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr h);
    public static Icon ToIcon(Bitmap bitmap) {
        IntPtr handle = bitmap.GetHicon();
        try { return (Icon)Icon.FromHandle(handle).Clone(); } finally { DestroyIcon(handle); }
    }
    static Icon windowIcon;
    // Every size in one icon, for the app's own windows (title bar, taskbar button, Alt+Tab).
    public static Icon ForWindows { get { if (windowIcon == null) using (MemoryStream s = new MemoryStream(Ico())) windowIcon = new Icon(s); return windowIcon; } }
    // A Windows .ico file holding every size: plain 32-bit pictures up to 64 px, PNG for 256 px (what Windows expects).
    public static byte[] Ico() {
        List<byte[]> images = new List<byte[]>();
        foreach (int size in Sizes) using (Bitmap b = Draw(size)) images.Add(size >= 256 ? Png(b) : Dib(b));
        using (MemoryStream file = new MemoryStream()) using (BinaryWriter w = new BinaryWriter(file)) {
            w.Write((short)0); w.Write((short)1); w.Write((short)Sizes.Length);
            int offset = 6 + 16 * Sizes.Length;
            for (int i = 0; i < Sizes.Length; i++) {
                byte edge = (byte)(Sizes[i] >= 256 ? 0 : Sizes[i]);
                w.Write(edge); w.Write(edge); w.Write((byte)0); w.Write((byte)0); w.Write((short)1); w.Write((short)32);
                w.Write(images[i].Length); w.Write(offset);
                offset += images[i].Length;
            }
            foreach (byte[] image in images) w.Write(image);
            w.Flush();
            return file.ToArray();
        }
    }
    static byte[] Png(Bitmap b) { using (MemoryStream s = new MemoryStream()) { b.Save(s, System.Drawing.Imaging.ImageFormat.Png); return s.ToArray(); } }
    static byte[] Dib(Bitmap b) {
        int size = b.Width, maskRow = ((size + 31) / 32) * 4;
        using (MemoryStream s = new MemoryStream()) using (BinaryWriter w = new BinaryWriter(s)) {
            w.Write(40); w.Write(size); w.Write(size * 2); w.Write((short)1); w.Write((short)32); w.Write(0); w.Write(size * size * 4 + maskRow * size); w.Write(0); w.Write(0); w.Write(0); w.Write(0);
            for (int y = size - 1; y >= 0; y--) for (int x = 0; x < size; x++) { Color c = b.GetPixel(x, y); w.Write(c.B); w.Write(c.G); w.Write(c.R); w.Write(c.A); }
            for (int y = size - 1; y >= 0; y--) {
                byte[] row = new byte[maskRow];
                for (int x = 0; x < size; x++) if (b.GetPixel(x, y).A == 0) row[x / 8] |= (byte)(0x80 >> (x % 8));
                w.Write(row);
            }
            w.Flush();
            return s.ToArray();
        }
    }
    // The sizes inside a .ico file's bytes (0 entries = not an icon). Used by the self-test.
    public static List<int> SizesIn(byte[] ico) {
        List<int> found = new List<int>();
        if (ico == null || ico.Length < 6 || BitConverter.ToInt16(ico, 0) != 0 || BitConverter.ToInt16(ico, 2) != 1) return found;
        int count = BitConverter.ToInt16(ico, 4);
        for (int i = 0; i < count; i++) {
            int at = 6 + 16 * i;
            if (at + 16 > ico.Length) return new List<int>();
            int size = ico[at] == 0 ? 256 : ico[at], length = BitConverter.ToInt32(ico, at + 8), offset = BitConverter.ToInt32(ico, at + 12);
            if (ico[at + 1] != ico[at] || BitConverter.ToInt16(ico, at + 6) != 32 || offset < 6 + 16 * count || length < 8 || offset > ico.Length - length) return new List<int>();
            bool png = ico[offset] == 0x89 && ico[offset + 1] == 0x50;
            if (png != (size >= 256) || (!png && (BitConverter.ToInt32(ico, offset) != 40 || BitConverter.ToInt32(ico, offset + 4) != size))) return new List<int>();
            found.Add(size);
        }
        return found;
    }
    delegate bool ResourceNameProc(IntPtr module, IntPtr type, IntPtr name, IntPtr data);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern IntPtr LoadLibraryExW(string path, IntPtr file, uint flags);
    [DllImport("kernel32.dll")] static extern bool FreeLibrary(IntPtr module);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool EnumResourceNamesW(IntPtr module, IntPtr type, ResourceNameProc callback, IntPtr data);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindResourceW(IntPtr module, IntPtr name, IntPtr type);
    [DllImport("kernel32.dll")] static extern IntPtr LoadResource(IntPtr module, IntPtr resource);
    [DllImport("kernel32.dll")] static extern IntPtr LockResource(IntPtr data);
    [DllImport("kernel32.dll")] static extern uint SizeofResource(IntPtr module, IntPtr resource);
    // The icon sizes built into a program file (empty = no icon). Used by the self-test.
    public static List<int> SizesInFile(string path) {
        List<int> found = new List<int>();
        IntPtr module = LoadLibraryExW(path, IntPtr.Zero, 0x2);   // as a data file: nothing in it runs
        if (module == IntPtr.Zero) return found;
        try {
            IntPtr groupType = new IntPtr(14), resource = IntPtr.Zero;   // RT_GROUP_ICON; the name is only valid inside the callback
            EnumResourceNamesW(module, groupType, delegate(IntPtr m, IntPtr type, IntPtr name, IntPtr data) { resource = FindResourceW(m, name, type); return false; }, IntPtr.Zero);
            if (resource == IntPtr.Zero) return found;
            IntPtr bytes = LockResource(LoadResource(module, resource));
            uint length = SizeofResource(module, resource);
            if (bytes == IntPtr.Zero || length < 6) return found;
            int count = Marshal.ReadInt16(bytes, 4);
            for (int i = 0; i < count && 6 + 14 * (i + 1) <= length; i++) { int edge = Marshal.ReadByte(bytes, 6 + 14 * i); found.Add(edge == 0 ? 256 : edge); }
        } finally { FreeLibrary(module); }
        return found;
    }
}
// Where this copy of the app lives, and what follows from it. The installer puts the app in its own folder inside
// Program Files, which Windows itself protects: ordinary programs cannot change files there, or swap the folder.
// Only that copy may be set to start as administrator at sign-in (a program that starts with full rights must not
// be replaceable), and only that copy updates itself. Every other copy is "portable": it works the same, but it
// never starts as administrator by itself and never updates itself. The app never changes the permissions of any
// folder, wherever it runs from (Build.ps1 stops the build if such a call comes back).
public static class Install {
    public const string SetupFile = "TaskbarNet-Setup.exe";
    const string RecordKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\" + Program.Id;
    public static readonly string Folder = Clean(AppDomain.CurrentDomain.BaseDirectory);
    public static readonly bool Installed = IsInstalled(Folder, Recorded(), ProtectedRoots());
    // A full path on a drive, tidied (no "..", no trailing slash); "" for anything else.
    internal static string Clean(string path) {
        try {
            if (path == null || path.Length < 3 || !char.IsLetter(path[0]) || path[1] != ':' || (path[2] != '\\' && path[2] != '/')) return "";
            return Path.GetFullPath(path).TrimEnd('\\');
        } catch (Exception) { return ""; }
    }
    // True for a folder inside root, at any depth, but not root itself. "C:\Program Files Extra" is not inside "C:\Program Files".
    internal static bool Within(string folder, string root) {
        string inner = Clean(folder), outer = Clean(root);
        return outer.Length > 3 && inner.Length > outer.Length + 1 && inner[outer.Length] == '\\' && inner.StartsWith(outer, StringComparison.OrdinalIgnoreCase);
    }
    // The installed copy sits exactly where the installer recorded, and that place is inside a folder Windows protects.
    // Both must hold: a record alone could point anywhere, and a place alone was not put there by the installer.
    internal static bool IsInstalled(string folder, string recorded, IEnumerable<string> roots) {
        string here = Clean(folder), there = Clean(recorded);
        if (here.Length == 0 || there.Length == 0 || !string.Equals(here, there, StringComparison.OrdinalIgnoreCase)) return false;
        foreach (string root in roots ?? new string[0]) if (Within(here, root)) return true;
        return false;
    }
    internal static List<string> ProtectedRoots() {
        List<string> roots = new List<string>();
        roots.Add(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles));
        roots.Add(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86));
#if TESTID
        roots.Add(Program.TestSetting("Root"));   // a throwaway folder stands in for Program Files in a live test
#endif
        return roots;
    }
    // The program itself, whatever name this copy of it goes by at the moment (the uninstaller renames it first).
    internal static string Exe { get { return Path.Combine(Folder, "TaskbarNet.exe"); } }
    // Written by the installer where only administrators can write (a test build keeps its own record under the user).
    static string Recorded() {
        try {
#if TESTID
            using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RecordKey))
#else
            using (RegistryKey key = Registry.LocalMachine.OpenSubKey(RecordKey))
#endif
                return key == null ? "" : Convert.ToString(key.GetValue("InstallLocation", ""));
        } catch (Exception) { return ""; }
    }
    // The program a startup task runs, read from Windows' description of the task; "" when there is none.
    internal static string TaskCommand(string xml) {
        xml = xml ?? "";
        int start = xml.IndexOf("<Command>", StringComparison.Ordinal), end = xml.IndexOf("</Command>", StringComparison.Ordinal);
        return start >= 0 && end > start ? System.Net.WebUtility.HtmlDecode(xml.Substring(start + 9, end - start - 9)).Trim().Trim('"') : "";
    }
    // A startup entry that starts another copy of TaskbarNet (an older one, somewhere else) is taken over by the installed copy.
    internal static bool ShouldAdopt(string command, string thisExe) {
        string other = Clean((command ?? "").Trim().Trim('"')), mine = Clean(thisExe);
        return other.Length > 0 && mine.Length > 0 && !string.Equals(other, mine, StringComparison.OrdinalIgnoreCase) && string.Equals(Path.GetFileName(other), Path.GetFileName(mine), StringComparison.OrdinalIgnoreCase);
    }
    // Run once by the installer ("--installed"), with the installer's rights. If Start with Windows was set up for a
    // copy somewhere else, it now starts this one, and that copy's settings come along when there are none yet.
    internal static int AfterInstall() {
        if (!Installed) return 1;
        string exe = Application.ExecutablePath, moved = "";
        // A sign-in task of this person's (their own, or the one for the whole PC from before 1.3.1) that starts another
        // copy. Only a task that ALREADY starts with full rights is taken over: a task any program could have made is
        // never turned into one that starts with full rights.
        // One that is switched off stays as it is. With another account's administrator rights the tasks found here
        // would be that account's, and nobody asked to change those.
        foreach (string name in Person.IsMe ? new[] { Meter.TaskName, Meter.OldTaskName } : new string[0]) {
            try {
                string xml = Meter.TaskXml(name), command = TaskCommand(xml);
                if (xml.Length == 0 || !Meter.RunsElevated(xml) || !Meter.IsMine(xml) || !Meter.SwitchedOn(xml) || !ShouldAdopt(command, exe)) continue;
                if (Meter.CreateElevatedTask() != null) continue;
                if (moved.Length == 0) moved = command;
                if (name == Meter.OldTaskName) { string o; Meter.RunSchtasks("/Delete /TN \"" + name + "\" /F", out o); }
            } catch (Exception) { }
        }
        if (Person.IsMe) try { Meter.MoveOldTask(); } catch (Exception) { }   // the old task for this copy (an update from 1.3.0) gets the person's own name
        PrivateFile.KeepAll();
        try {
            using (RegistryKey key = Person.Key(Meter.RunPath, true)) {
                string command = key == null ? "" : Convert.ToString(key.GetValue(Program.Id, ""));
                if (ShouldAdopt(command, exe)) { if (moved.Length == 0) moved = command.Trim().Trim('"'); key.SetValue(Program.Id, "\"" + exe + "\""); }
            }
        } catch (Exception) { }
        try {
            // Into the install folder, never into the user's folders: this runs with the installer's administrator
            // rights. The values are read and written afresh (never a raw copy of a file whose place came from the
            // person's startup entry), and the new file carries today's date.
            string old = moved.Length > 0 ? Path.Combine(Path.GetDirectoryName(moved), "settings.xml") : "", mine = Path.Combine(Folder, Meter.AdminSettingsName(Person.Sid));
            bool found;
            // The file that administrator-run meters shared until 1.3.0 becomes this person's own, and is set aside, so
            // nobody else on the PC picks it up.
            string shared = Path.Combine(Folder, "settings.xml");
            if (File.Exists(shared)) {
                if (!File.Exists(mine)) { Settings values = Meter.ReadSettings(new[] { shared }, "", out found); if (found) Meter.WriteSettings(mine, values); }
                File.Copy(shared, shared + ".before-1.3.1", true); File.Delete(shared);
            }
            if (old.Length > 0 && File.Exists(old) && !File.Exists(mine)) {
                Settings values = Meter.ReadSettings(new[] { old }, "", out found);
                if (found) Meter.WriteSettings(mine, values);
            }
        } catch (Exception) { }
        return 0;
    }
    // Run by the installer ("--launch") after an update or from its last page: starts the installed copy for the person
    // signed in, with their own rights, and looks whether a meter really came. Their sign-in task goes first when they have
    // one (it is their own choice to start as administrator).
    internal static int Launch() {
#if TESTID
        // A test must stay inside whatever started it, and a test installer has no administrator rights to shed.
        ProcessStartInfo plain = new ProcessStartInfo(Exe); plain.UseShellExecute = false; plain.WorkingDirectory = Folder;
        using (Process.Start(plain)) return 0;
#else
        if (Person.IsMe) {
            try {
                string o, xml = Meter.TaskXml(Meter.TaskName);
                if (Meter.StartsAtSignIn(xml) && string.Equals(Clean(TaskCommand(xml)), Clean(Exe), StringComparison.OrdinalIgnoreCase) && Meter.RunSchtasks("/Run /TN \"" + Meter.TaskName + "\"", out o) == 0 && MeterCame()) return 0;
            } catch (Exception) { }
        } else if (Person.Start(Exe) && MeterCame()) return 0;
        // Through Explorer, so it starts with the person's ordinary rights and not with the installer's.
        try { using (Process.Start(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"), "\"" + Exe + "\"")) { } } catch (Exception) { }
        return MeterCame() ? 0 : 1;
#endif
    }
    static bool MeterCame() {
        for (int i = 0; i < 50; i++) { if (Native.Meters().Count > 0) return true; Thread.Sleep(200); }
        return false;
    }
    // Run by the uninstaller ("--uninstall") once the program file is known to be removable: Start with Windows in both its
    // forms, and what is never needed again in the folders of the person signed in. 1 = a sign-in task could not be removed.
    internal static int Leave() {
        int result = 1;
        try { result = Meter.RemoveAllTasks(); } catch (Exception) { }
        try {
            using (RegistryKey key = Person.Key(Meter.RunPath, true))
                if (key != null && StartsCopy(Convert.ToString(key.GetValue(Program.Id, "")), Exe)) key.DeleteValue(Program.Id, false);
        } catch (Exception) { }
        // In the person's own folders with the person's own rights: where those folders are is theirs to say, and nothing
        // there may lead administrator rights to another place.
        if ((Meter.IsAdmin() && Person.Start(Application.ExecutablePath, "--forget", 15000)) || !Person.IsMe) return result;
        Forget();
        return result;
    }
    internal static void Forget() { LeaveFolders(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)); }
    // A file or an empty folder. With administrator rights only the careful way (see SureDelete).
    static void Drop(string path) {
        if (Meter.IsAdmin()) { SureDelete.Remove(path); return; }
        try { if (Directory.Exists(path)) Directory.Delete(path, false); else File.Delete(path); } catch (Exception) { }
    }
    // A startup entry goes with the copy that it starts; one that starts another copy is left alone.
    internal static bool StartsCopy(string command, string exe) { return string.Equals(Clean((command ?? "").Trim().Trim('"')), Clean(exe), StringComparison.OrdinalIgnoreCase) && Clean(exe).Length > 0; }
    internal static void LeaveFolders(string roaming, string local) {
        if (roaming.Length > 0) foreach (string name in new[] { "data-use.xml", "data-use.xml.tmp" }) Drop(Path.Combine(roaming, Program.Id, name));
        if (local.Length == 0) return;
        string mine = Path.Combine(local, Program.Id), update = Path.Combine(mine, "update");
        try { foreach (string setup in Directory.GetFiles(update, "TaskbarNet-Setup-*")) Drop(setup); } catch (Exception) { }
        Drop(update); Drop(mine);   // only when empty
    }
}
// The person signed in to Windows. The installer and the uninstaller can run with another account's administrator rights (a
// password typed for someone else); what belongs to the person must then still be looked for with the person.
public static class Person {
    static readonly SecurityIdentifier me = Current(), owner = Program.TaskbarOwner() ?? me;
    static SecurityIdentifier Current() { try { using (WindowsIdentity identity = WindowsIdentity.GetCurrent()) return identity.User; } catch (Exception) { return null; } }
    internal static bool IsMe { get { return owner == null || owner.Equals(me); } }
    internal static string Sid { get { return owner == null ? "unknown" : owner.Value; } }
    internal static RegistryKey Key(string path, bool write) { return IsMe ? Registry.CurrentUser.OpenSubKey(path, write) : Registry.Users.OpenSubKey(Sid + "\\" + path, write); }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] struct StartInfo {
        public int Size; public string Reserved, Desktop, Title; public int X, Y, Width, Height, Columns, Rows, Fill, Flags; public short Show, More; public IntPtr Rest, Input, Output, Error;
    }
    [StructLayout(LayoutKind.Sequential)] struct ProcessInfo { public IntPtr Process, Thread; public int ProcessId, ThreadId; }
    [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr OpenProcess(uint access, bool inherit, uint id);
    [DllImport("advapi32.dll", SetLastError = true)] static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);
    [DllImport("advapi32.dll", SetLastError = true)] static extern bool DuplicateTokenEx(IntPtr token, uint access, IntPtr attributes, int level, int kind, out IntPtr copy);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool CreateProcessWithTokenW(IntPtr token, uint logon, string program, string command, uint flags, IntPtr environment, string folder, ref StartInfo start, out ProcessInfo made);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr handle);
    [DllImport("kernel32.dll")] static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);
    // Starts a program as that person, with the rights their Explorer has, and waits for its end if asked to. Needs
    // administrator rights; false when Windows refuses.
    internal static bool Start(string program, string arguments = "", uint wait = 0) {
        IntPtr bar = Native.FindWindow("Shell_TrayWnd", null), process = IntPtr.Zero, token = IntPtr.Zero, copy = IntPtr.Zero;
        if (bar == IntPtr.Zero) return false;
        try {
            uint pid;
            Native.GetWindowThreadProcessId(bar, out pid);
            process = OpenProcess(0x1000, false, pid);   // PROCESS_QUERY_LIMITED_INFORMATION
            if (process == IntPtr.Zero || !OpenProcessToken(process, 0x0002, out token)) return false;   // TOKEN_DUPLICATE
            if (!DuplicateTokenEx(token, 0x018B, IntPtr.Zero, 2, 1, out copy)) return false;   // query, duplicate, assign, adjust default and session: what starting a program takes; a primary token
            StartInfo start = new StartInfo(); start.Size = Marshal.SizeOf(typeof(StartInfo));
            ProcessInfo made;
            if (!CreateProcessWithTokenW(copy, 0, program, "\"" + program + "\" " + arguments, 0, IntPtr.Zero, Path.GetDirectoryName(program), ref start, out made)) return false;
            if (wait > 0) WaitForSingleObject(made.Process, wait);
            CloseHandle(made.Thread); CloseHandle(made.Process);
            return true;
        } catch (Exception) { return false; }
        finally { foreach (IntPtr handle in new[] { copy, token, process }) if (handle != IntPtr.Zero) CloseHandle(handle); }
    }
}
// Removes a file or an empty folder in a place that other programs control, also with administrator rights: it is opened
// first, and goes only if what was opened really is in that place. A folder on the way that was pointed somewhere else
// (a junction or link) makes the two differ, and then nothing happens.
public static class SureDelete {
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security, uint how, uint flags, IntPtr template);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern uint GetFinalPathNameByHandle(Microsoft.Win32.SafeHandles.SafeFileHandle file, System.Text.StringBuilder path, uint size, uint flags);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool SetFileInformationByHandle(Microsoft.Win32.SafeHandles.SafeFileHandle file, int what, ref byte value, uint size);
    internal static bool Remove(string path) {
        string wanted = Install.Clean(path);
        if (wanted.Length == 0) return false;
        // DELETE and reading attributes; shared with everyone; must exist; folders too, and a link itself rather than its target.
        using (Microsoft.Win32.SafeHandles.SafeFileHandle handle = CreateFileW(wanted, 0x00010080, 7, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero)) {
            if (handle.IsInvalid) return false;
            System.Text.StringBuilder real = new System.Text.StringBuilder(1024);
            uint length = GetFinalPathNameByHandle(handle, real, 1024, 0);
            if (length == 0 || length >= 1024 || !string.Equals(real.ToString(), @"\\?\" + wanted, StringComparison.OrdinalIgnoreCase)) return false;
            byte yes = 1;
            return SetFileInformationByHandle(handle, 4, ref yes, 1);   // 4 = delete when closed
        }
    }
}
// The one place where the app sets permissions, and only on files it made itself: what an administrator-run meter saves in
// the install folder can be read by every account on the PC, and it says which apps someone uses. Each such file is for its
// own person and for administrators. Never a folder, and never a file with another name or in another place (Build.ps1
// stops the build when a permission call stands anywhere else).
public static class PrivateFile {
    internal static string PersonOf(string file) { System.Text.RegularExpressions.Match sid = System.Text.RegularExpressions.Regex.Match(Path.GetFileName(file ?? ""), "S-1-[0-9-]+"); return sid.Success ? sid.Value : Meter.MySid(); }
    internal static bool Ours(string file, string folder) {
        string name = Path.GetFileName(file ?? "");
        return folder.Length > 0 && string.Equals(Install.Clean(Path.GetDirectoryName(file ?? "")), Install.Clean(folder), StringComparison.OrdinalIgnoreCase)
            && (System.Text.RegularExpressions.Regex.IsMatch(name, @"^((settings|data-use)-S-1-[0-9-]+\.xml(\.tmp)?|settings\.(bad\.xml|xml\.before-1\.3\.1))$", System.Text.RegularExpressions.RegexOptions.IgnoreCase) || name == "errors.log");
    }
    // Before anything is written into it, and before it takes the place of an older one (which hands its permissions on).
    internal static void Keep(string file) {
        if (!Install.Installed || !Meter.IsAdmin() || !Ours(file, Install.Folder)) return;
        // What several people share (errors.log, a damaged file set aside) names nobody: administrators only.
        try { if (File.Exists(file)) Limit(file, Path.GetFileName(file).IndexOf("S-1-", StringComparison.OrdinalIgnoreCase) < 0 ? null : new SecurityIdentifier(PersonOf(file))); }
        catch (Exception e) { if (Path.GetFileName(file) != "errors.log") Program.Trouble("private file", e); }
    }
    // Everything there already, everyone's: files from before 1.5.1.
    internal static void KeepAll() {
        if (!Install.Installed || !Meter.IsAdmin()) return;
        try { foreach (string file in Directory.GetFiles(Install.Folder)) Keep(file); } catch (Exception) { }
    }
    internal static void Limit(string file, SecurityIdentifier person) {
        System.Security.AccessControl.FileSecurity rules = new System.Security.AccessControl.FileSecurity();
        rules.SetAccessRuleProtection(true, false);
        foreach (WellKnownSidType all in new[] { WellKnownSidType.LocalSystemSid, WellKnownSidType.BuiltinAdministratorsSid })
            rules.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(new SecurityIdentifier(all, null), System.Security.AccessControl.FileSystemRights.FullControl, System.Security.AccessControl.AccessControlType.Allow));
        if (person != null) rules.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(person, System.Security.AccessControl.FileSystemRights.Read, System.Security.AccessControl.AccessControlType.Allow));
        File.SetAccessControl(file, rules);
    }
}
// Asks GitHub whether a newer version has been published. The app goes online for this only: one small request
// for the latest release of Program.Repo, 20 seconds after start, once a day after that, and whenever "Check for
// updates" is pressed; and, in the installed copy, the download of that newer version's installer from GitHub.
// The answer is shown in About and at the top of the right-click menu.
public static class Updates {
    public enum Phase { Never, Checking, Current, Available, Downloading, Ready, Failed }
    public static volatile Phase Now = Phase.Never;
    public static string Latest = "", Notes = "", Error = "", Tag = "", SetupPath = "";
    public static volatile int Percent;              // how much of the new version has been downloaded, 0-100
    public static volatile bool DownloadFailed;      // a newer version exists, but its installer could not be fetched
    public static DateTime When;
    public static event Action Changed;        // raised on whichever thread finished; listeners move to their own
    public static Func<string> Fetch = FromGitHub;   // tests and pictures put their own answer here, so they never go online
    // Fetches a version's installer (address, where to write the bytes) and reports 0-100 as it goes. Tests put their own here.
    public static Action<string, Stream, Action<int>> Download = FromGitHubFile;
    // Fetches the newer version's own CHANGELOG.md from this address. Tests put their own here.
    public static Func<string, string> FetchChanges = ChangesFromGitHub;
    // What the newer version brings, newest first: every version after this one. Only the newest, from its release text,
    // when its CHANGELOG.md could not be read. Replaced as a whole, never changed in place.
    public static volatile List<VersionNews> News = new List<VersionNews>();
    static string newsRead = "";   // the version whose CHANGELOG.md the list came from; "" = not read yet, so the next check tries again
    // Only the installed copy updates itself. A portable copy says a newer version exists and where to get it.
    public static bool SelfUpdating = Install.Installed;
    public static Func<string> SetupFolder = DefaultSetupFolder;
    static FileStream held;   // keeps the checked installer open, so no other program can swap or change it before it runs
    static int busy;
    public static string Page { get { return "https://github.com/" + Program.Repo; } }
    static void Raise() { Action listeners = Changed; if (listeners != null) listeners(); }
    public static void Check() {
        if (Interlocked.CompareExchange(ref busy, 1, 0) != 0) return;
        Now = Phase.Checking; Raise();
        ThreadPool.QueueUserWorkItem(delegate {
            Phase result;
            if (held == null) Tidy();   // the installer that brought this version is no longer needed
            try { result = Read(Fetch()); Error = ""; }
            catch (Exception e) { Error = Reason(e); result = Phase.Failed; }
            When = DateTime.Now;
            if (result == Phase.Available) ReadNews();
            // The installed copy fetches the new version straight away, in the background; "Restart to update" appears when it is ready.
            if (result == Phase.Available && SelfUpdating) result = Fetched() ? Phase.Ready : GetSetup();
            else if (result == Phase.Failed && Fetched()) result = Phase.Ready;   // a later check that fails does not throw away an update that is already waiting
            else if (result == Phase.Current && SkippedTestTag && Fetched()) result = Phase.Ready;   // a test release on top changes nothing
            else if (result == Phase.Current && held != null) { Release(); Tidy(); }   // the release was withdrawn: let go of its installer
            Now = result;   // said before the next check may begin, so an old answer never lands on top of a new "Checking"
            Interlocked.Exchange(ref busy, 0);
            Raise();
        });
    }
    // Reads GitHub's answer for the latest release: its tag is the version, its text is what's new.
    internal static Phase Read(string json) {
        Dictionary<string, string> release = Json.Strings(json);
        string tag, notes;
        if (!release.TryGetValue("tag_name", out tag)) throw new FormatException("No version number in GitHub's answer.");
        // A test version ("v1.4.0-rc1", "v1.4.0+build") is never offered: nothing newer for this copy.
        int cut = tag.Trim().IndexOfAny(new[] { '-', '+' });
        SkippedTestTag = cut > 0 && Parts(tag.Trim().Substring(0, cut)) != null;
        if (SkippedTestTag) return Phase.Current;
        if (Parts(tag) == null) throw new FormatException("No version number in GitHub's answer.");
        Tag = tag.Trim();
        Latest = Tag.TrimStart('v', 'V');
        Notes = release.TryGetValue("body", out notes) ? notes : "";
        return Newer(Latest, Running) ? Phase.Available : Phase.Current;
    }
    // The release text covers one version only, and not every version gets a release of its own. So the list comes from
    // the new version's CHANGELOG.md; the release text stands in when that cannot be read or does not name the version.
    static void ReadNews() {
        if (newsRead == Latest) return;
        List<VersionNews> found = new List<VersionNews>();
        try { found = Changelog.Since(FetchChanges(ChangesAddress(Tag)), Running, Latest); } catch (Exception) { }
        if (found.Count > 0 && Same(found[0].Version, Latest)) { News = found; newsRead = Latest; return; }
        VersionNews only = new VersionNews(Latest, Changelog.Bullets(Notes));
        News = only.Items.Count > 0 ? new List<VersionNews> { only } : new List<VersionNews>();
        newsRead = "";
    }
    // CHANGELOG.md exactly as it was in that release.
    internal static string ChangesAddress(string tag) {
#if TESTID
        if (Program.TestSetting("Feed").Length > 0) return Program.TestSetting("Feed") + "CHANGELOG.md";
#endif
        return "https://raw.githubusercontent.com/" + Program.Repo + "/" + Uri.EscapeDataString(tag) + "/CHANGELOG.md";
    }
    internal static string Running = Program.Version;
    internal static bool SkippedTestTag;   // the latest release was a test version: nothing changes, a waiting update stays   // the self-test pretends to be an older version here
    // Back to "not checked yet", letting go of a waiting installer (the self-test, between its cases).
    internal static void Reset() { Release(); DownloadFailed = false; Percent = 0; Latest = Notes = Tag = Error = newsRead = ""; News = new List<VersionNews>(); Now = Phase.Never; }
    // Every release carries the installer under the same file name, so its address follows from the version tag.
    internal static string SetupAddress(string tag) {
#if TESTID
        if (Program.TestSetting("Feed").Length > 0) return Program.TestSetting("Feed") + Install.SetupFile;
#endif
        return Page + "/releases/download/" + Uri.EscapeDataString(tag) + "/" + Install.SetupFile;
    }
    // Where the downloaded installer waits. A meter running as administrator will start it with full rights and no
    // question from Windows, so there it is kept inside the install folder, which only administrators can write to.
    static string DefaultSetupFolder() {
        if (Install.Installed && Meter.IsAdmin()) return Path.Combine(Install.Folder, "update");
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), Program.Id, "update");
    }
    // Meters of two accounts that both run as administrator share one folder: each has its own installer in it. Up to 1.5.0
    // the name was without the account; such a file is anybody's to clear away.
    static readonly string OwnSetup = "TaskbarNet-Setup-" + Meter.MySid() + "-";
    internal static List<string> OwnSetups(string folder) { return Directory.GetFiles(folder, "TaskbarNet-Setup-*").Where(file => Path.GetFileName(file).StartsWith(OwnSetup, StringComparison.OrdinalIgnoreCase) || !Path.GetFileName(file).StartsWith("TaskbarNet-Setup-S-1-", StringComparison.OrdinalIgnoreCase)).ToList(); }
    static bool Fetched() { return held != null && Latest.Length > 0 && SetupPath.EndsWith("-" + Latest + ".exe", StringComparison.OrdinalIgnoreCase) && File.Exists(SetupPath); }
    static readonly object gate = new object();   // the waiting installer is never let go of while it is being started
    static void Release() { lock (gate) { FileStream open = held; held = null; SetupPath = ""; if (open != null) open.Dispose(); } }
    // Fetches the installer of the newer version, then checks that it really is TaskbarNet's installer for that version.
    static Phase GetSetup() {
        Release();
        DownloadFailed = false; Percent = 0; Now = Phase.Downloading; Raise();
        string file = "";
        FileStream writer = null, bridge = null, keep = null;
        try {
            string folder = SetupFolder();
            Directory.CreateDirectory(folder);
            foreach (string old in OwnSetups(folder)) { try { File.Delete(old); } catch (Exception) { } }
            file = Path.Combine(folder, OwnSetup + Latest + ".exe");
            // What runs must be exactly what GitHub sent. So the bytes are fingerprinted as they arrive; the file is
            // never without one of our handles on it (nobody can delete or replace it); the handle that is kept
            // refuses to open while anyone else can write to the file; and the kept file is fingerprinted again.
            byte[] sent, kept;
            writer = new FileStream(file, FileMode.Create, FileAccess.Write, FileShare.Read);
            using (System.Security.Cryptography.SHA256 fingerprint = System.Security.Cryptography.SHA256.Create()) {
                HashingStream through = new HashingStream(writer, fingerprint);
                Download(SetupAddress(Tag), through, delegate(int percent) {
                    percent = Math.Max(0, Math.Min(100, percent));
                    if (percent != Percent) { Percent = percent; Raise(); }
                });
                writer.Flush();
                sent = through.Finish();
            }
            bridge = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            writer.Dispose(); writer = null;
            if (Between != null) Between(file);
            keep = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
            bridge.Dispose(); bridge = null;
            using (System.Security.Cryptography.SHA256 fingerprint = System.Security.Cryptography.SHA256.Create()) kept = fingerprint.ComputeHash(keep);
            // It is started by the place Windows itself reports for the kept file, so a redirected folder cannot lead elsewhere.
            string real = FinalPath(keep);
            if (real.Length == 0) throw new IOException("Windows couldn't say where the download is kept.");   // never fall back to a name that could be redirected
            if (!sent.SequenceEqual(kept) || !IsSetup(real, Latest)) throw new InvalidDataException("Not the installer that was expected.");
            lock (gate) { held = keep; keep = null; SetupPath = real; }
            Percent = 100;
            return Phase.Ready;
        } catch (Exception) {
            foreach (FileStream open in new[] { writer, bridge, keep }) if (open != null) open.Dispose();
            try { if (file.Length > 0 && File.Exists(file)) File.Delete(file); } catch (Exception) { }   // no half or wrong download is left behind
            DownloadFailed = true; return Phase.Available;
        }
    }
    internal static Action<string> Between;   // the self-test meddles with the file here, at the one moment the writer has let go
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern uint GetFinalPathNameByHandle(IntPtr file, System.Text.StringBuilder path, uint size, uint flags);
    static string FinalPath(FileStream open) {
        try {
            System.Text.StringBuilder path = new System.Text.StringBuilder(1024);
            uint length = GetFinalPathNameByHandle(open.SafeFileHandle.DangerousGetHandle(), path, 1024, 0);
            string full = length == 0 || length >= 1024 ? "" : path.ToString();
            return full.StartsWith(@"\\?\UNC\", StringComparison.Ordinal) ? "" : full.StartsWith(@"\\?\", StringComparison.Ordinal) ? full.Substring(4) : full;
        } catch (Exception) { return ""; }
    }
    // A Windows program whose own details say "TaskbarNet" and exactly the version that was announced.
    internal static bool IsSetup(string file, string version) {
        try {
            if (new FileInfo(file).Length < 30000) return false;
            using (FileStream start = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read)) if (start.ReadByte() != 'M' || start.ReadByte() != 'Z') return false;
            FileVersionInfo details = FileVersionInfo.GetVersionInfo(file);
            return details.ProductName == "TaskbarNet" && Parts(details.ProductVersion) != null && Parts(version) != null && !Newer(details.ProductVersion, version) && !Newer(version, details.ProductVersion);
        } catch (Exception) { return false; }
    }
    // "Restart to update": starts the waiting installer without its windows. It closes the meter, replaces it and
    // starts it again. Windows asks for permission first, unless the meter already runs as administrator.
    // False when there is nothing to run or permission was declined; the meter then simply carries on.
    public static bool RunSetup() {
        lock (gate) {
            if (Now != Phase.Ready || !Fetched()) return false;
            try {
                ProcessStartInfo info = new ProcessStartInfo(SetupPath, "/S /update");
                info.UseShellExecute = true; info.WorkingDirectory = Environment.SystemDirectory;   // never a folder other programs can write to
                Process started = Process.Start(info);
                if (started != null) started.Dispose();
                return true;
            } catch (Exception) { return false; }
        }
    }
    // A download left behind by an earlier version (the update that was just installed) is removed before the next
    // check. Only in the folder this copy itself downloads to: a meter running as administrator never deletes
    // anything in a folder that other programs control.
    public static void Tidy() {
        try {
            string folder = SetupFolder();
            if (Install.Installed && Directory.Exists(folder)) foreach (string old in OwnSetups(folder)) { try { File.Delete(old); } catch (Exception) { } }
        } catch (Exception) { }
    }
    static int[] Parts(string version) {
        string[] bits = (version ?? "").Trim().TrimStart('v', 'V').Split('.');
        if (bits.Length < 2 || bits.Length > 4) return null;
        int[] parts = new int[4];
        for (int i = 0; i < bits.Length; i++) if (!int.TryParse(bits[i], NumberStyles.None, CultureInfo.InvariantCulture, out parts[i])) return null;
        return parts;
    }
    // Version numbers compare part by part as numbers: 1.10.0 is newer than 1.9.9.
    public static bool Newer(string candidate, string current) {
        int[] x = Parts(candidate), y = Parts(current);
        if (x == null || y == null) return false;
        for (int i = 0; i < 4; i++) if (x[i] != y[i]) return x[i] > y[i];
        return false;
    }
    public static bool Same(string a, string b) { return Parts(a) != null && Parts(b) != null && !Newer(a, b) && !Newer(b, a); }
    // A plain sentence for what went wrong; the raw Windows text is of no use to the person reading it.
    static string Reason(Exception e) {
        System.Net.WebException web = e as System.Net.WebException;
        if (web == null) return "Couldn't check for updates. Try again later.";
        System.Net.HttpWebResponse reply = web.Response as System.Net.HttpWebResponse;
        if (reply != null && (int)reply.StatusCode == 404) return "No published version of TaskbarNet was found on GitHub.";
        if (reply != null) return "GitHub didn't answer the update check. Try again later.";
        return "Couldn't reach GitHub. Check your internet connection.";
    }
    // The line at the top of the right-click menu while a newer version waits; it opens About.
    public static string MenuLine() {
        Phase phase = Now;
        return phase == Phase.Ready ? "Version " + Latest + " is ready: restart to update…" : phase == Phase.Available || phase == Phase.Downloading ? "Version " + Latest + " is available…" : "";
    }
    public static string StatusText() {
        switch (Now) {
            case Phase.Checking: return "Checking for updates…";
            case Phase.Current: return "You have the latest version. Checked " + (When.Date == DateTime.Now.Date ? "today" : "on " + When.ToString("d MMM", CultureInfo.InvariantCulture)) + " at " + When.ToString("HH:mm", CultureInfo.InvariantCulture) + ".";
            case Phase.Available: return SelfUpdating && DownloadFailed ? "Version " + Latest + " is available, but the download didn't finish." : "Version " + Latest + " is available.";
            case Phase.Downloading: return "Downloading version " + Latest + "… " + Percent + "%";
            case Phase.Ready: return "Version " + Latest + " is ready to install.";
            case Phase.Failed: return Error.Length > 0 ? Error : "Couldn't check for updates. Try again later.";
            default: return "TaskbarNet hasn't checked for updates yet.";
        }
    }
    // Only GitHub's own servers, and only over an encrypted connection.
    internal static bool Trusted(Uri address) {
#if TESTID
        if (Program.TestSetting("Feed").Length > 0) return true;
#endif
        if (address == null || !address.IsAbsoluteUri || address.Scheme != "https") return false;
        string host = address.Host.ToLowerInvariant();
        return host == "github.com" || host.EndsWith(".github.com", StringComparison.Ordinal) || host.EndsWith(".githubusercontent.com", StringComparison.Ordinal);
    }
    // The installer of one release, saved to a file. It is followed wherever GitHub sends it, as long as that is still GitHub.
    static void FromGitHubFile(string address, Stream to, Action<int> progress) {
        if (!Trusted(new Uri(address))) throw new System.Net.WebException("Not a GitHub address.");
        System.Net.ServicePointManager.SecurityProtocol |= (System.Net.SecurityProtocolType)3072;   // TLS 1.2, which GitHub requires
        System.Net.HttpWebRequest request = (System.Net.HttpWebRequest)System.Net.WebRequest.Create(address);
        request.UserAgent = "TaskbarNet/" + Program.Version;
        request.Timeout = 30000; request.ReadWriteTimeout = 30000;
        Stopwatch took = Stopwatch.StartNew();
        using (System.Net.WebResponse response = request.GetResponse()) {
            if (!Trusted(response.ResponseUri)) throw new System.Net.WebException("The download left GitHub.");
            long total = response.ContentLength, done = 0;
            using (Stream from = response.GetResponseStream()) {
                byte[] part = new byte[65536];
                int read;
                while ((read = from.Read(part, 0, part.Length)) > 0) {
                    done += read;
                    if (done > 100000000) throw new InvalidDataException("The download is far larger than the installer can be.");   // the installer is well under 1 MB
                    // A download that only trickles in would otherwise hold up every later check until the app restarts.
                    if (took.ElapsedMilliseconds > 600000) throw new TimeoutException("The download took longer than 10 minutes.");
                    to.Write(part, 0, read);
                    if (total > 0) progress((int)(done * 100 / total));
                }
            }
            if (total > 0 && done != total) throw new EndOfStreamException("The download stopped early.");
        }
    }
    static string FromGitHub() {
        string address = "https://api.github.com/repos/" + Program.Repo + "/releases/latest";
#if TESTID
        if (Program.TestSetting("Feed").Length > 0) address = Program.TestSetting("Feed") + "latest.json";
#endif
        return TextFromGitHub(address, "application/vnd.github+json");
    }
    static string ChangesFromGitHub(string address) { return TextFromGitHub(address, "text/plain"); }
    // A short text from GitHub: only from its own servers, in at most 20 s altogether, at most a million characters.
    static string TextFromGitHub(string address, string kind) {
        if (!Trusted(new Uri(address))) throw new System.Net.WebException("Not a GitHub address.");
        System.Net.ServicePointManager.SecurityProtocol |= (System.Net.SecurityProtocolType)3072;   // TLS 1.2, which GitHub requires
        System.Net.HttpWebRequest request = (System.Net.HttpWebRequest)System.Net.WebRequest.Create(address);
        request.UserAgent = "TaskbarNet/" + Program.Version; request.Accept = kind;
        request.Timeout = 15000; request.ReadWriteTimeout = 15000;
        using (new System.Threading.Timer(delegate { request.Abort(); }, null, 20000, Timeout.Infinite))   // also ends a read that is still waiting
        using (System.Net.WebResponse response = request.GetResponse()) {
            if (!Trusted(response.ResponseUri)) throw new System.Net.WebException("The answer did not come from GitHub.");
            using (StreamReader reader = new StreamReader(response.GetResponseStream(), System.Text.Encoding.UTF8)) return ReadAll(reader, 1000000, 20000);
        }
    }
    // Never reads without end: more than this many characters or milliseconds is an error, not half a text.
    internal static string ReadAll(TextReader reader, int most, int limit) {
        char[] part = new char[8192];
        System.Text.StringBuilder all = new System.Text.StringBuilder();
        Stopwatch took = Stopwatch.StartNew();
        int read;
        while ((read = reader.Read(part, 0, part.Length)) > 0) {
            all.Append(part, 0, read);
            if (all.Length > most) throw new InvalidDataException("The answer is far larger than expected.");
            if (took.ElapsedMilliseconds > limit) throw new TimeoutException("The answer took too long.");
        }
        return all.ToString();
    }
}
// Passes bytes on to a file and fingerprints them (SHA-256) on the way, so the download can be compared with the file kept.
sealed class HashingStream : Stream {
    readonly Stream inner;
    readonly System.Security.Cryptography.HashAlgorithm fingerprint;
    public HashingStream(Stream to, System.Security.Cryptography.HashAlgorithm with) { inner = to; fingerprint = with; }
    public override void Write(byte[] buffer, int offset, int count) { inner.Write(buffer, offset, count); fingerprint.TransformBlock(buffer, offset, count, null, 0); }
    public byte[] Finish() { fingerprint.TransformFinalBlock(new byte[0], 0, 0); return fingerprint.Hash; }
    public override void Flush() { inner.Flush(); }
    public override bool CanRead { get { return false; } }
    public override bool CanSeek { get { return false; } }
    public override bool CanWrite { get { return true; } }
    public override long Length { get { throw new NotSupportedException(); } }
    public override long Position { get { throw new NotSupportedException(); } set { throw new NotSupportedException(); } }
    public override int Read(byte[] buffer, int offset, int count) { throw new NotSupportedException(); }
    public override long Seek(long offset, SeekOrigin origin) { throw new NotSupportedException(); }
    public override void SetLength(long value) { throw new NotSupportedException(); }
}
// Just enough JSON for a GitHub release: the text values at the top level of an object. Nested objects and lists
// are stepped over properly, so a "tag_name" or "body" inside them (or inside a text) is never mistaken for the real one.
static class Json {
    public static Dictionary<string, string> Strings(string json) {
        Dictionary<string, string> found = new Dictionary<string, string>();
        int i = 0;
        Space(json, ref i);
        if (i >= json.Length || json[i] != '{') throw new FormatException("The answer is not JSON.");
        i++;
        while (true) {
            Space(json, ref i);
            if (i >= json.Length) throw new FormatException("The answer ended early.");
            if (json[i] == '}') break;
            if (json[i] == ',') { i++; continue; }
            string key = Text(json, ref i);
            Space(json, ref i);
            if (i >= json.Length || json[i] != ':') throw new FormatException("The answer is not JSON.");
            i++;
            Space(json, ref i);
            if (i < json.Length && json[i] == '"') found[key] = Text(json, ref i); else Skip(json, ref i);
        }
        return found;
    }
    static void Space(string s, ref int i) { while (i < s.Length && char.IsWhiteSpace(s[i])) i++; }
    static string Text(string s, ref int i) {
        if (i >= s.Length || s[i] != '"') throw new FormatException("The answer is not JSON.");
        i++;
        System.Text.StringBuilder text = new System.Text.StringBuilder();
        while (i < s.Length && s[i] != '"') {
            char c = s[i++];
            if (c != '\\') { text.Append(c); continue; }
            if (i >= s.Length) break;
            char escape = s[i++];
            if (escape == 'n') text.Append('\n');
            else if (escape == 'r') text.Append('\r');
            else if (escape == 't') text.Append('\t');
            else if (escape == 'u' && i + 4 <= s.Length) { text.Append((char)Convert.ToInt32(s.Substring(i, 4), 16)); i += 4; }
            else if (escape != 'b' && escape != 'f') text.Append(escape);
        }
        if (i >= s.Length) throw new FormatException("The answer ended early.");
        i++;
        return text.ToString();
    }
    // Steps over a number, true, false, null, an object or a list, stopping before the comma or bracket that follows it.
    static void Skip(string s, ref int i) {
        int depth = 0;
        while (i < s.Length) {
            char c = s[i];
            if (c == '"') { Text(s, ref i); continue; }
            if (c == '{' || c == '[') depth++;
            else if (c == '}' || c == ']') { if (depth == 0) return; depth--; }
            else if (c == ',' && depth == 0) return;
            i++;
        }
    }
}
// One version and what it brought.
public sealed class VersionNews {
    public readonly string Version;
    public readonly List<string> Items;
    public VersionNews(string version, List<string> items) { Version = version; Items = items; }
}
// What's new comes from CHANGELOG.md, the one source, which Build.ps1 puts inside the app.
public static class Changelog {
    static string text;
    public static string Text {
        get {
            if (text != null) return text;
            try { using (Stream inside = typeof(Program).Assembly.GetManifestResourceStream("CHANGELOG.md")) using (StreamReader reader = new StreamReader(inside, System.Text.Encoding.UTF8)) text = reader.ReadToEnd(); }
            catch (Exception) { text = ""; }
            return text;
        }
    }
    static string Plain(string item) { return item.Replace("**", "").Replace("`", "").Trim(); }
    // Every "- item" line of a text (release notes from GitHub).
    public static List<string> Bullets(string markdown) {
        List<string> items = new List<string>();
        foreach (string raw in (markdown ?? "").Replace("\r", "").Split('\n')) {
            string line = raw.Trim();
            if (line.StartsWith("- ", StringComparison.Ordinal) || line.StartsWith("* ", StringComparison.Ordinal)) items.Add(Plain(line.Substring(2)));
        }
        return items;
    }
    // Every version after "from", up to and including "upTo", newest first, each with the items under its
    // "## 1.2.0 (date)" heading. Without "from": only the version "upTo".
    public static List<VersionNews> Since(string markdown, string from, string upTo) {
        List<VersionNews> found = new List<VersionNews>();
        VersionNews open = null;
        foreach (string raw in (markdown ?? "").Replace("\r", "").Split('\n')) {
            string line = raw.Trim();
            if (line.StartsWith("## ", StringComparison.Ordinal)) {
                string version = line.Substring(3).Trim().Split(' ')[0];
                bool wanted = string.IsNullOrEmpty(from) ? Updates.Same(version, upTo) : Updates.Newer(version, from) && !Updates.Newer(version, upTo);
                open = wanted ? new VersionNews(version, new List<string>()) : null;
                if (wanted) found.Add(open);
            } else if (open != null) open.Items.AddRange(Bullets(line));
        }
        found.Sort((a, b) => Updates.Newer(a.Version, b.Version) ? -1 : Updates.Newer(b.Version, a.Version) ? 1 : 0);
        return found;
    }
    // This copy's own list since the version it was updated from; only this version's on a copy that was never updated.
    public static List<VersionNews> Mine(string from) {
        List<VersionNews> found = Since(Text, from, Program.Version);
        return found.Count > 0 ? found : Since(Text, "", Program.Version);
    }
    // The line that ends most versions. The dialog says it once, after everything else.
    public const string General = "General performance and stability improvements.";
    public static bool IsGeneral(string item) { return string.Equals(item.Trim().TrimEnd('.'), General.TrimEnd('.'), StringComparison.OrdinalIgnoreCase); }
}
// What one of the app's dialogs says: a short heading, a plain sentence or two, a quieter note, and the
// raw Windows text kept behind "Show details". The first button is the main one (Enter); the last is
// the way out (Escape).
public sealed class DialogText {
    public string Heading = "", Body = "", Note = "", Details = "";
    public string[] Buttons = { "OK" };
    public bool MainButton = true;   // false: the first button is drawn quiet (Enter still presses it), because a row above holds the main action
    public bool Hero;                // About: the icon large beside the name, in place of the small mark in the corner
    public List<NewsLine> News = new List<NewsLine>();   // What's new: a list below the body that scrolls when it is long
    public List<DialogRow> Rows = new List<DialogRow>();   // extra lines, buttons and links between the body and the note
    public DialogText() { }
    public DialogText(string heading, string body, string details) { Heading = heading; Body = body ?? ""; Details = (details ?? "").Trim(); }
}
// One paragraph of What's new: a version's heading, one change, or the line that closes the whole list.
public sealed class NewsLine {
    public enum Sort { Heading, Item, Closing }
    public readonly Sort Kind;
    public readonly string Text;
    public NewsLine(Sort kind, string text) { Kind = kind; Text = text; }
}
// One extra line in a dialog: a sentence, a button that does something without closing the dialog, or a link.
public sealed class DialogRow {
    public enum Sort { Text, Button, MainButton, Link, Check }
    public Sort Kind;
    public string Text = "";
    public Action Run;
    public bool Busy;   // a button that cannot be pressed right now
    public bool Checked;   // a tick box: whether it is ticked (the dialog keeps this up to date)
    public static DialogRow Tick(string text, bool on) { DialogRow row = new DialogRow(); row.Kind = Sort.Check; row.Text = text; row.Checked = on; return row; }
    public static DialogRow Line(string text) { DialogRow row = new DialogRow(); row.Kind = Sort.Text; row.Text = text; return row; }
    public static DialogRow Button(string text, Action run, bool main, bool busy) { DialogRow row = new DialogRow(); row.Kind = main ? Sort.MainButton : Sort.Button; row.Text = text; row.Run = run; row.Busy = busy; return row; }
    public static DialogRow Link(string text, Action run) { DialogRow row = new DialogRow(); row.Kind = Sort.Link; row.Text = text; row.Run = run; return row; }
}
// Every message the app shows, in one place, so the words can be read, tested and photographed together.
public static class Say {
    // After a click on a number: "" when Task Manager shows its page, or the person went elsewhere.
    internal static string TaskManager(global::TaskManager.Answer answer, string page) {
        return answer == global::TaskManager.Answer.OutOfReach || answer == global::TaskManager.Answer.NotFound ? "In Task Manager, choose Performance, then " + page
            : answer == global::TaskManager.Answer.NotOpened ? "Couldn't open Task Manager" : "";
    }
    public static DialogText SaveFailed(string details) { return new DialogText("Couldn't save your settings", "They will work until TaskbarNet closes.", details); }

    // "Show which apps use the network…" (audit finding 5): one step in place of two trips through the menu. Only the
    // installed copy may start as administrator at every sign-in, so only it offers to keep it that way.
    public const string KeepAdmin = "Keep it this way each time I sign in";
    public static DialogText NetworkAccess(bool installed, Action getInstaller) {
        return WithRights("Show which apps use the network", "Windows only shares per-app network use with apps that run as administrator. TaskbarNet will restart with administrator rights.", installed, getInstaller);
    }
    // The fan button, pressed in a copy without those rights.
    public static DialogText CoolerAccess(bool installed, Action getInstaller) {
        return WithRights("Turn Cooler Boost on and off here", "Windows only lets apps that run as administrator switch the fans. TaskbarNet will restart with administrator rights. Then click the fan again.", installed, getInstaller);
    }
    public static string CoolerNote(CoolerBoost.State state, bool rights, bool silent) {
        return !rights ? "Click to set it up." : state == CoolerBoost.State.On ? "The fans run at full speed. Click to turn it off." : state == CoolerBoost.State.Off ? "Click to run the fans at full speed." : silent ? "Couldn't read it just now." : "Measuring…";
    }
    public static string CoolerFailed(bool on) { return "Couldn't turn Cooler Boost " + (on ? "on" : "off"); }
    static DialogText WithRights(string heading, string why, bool installed, Action getInstaller) {
        DialogText text = new DialogText(heading, why, null);
        text.Buttons = new[] { "Restart as administrator", "Cancel" };
        if (installed) text.Rows.Add(DialogRow.Tick(KeepAdmin, true));
        else {
            text.Rows.Add(DialogRow.Line("This copy isn't installed, so it can't start this way each time you sign in. The installed version can."));
            text.Rows.Add(DialogRow.Link("Get the installer", getInstaller));
        }
        return text;
    }
    // "Start with Windows > Off" while it is set to start as administrator, from a copy without those rights.
    public static DialogText StartupNeedsAdmin() {
        DialogText text = new DialogText("Start with Windows was set up as administrator", "To turn it off, TaskbarNet has to restart with administrator rights.", null);
        text.Buttons = new[] { "Restart as administrator", "Cancel" };
        return text;
    }
    public static DialogText RestartExplorer() {
        DialogText text = new DialogText("Restart Explorer?", "The taskbar and the desktop disappear for a moment while Windows Explorer starts again. Open folder windows can close, and files it is still copying or moving can stop.", null);
        text.Buttons = new[] { "Restart Explorer", "Cancel" };
        return text;
    }
    public static DialogText ExplorerFailed() { return new DialogText("Couldn't restart Explorer", "If the taskbar is missing, press Ctrl+Shift+Esc, choose Run new task, type explorer and press Enter.", null); }
    // The popup for upload or download, without administrator rights: two plain lines at normal brightness.
    public const string AdminNote = "Per-app network needs administrator rights.\nRight-click the meter to turn it on.";
    public static DialogText StartupFailed(bool turningOff, string details) { return new DialogText(turningOff ? "Couldn't turn off Start with Windows" : "Couldn't set TaskbarNet to start with Windows", "Try again, or restart your PC first.", details); }

    // Someone started TaskbarNet while it was already running: say where it is, because nothing else would happen.
    public static DialogText OtherAccount(bool running) { return new DialogText("TaskbarNet runs for the person signed in", "It was started with another account's administrator rights, which can't be used here. " + (running ? "Your meter carries on as before." : "Start TaskbarNet again from the Start menu."), null); }
    public static DialogText UpdateFailed(string version) { return new DialogText("The update didn't finish", "Version " + version + " couldn't be installed, so TaskbarNet is still version " + Program.Version + ". You can try again from About TaskbarNet.", null); }
    public static DialogText AlreadyRunning() { return new DialogText("TaskbarNet is already running", "Look next to the clock on the taskbar. If the meter is hidden, its small icon is by the clock or under the ^ arrow.", null); }
    public static DialogText StartupLocked(string details) { return new DialogText("Couldn't change Start with Windows", "It was set up with administrator rights. Restart TaskbarNet as administrator, then try again.", details); }
    // What's new, before and after updating: every version after "from", the one the user has or had, newest first, each
    // under its own heading with at most eight short items. The general line comes once, at the very end; a version with
    // nothing else gets no heading. A single version needs no heading of its own: the dialog's heading names it.
    public static DialogText WhatsNew(string version, string from, List<VersionNews> versions) {
        DialogText text = new DialogText("What's new in TaskbarNet " + version, "", null);
        bool several = versions.Count > 1, general = versions.Any(v => v.Items.Count == 0 || v.Items.Any(Changelog.IsGeneral));
        foreach (VersionNews one in versions) {
            List<string> items = one.Items.Where(item => !Changelog.IsGeneral(item)).Take(8).ToList();
            if (items.Count == 0) continue;
            if (several) text.News.Add(new NewsLine(NewsLine.Sort.Heading, "TaskbarNet " + one.Version));
            foreach (string item in items) text.News.Add(new NewsLine(NewsLine.Sort.Item, item.Length > 600 ? item.Substring(0, 600) + "…" : item));   // laying out an endless line would hold up the window
        }
        if (several && text.News.Count > 0) text.Body = "Everything that's changed since " + from + ":";
        if (general || text.News.Count == 0) text.News.Add(new NewsLine(several && text.News.Count > 0 ? NewsLine.Sort.Closing : NewsLine.Sort.Item, Changelog.General));
        return text;
    }
    // About: which version this is, who made it, and whether a newer one exists. The rows change while the window is open.
    public static DialogText About(bool amdCard, List<DialogRow> rows) {
        DialogText text = new DialogText("TaskbarNet", "Version " + Program.Version + "\nCreated by " + Program.Author, null);
        text.Hero = true; text.MainButton = false; text.Buttons = new[] { "Close" }; text.Rows = rows;
        text.Note = "Speeds are in megabytes per second (1 MB = 1,000,000 bytes). " +
            (Updates.SelfUpdating ? "TaskbarNet goes online only to ask GitHub whether a newer version exists and what it brings, and to download it." : "TaskbarNet goes online only to ask GitHub whether a newer version exists and what it brings. This is a portable copy: it tells you about a new version but doesn't update itself.") +
            (amdCard ? " Graphics memory on AMD cards is experimental." : "");
        return text;
    }
    // The update line, its one button and the links. The installed copy downloads a newer version by itself and then
    // offers "Restart to update"; a portable copy offers "Get the update", which opens the download page.
    public static List<DialogRow> AboutRows(Action check, Action get, Action restart, Action news, Action page, Action folder, Action tour = null) {
        List<DialogRow> rows = new List<DialogRow>();
        Updates.Phase phase = Updates.Now;
        rows.Add(DialogRow.Line(Updates.StatusText()));
        if (phase == Updates.Phase.Available || phase == Updates.Phase.Downloading || phase == Updates.Phase.Ready) {
            if (phase == Updates.Phase.Available) rows.Add(Updates.SelfUpdating ? DialogRow.Button("Try again", check, true, false) : DialogRow.Button("Get the update", get, true, false));
            else rows.Add(DialogRow.Button("Restart to update", restart, true, phase == Updates.Phase.Downloading));   // greyed until the download is complete
            rows.Add(DialogRow.Link(Updates.News.Count > 0 ? "See what's new in " + Updates.Latest : "See what's new on GitHub", news));
        } else {
            rows.Add(DialogRow.Button(phase == Updates.Phase.Failed ? "Try again" : "Check for updates", check, false, phase == Updates.Phase.Checking));
            rows.Add(DialogRow.Link("See what's new in " + Program.Version, news));
        }
        if (tour != null) rows.Insert(3, DialogRow.Link("Show the tour again", tour));   // after "See what's new"
        rows.Add(DialogRow.Link("TaskbarNet on GitHub", page));
        rows.Add(DialogRow.Link("Open app folder", folder));
        return rows;
    }
}
// A line or paragraph of text inside a dialog. A real control, so a screen reader finds the words;
// clicks pass through it, so the dialog can be dragged by its text.
sealed class DialogLabel : Control {
    public DialogLabel() {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        SetStyle(ControlStyles.Selectable, false);
        TabStop = false; AccessibleRole = AccessibleRole.StaticText;
    }
    const TextFormatFlags One = TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix;
    public static int LineHeight(Font font) { return TextRenderer.MeasureText("Ag", font, Size.Empty, One).Height; }
    // The dialog wraps its own lines, so what is measured and what is drawn can never disagree.
    public static List<string> Lines(string text, Font font, int width) {
        List<string> lines = new List<string>();
        foreach (string paragraph in text.Replace("\r", "").Split('\n')) {
            string line = "";
            foreach (string whole in paragraph.Split(' ')) {
                string word = whole;
                // A word wider than the whole line (a long link) is cut into pieces that fit.
                while (word.Length > 1 && TextRenderer.MeasureText(word, font, Size.Empty, One).Width > width) {
                    int fit = word.Length - 1;
                    while (fit > 1 && TextRenderer.MeasureText(word.Substring(0, fit), font, Size.Empty, One).Width > width) fit--;
                    if (line.Length > 0) { lines.Add(line); line = ""; }
                    lines.Add(word.Substring(0, fit));
                    word = word.Substring(fit);
                }
                string longer = line.Length == 0 ? word : line + " " + word;
                if (line.Length > 0 && TextRenderer.MeasureText(longer, font, Size.Empty, One).Width > width) { lines.Add(line); line = word; }
                else line = longer;
            }
            lines.Add(line);
        }
        return lines;
    }
    // An empty line (a paragraph break) is half a line tall.
    public static int HeightOf(string text, Font font, int width) {
        int line = LineHeight(font), total = 0;
        foreach (string s in Lines(text, font, width)) total += s.Length == 0 ? line / 2 : line;
        return total;
    }
    protected override void OnPaint(PaintEventArgs e) {
        e.Graphics.Clear(BackColor);
        int line = LineHeight(Font), y = 0;
        foreach (string s in Lines(Text, Font, Width)) {
            if (s.Length == 0) { y += line / 2; continue; }
            TextRenderer.DrawText(e.Graphics, s, Font, new Rectangle(0, y, Width, line), ForeColor, One | TextFormatFlags.EndEllipsis);
            y += line;
        }
    }
    protected override void WndProc(ref Message m) {
        if (m.Msg == 0x0084) { m.Result = new IntPtr(-1); return; }   // WM_NCHITTEST -> HTTRANSPARENT
        base.WndProc(ref m);
    }
}
// A plain surface that lets the mouse through, so the dialog can be dragged by it.
class DialogPane : Control {
    public DialogPane() { SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint, true); SetStyle(ControlStyles.Selectable, false); TabStop = false; }
    protected override void WndProc(ref Message m) {
        if (m.Msg == 0x0084) { m.Result = new IntPtr(-1); return; }   // WM_NCHITTEST -> HTTRANSPARENT
        base.WndProc(ref m);
    }
}
// The list in What's new. It is as tall as its text until the dialog would get too tall; then it scrolls, with the wheel
// anywhere over the dialog, the arrow keys, Page Up, Page Down, Home and End, or Windows' own scroll bar at the edge.
// The paragraphs are real labels, so a screen reader finds them one by one. They sit on one sheet that moves behind the
// list's window (Panel's own scrolling does nothing while a window is hidden, so no test could have seen it work).
sealed class DialogNews : DialogPane {
    readonly List<NewsLine> lines;
    readonly DialogPane sheet = new DialogPane();
    readonly VScrollBar bar = new VScrollBar();
    internal readonly List<DialogLabel> labels = new List<DialogLabel>();
    double carry;   // part of a pixel left over from a fine touchpad movement
    int step = 20;
    internal bool Scrolls { get; private set; }
    internal int Offset { get { return -sheet.Top; } }
    internal int Whole { get { return sheet.Height; } }   // the height of all the text
    internal int Column { get { return Scrolls ? bar.Left : Width; } }   // the width beside the scroll bar
    public DialogNews(List<NewsLine> what, bool dark) {
        lines = what; BackColor = sheet.BackColor = Fluent.Back(dark);
        AccessibleRole = sheet.AccessibleRole = AccessibleRole.Grouping; AccessibleName = "Changes";
        foreach (NewsLine line in lines) {
            DialogLabel label = new DialogLabel();
            label.Text = label.AccessibleName = line.Text; label.BackColor = BackColor;
            label.ForeColor = line.Kind == NewsLine.Sort.Closing ? Fluent.Dim(dark) : Fluent.Ink(dark);   // quieter: it is about all versions, not the one above it
            labels.Add(label); sheet.Controls.Add(label);
        }
        bar.TabStop = false; bar.Visible = false; bar.AccessibleName = "Scroll";
        bar.HandleCreated += delegate { Fluent.DarkScrollbars(bar.Handle, dark); };
        bar.ValueChanged += delegate { sheet.Top = -bar.Value; };
        Controls.Add(bar); Controls.Add(sheet);
    }
    // Puts the text in a column this wide, with this much air above and below it.
    void Lay(int width, int air, float scale, Font words, Font bold) {
        int y = air;
        for (int i = 0; i < labels.Count; i++) {
            Font font = lines[i].Kind == NewsLine.Sort.Heading ? bold : words;
            if (i > 0) y += (int)Math.Round((lines[i].Kind != NewsLine.Sort.Item ? 20 : lines[i - 1].Kind == NewsLine.Sort.Heading ? 4 : 10) * scale);
            labels[i].Font = font;
            labels[i].Bounds = new Rectangle(0, y, width, DialogLabel.HeightOf(lines[i].Text, font, width));
            y = labels[i].Bottom;
        }
        sheet.Size = new Size(width, y + air);
    }
    // Takes its place below "at": the column when all of it fits in "most", otherwise up to the window's edge, where the scroll bar sits.
    public void Fit(Point at, int column, int edge, int most, float scale, Font words, Font bold) {
        step = DialogLabel.LineHeight(words);
        Lay(column, 0, scale, words, bold);
        Scrolls = Whole > most;
        if (Scrolls) {
            int wide = SystemInformation.GetVerticalScrollBarWidthForDpi((int)Math.Round(96 * scale)), gap = (int)Math.Round(6 * scale);
            Lay(Math.Min(column, edge - at.X - wide - gap), (int)Math.Round(16 * scale), scale, words, bold);
            Bounds = new Rectangle(at.X, at.Y, edge - at.X, most);
            bar.Bounds = new Rectangle(Width - wide, 0, wide, most);
            // A scroll bar's highest value is Maximum - LargeChange + 1.
            bar.Maximum = Whole - 1; bar.LargeChange = most; bar.SmallChange = step * 2;
        } else Bounds = new Rectangle(at.X, at.Y, column, Whole);
        To(Offset);
        bar.Visible = Scrolls;
    }
    void To(int y) { bar.Value = Math.Max(0, Math.Min(Scrolls ? Whole - Height : 0, y)); }
    // True when the key moved the list (or would have, at either end).
    public bool Key(Keys key) {
        if (!Scrolls) return false;
        int page = Math.Max(step, Height - step * 2);
        if (key == Keys.Down) To(Offset + step * 2); else if (key == Keys.Up) To(Offset - step * 2);
        else if (key == Keys.PageDown) To(Offset + page); else if (key == Keys.PageUp) To(Offset - page);
        else if (key == Keys.End) To(Whole); else if (key == Keys.Home) To(0);
        else return false;
        return true;
    }
    // As far as Windows' own setting says: so many lines for each notch of the wheel, or a page.
    public void Wheel(int delta) {
        if (!Scrolls) return;
        int rows = SystemInformation.MouseWheelScrollLines;
        carry -= delta / 120.0 * (rows < 0 ? Height - step : rows * step);
        int whole = (int)carry;
        carry -= whole;
        if (whole != 0) To(Offset + whole);
    }
}
// A button in a dialog, drawn in the Windows 11 look: the main one filled with the accent colour, the
// others quiet, and a text-only kind for "Show details". Works with the mouse, Space and Enter.
sealed class DialogButton : Control {
    public enum Look { Main, Plain, Link }
    public Look Kind = Look.Plain;
    public bool Light, PictureFocus;
    public float Zoom = 1f;
    public Func<bool> KeyboardUsed;   // the focus ring shows only once the keyboard has been used, as in Windows
    bool hot, mouseDown, spaceDown;
    bool down { get { return mouseDown || spaceDown; } }
    public DialogButton() {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
        SetStyle(ControlStyles.StandardClick | ControlStyles.StandardDoubleClick, false);   // WinForms would press it with any mouse button; see OnMouseUp
        TabStop = true; AccessibleRole = AccessibleRole.PushButton;
    }
    // Room kept around the button for the focus ring.
    public static int Ring(float scale) { return (int)Math.Round(4 * scale); }
    public void Press() { OnClick(EventArgs.Empty); }
    // A screen reader (or voice control) presses a button through this; without it the press was accepted and did nothing.
    protected override AccessibleObject CreateAccessibilityInstance() { return new ButtonAccess(this); }
    sealed class ButtonAccess : ControlAccessibleObject {
        readonly DialogButton owner;
        public ButtonAccess(DialogButton button) : base(button) { owner = button; }
        public override string DefaultAction { get { return "Press"; } }
        public override void DoDefaultAction() { if (owner.Enabled && owner.Visible && owner.IsHandleCreated) owner.BeginInvoke(new Action(owner.Press)); }
    }
    protected override void OnTextChanged(EventArgs e) { base.OnTextChanged(e); AccessibleName = Text; Invalidate(); }
    protected override void OnMouseEnter(EventArgs e) { hot = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { hot = false; Invalidate(); base.OnMouseLeave(e); }
    protected override void OnMouseDown(MouseEventArgs e) { if (e.Button == MouseButtons.Left) { mouseDown = true; Focus(); Invalidate(); } base.OnMouseDown(e); }
    // Pressed only by the left button, and only when it is let go over the button (as Windows buttons behave).
    internal bool Release(MouseButtons button, Point at) {
        bool press = button == MouseButtons.Left && mouseDown && ClientRectangle.Contains(at);
        if (button == MouseButtons.Left) { mouseDown = false; Invalidate(); }
        return press;
    }
    protected override void OnMouseUp(MouseEventArgs e) { bool press = Release(e.Button, e.Location); base.OnMouseUp(e); if (press) Press(); }
    protected override void OnKeyDown(KeyEventArgs e) { if (e.KeyCode == Keys.Space) { spaceDown = true; Invalidate(); e.Handled = true; } base.OnKeyDown(e); }
    protected override void OnKeyUp(KeyEventArgs e) { if (e.KeyCode == Keys.Space && spaceDown) { spaceDown = false; Invalidate(); e.Handled = true; Press(); } base.OnKeyUp(e); }
    protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
    protected override void OnEnabledChanged(EventArgs e) { hot = false; mouseDown = false; spaceDown = false; Invalidate(); base.OnEnabledChanged(e); }
    protected override void OnLostFocus(EventArgs e) { spaceDown = false; Invalidate(); base.OnLostFocus(e); }
    // Self-test: what a mouse press and release with this button would do.
    internal bool WouldPress(MouseButtons button, Point at) { mouseDown = button == MouseButtons.Left; return Release(button, at); }
    protected override void OnPaint(PaintEventArgs e) {
        Graphics g = e.Graphics;
        bool dark = !Light;
        int ring = Ring(Zoom);
        g.Clear(BackColor);
        g.SmoothingMode = SmoothingMode.AntiAlias; g.PixelOffsetMode = PixelOffsetMode.Half;
        Rectangle face = Rectangle.Inflate(ClientRectangle, -ring, -ring);
        TextFormatFlags centre = TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter | TextFormatFlags.HorizontalCenter | TextFormatFlags.NoPrefix;
        if (Kind == Look.Link) {
            Color ink = Fluent.AccentText(dark);
            TextRenderer.DrawText(g, Text, Font, face, ink, centre);
            if (hot) {
                Size words = TextRenderer.MeasureText(g, Text, Font, Size.Empty, TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
                int left = face.Left + (face.Width - words.Width) / 2, under = face.Top + (face.Height + words.Height) / 2 - (int)Math.Round(1 * Zoom);
                using (Pen line = new Pen(ink, Math.Max(1f, (float)Math.Round(Zoom)))) { g.SmoothingMode = SmoothingMode.None; g.DrawLine(line, left, under, left + words.Width, under); g.SmoothingMode = SmoothingMode.AntiAlias; }
            }
        } else {
            Color fill = Kind == Look.Main ? Fluent.Accent(dark) : Fluent.Hover(dark);
            if (down) fill = Fluent.Mix(fill, Fluent.Back(dark), Kind == Look.Main ? 0.25f : 0.4f);
            else if (hot) fill = Kind == Look.Main ? Fluent.Mix(fill, Fluent.Back(dark), 0.12f) : Fluent.Mix(fill, Fluent.Ink(dark), 0.08f);
            if (!Enabled) fill = Fluent.Mix(Fluent.Hover(dark), Fluent.Back(dark), 0.5f);   // busy: flat, grey words, no outline
            using (GraphicsPath path = Fluent.Rounded(face, 4 * Zoom)) {
                using (SolidBrush brush = new SolidBrush(fill)) g.FillPath(brush, path);
                if (Kind == Look.Plain && Enabled) {
                    RectangleF edge = face; edge.Inflate(-0.5f, -0.5f);
                    using (GraphicsPath outline = Fluent.Rounded(edge, 4 * Zoom - 0.5f)) using (Pen pen = new Pen(Fluent.Outline(dark))) g.DrawPath(pen, outline);
                }
            }
            TextRenderer.DrawText(g, Text, Font, face, !Enabled ? Fluent.Dim(dark) : Kind == Look.Main ? Fluent.On(fill) : Fluent.Ink(dark), centre);
        }
        if ((Focused && (KeyboardUsed == null || KeyboardUsed())) || PictureFocus) {
            float width = Math.Max(2f, (float)Math.Round(2 * Zoom));
            RectangleF around = ClientRectangle; around.Inflate(-width / 2f, -width / 2f);
            using (GraphicsPath path = Fluent.Rounded(around, 4 * Zoom + ring - width / 2f)) using (Pen pen = new Pen(Fluent.Ink(dark), width)) g.DrawPath(pen, path);
        }
    }
}
// A tick box in the Windows 11 look: a 20 px box with rounded corners, filled with the accent colour and a white
// tick when on, an outline when off, the words beside it. Click anywhere on it or press Space to change it.
sealed class DialogCheck : Control {
    public bool Light, Checked;
    public float Zoom = 1f;
    public Func<bool> KeyboardUsed;
    public Action<bool> Changed;
    bool hot;
    public DialogCheck() {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
        TabStop = true; AccessibleRole = AccessibleRole.CheckButton;
    }
    public void Toggle() { Checked = !Checked; AccessibilityNotifyClients(AccessibleEvents.StateChange, -1); Invalidate(); if (Changed != null) Changed(Checked); }
    protected override AccessibleObject CreateAccessibilityInstance() { return new TickAccess(this); }
    sealed class TickAccess : ControlAccessibleObject {
        readonly DialogCheck owner;
        public TickAccess(DialogCheck tick) : base(tick) { owner = tick; }
        public override AccessibleStates State { get { return base.State | (owner.Checked ? AccessibleStates.Checked : AccessibleStates.None); } }
        public override string DefaultAction { get { return owner.Checked ? "Untick" : "Tick"; } }
        public override void DoDefaultAction() { owner.Toggle(); }
    }
    // Room for the box and the gap before the words.
    public static int BoxRoom(float scale) { return (int)Math.Round(20 * scale) + (int)Math.Round(12 * scale); }
    protected override void OnTextChanged(EventArgs e) { base.OnTextChanged(e); AccessibleName = Text; Invalidate(); }
    protected override void OnMouseEnter(EventArgs e) { hot = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { hot = false; Invalidate(); base.OnMouseLeave(e); }
    protected override void OnMouseUp(MouseEventArgs e) { base.OnMouseUp(e); if (e.Button == MouseButtons.Left && ClientRectangle.Contains(e.Location)) { Focus(); Toggle(); } }
    protected override void OnKeyUp(KeyEventArgs e) { base.OnKeyUp(e); if (e.KeyCode == Keys.Space) { e.Handled = true; Toggle(); } }
    protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
    protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }
    protected override void OnPaint(PaintEventArgs e) {
        Graphics g = e.Graphics;
        bool dark = !Light;
        int ring = DialogButton.Ring(Zoom), box = (int)Math.Round(20 * Zoom);
        g.Clear(BackColor);
        g.SmoothingMode = SmoothingMode.AntiAlias; g.PixelOffsetMode = PixelOffsetMode.Half;
        RectangleF square = new RectangleF(ring, (Height - box) / 2f, box, box);
        using (GraphicsPath path = Fluent.Rounded(square, 4 * Zoom)) {
            if (Checked) {
                Color fill = hot ? Fluent.Mix(Fluent.Accent(dark), Fluent.Back(dark), 0.12f) : Fluent.Accent(dark);
                using (SolidBrush brush = new SolidBrush(fill)) g.FillPath(brush, path);
                using (Pen tick = new Pen(Fluent.On(fill), Math.Max(1.5f, 1.6f * Zoom))) {
                    tick.StartCap = LineCap.Round; tick.EndCap = LineCap.Round; tick.LineJoin = LineJoin.Round;
                    g.DrawLines(tick, new[] { new PointF(square.X + box * 0.24f, square.Y + box * 0.52f), new PointF(square.X + box * 0.43f, square.Y + box * 0.70f), new PointF(square.X + box * 0.77f, square.Y + box * 0.32f) });
                }
            } else {
                if (hot) using (SolidBrush brush = new SolidBrush(Fluent.Hover(dark))) g.FillPath(brush, path);
                RectangleF edge = square; edge.Inflate(-0.5f, -0.5f);
                using (GraphicsPath outline = Fluent.Rounded(edge, 4 * Zoom - 0.5f)) using (Pen pen = new Pen(Fluent.Outline(dark))) g.DrawPath(pen, outline);
            }
        }
        TextRenderer.DrawText(g, Text, Font, new Rectangle(ring + BoxRoom(Zoom), 0, Width - ring * 2 - BoxRoom(Zoom), Height), Fluent.Ink(dark), TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);
        if (Focused && (KeyboardUsed == null || KeyboardUsed())) {
            float width = Math.Max(2f, (float)Math.Round(2 * Zoom));
            RectangleF around = ClientRectangle; around.Inflate(-width / 2f, -width / 2f);
            using (GraphicsPath path = Fluent.Rounded(around, 4 * Zoom + ring - width / 2f)) using (Pen pen = new Pen(Fluent.Ink(dark), width)) g.DrawPath(pen, path);
        }
    }
}
// The app's own dialog, used for every message in place of a Windows message box: the hover popup's
// colours and typeface, corners rounded by Windows, the main button in the accent colour, Enter and
// Escape, and no system sound. It can be dragged by any empty part.
public sealed class AppDialog : Form {
    readonly DialogText text;
    readonly bool light, followScreen;
    float scale;
    Font bodyFont, headFont, smallFont, boldFont;
    Bitmap mark;
    internal readonly DialogNews news;   // What's new only; null in every other dialog
    int room = int.MaxValue;             // how tall the dialog may be on its screen
    internal readonly DialogLabel heading = new DialogLabel(), body = new DialogLabel(), note = new DialogLabel();
    internal readonly DialogButton link = new DialogButton();
    internal readonly TextBox details = new TextBox();
    internal readonly List<DialogButton> buttons = new List<DialogButton>();
    internal readonly List<Control> rowControls = new List<Control>();
    List<DialogRow> rows = new List<DialogRow>();
    internal Rectangle panel;
    internal bool detailsOpen, keyboardUsed;
    public int Result = -1;
    // Test-only (set by --self-test): the dialog really opens and runs, but see-through, off-screen, with no taskbar
    // button, and without taking the keyboard, so a test never interrupts whoever is using the PC.
    internal static bool Quiet;
    internal static bool Behind;   // a test that should disturb nobody: opens below every other window and never takes the keyboard
    protected override bool ShowWithoutActivation { get { return Quiet || Behind; } }
    protected override CreateParams CreateParams { get { CreateParams c = base.CreateParams; if (Quiet) c.ExStyle |= 0x08000000 | 0x80; return c; } }
    int S(float v) { return (int)Math.Round(v * scale); }
    internal static Func<DialogText, int> Answer;   // the self-test answers in the user's place
    // Shows the dialog and waits for an answer: the number of the button chosen (0 = the main one).
    public static int Show(DialogText text, bool light) { return Show(text, light, null); }
    // opened: handed the dialog just before it appears, for a caller that changes its rows while it is open (About).
    public static int Show(DialogText text, bool light, Action<AppDialog> opened) {
        if (Program.SelfTest) return Answer != null ? Answer(text) : text.Buttons.Length - 1;   // tests never put a window on screen
        if (Program.TestQuiet) { Program.TestLog("dialog: " + text.Heading + (text.News.Count > 0 ? " | " + string.Join(", ", text.News.Where(line => line.Kind == NewsLine.Sort.Heading).Select(line => line.Text).ToArray()) : "")); return text.Buttons.Length - 1; }   // a quiet live test (test builds only)
        // Always-on-top is set here only, for a dialog the user is about to see. Windows activates a window the moment it
        // is made always-on-top, even a hidden one, so the copies made for tests and pictures must never have it.
        using (AppDialog dialog = new AppDialog(text, light, 0f)) { dialog.TopMost = true; if (opened != null) opened(dialog); dialog.ShowDialog(); return dialog.Result; }
    }
    // fixedScale: 0 = use the scaling of the screen the pointer is on; otherwise draw at exactly this scale (tests and pictures).
    internal AppDialog(DialogText what, bool lightTheme, float fixedScale) {
        text = what; light = lightTheme; followScreen = fixedScale <= 0; scale = followScreen ? 1f : fixedScale;
        bool dark = !light;
        FormBorderStyle = FormBorderStyle.None; StartPosition = FormStartPosition.Manual; AutoScaleMode = AutoScaleMode.None;
        ShowInTaskbar = true; MaximizeBox = false; MinimizeBox = false; ControlBox = false; DoubleBuffered = true;
        Text = "TaskbarNet"; Icon = AppIcon.ForWindows; BackColor = Fluent.Back(dark);
        AccessibleRole = AccessibleRole.Dialog; AccessibleName = text.Heading; AccessibleDescription = string.Join("\n", new[] { text.Body }.Concat(text.News.Select(line => line.Text)).Where(line => line.Length > 0).ToArray());
        heading.Text = heading.AccessibleName = text.Heading; body.Text = body.AccessibleName = text.Body; note.Text = note.AccessibleName = text.Note;
        heading.ForeColor = body.ForeColor = Fluent.Ink(dark); note.ForeColor = Fluent.Dim(dark);
        link.Kind = DialogButton.Look.Link; link.AccessibleRole = AccessibleRole.Link; link.Cursor = Cursors.Hand;
        link.Click += delegate { ToggleDetails(); };
        details.ReadOnly = true; details.Multiline = true; details.BorderStyle = BorderStyle.None; details.WordWrap = true;
        details.Text = text.Details.Replace("\r\n", "\n").Replace("\n", "\r\n");
        details.BackColor = Fluent.Well(dark); details.ForeColor = Fluent.Ink(dark); details.AccessibleName = "Details"; details.Visible = false;
        details.HandleCreated += delegate { Fluent.DarkScrollbars(details.Handle, dark); };
        Controls.Add(heading); Controls.Add(body);
        if (text.News.Count > 0) { news = new DialogNews(text.News, dark); Controls.Add(news); }
        Controls.Add(note); Controls.Add(link); Controls.Add(details);
        for (int i = 0; i < text.Buttons.Length; i++) {
            DialogButton button = new DialogButton();
            int index = i;
            button.Text = text.Buttons[i]; button.Kind = i == 0 && text.MainButton ? DialogButton.Look.Main : DialogButton.Look.Plain;
            button.Click += delegate { Finish(index); };
            buttons.Add(button); Controls.Add(button);
        }
        int order = 0;
        foreach (Control control in Controls) { Dress(control); control.TabIndex = order++; }
        if (followScreen) Location = Screen.FromPoint(Cursor.Position).WorkingArea.Location;
        if (Quiet) { Opacity = 0; ShowInTaskbar = false; Location = new Point(-32000, -32000); }
        Rebuild();
        if (text.Rows.Count > 0) SetRows(text.Rows);
    }
    void Dress(Control control) {
        control.BackColor = control == details ? Fluent.Well(!light) : Fluent.Back(!light);
        DialogButton button = control as DialogButton;
        if (button != null) { button.Light = light; button.KeyboardUsed = delegate { return keyboardUsed; }; }
        DialogCheck tick = control as DialogCheck;
        if (tick != null) { tick.Light = light; tick.KeyboardUsed = delegate { return keyboardUsed; }; }
    }
    // Replaces the extra rows while the dialog is open (About's update line and buttons) and keeps the keyboard where it was.
    internal void SetRows(List<DialogRow> next) {
        next = next ?? new List<DialogRow>();
        // The same rows with new words (a download percentage counting up): change them in place, so nothing flickers.
        bool same = next.Count > 0 && next.Count == rows.Count && rowControls.Count == rows.Count;
        for (int i = 0; same && i < next.Count; i++) same = next[i].Kind == rows[i].Kind;
        if (same) {
            bool lost = false; Control used = null;
            rows = next;
            for (int i = 0; i < rows.Count; i++) {
                Control control = rowControls[i];
                if (control.Text != rows[i].Text) { control.Text = control.AccessibleName = rows[i].Text; control.Invalidate(); }
                if (control is DialogButton && control.Enabled == rows[i].Busy) { if (rows[i].Busy && control == ActiveControl) { lost = true; used = control; } control.Enabled = !rows[i].Busy; }
            }
            Arrange();
            if (lost) { waiting = true; waitedFor = used; if (Visible && !Quiet) ActiveControl = null; }
            else if (waiting && waitedFor != null && waitedFor.Enabled) {
                waiting = false;
                if (Visible && !Quiet && ActiveControl == null) waitedFor.Select();   // unless the person went elsewhere meanwhile
            }
            return;
        }
        int had = rowControls.IndexOf(ActiveControl);
        if (had >= 0) waiting = false;
        else if (waiting) had = Math.Max(0, next.FindIndex(row => row.Kind == DialogRow.Sort.Button || row.Kind == DialogRow.Sort.MainButton));
        foreach (Control old in rowControls) { Controls.Remove(old); old.Dispose(); }
        rowControls.Clear();
        rows = next;
        foreach (DialogRow row in rows) {
            Control control;
            if (row.Kind == DialogRow.Sort.Text) { control = new DialogLabel(); control.ForeColor = Fluent.Ink(!light); }
            else if (row.Kind == DialogRow.Sort.Check) {
                DialogCheck tick = new DialogCheck();
                tick.Checked = row.Checked;
                DialogRow kept = row;
                tick.Changed = delegate(bool on) { kept.Checked = on; };
                control = tick;
            } else {
                DialogButton button = new DialogButton();
                button.Kind = row.Kind == DialogRow.Sort.Link ? DialogButton.Look.Link : row.Kind == DialogRow.Sort.MainButton ? DialogButton.Look.Main : DialogButton.Look.Plain;
                if (row.Kind == DialogRow.Sort.Link) { button.AccessibleRole = AccessibleRole.Link; button.Cursor = Cursors.Hand; }
                button.Enabled = !row.Busy;
                int index = rowControls.Count;
                button.Click += delegate { Action run = index < rows.Count ? rows[index].Run : null; if (run != null) run(); };   // does its job; the dialog stays open
                control = button;
            }
            control.Text = control.AccessibleName = row.Text;
            Dress(control);
            rowControls.Add(control); Controls.Add(control);
        }
        FontRows();
        // The keyboard follows reading order: details, the rows, then the buttons at the bottom.
        int order = 0;
        foreach (Control control in new Control[] { heading, body, link, details }) control.TabIndex = order++;
        foreach (Control control in rowControls) control.TabIndex = order++;
        note.TabIndex = order++;
        foreach (DialogButton button in buttons) button.TabIndex = order++;
        Arrange();
        if (had < 0) return;
        Control back = had < rowControls.Count && rowControls[had] is DialogButton ? rowControls[had] : buttons[0];
        waiting = !back.Enabled; waitedFor = back;
        if (Visible && !Quiet) { if (waiting) ActiveControl = null; else back.Select(); }
    }
    // The button that was just used is busy ("Checking…"). The keyboard waits for it: on the closing button, a second Enter
    // would shut the dialog before the answer is there.
    bool waiting;
    Control waitedFor;   // that button
    internal bool Waiting { get { return waiting; } }
    void FontRows() {
        for (int i = 0; i < rowControls.Count; i++) {
            rowControls[i].Font = rows[i].Kind == DialogRow.Sort.Link ? smallFont : bodyFont;
            DialogButton button = rowControls[i] as DialogButton;
            if (button != null) button.Zoom = scale;
            DialogCheck tick = rowControls[i] as DialogCheck;
            if (tick != null) tick.Zoom = scale;
        }
    }
    protected override void Dispose(bool disposing) {
        if (disposing) { foreach (Font font in new[] { bodyFont, headFont, smallFont, boldFont }) if (font != null) font.Dispose(); if (mark != null) mark.Dispose(); }
        base.Dispose(disposing);
    }
    // Three text sizes: 16 px heading, 14 px body and buttons, 13 px for the quiet parts (the popup's size).
    void Rebuild() {
        Font[] old = { bodyFont, headFont, smallFont, boldFont };
        boldFont = Fluent.Text(14 * scale, FontStyle.Bold);
        bodyFont = Fluent.Text(14 * scale, FontStyle.Regular); headFont = Fluent.Text(16 * scale, FontStyle.Bold); smallFont = Fluent.Text(13 * scale, FontStyle.Regular);
        heading.Font = headFont; body.Font = bodyFont; note.Font = smallFont; link.Font = smallFont; details.Font = smallFont;
        link.Zoom = scale;
        foreach (DialogButton button in buttons) { button.Font = bodyFont; button.Zoom = scale; }
        FontRows();
        Arrange();
        foreach (Font font in old) if (font != null) font.Dispose();   // only now: until Arrange the list still has the old ones
    }
    // The tallest this dialog may be. Only What's new can be taller than a screen; its list then scrolls.
    internal void FitTo(int available) { room = available; if (news != null) Arrange(); }
    void Arrange() {
        int pad = S(24), width = S(400), inner = width - pad * 2, ring = DialogButton.Ring(scale);
        // About (Hero): the icon at 48 px with the name and version beside it. Every other dialog: the small mark and
        // "TaskbarNet" in the corner, then the heading across the full width.
        int left = text.Hero ? pad + S(48) + S(16) : pad, column = width - pad - left, y = text.Hero ? S(24) : S(20) + S(16) + S(16);
        heading.Bounds = new Rectangle(left, y, column, DialogLabel.HeightOf(heading.Text, headFont, column)); y = heading.Bottom;
        body.Visible = body.Text.Length > 0; note.Visible = note.Text.Length > 0;
        if (body.Text.Length > 0) { y += text.Hero ? S(4) : S(8); body.Bounds = new Rectangle(left, y, column, DialogLabel.HeightOf(body.Text, bodyFont, column)); y = body.Bottom; }
        if (text.Hero) y = Math.Max(y, S(24) + S(48));
        if (news != null) {
            y += S(12);
            news.Fit(new Point(pad, y), inner, width, Math.Max(S(60), Math.Min(S(420), room - y - S(24) - S(32) - pad)), scale, bodyFont, boldFont);
            y = news.Bottom;
        }
        bool hasDetails = text.Details.Length > 0;
        link.Visible = hasDetails; details.Visible = hasDetails && detailsOpen; panel = Rectangle.Empty;
        if (hasDetails) {
            link.Text = detailsOpen ? "Hide details" : "Show details";
            int words = TextRenderer.MeasureText(link.Text, smallFont, Size.Empty, TextFormatFlags.NoPadding | TextFormatFlags.SingleLine).Width;
            link.Bounds = new Rectangle(pad - ring - S(4), y + S(4), words + ring * 2 + S(8), S(32));
            y = link.Bottom;
            if (detailsOpen) {
                int box = S(8), room = inner - box * 2, line = TextRenderer.MeasureText("Ag", smallFont, Size.Empty, TextFormatFlags.NoPadding).Height;
                int wanted = TextRenderer.MeasureText(details.Text, smallFont, new Size(room - S(6), int.MaxValue), TextFormatFlags.NoPadding | TextFormatFlags.WordBreak | TextFormatFlags.TextBoxControl | TextFormatFlags.NoPrefix).Height + S(2);
                details.ScrollBars = wanted > line * 8 ? ScrollBars.Vertical : ScrollBars.None;
                int tall = Math.Min(wanted, line * 8);
                panel = new Rectangle(pad, y, inner, tall + box * 2);
                details.Bounds = new Rectangle(pad + box, y + box, room, tall);
                y = panel.Bottom;
            }
        }
        // Extra rows: a sentence gets 16 px of air above it, a button 12, links sit close together in a list.
        for (int i = 0; i < rowControls.Count; i++) {
            DialogRow.Sort kind = rows[i].Kind;
            TextFormatFlags one = TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix;
            if (kind == DialogRow.Sort.Text) {
                y += S(16);
                rowControls[i].Bounds = new Rectangle(pad, y, inner, DialogLabel.HeightOf(rows[i].Text, bodyFont, inner)); y = rowControls[i].Bottom;
            } else if (kind == DialogRow.Sort.Check) {
                y += S(12);
                rowControls[i].Bounds = new Rectangle(pad - ring, y - ring, inner + ring * 2, S(28) + ring * 2); y = rowControls[i].Bottom - ring;
            } else if (kind == DialogRow.Sort.Link) {
                bool afterLink = i > 0 && rows[i - 1].Kind == DialogRow.Sort.Link;
                rowControls[i].Bounds = new Rectangle(pad - ring - S(4), y + (afterLink ? 0 : S(4)), TextRenderer.MeasureText(rows[i].Text, smallFont, Size.Empty, one).Width + ring * 2 + S(8), S(32)); y = rowControls[i].Bottom;
            } else {
                int wide = Math.Max(S(96), TextRenderer.MeasureText(rows[i].Text, bodyFont, Size.Empty, one).Width + S(32)) + ring * 2;
                rowControls[i].Bounds = new Rectangle(pad - ring, y + S(12) - ring, wide, S(32) + ring * 2); y = rowControls[i].Bottom - ring;
            }
        }
        // The quieter note comes last, after the details it does not belong to.
        if (note.Text.Length > 0) { y += S(12); note.Bounds = new Rectangle(pad, y, inner, DialogLabel.HeightOf(note.Text, smallFont, inner)); y = note.Bottom; }
        y += S(24) - ring;
        int x = width - pad + ring;
        for (int i = buttons.Count - 1; i >= 0; i--) {
            int wide = Math.Max(S(96), TextRenderer.MeasureText(buttons[i].Text, bodyFont, Size.Empty, TextFormatFlags.NoPadding | TextFormatFlags.SingleLine).Width + S(32)) + ring * 2;
            x -= wide;
            buttons[i].Bounds = new Rectangle(x, y, wide, S(32) + ring * 2);
            x -= S(8) - ring * 2;
        }
        ClientSize = new Size(width, y + ring + S(32) + pad);
        if (IsHandleCreated && Visible) {   // keep the whole dialog on its screen when it grows
            Rectangle area = Screen.FromControl(this).WorkingArea;
            Location = new Point(Math.Max(area.Left, Math.Min(Left, area.Right - Width)), Math.Max(area.Top, Math.Min(Top, area.Bottom - Height)));
        }
        Invalidate(true);
    }
    // Self-test: every part inside the dialog and in reading order, none overlapping, no text cut off.
    internal bool LayoutOk() {
        int ring = DialogButton.Ring(scale);
        Rectangle all = new Rectangle(Point.Empty, ClientSize), row = buttons[0].Bounds;
        foreach (DialogButton button in buttons) row = Rectangle.Union(row, button.Bounds);
        List<Rectangle> stack = new List<Rectangle> { heading.Bounds };
        if (body.Text.Length > 0) stack.Add(body.Bounds);
        if (news != null) {
            stack.Add(news.Bounds);
            if (news.Scrolls != (news.Whole > news.Height) || news.Offset < 0 || news.Offset > Math.Max(0, news.Whole - news.Height) || ClientSize.Height > room) return false;
            for (int i = 0; i < news.labels.Count; i++) if (news.labels[i].Height <= 0 || news.labels[i].Right > news.Column || (i > 0 && news.labels[i].Top <= news.labels[i - 1].Bottom)) return false;
        }
        if (text.Details.Length > 0) { stack.Add(link.Bounds); if (detailsOpen) stack.Add(panel); }
        foreach (Control extra in rowControls) stack.Add(extra.Bounds);
        if (note.Text.Length > 0) stack.Add(note.Bounds);
        stack.Add(row);
        for (int i = 0; i < stack.Count; i++)
            if (!all.Contains(stack[i]) || stack[i].Height <= 0 || (i > 0 && stack[i].Top < stack[i - 1].Bottom)) return false;
        for (int i = 1; i < buttons.Count; i++) if (buttons[i].Left < buttons[i - 1].Right) return false;
        if (detailsOpen && text.Details.Length > 0 && !panel.Contains(details.Bounds)) return false;
        foreach (DialogLabel label in Controls.OfType<DialogLabel>().Concat(news == null ? new List<DialogLabel>() : news.labels)) {
            if (label.Text.Length == 0) continue;
            if (label.Height < DialogLabel.HeightOf(label.Text, label.Font, label.Width)) return false;
            foreach (string line in DialogLabel.Lines(label.Text, label.Font, label.Width))
                if (TextRenderer.MeasureText(line, label.Font, Size.Empty, TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix).Width > label.Width) return false;
        }
        foreach (DialogButton button in Controls.OfType<DialogButton>())
            if (button.Text.Length > 0 && TextRenderer.MeasureText(button.Text, button.Font, Size.Empty, TextFormatFlags.NoPadding | TextFormatFlags.SingleLine).Width > button.Width - ring * 2 - S(8)) return false;
        foreach (DialogCheck tick in Controls.OfType<DialogCheck>())
            if (TextRenderer.MeasureText(tick.Text, tick.Font, Size.Empty, TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix).Width > tick.Width - ring * 2 - DialogCheck.BoxRoom(scale)) return false;
        if (text.Hero && (heading.Left < S(24) + S(48) || heading.Top != S(24))) return false;
        return ClientSize.Width == S(400) && row.Bottom - ring + S(24) == ClientSize.Height;
    }
    internal void ToggleDetails() { detailsOpen = !detailsOpen; Arrange(); }
    internal void Finish(int index) { Result = index; if (Modal) DialogResult = DialogResult.OK; else if (Visible) Close(); }
    // Enter presses the button that has the keyboard, or the main one. Escape and Alt+F4 take the way out.
    internal bool HandleKey(Keys key, Control focused) {
        if (news != null && news.Key(key)) return true;
        if (key == Keys.Tab || key == (Keys.Tab | Keys.Shift) || key == Keys.Left || key == Keys.Right || key == Keys.Up || key == Keys.Down) {
            if (!keyboardUsed) { keyboardUsed = true; Invalidate(true); }
            waiting = false;   // the person goes elsewhere
            return false;
        }
        if (key == Keys.Escape || key == (Keys.Alt | Keys.F4)) { Finish(buttons.Count - 1); return true; }
        if ((key & Keys.Alt) == Keys.Alt) return true;   // no menu here: an Alt+letter would only make Windows ding
        if (key == Keys.Enter) {
            DialogButton button = focused as DialogButton;
            if (button != null) button.Press(); else if (!waiting) Finish(0);
            return true;
        }
        return false;
    }
    protected override bool ProcessCmdKey(ref Message msg, Keys keyData) { return HandleKey(keyData, ActiveControl) || base.ProcessCmdKey(ref msg, keyData); }
    protected override void OnHandleCreated(EventArgs e) {
        base.OnHandleCreated(e);
        Fluent.Round(Handle, Fluent.Line(!light));
        if (!followScreen) return;
        float found = 0;
        try { found = Native.GetDpiForWindow(Handle) / 96f; } catch (Exception) { }
        if (found > 0 && Math.Abs(found - scale) > 0.01f) { scale = found; Rebuild(); }
        Rectangle area = Screen.FromPoint(Cursor.Position).WorkingArea;
        FitTo(area.Height - S(16));
        Location = new Point(area.Left + (area.Width - Width) / 2, area.Top + (area.Height - Height) / 2);
    }
    protected override void OnShown(EventArgs e) {
        base.OnShown(e);
        if (Behind) Native.SetWindowPos(Handle, new IntPtr(1), 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010);   // HWND_BOTTOM; no move, size or activation
        else if (!Quiet && buttons.Count > 0) buttons[0].Select();
    }
    protected override void OnMouseWheel(MouseEventArgs e) { if (news != null) news.Wheel(e.Delta); else base.OnMouseWheel(e); }
    protected override void OnFormClosing(FormClosingEventArgs e) { if (Result < 0) Result = buttons.Count - 1; base.OnFormClosing(e); }
    protected override void WndProc(ref Message m) {
        if (m.Msg == 0x02E0 && followScreen) {   // WM_DPICHANGED: dragged to a screen with another scaling
            float next = (m.WParam.ToInt64() & 0xFFFF) / 96f;
            if (next > 0 && Math.Abs(next - scale) > 0.01f) { scale = next; Rebuild(); }
            // Windows says where the window should sit on the new screen: take that corner, keep our own rebuilt size.
            if (m.LParam != IntPtr.Zero) {
                Native.Rect suggested = (Native.Rect)Marshal.PtrToStructure(m.LParam, typeof(Native.Rect));
                FitTo(Screen.FromRectangle(Rectangle.FromLTRB(suggested.Left, suggested.Top, suggested.Right, suggested.Bottom)).WorkingArea.Height - S(16));
                Location = new Point(suggested.Left, suggested.Top);
            }
            return;
        }
        base.WndProc(ref m);
        if (m.Msg == 0x0084 && m.Result == new IntPtr(1)) m.Result = new IntPtr(2);   // WM_NCHITTEST: empty parts drag the dialog
    }
    protected override void OnPaint(PaintEventArgs e) {
        Graphics g = e.Graphics;
        bool dark = !light;
        g.Clear(Fluent.Back(dark));
        int pad = S(24), top = text.Hero ? S(24) : S(20), edge = text.Hero ? S(48) : S(16);
        if (mark == null || mark.Width != edge) { if (mark != null) mark.Dispose(); mark = AppIcon.Draw(edge); }
        g.DrawImageUnscaled(mark, pad, top);
        if (!text.Hero) TextRenderer.DrawText(g, "TaskbarNet", smallFont, new Rectangle(pad + edge + S(8), top - S(4), Width - pad * 2 - edge - S(8), edge + S(8)), Fluent.Dim(dark), TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter);
        // A hairline above and below a list that scrolls, so text cut off there reads as "there is more".
        if (news != null && news.Scrolls) using (SolidBrush line = new SolidBrush(Fluent.Line(dark))) foreach (int y in new[] { news.Top - Math.Max(1, S(1)), news.Bottom }) g.FillRectangle(line, 0, y, Width, Math.Max(1, S(1)));
        if (!panel.IsEmpty) {
            g.SmoothingMode = SmoothingMode.AntiAlias; g.PixelOffsetMode = PixelOffsetMode.Half;
            using (GraphicsPath well = Fluent.Rounded(panel, 4 * scale)) using (SolidBrush fill = new SolidBrush(Fluent.Well(dark))) g.FillPath(fill, well);
        }
    }
    // A picture of the dialog without showing it (self-test and the off-screen picture helper).
    internal Bitmap Snapshot() {
        ForceHandles(this);
        Bitmap picture = new Bitmap(ClientSize.Width, ClientSize.Height, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        DrawToBitmap(picture, new Rectangle(Point.Empty, ClientSize));
        return picture;
    }
    static void ForceHandles(Control control) { IntPtr handle = control.Handle; foreach (Control child in control.Controls) ForceHandles(child); }
}
// The week as a level meter, like the app's icon: one column of small segments per day, oldest on the left, today on the
// right. Segments above the line are data downloaded, segments below it data uploaded, both on the one numbered scale at
// the left. A click, or the arrow keys, picks the day that the window shows below. With free hours set, the data moved in
// them is the paler far end of each bar, so the data that counts starts at the line and can be compared between days.
sealed class DayChart : Control {
    public const int Columns = DataRecord.PastDays + 1, PerTick = 5;   // five segments between two numbers of the scale
    public DayUse[] Days = new DayUse[Columns];   // oldest first, today last; null = not read (yet)
    public DateTime Newest = DateTime.Now.Date;
    public bool Light, PictureFocus;
    public string FreeHours = "";   // "" = no free hours set
    public float Zoom = 1f;
    public int Selected = Columns - 1, Plot = 240;   // Plot: height of all segments together, before scaling
    public Func<bool> KeyboardUsed;
    public Action Chosen;
    public Font NameFont, BoldFont;
    int hot = -1;
    internal long Tick = 1000000000;
    internal bool Finished;          // the days have been read: one that is still missing could not be
    internal bool Blank = true;      // nothing to measure yet: the scale shows only its 0
    internal int Up = 3, Down = 1;   // steps of the scale above the line (downloads) and below it (uploads)
    public DayChart() {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
        TabStop = true; AccessibleRole = AccessibleRole.Slider;
    }
    int S(float v) { return (int)Math.Round(v * Zoom); }
    internal int ScaleRoom { get { return S(64); } }
    internal int HeightNeeded { get { return S(10) + S(Plot) + S(10) + S(34); } }
    internal static string DayName(DateTime day, DateTime newest) { return day == newest ? "Today" : day.ToString("ddd d", CultureInfo.InvariantCulture); }
    // A scale of round numbers (1, 2 or 5 and zeros) on which the biggest download and the biggest upload both fit,
    // with at most six steps in all, so that every segment stays tall enough to see.
    internal static void Fit(long down, long up, out long tick, out int above, out int below) {
        for (long unit = 1000000; ; unit *= 10)   // from 1 MB
            foreach (int round in new[] { 1, 2, 5 }) {
                tick = unit * round;
                long a = Math.Max(1, (down + tick - 1) / tick), b = Math.Max(1, (up + tick - 1) / tick);
                if (a + b <= 6) { above = (int)a; below = (int)b; return; }
            }
    }
    // How much of segment k (0 = next to the line) an amount lights: 1 = all of it, 0.5 = half its height, 0 = none.
    internal static double Lit(long bytes, long tick, int k) { return Math.Max(0, Math.Min(1, bytes * (double)PerTick / tick - k)); }
    internal static string TickText(long bytes) {
        if (bytes == 0) return "0";
        return bytes >= 1000000000 ? (bytes / 1e9).ToString("0.#", CultureInfo.InvariantCulture) + " GB" : (bytes / 1e6).ToString("0", CultureInfo.InvariantCulture) + " MB";
    }
    public void Refit() {
        long down = Days.Max(d => d == null ? 0 : d.Down), up = Days.Max(d => d == null ? 0 : d.Up);
        Blank = down == 0 && up == 0;
        if (Blank) { Tick = 1000000000; Up = 3; Down = 1; } else Fit(down, up, out Tick, out Up, out Down);
        Invalidate();
    }
    int Pitch { get { return Math.Max(4, S(Plot) / ((Up + Down) * PerTick)); } }
    int Gap { get { return Math.Max(1, Math.Min(S(3), Pitch * 2 / 5)); } }
    internal int Baseline { get { return S(10) + Math.Max(0, (S(Plot) - Pitch * (Up + Down) * PerTick) / 2) + Up * PerTick * Pitch; } }
    // Where the scale's number for step n belongs (0 = the line; 1, 2… above it; -1, -2… below): the far end of the segment that reaches it.
    internal int TickY(int n) { return Baseline - n * PerTick * Pitch; }
    internal Rectangle ColumnAt(int i) { int room = Width - ScaleRoom, left = ScaleRoom + room * i / Columns; return new Rectangle(left, 0, ScaleRoom + room * (i + 1) / Columns - left, Height); }
    internal Rectangle Segment(int column, bool upload, int k) {
        Rectangle c = ColumnAt(column);
        int wide = Math.Min(S(36), c.Width - S(8));
        return new Rectangle(c.Left + (c.Width - wide) / 2, upload ? Baseline + Gap + k * Pitch : Baseline - (k + 1) * Pitch, wide, Pitch - Gap);
    }
    internal int Hit(Point at) { for (int i = 0; i < Columns; i++) if (ColumnAt(i).Contains(at)) return i; return -1; }
    public void Choose(int i) {
        i = Math.Max(0, Math.Min(Columns - 1, i));
        if (i == Selected) return;
        Selected = i; Invalidate();
        if (Chosen != null) Chosen();
    }
    protected override void OnMouseMove(MouseEventArgs e) { base.OnMouseMove(e); int at = Hit(e.Location); if (at != hot) { hot = at; Cursor = at >= 0 ? Cursors.Hand : Cursors.Default; Invalidate(); } }
    protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hot = -1; Invalidate(); }
    protected override void OnMouseDown(MouseEventArgs e) { base.OnMouseDown(e); if (e.Button != MouseButtons.Left) return; Focus(); int at = Hit(e.Location); if (at >= 0) Choose(at); }
    protected override bool IsInputKey(Keys key) { return key == Keys.Left || key == Keys.Right || key == Keys.Home || key == Keys.End || base.IsInputKey(key); }
    internal void Key(Keys key) { if (key == Keys.Left) Choose(Selected - 1); else if (key == Keys.Right) Choose(Selected + 1); else if (key == Keys.Home) Choose(0); else if (key == Keys.End) Choose(Columns - 1); }
    protected override void OnKeyDown(KeyEventArgs e) { base.OnKeyDown(e); if (IsInputKey(e.KeyCode)) { Key(e.KeyCode); e.Handled = true; } }
    protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
    protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }
    // A screen reader hears the chosen day and all its figures as the value of the chart.
    protected override AccessibleObject CreateAccessibilityInstance() { return new ChartAccess(this); }
    sealed class ChartAccess : ControlAccessibleObject {
        readonly DayChart owner;
        public ChartAccess(DayChart chart) : base(chart) { owner = chart; }
        public override string Value { get { return owner.AccessibleDescription; } set { } }
    }
    internal int Announced;   // self-test
    internal void Announce() { Announced++; AccessibilityNotifyClients(AccessibleEvents.ValueChange, -1); }
    static Color Seen(Color c, Color back, bool dark) { for (int i = 0; i < 12 && Fluent.Contrast(c, back) < 3; i++) c = Fluent.Mix(c, dark ? Color.White : Color.Black, 0.12f); return c; }
    // Downloads and uploads wear the same colour (Ali, 2026-12-20): above or below the line tells them apart. Only free
    // hours look different: the same colour, see-through. Readable (3:1) on the surface and on the chosen day's lighter column.
    internal static Color Tone(bool dark) { return Seen(Fluent.Accent(dark), Fluent.Hover(dark), dark); }
    internal static Color Pale(bool dark, Color behind) { return Fluent.Mix(behind, Tone(dark), 0.4f); }
    void FillPart(Graphics g, Brush brush, Rectangle r, bool upload, double part) {
        float tall = Math.Max(Math.Max(1f, Zoom), (float)(r.Height * part));   // anything at all shows at least a hairline
        using (GraphicsPath path = Fluent.Rounded(new RectangleF(r.X, upload ? r.Y : r.Bottom - tall, r.Width, tall), Math.Min(2 * Zoom, tall / 2f - 0.01f))) g.FillPath(brush, path);
    }
    protected override void OnPaint(PaintEventArgs e) {
        Graphics g = e.Graphics;
        bool dark = !Light;
        Color back = Fluent.Back(dark), ink = Fluent.Ink(dark), dim = Fluent.Dim(dark);
        g.Clear(back);
        TextFormatFlags one = TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix;
        int half = S(10);
        g.SmoothingMode = SmoothingMode.AntiAlias; g.PixelOffsetMode = PixelOffsetMode.Half;
        // The chosen day's column is lit from behind, as a chosen row is in Windows; the one under the mouse half as much.
        foreach (int i in new[] { hot, Selected })
            if (i >= 0) using (GraphicsPath path = Fluent.Rounded(Rectangle.Inflate(ColumnAt(i), -S(1), 0), 4 * Zoom)) using (SolidBrush fill = new SolidBrush(i == Selected ? Fluent.Hover(dark) : Fluent.Mix(back, Fluent.Hover(dark), 0.5f))) g.FillPath(fill, path);
        g.SmoothingMode = SmoothingMode.None; g.PixelOffsetMode = PixelOffsetMode.Default;
        // The scale: a number at each step, and a faint line across so the far columns can be read against it too.
        using (Pen faint = new Pen(Fluent.Mix(back, ink, 0.09f))) using (Pen middle = new Pen(Fluent.Outline(dark)))
            for (int n = -Down; n <= Up; n++) {
                int y = TickY(n);
                if (Blank && n != 0) continue;
                TextRenderer.DrawText(g, TickText(Math.Abs(n) * Tick), NameFont, new Rectangle(0, y - half, ScaleRoom - S(12), half * 2), dim, one | TextFormatFlags.Right);
                int at = n > 0 ? y - (Gap + 1) / 2 : n < 0 ? y + Gap / 2 : y;   // in the gap between two segments
                g.DrawLine(n == 0 ? middle : faint, ScaleRoom - S(4), at, Width, at);
            }
        g.SmoothingMode = SmoothingMode.AntiAlias; g.PixelOffsetMode = PixelOffsetMode.Half;
        for (int i = 0; i < Columns; i++) {
            Rectangle column = ColumnAt(i);
            bool chosen = i == Selected;
            DayUse day = Days[i];
            if (day == null && Finished) TextRenderer.DrawText(g, "Not read", NameFont, new Rectangle(column.Left, Baseline - S(28), column.Width, S(24)), dim, one | TextFormatFlags.HorizontalCenter);
            else foreach (bool upload in new[] { false, true }) {
                int all = (upload ? Down : Up) * PerTick;
                long moved = day == null ? 0 : upload ? day.Up : day.Down, free = day == null || FreeHours.Length == 0 || day.FreeHours != FreeHours ? 0 : upload ? day.FreeUp : day.FreeDown;
                Color behind = chosen ? Fluent.Hover(dark) : back;
                using (SolidBrush on = new SolidBrush(Tone(dark))) using (SolidBrush pale = new SolidBrush(Pale(dark, behind))) using (SolidBrush off = new SolidBrush(Fluent.Mix(behind, ink, 0.055f)))
                    for (int k = 0; k < all; k++) {
                        Rectangle r = Segment(i, upload, k);
                        double lit = Lit(moved, Tick, k), counts = Lit(moved - free, Tick, k);
                        if (lit < 1) using (GraphicsPath path = Fluent.Rounded(r, Math.Min(2 * Zoom, r.Height / 2f - 0.01f))) g.FillPath(off, path);
                        if (lit > counts) FillPart(g, pale, r, upload, lit);
                        if (counts > 0) FillPart(g, on, r, upload, counts);
                    }
            }
            Rectangle name = new Rectangle(column.Left, Height - S(34), column.Width, S(24));
            TextRenderer.DrawText(g, DayName(Newest.AddDays(i - Columns + 1), Newest), chosen ? BoldFont : NameFont, name, chosen ? ink : dim, one | TextFormatFlags.HorizontalCenter);
            if (chosen) using (SolidBrush line = new SolidBrush(Tone(dark))) using (GraphicsPath path = Fluent.Rounded(new RectangleF(column.Left + (column.Width - S(36)) / 2, name.Bottom + S(2), S(36), Math.Max(2, S(3))), Zoom)) g.FillPath(line, path);
            if (chosen && ((Focused && (KeyboardUsed == null || KeyboardUsed())) || PictureFocus)) {
                float width = Math.Max(2f, (float)Math.Round(2 * Zoom));
                RectangleF around = column; around.Inflate(-width / 2f, -width / 2f);
                using (GraphicsPath path = Fluent.Rounded(around, 4 * Zoom)) using (Pen pen = new Pen(ink, width)) g.DrawPath(pen, path);
            }
        }
    }
}
// "Data used by apps": the week as a level meter, and below it the chosen day's three apps that downloaded the most and the
// three that uploaded the most. The figures are read away from the window's thread and refreshed while it is open.
public sealed class DataWindow : Form {
    internal const string Heading = "Data used by apps", Note = "Counted by Windows. Your home network is included.";
    readonly bool light, followScreen;
    float scale, screenScale;   // the scaling in use, and the screen's own; smaller only where the window would not fit (see FitTo)
    Font bodyFont, boldFont, headFont, smallFont, smallBold;
    Bitmap mark;
    internal readonly DayChart chart = new DayChart();
    internal readonly DialogButton close = new DialogButton(), again = new DialogButton(), hours = new DialogButton(), leave = new DialogButton();
    ContextMenuStrip openMenu;
    readonly DayUse[] whole = new DayUse[DayChart.Columns];   // the days with every app in them; the chart has them without the ones left out
    List<string> leftOut = new List<string>();
    internal Action<List<string>> LeftOutChanged;   // the user left an app out, or brought one back
    bool freeOn;
    int freeFrom = 23, freeUntil = 7;
    internal Action<bool, int, int> FreeChanged;   // the user switched the free hours on or off, or picked others
    readonly System.Windows.Forms.Timer refresh = new System.Windows.Forms.Timer();
    // Reads the days and hands them over, today first; called away from the window's thread. null = a picture or a test.
    internal Action<Action<DayUse[], DateTime, bool>> Source;
    bool keyboardUsed, reading, readOnce, readAgain;
    int totalTop, listTop, plotRoom = 240;
    internal static bool Behind;   // a test that should disturb nobody: opens below every other window and never takes the keyboard
    protected override bool ShowWithoutActivation { get { return Behind || AppDialog.Quiet; } }
    protected override CreateParams CreateParams { get { CreateParams c = base.CreateParams; if (AppDialog.Quiet) c.ExStyle |= 0x08000000 | 0x80; return c; } }
    int S(float v) { return (int)Math.Round(v * scale); }
    internal DataWindow(bool lightTheme, float fixedScale) {
        light = lightTheme; followScreen = fixedScale <= 0; scale = screenScale = followScreen ? 1f : fixedScale;
        FormBorderStyle = FormBorderStyle.None; StartPosition = FormStartPosition.Manual; AutoScaleMode = AutoScaleMode.None;
        ShowInTaskbar = true; MaximizeBox = false; MinimizeBox = false; ControlBox = false; DoubleBuffered = true;
        Text = Heading; Icon = AppIcon.ForWindows; BackColor = Fluent.Back(!light);
        AccessibleRole = AccessibleRole.Dialog; AccessibleName = Heading; AccessibleDescription = Note;
        chart.Light = light; chart.BackColor = BackColor; chart.KeyboardUsed = delegate { return keyboardUsed; }; chart.AccessibleName = "Day";
        chart.Chosen = delegate { UpdateState(); };
        close.Text = "Close"; close.Click += delegate { Close(); };
        again.Text = "Try again"; again.Kind = DialogButton.Look.Link; again.Cursor = Cursors.Hand; again.Click += delegate { told = null; Read(); };
        hours.Text = "Set free hours…"; hours.Kind = DialogButton.Look.Link; hours.Cursor = Cursors.Hand; hours.Click += delegate { Open(HoursMenu(), hours, new Point(0, hours.Height)); };
        hours.AccessibleDescription = "For internet plans with free data at certain hours";
        leave.Text = "Leave out apps…"; leave.Kind = DialogButton.Look.Link; leave.Cursor = Cursors.Hand; leave.Click += delegate { Open(LeaveMenu(), leave, new Point(0, leave.Height)); };
        leave.AccessibleDescription = "For an app that only sends data inside your home, such as a media server";
        foreach (DialogButton button in new[] { hours, again, leave, close }) { button.Light = light; button.BackColor = BackColor; button.KeyboardUsed = delegate { return keyboardUsed; }; }
        Controls.Add(chart); Controls.Add(hours); Controls.Add(again); Controls.Add(leave); Controls.Add(close);
        for (int i = 0; i < Controls.Count; i++) Controls[i].TabIndex = i;
        refresh.Interval = 60000; refresh.Tick += delegate { Read(true); };
        if (followScreen) Location = Screen.FromPoint(Cursor.Position).WorkingArea.Location;
        if (AppDialog.Quiet) { Opacity = 0; ShowInTaskbar = false; Location = new Point(-32000, -32000); }
        Rebuild(); UpdateState();
    }
    internal static void FromWindows(Action<DayUse[], DateTime, bool> show) { FromRecord(show, Meter.DataFile, Meter.DataPlaces); }
    internal static void FromRecord(Action<DayUse[], DateTime, bool> show, string saveTo, IEnumerable<string> places) {
        // Everything in one round is about the same date. If midnight passes during it, it starts again with the new one.
        for (int round = 0; ; round++) {
            DateTime newest = DataRecord.Now().Date;
            // First what is known already: asking Windows takes a second or so, and for days that are not kept yet several.
            DataRecord.Open(saveTo, places);
            DayUse[] days = DataRecord.Known(newest);
            if (days.Any(d => d != null)) show((DayUse[])days.Clone(), newest, false);
            DayUse now;
            try { now = DataRecord.ReadToday(30); } catch (Exception) { now = DataRecord.Today; }   // the last good figures, if there are any
            if (now != null && now.Day == DataRecord.Key(newest)) days[DayChart.Columns - 1] = now;
            show((DayUse[])days.Clone(), newest, false);
            Action<DayUse[]> fill = delegate(DayUse[] past) { for (int i = 0; i < past.Length; i++) if (past[i] != null) days[DayChart.Columns - 2 - i] = past[i]; };
            try { fill(DataRecord.Past(saveTo, places, newest, delegate(DayUse[] sofar) { fill(sofar); show((DayUse[])days.Clone(), newest, false); })); } catch (Exception) { }
            if (round == 0 && DataRecord.Now().Date != newest) continue;
            show(days, newest, true);
            return;
        }
    }
    // The look once a minute is quiet: a day that couldn't be read keeps saying so, with "Try again", until it is there.
    bool quietly;
    bool Busy { get { return !readOnce || (reading && !quietly); } }
    void Read() { Read(false); }
    internal void Read(bool quiet) {
        if (Source == null) return;
        if (reading) { readAgain |= FreeHoursMissing; if (!quiet && quietly) { quietly = false; UpdateState(); } return; }
        reading = true; quietly = quiet; UpdateState();
        Action<DayUse[], DateTime, bool> show = delegate(DayUse[] days, DateTime newest, bool last) {
            try { BeginInvoke(new Action(delegate { SetDays(days, newest, last); })); } catch (InvalidOperationException) { }   // closed meanwhile
        };
        ThreadPool.QueueUserWorkItem(delegate {
            try { Source(show); } catch (Exception e) { Program.Trouble("data window", e); show(new DayUse[DayChart.Columns], DateTime.Now.Date, true); }
        });
    }
    internal void SetDays(DayUse[] days, DateTime newest, bool last) {
        DateTime before = chart.Newest;
        int passed = (newest - before).Days;
        // What is already there stays until something better comes: while the days are being read, and when one can't be read
        // this time. After midnight it moves along with its day.
        DayUse[] shown = (DayUse[])whole.Clone();
        for (int i = 0; i < days.Length; i++) {
            DayUse old = i + passed >= 0 && i + passed < shown.Length ? shown[i + passed] : null;
            if (old != null && passed > 0 && i + passed == shown.Length - 1) old = old.CutOff();   // read before midnight: the rest of that day is not in it
            whole[i] = days[i] == null || DataRecord.Worse(days[i], old) ? old : days[i];
        }
        if (readOnce && passed != 0 && chart.Selected < DayChart.Columns - 1) chart.Selected = Math.Max(0, Math.Min(DayChart.Columns - 1, chart.Selected - passed));   // past midnight: stay on the same day
        chart.Newest = newest;
        if (last) { reading = false; readOnce = true; }
        ShowDays();
        if (last && readAgain) { readAgain = false; if (FreeHoursMissing) Read(); }   // the free hours were changed while this reading was under way
    }
    void ShowDays() {
        for (int i = 0; i < whole.Length; i++) chart.Days[i] = whole[i] == null ? null : whole[i].Without(leftOut);
        chart.Refit(); UpdateState();
    }
    // Apps that are not counted. Windows records what an app moved but not where to, so data that stays inside the home can
    // only be left out together with the app that moved it.
    internal void SetLeftOut(IEnumerable<string> names) {
        leftOut = names.ToList();
        Arrange(); ShowDays();
        AccessibleDescription = NoteText;
    }
    void LeaveOut(string name, bool yes) {
        SetLeftOut(yes ? leftOut.Concat(new[] { name }).Distinct() : leftOut.Where(other => other != name));
        if (LeftOutChanged != null) LeftOutChanged(new List<string>(leftOut));
    }
    // "Jellyfin", or "2 apps"; a very long name is "1 app".
    internal static string Few(ICollection<string> names) { return names.Count == 1 && names.First().Length <= 28 ? names.First() : names.Count == 1 ? "1 app" : names.Count.ToString(CultureInfo.InvariantCulture) + " apps"; }
    // The line at the bottom: what the figures count. A name too long for it gives way to "1 app".
    internal string NoteText { get {
        if (leftOut.Count == 0) return Note;
        string words = "Left out: " + Few(leftOut) + NoteRest;
        return S(24) + Wide(words, smallFont) + S(14) + leave.Width <= close.Left ? words : "Left out: " + (leftOut.Count == 1 ? "1 app" : Few(leftOut)) + NoteRest;
    } }
    const string NoteRest = ". Other home network data is included.";
    bool FreeHoursMissing { get { return chart.FreeHours.Length > 0 && chart.Days.Any(d => d != null && d.FreeHours != chart.FreeHours); } }
    internal static string Hour(int h) { return h == 0 ? "midnight" : h == 12 ? "noon" : (h % 12).ToString(CultureInfo.InvariantCulture) + (h < 12 ? " am" : " pm"); }
    // Free hours: on or off, from when, until when.
    internal void SetFree(bool on, int from, int until) {
        freeOn = on; freeFrom = from; freeUntil = until;
        chart.FreeHours = on ? DataRecord.HoursKey(from, until) : "";
        Arrange();
        if (followScreen && IsHandleCreated && !AppDialog.Quiet) {   // the extra line must not push the window off the screen
            Rectangle area = Screen.FromControl(this).WorkingArea;
            FitTo(area.Height - S(16));
            if (Bottom > area.Bottom) Top = Math.Max(area.Top, area.Bottom - Height);
        }
        UpdateState();
    }
    void PickFree(bool on, int from, int until) {
        SetFree(on, from, until);
        if (FreeChanged != null) FreeChanged(on, from, until);
        if (on) { if (reading) readAgain = true; Read(); }   // also before the first day is there: it may come without them
    }
    // An empty menu in the app's look, and the way to give a list inside it the same look.
    ContextMenuStrip NewMenu(out Action<ToolStripDropDown> dresser) {
        ContextMenuStrip built = new ContextMenuStrip();
        FluentMenuRenderer look = new FluentMenuRenderer();
        look.Dark = !light; look.Scale = scale;
        Font words = Fluent.Text(14 * scale, FontStyle.Regular);   // its own: the window may rebuild its fonts while the menu closes
        Action<ToolStripDropDown> dress = delegate(ToolStripDropDown drop) {
            drop.Renderer = look; drop.Font = words; drop.DropShadowEnabled = false;
            drop.ImageScalingSize = new Size(S(16), S(16)); drop.Padding = new Padding(0, S(4), 0, S(4));
            drop.Opened += delegate { Fluent.Round(drop.Handle, Fluent.Line(!light)); };
        };
        dress(built);
        built.Disposed += delegate { words.Dispose(); };
        dresser = dress;
        return built;
    }
    static string InMenu(string name) { return (name.Length > 44 ? name.Substring(0, 43).TrimEnd() + "…" : name).Replace("&", "&&"); }
    // Which apps not to count: the ones left out on top, with a tick, then the week's twelve biggest and those in the lists now.
    internal ContextMenuStrip LeaveMenu() {
        Action<ToolStripDropDown> dress;
        ContextMenuStrip built = NewMenu(out dress);
        List<string> listed = Day == null ? new List<string>() : Day.MostDown.Concat(Day.MostUp).Select(a => a.Name).ToList();
        List<string> others = whole.Where(d => d != null).SelectMany(d => d.Apps).GroupBy(a => a.Name).OrderByDescending(g => g.Sum(a => a.Down + a.Up)).Select(g => g.Key).Where(name => !leftOut.Contains(name)).Where((name, place) => place < 12 || listed.Contains(name)).ToList();
        ToolStripMenuItem head = new ToolStripMenuItem(leftOut.Count + others.Count == 0 ? "No apps to show yet" : "Don't count:");
        head.Enabled = false;
        built.Items.Add(head);
        foreach (string app in leftOut.Concat(others)) {
            string name = app; bool on = leftOut.Contains(app);
            ToolStripMenuItem one = new ToolStripMenuItem(InMenu(name));
            one.Checked = on; one.Click += delegate { LeaveOut(name, !on); };
            built.Items.Add(one);
        }
        foreach (ToolStripMenuItem item in built.Items.OfType<ToolStripMenuItem>()) Meter.SizeRow(item, scale);
        return built;
    }
    // The same for one app, from a right-click on its row.
    internal ContextMenuStrip AppMenu(string name) {
        Action<ToolStripDropDown> dress;
        ContextMenuStrip built = NewMenu(out dress);
        ToolStripMenuItem one = new ToolStripMenuItem("Leave out " + InMenu(name));
        one.Click += delegate { LeaveOut(name, true); };
        built.Items.Add(one); Meter.SizeRow(one, scale);
        return built;
    }
    int ListWidth { get { return (Width - S(24) * 2 - S(32)) / 2; } }
    int RowsTop { get { return listTop + S(22) + S(6); } }
    // The app whose row is at this point of the window; null = none there.
    internal string RowAt(Point at) {
        DayUse day = Day;
        int row = at.Y - RowsTop, second = Width - S(24) - ListWidth;
        if (day == null || row < 0) return null;
        bool upload = at.X >= second;
        if (upload ? at.X >= Width - S(24) : at.X < S(24) || at.X >= S(24) + ListWidth) return null;
        List<AppUse> apps = upload ? day.MostUp : day.MostDown;
        return row / S(30) < apps.Count ? apps[row / S(30)].Name : null;
    }
    internal ContextMenuStrip HoursMenu() {
        Action<ToolStripDropDown> dress;
        ContextMenuStrip built = NewMenu(out dress);
        ToolStripMenuItem show = new ToolStripMenuItem("Show free hours in a paler colour");
        show.Checked = freeOn; show.Click += delegate { PickFree(!freeOn, freeFrom, freeUntil); };
        built.Items.Add(show);
        built.Items.Add(new ToolStripSeparator());
        foreach (bool start in new[] { true, false }) {
            bool first = start;
            ToolStripMenuItem list = new ToolStripMenuItem((first ? "Free from: " : "Free until: ") + Hour(first ? freeFrom : freeUntil));
            dress(list.DropDown);
            for (int h = 0; h < 24; h++) {
                int picked = h;
                ToolStripMenuItem one = new ToolStripMenuItem(Hour(h));
                one.Tag = Meter.PickOne; one.Checked = h == (first ? freeFrom : freeUntil); one.Enabled = h != (first ? freeUntil : freeFrom);
                one.Click += delegate { PickFree(true, first ? picked : freeFrom, first ? freeUntil : picked); };
                list.DropDownItems.Add(one);
                Meter.SizeRow(one, S(24));   // closer together than other menus, so that a whole day fits on the screen
            }
            built.Items.Add(list);
        }
        foreach (ToolStripMenuItem item in built.Items.OfType<ToolStripMenuItem>()) Meter.SizeRow(item, scale);
        return built;
    }
    void Open(ContextMenuStrip menu, Control from, Point at) {
        if (openMenu != null) openMenu.Dispose();
        openMenu = menu;
        if (AppDialog.Quiet || Behind) return;   // a test never puts a menu over someone's windows
        menu.Closed += delegate { CloseIfLeft(); };   // a click elsewhere while the menu was open
        menu.Show(from, at);
    }
    internal ContextMenuStrip OpenMenu { get { return openMenu; } }   // self-test
    // A click anywhere else closes the window (Ali, 2026-12-22), like the clock's or the volume's panel. A click on another
    // window, the desktop or the taskbar takes the keyboard away from this one, which is what is noticed here; the meter
    // never takes the keyboard, so it closes the window itself (Meter.Clicked and its menu). The window's own menus are part of it.
    internal static Func<IntPtr> Front = Native.GetForegroundWindow;   // a test says which window is in front
    internal bool IsLeftFor(IntPtr front) {
        if (front == Handle) return false;
        ToolStripDropDown drop = Control.FromHandle(front) as ToolStripDropDown;
        while (drop != null && drop != openMenu) drop = drop.OwnerItem == null ? null : drop.OwnerItem.Owner as ToolStripDropDown;
        return drop == null;
    }
    // Asked a moment later: while Windows is still changing over, no window or the wrong one is in front.
    void CloseIfLeft() {
        if (Behind || !IsHandleCreated) return;
        try { BeginInvoke(new Action(delegate { if (!IsDisposed && !Disposing && IsLeftFor(Front())) Close(); })); } catch (InvalidOperationException) { }   // closing already
    }
    protected override void OnDeactivate(EventArgs e) { base.OnDeactivate(e); CloseIfLeft(); }
    internal void LoseKeyboard() { OnDeactivate(EventArgs.Empty); }   // self-test: sending Windows' own message could really bring the window to the front
    DayUse Day { get { return chart.Days[chart.Selected]; } }
    string DayTitle { get { DateTime last = chart.Newest, day = last.AddDays(chart.Selected - DayChart.Columns + 1); return day == last ? "Today" : day.ToString("dddd d MMMM", CultureInfo.InvariantCulture); } }
    // When Windows was last asked for today's figures; "" = not yet. A refresh that failed leaves the old time with the old figures.
    internal string UpdatedText { get {
        DayUse now = whole[DayChart.Columns - 1];
        return now == null || now.ReadAt == DateTime.MinValue ? "" : "Last updated " + now.ReadAt.ToString("h:mm", CultureInfo.InvariantCulture) + (now.ReadAt.Hour < 12 ? " am" : " pm");
    } }
    string StateText { get { return Busy ? "reading Windows' record…" : "Windows' record of this day couldn't be read."; } }
    internal static string Amounts(DayUse day) { return Meter.DataAmount(day.Down) + " down, " + Meter.DataAmount(day.Up) + " up"; }
    // An answer that some connection is missing from is shown, but never as if it were the whole.
    internal static string Whole(DayUse day) { return Amounts(day) + (day.Partial ? " (may be incomplete)" : ""); }
    // The line about the free hours: what was moved in them on the chosen day.
    string FreeText(DayUse day) {
        string lead = "Free, " + Hour(freeFrom) + " to " + Hour(freeUntil) + ": ";
        if (day.FreeHours == chart.FreeHours) return lead + Meter.DataAmount(day.FreeDown) + " down, " + Meter.DataAmount(day.FreeUp) + " up";
        return lead + (Busy ? "reading…" : "couldn't be read");
    }
    static string Spoken(List<AppUse> apps, bool upload) { return apps.Count == 0 ? "nothing" : string.Join(", ", apps.Select(a => a.Name + " " + Meter.DataAmount(upload ? a.Up : a.Down)).ToArray()); }
    void UpdateState() {
        DayUse day = Day;
        again.Visible = CanRetry;
        chart.Finished = !Busy; chart.Invalidate();
        string words = DayTitle + ": " + (day == null ? StateText : Whole(day) + ". " + (chart.FreeHours.Length > 0 ? FreeText(day) + ". " : "") + "Downloaded most: " + Spoken(day.MostDown, false) + ". Uploaded most: " + Spoken(day.MostUp, true) + ".") + (leftOut.Count > 0 ? " Left out: " + string.Join(", ", leftOut.ToArray()) + "." : "") + (UpdatedText.Length > 0 ? " " + UpdatedText + "." : "");
        chart.AccessibleDescription = words;
        // A screen reader is told when another day is chosen, when a day turns out readable or not, and when the free hours
        // change; not each minute that today's figures grow. Asked for the value, it always gets the newest figures.
        DateTime newest = chart.Newest;
        string news = newest.AddDays(chart.Selected - DayChart.Columns + 1).Ticks + "|" + (day != null ? day.Partial ? "incomplete" : "there" : Busy ? "reading" : "missing") + "|" + chart.FreeHours + "|" + (chart.FreeHours.Length > 0 && day != null && day.FreeHours == chart.FreeHours) + "|" + string.Join("|", leftOut.ToArray());
        if (news != told && !(day == null && reading && readOnce)) { told = news; if (chart.IsHandleCreated) chart.Announce(); }
        Invalidate();
    }
    string told;
    internal string SpokenDay { get { return chart.AccessibleDescription; } }
    internal bool CanRetry { get { return !Busy && Day == null; } }
    protected override void Dispose(bool disposing) {
        if (disposing) { refresh.Dispose(); if (openMenu != null) openMenu.Dispose(); foreach (Font font in new[] { bodyFont, boldFont, headFont, smallFont, smallBold }) if (font != null) font.Dispose(); if (mark != null) mark.Dispose(); }
        base.Dispose(disposing);
    }
    // The dialogs' three text sizes: 16 px heading, 14 px body, 13 px for the quiet parts.
    void Rebuild() {
        Font[] old = { bodyFont, boldFont, headFont, smallFont, smallBold };
        bodyFont = Fluent.Text(14 * scale, FontStyle.Regular); boldFont = Fluent.Text(14 * scale, FontStyle.Bold); headFont = Fluent.Text(16 * scale, FontStyle.Bold);
        smallFont = Fluent.Text(13 * scale, FontStyle.Regular); smallBold = Fluent.Text(13 * scale, FontStyle.Bold);
        chart.NameFont = smallFont; chart.BoldFont = smallBold; chart.Zoom = scale;
        close.Font = bodyFont; again.Font = hours.Font = leave.Font = smallFont; close.Zoom = again.Zoom = hours.Zoom = leave.Zoom = scale;
        foreach (Font font in old) if (font != null) font.Dispose();
        Arrange();
    }
    // Everything except the chart's segments has a fixed height; on a low screen the segments give way, down to half. Where
    // that is not enough (a large scaling on a small screen) the whole window is drawn smaller, down to 100%.
    internal void FitTo(int available) {
        if (scale != screenScale) { scale = screenScale; Rebuild(); }
        int rest = ClientSize.Height - S(plotRoom);
        plotRoom = Math.Max(120, Math.Min(240, (int)((available - rest) / scale)));
        Arrange();
        while (ClientSize.Height > available && scale > 1f) { scale = Math.Max(1f, Math.Min(scale - 0.01f, scale * available / ClientSize.Height)); Rebuild(); }
    }
    void Arrange() {
        int pad = S(24), width = S(640), ring = DialogButton.Ring(scale), line = S(22);
        chart.Plot = plotRoom;
        chart.Bounds = new Rectangle(pad, S(84), width - pad * 2, chart.HeightNeeded);
        totalTop = chart.Bottom + S(25);
        listTop = totalTop + line + S(14) + (chart.FreeHours.Length > 0 ? line : 0);
        int bottom = listTop + line + S(6) + S(30) * 3 + S(18);
        again.Bounds = new Rectangle(pad - ring - S(4), totalTop + line + S(4), Wide(again.Text, smallFont) + ring * 2 + S(8), S(32));
        int link = Wide(hours.Text, smallFont) + ring * 2 + S(8);
        hours.Bounds = new Rectangle(width - pad + ring + S(4) - link, totalTop + (line - S(32)) / 2, link, S(32));
        close.Bounds = new Rectangle(width - pad - S(96) - ring, bottom - ring, S(96) + ring * 2, S(32) + ring * 2);
        leave.Size = new Size(Wide(leave.Text, smallFont) + ring * 2 + S(8), S(32));
        leave.Location = new Point(pad + Wide(NoteText, smallFont) + S(14) - ring - S(4), bottom);   // right after the note, as part of the same line
        ClientSize = new Size(width, bottom + S(32) + pad);
        Invalidate(true);
    }
    const TextFormatFlags One = TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix;
    // Measured on a drawing surface: without one the width comes out wider than the words, and right edges don't line up.
    internal static int Wide(string text, Font font) { using (Bitmap small = new Bitmap(1, 1)) using (Graphics g = Graphics.FromImage(small)) return TextRenderer.MeasureText(g, text, font, Size.Empty, One).Width; }
    protected override void OnPaint(PaintEventArgs e) {
        Graphics g = e.Graphics;
        bool dark = !light;
        int pad = S(24), line = S(22);
        Color ink = Fluent.Ink(dark), dim = Fluent.Dim(dark);
        TextFormatFlags left = One | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis;
        g.Clear(Fluent.Back(dark));
        if (mark == null || mark.Width != S(16)) { if (mark != null) mark.Dispose(); mark = AppIcon.Draw(S(16)); }
        g.DrawImageUnscaled(mark, pad, S(20));
        TextRenderer.DrawText(g, "TaskbarNet", smallFont, new Rectangle(pad + S(24), S(16), S(200), S(24)), dim, left);
        int updated = Wide(UpdatedText, smallFont);
        TextRenderer.DrawText(g, UpdatedText, smallFont, new Rectangle(Width - pad - updated, S(16), updated, S(24)), dim, One | TextFormatFlags.VerticalCenter);
        TextRenderer.DrawText(g, Heading, headFont, new Rectangle(pad, S(52), S(320), line), ink, left);
        // Beside the heading: which half is which and, with free hours set, what their see-through colour means.
        int x = Width - pad;
        if (chart.FreeHours.Length > 0) {
            int free = Wide(FreeLegend, smallFont);
            TextRenderer.DrawText(g, FreeLegend, smallFont, new Rectangle(x - free, S(52), free, line), dim, One | TextFormatFlags.VerticalCenter);
            x -= free + S(8) + S(16);
            g.SmoothingMode = SmoothingMode.AntiAlias; g.PixelOffsetMode = PixelOffsetMode.Half;
            using (SolidBrush tone = new SolidBrush(DayChart.Pale(dark, Fluent.Back(dark)))) using (GraphicsPath path = Fluent.Rounded(new RectangleF(x, S(52) + (line - S(5)) / 2, S(16), S(5)), 2 * scale)) g.FillPath(tone, path);
            g.SmoothingMode = SmoothingMode.None; g.PixelOffsetMode = PixelOffsetMode.Default;
            x -= S(20);
        }
        int halves = Wide(HalvesLegend, smallFont);
        TextRenderer.DrawText(g, HalvesLegend, smallFont, new Rectangle(x - halves, S(52), halves, line), dim, One | TextFormatFlags.VerticalCenter);
        using (Pen pen = new Pen(Fluent.Line(dark))) g.DrawLine(pen, pad, chart.Bottom + S(12), Width - pad, chart.Bottom + S(12));
        DayUse day = Day;
        string title = DayTitle + ":";
        int lead = Wide(title, boldFont) + S(6);
        TextRenderer.DrawText(g, title, boldFont, new Rectangle(pad, totalTop, lead, line), ink, One | TextFormatFlags.VerticalCenter);
        TextRenderer.DrawText(g, day == null ? StateText : Whole(day), bodyFont, new Rectangle(pad + lead, totalTop, hours.Left - S(4) - pad - lead, line), ink, left);
        if (day != null && chart.FreeHours.Length > 0) {
            string words = FreeText(day), head = words.Substring(0, words.IndexOf(':') + 1);
            int after = Wide(head, boldFont) + S(6);
            TextRenderer.DrawText(g, head, boldFont, new Rectangle(pad, totalTop + line, after, line), ink, One | TextFormatFlags.VerticalCenter);
            TextRenderer.DrawText(g, words.Substring(head.Length + 1), bodyFont, new Rectangle(pad + after, totalTop + line, Width - pad * 2 - after, line), ink, left);
        }
        if (day != null) {
            int column = ListWidth;
            DrawList(g, "Downloaded most", day.MostDown, false, day.Down, pad, column);
            DrawList(g, "Uploaded most", day.MostUp, true, day.Up, Width - pad - column, column);
        }
        TextRenderer.DrawText(g, NoteText, smallFont, new Rectangle(pad, close.Top, close.Left - pad, close.Height), dim, left);
    }
    const string HalvesLegend = "Downloads above the line, uploads below", FreeLegend = "Free hours";
    // Self-test: the legend leaves the heading free.
    internal bool LegendFits(bool withFree) {
        int wide = Wide(HalvesLegend, smallFont) + (withFree ? Wide(FreeLegend, smallFont) + S(44) : 0);
        return S(24) + Wide(Heading, headFont) + S(20) <= Width - S(24) - wide;
    }
    // Some traffic carries no app's name in Windows' record: then the total is not zero although no app can be listed.
    internal static string NoApps(bool upload, long whole) { return whole >= 1000 ? "Windows didn't name the app" : upload ? "Nothing uploaded" : "Nothing downloaded"; }
    // Three rows like the hover popup's: a bar behind the name for the app's share of the day, the amount at the right.
    // The bars end where the amounts begin, so a full bar never runs under a number.
    void DrawList(Graphics g, string title, List<AppUse> apps, bool upload, long whole, int at, int width) {
        bool dark = !light;
        int line = S(22), row = S(30), y = RowsTop, inset = S(8);
        TextFormatFlags left = One | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis;
        TextRenderer.DrawText(g, title, boldFont, new Rectangle(at, listTop, width, line), Fluent.Ink(dark), left);
        if (apps.Count == 0) { TextRenderer.DrawText(g, NoApps(upload, whole), bodyFont, new Rectangle(at, y, width, row), Fluent.Dim(dark), left); return; }
        int barRoom = width - inset * 2 - apps.Max(a => Wide(Meter.DataAmount(upload ? a.Up : a.Down), bodyFont));
        foreach (AppUse app in apps) {
            long bytes = upload ? app.Up : app.Down;
            int wide = (int)Math.Round(barRoom * Math.Min(1.0, bytes / (double)Math.Max(1, whole)));
            g.SmoothingMode = SmoothingMode.AntiAlias; g.PixelOffsetMode = PixelOffsetMode.Half;
            using (GraphicsPath bar = Fluent.Rounded(new RectangleF(at, y + S(2), Math.Max(wide, S(6)), row - S(4)), 3 * scale)) using (SolidBrush fill = new SolidBrush(Color.FromArgb(light ? 46 : 70, Fluent.Accent(dark)))) g.FillPath(fill, bar);
            g.SmoothingMode = SmoothingMode.None; g.PixelOffsetMode = PixelOffsetMode.Default;
            string amount = Meter.DataAmount(bytes);
            int room = Wide(amount, bodyFont);
            TextRenderer.DrawText(g, app.Name, bodyFont, new Rectangle(at + inset, y, width - inset * 2 - room - S(12), row), Fluent.Ink(dark), left);
            TextRenderer.DrawText(g, amount, bodyFont, new Rectangle(at + width - inset - room, y, room, row), Fluent.Ink(dark), One | TextFormatFlags.VerticalCenter);
            y += row;
        }
    }
    protected override bool ProcessCmdKey(ref Message msg, Keys key) {
        Keys plain = key & Keys.KeyCode;
        if ((plain == Keys.Tab || plain == Keys.Left || plain == Keys.Right || plain == Keys.Home || plain == Keys.End) && !keyboardUsed) { keyboardUsed = true; Invalidate(true); }
        if (key == Keys.Escape) { Close(); return true; }
        if (key == Keys.Enter) { if (ActiveControl == again && again.Visible) again.Press(); else if (ActiveControl == hours) hours.Press(); else if (ActiveControl == leave) leave.Press(); else Close(); return true; }
        return base.ProcessCmdKey(ref msg, key);
    }
    protected override void OnHandleCreated(EventArgs e) {
        base.OnHandleCreated(e);
        Fluent.Round(Handle, Fluent.Line(!light));
        if (!followScreen) return;
        float found = 0;
        try { found = Native.GetDpiForWindow(Handle) / 96f; } catch (Exception) { }
        if (found > 0 && Math.Abs(found - scale) > 0.01f) { scale = screenScale = found; Rebuild(); }
        if (AppDialog.Quiet) return;
        Rectangle area = Screen.FromPoint(Cursor.Position).WorkingArea;
        FitTo(area.Height - S(16));
        Location = new Point(area.Left + (area.Width - Width) / 2, area.Top + Math.Max(0, (area.Height - Height) / 2));
    }
    protected override void OnShown(EventArgs e) {
        base.OnShown(e);
        if (Behind) Native.SetWindowPos(Handle, new IntPtr(1), 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010);   // HWND_BOTTOM; no move, size or activation
        else if (!AppDialog.Quiet) chart.Select();
        if (Source != null) { Read(); refresh.Start(); }
    }
    protected override void WndProc(ref Message m) {
        if (m.Msg == 0x02E0 && followScreen) {   // WM_DPICHANGED: dragged to a screen with another scaling
            float next = (m.WParam.ToInt64() & 0xFFFF) / 96f;
            if (next > 0 && Math.Abs(next - screenScale) > 0.01f) { scale = screenScale = next; Rebuild(); FitTo(Screen.FromControl(this).WorkingArea.Height - S(16)); }
            if (m.LParam != IntPtr.Zero) { Native.Rect suggested = (Native.Rect)Marshal.PtrToStructure(m.LParam, typeof(Native.Rect)); Location = new Point(suggested.Left, suggested.Top); }
            return;
        }
        if (m.Msg == 0x00A5) {   // WM_NCRBUTTONUP: the painted parts count as the title bar (see below), so a right-click on a row arrives here
            long where = m.LParam.ToInt64();
            Point at = PointToClient(new Point((short)(where & 0xFFFF), (short)((where >> 16) & 0xFFFF)));
            string app = RowAt(at);
            if (app != null) Open(AppMenu(app), this, at);
            return;
        }
        base.WndProc(ref m);
        if (m.Msg == 0x0084 && m.Result == new IntPtr(1)) m.Result = new IntPtr(2);   // WM_NCHITTEST: empty parts drag the window
    }
    // A picture of the window without showing it (self-test and the picture helper).
    internal Bitmap Snapshot() {
        IntPtr handle = Handle; foreach (Control child in Controls) handle = child.Handle;
        Bitmap picture = new Bitmap(ClientSize.Width, ClientSize.Height, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        DrawToBitmap(picture, new Rectangle(Point.Empty, ClientSize));
        return picture;
    }
    // Made-up days for tests and pictures: never anyone's real apps.
    internal static DayUse[] Sample(DateTime newest) {
        string[] days = {
            "10.6|2.2|Steam 6.2,Google Chrome 2.8,Dropbox 1.1|Zoom 1.1,Google Chrome 0.56,Dropbox 0.34",
            "5.0|8.8|Google Chrome 2.6,Spotify 1.2,OneDrive 0.72|OneDrive 6.5,Dropbox 1.4,Zoom 0.61",
            "12.3|0.9|Windows services 7.4,Steam 3.1,Google Chrome 1.2|Google Chrome 0.42,OneDrive 0.26,Zoom 0.12",
            "7.7|2.6|Microsoft Edge 3.8,Google Chrome 2.1,Spotify 0.95|Dropbox 1.5,Zoom 0.62,OneDrive 0.3",
            "41.0|1.2|Steam 35.0,Windows services 3.6,Google Chrome 1.8|Zoom 0.64,OneDrive 0.31,Dropbox 0.14",
            "9.1|5.4|Google Chrome 4.7,OneDrive 2.3,Microsoft Edge 1.2|OneDrive 3.2,Zoom 1.4,Google Chrome 0.46",
            "14.2|3.0|Steam 9.2,Google Chrome 3.1,Spotify 0.87|Dropbox 1.8,OneDrive 0.72,Zoom 0.32",
            "6.8|2.1|Google Chrome 3.9,Steam 1.6,OneDrive 0.64|OneDrive 1.4,Google Chrome 0.31,Zoom 0.18" };
        Func<string, long> bytes = text => (long)Math.Round(double.Parse(text, CultureInfo.InvariantCulture) * 1e9);
        Func<string, bool, List<AppUse>> apps = (list, upload) => list.Split(',').Select(app => {
            int cut = app.LastIndexOf(' ');
            AppUse use = new AppUse(); use.Name = app.Substring(0, cut);
            if (upload) use.Up = bytes(app.Substring(cut + 1)); else use.Down = bytes(app.Substring(cut + 1));
            return use;
        }).ToList();
        // What of each day was moved between 11 pm and 7 am.
        double[] freeDown = { 3.1, 0.6, 2.2, 2.4, 33.0, 1.0, 8.2, 1.5 }, freeUp = { 0.4, 6.1, 0.1, 0.9, 0.3, 2.0, 1.1, 0.9 };
        return days.Select((text, i) => {
            string[] part = text.Split('|');
            DayUse day = new DayUse();
            day.Day = DataRecord.Key(newest.AddDays(i - days.Length + 1)); day.Down = bytes(part[0]); day.Up = bytes(part[1]);
            // Both lists as one, plus two small apps that move up when a bigger one is left out.
            foreach (AppUse use in apps(part[2] + ",Discord 0.06,Notion 0.04", false).Concat(apps(part[3] + ",Discord 0.03,Notion 0.02", true))) {
                AppUse app = day.Apps.FirstOrDefault(a => a.Name == use.Name);
                if (app == null) { app = use; day.Apps.Add(app); } else { app.Down += use.Down; app.Up += use.Up; }
            }
            foreach (AppUse app in day.Apps) { app.OfDown = app.Down; app.OfUp = app.Up; app.FreeDown = (long)(app.Down * freeDown[i] * 1e9 / day.Down); app.FreeUp = (long)(app.Up * freeUp[i] * 1e9 / day.Up); }
            day.Pick();
            if (i == days.Length - 1) day.ReadAt = newest.Date.AddHours(16).AddMinutes(32);
            DataRecord.SetFree(day, "23-7", (long)(freeDown[i] * 1e9), (long)(freeUp[i] * 1e9));
            return day;
        }).ToArray();
    }
}
public class Meter : Form {
    readonly Native.WinEventCallback shellEvent;
    readonly List<IntPtr> shellHooks = new List<IntPtr>();
    readonly System.Windows.Forms.Timer stackingTimer = new System.Windows.Forms.Timer();
    // Re-raise moments after a shell event, in milliseconds. Explorer usually restacks within the first
    // 100 ms; the later ones catch slow animations (Start, Search, task view).
    static readonly int[] RaiseSchedule = { 30, 60, 120, 250, 500, 1000 };
    int raiseStep;
    long raiseFrom;
    bool systemLightTaskbar;
    long themeCheckAt;
    // Set by Windows' setting-change, theme, DPI and display messages. A slow check every 30 s stays as a safety net.
    volatile bool themeDirty = true;
    // Dark text is used when chosen, or automatically when Windows reports a light taskbar.
    bool DarkText() { return settings.AutoTheme ? systemLightTaskbar : settings.Light; }
    void RefreshTheme(long now) {
        if (!themeDirty && now - themeCheckAt < Stopwatch.Frequency * 30) return;
        themeDirty = false; themeCheckAt = now; trayDirty = true;
        try {
            using (RegistryKey key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize")) {
                object value = key == null ? null : key.GetValue("SystemUsesLightTheme");
                systemLightTaskbar = value is int && (int)value != 0;
            }
        } catch (Exception) { }
    }
    readonly HardwareUsage hardware;
    int fanWidth, hardwareWidth, memoryWidth, diskWidth, valueWidthCache, arrowWidthCache;
    int neededValue, neededHardware, neededMemory, neededDisk, shrinkValue, shrinkHardware, shrinkMemory, shrinkDisk;
    // innerPx: label to its own number. colGapPx: between the three groups. Labels end on one line (labelHardware / labelMemory wide).
    int innerPx = 4, outerPx = 2, colGapPx = 12, labelHardware, labelMemory, labelDisk;
    // Widen immediately, but only narrow after the smaller size has lasted (~5 s), so the meter does not jitter.
    internal static int Settle(int needed, int current, ref int shrink) {
        if (needed > current || current == 0) { shrink = 0; return needed; }
        if (needed == current) { shrink = 0; return current; }
        if (++shrink >= 20) { shrink = 0; return needed; }
        return current;
    }
    string lastRenderKey, lastMeasureKey;
    readonly ProcessUsage usage;
    readonly NetworkTrace network;
    readonly bool isAdmin = IsAdmin();
    internal static bool IsAdmin() {
        try { using (WindowsIdentity identity = WindowsIdentity.GetCurrent()) return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator); }
        catch (Exception) { return false; }
    }
    // "Show which apps use the network…": asks once, then restarts as administrator. With the tick box on, the new copy
    // (which has the rights) also sets itself to start that way at every sign-in: one step where it used to take two.
    void AskForNetwork() {
        AskForNetwork(Say.NetworkAccess(Install.Installed, delegate { OpenPage(Updates.Page + "/releases/latest"); }));
    }
    internal void AskForNetwork(DialogText ask) {
        if (AppDialog.Show(ask, DarkText()) != 0) return;
        RestartElevated(ask.Rows.Any(r => r.Kind == DialogRow.Sort.Check && r.Checked) ? KeepAdminSwitch : "");
    }
    internal const string KeepAdminSwitch = "--keep-admin";
    // The restarted copy makes the sign-in task only when asked to, when it is the installed copy, and when it really has the rights.
    internal static bool MakeTaskOnStart(bool asked, bool installed, bool admin) { return asked && installed && admin; }
    internal static Func<ProcessStartInfo, Process> StartProcess = Process.Start;   // the self-test starts nothing
    internal const string StartupOffSwitch = "--startup-off";
    // This copy stays until the new one says that it takes over (see Main): with another account's password it can't, and
    // the meter would be gone.
    void RestartElevated(string then) {
        if (Later(delegate { RestartElevated(then); })) return;
        try {
            ProcessStartInfo info = new ProcessStartInfo(Application.ExecutablePath, ("--relaunch " + then).Trim());
            info.UseShellExecute = true; info.Verb = "runas"; info.WorkingDirectory = AppDomain.CurrentDomain.BaseDirectory;
            Process started = StartProcess(info);
            if (started != null) started.Dispose();
        } catch (System.ComponentModel.Win32Exception) { /* the administrator prompt was declined */ }
    }
    readonly HoverCard card = new HoverCard();
    readonly System.Windows.Forms.Timer hoverTimer = new System.Windows.Forms.Timer();
    static readonly string[] CellNames = { "Upload", "Download", "CPU", "GPU", "RAM", "VRAM", "Disk", "Disk", "Cooler Boost" };
    int hoverCell = -1, hoverGeneration;
    long hoverSince, lastQuery;
    bool cardShown, querying;
    // What was measured before the popup opened.
    bool measured;
    List<UsageRow> readyRows;
    string readyNote;
    static readonly int OwnPid = CurrentPid();
    static int CurrentPid() { using (Process p = Process.GetCurrentProcess()) return p.Id; }
    static readonly Media.Typeface MeterTypeface = new Media.Typeface(new Media.FontFamily("Segoe UI Variable Small"), Wpf.FontStyles.Normal, Wpf.FontWeights.Normal, Wpf.FontStretches.Normal);
    readonly string settingsPath = Program.SelfTest ? "" : SettingsPath;   // a self-test reads and writes nobody's settings
    // Where settings.xml is SAVED. A portable copy: beside the executable, or in the user's %APPDATA%\TaskbarNet when
    // its folder cannot be written. The installed copy: in %APPDATA%\TaskbarNet; but while it runs as administrator,
    // beside the executable in the install folder, because a program with full rights must not write into a folder
    // that other programs control (they could point that folder somewhere else). Settings are READ from whichever of
    // the two places was saved last (LoadSettings), so both ways of running show the same settings.
    internal const int SettingsFormat = 2;
    internal static readonly string RoamingSettings = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), Program.Id, "settings.xml");
    // The installed copy running as administrator keeps one file per person in the install folder (named by the
    // person's Windows account id), so two people on one PC never share or overwrite each other's settings.
    internal static string AdminSettingsName(string sid) { return "settings-" + sid + ".xml"; }
    internal static string MySid() { try { using (WindowsIdentity me = WindowsIdentity.GetCurrent()) return me.User.Value; } catch (Exception) { return "unknown"; } }
    internal static readonly string AdminSettings = Path.Combine(Install.Folder, AdminSettingsName(MySid()));
    // "" = this copy does not save at all (a portable copy running as administrator: its folder is one that other
    // programs control, and a program with full rights must not write there).
    internal static string SettingsFile(bool installed, bool admin, string folder, string roaming, bool folderWritable) {
        if (installed) return admin ? Path.Combine(folder, AdminSettingsName(MySid())) : roaming;
        if (admin) return "";
        return folderWritable ? Path.Combine(folder, "settings.xml") : roaming;
    }
    static readonly string BesideSettings = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "settings.xml");
    internal static readonly string SettingsPath = ChooseSettingsPath();
    static string ChooseSettingsPath() {
        string folder = AppDomain.CurrentDomain.BaseDirectory;
        bool writable = false, admin = IsAdmin();
        if (!Install.Installed && !admin) try {
            string probe = Path.Combine(folder, "settings.write-test");
            using (File.Create(probe, 1, FileOptions.DeleteOnClose)) { }
            writable = true;
        } catch (Exception) { }
        string chosen = SettingsFile(Install.Installed, admin, Install.Folder, RoamingSettings, writable);
        if (chosen.Length > 0) try { Directory.CreateDirectory(Path.GetDirectoryName(chosen)); } catch (Exception) { }
        return chosen;
    }
    // Every place this person's settings may be: where this copy saves, and the other way of running it. (The file that
    // administrator-run meters shared before 1.3.1 is turned into the installing person's own by --installed.)
    static IEnumerable<string> SettingsPlaces(string saved) {
        List<string> places = new List<string>();
        if (saved.Length > 0) places.Add(saved);
        foreach (string other in new[] { RoamingSettings, Install.Installed ? AdminSettings : BesideSettings })
            if (!places.Any(p => string.Equals(p, other, StringComparison.OrdinalIgnoreCase))) places.Add(other);
        return places;
    }
    static readonly XmlSerializer SettingsXml = new XmlSerializer(typeof(Settings));
    bool saveWarned;
    readonly string statusPath;
    readonly Sampler sampler;
    Settings settings;
    volatile Rate rateValue = new Rate();
    Rate rate { get { return primary != null ? primary.rateValue : rateValue; } set { rateValue = value; } }
    // The primary meter owns the tray icon, menu and sampling; meters on other monitors' taskbars share them.
    readonly Meter primary;
    readonly IntPtr ownTaskbar;
    readonly List<Meter> secondaries = new List<Meter>();
    long lastSync;
    // The primary taskbar's offset, or this extra monitor's own (keyed by its display name, such as DISPLAY2).
    int MyOffset {
        get {
            if (primary == null) return settings.Offset;
            MonitorOffset own = settings.MonitorOffsets.FirstOrDefault(m => m.Monitor == MonitorName());
            return own != null ? own.Offset : settings.SecondaryOffset;
        }
        set {
            if (primary == null) { settings.Offset = value; return; }
            string name = MonitorName();
            MonitorOffset own = settings.MonitorOffsets.FirstOrDefault(m => m.Monitor == name);
            if (own == null) { own = new MonitorOffset(); own.Monitor = name; settings.MonitorOffsets.Add(own); }
            own.Offset = value;
        }
    }
    string MonitorName() { try { return Screen.FromHandle(ownTaskbar).DeviceName; } catch (Exception) { return ""; } }
    void SyncSecondaries() {
        if (primary != null || Program.SelfTest) return;
        long now = Stopwatch.GetTimestamp();
        if (lastSync != 0 && now - lastSync < Stopwatch.Frequency * 3) return;
        lastSync = now;
        List<IntPtr> bars = new List<IntPtr>();
        if (settings.AllTaskbars) {
            IntPtr after = IntPtr.Zero;
            while ((after = Native.FindWindowEx(IntPtr.Zero, after, "Shell_SecondaryTrayWnd", null)) != IntPtr.Zero) bars.Add(after);
        }
        foreach (Meter other in secondaries.ToArray()) if (!bars.Contains(other.ownTaskbar)) other.Close();
        foreach (IntPtr bar in bars) {
            if (secondaries.Any(m => m.ownTaskbar == bar)) continue;
            Meter extra = new Meter(null, this, bar);
            secondaries.Add(extra);
            extra.Show();
        }
    }
    int sampling, refreshingAdapters;
    volatile NetworkInterface[] adapterCache = new NetworkInterface[0];
    readonly System.Windows.Forms.Timer menuWatch = new System.Windows.Forms.Timer();
    readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
    readonly System.Windows.Forms.Timer layoutTimer = new System.Windows.Forms.Timer();
    readonly TaskbarLayout layout = new TaskbarLayout();
    readonly Attachment attachment = new Attachment();
    internal static Func<IntPtr, IntPtr, bool> Attach = Native.Attach;   // a test makes it refuse
    static long Milliseconds { get { return (long)(Stopwatch.GetTimestamp() * 1000.0 / Stopwatch.Frequency); } }
    readonly NotifyIcon tray = new NotifyIcon();
    readonly ContextMenuStrip menu = new ContextMenuStrip();
    readonly FluentMenuRenderer fluent = new FluentMenuRenderer();
    Font meterFont;
    bool dragging;
    static bool menuOpen;
    Point dragStart;
    bool pressed, moved;   // left button down on the meter; and whether it has moved far enough to be a drag
    internal static bool DragStarted(Point from, Point to) { Size d = SystemInformation.DragSize; return Math.Abs(to.X - from.X) > d.Width / 2 || Math.Abs(to.Y - from.Y) > d.Height / 2; }
    int originalOffset, tick, anchorX;
    string placement = "";
    public Meter(string status) : this(status, null, IntPtr.Zero) { }
    Meter(string status, Meter owner, IntPtr secondaryTaskbar) {
        primary = owner; ownTaskbar = secondaryTaskbar;
        hardware = owner != null ? owner.hardware : new HardwareUsage();
        usage = owner != null ? owner.usage : new ProcessUsage();
        network = owner != null ? owner.network : new NetworkTrace();
        sampler = owner != null ? owner.sampler : new Sampler();
        shellEvent = OnShellEvent;
        stackingTimer.Tick += delegate {
            RaiseMeter();
            if (++raiseStep >= RaiseSchedule.Length) { stackingTimer.Stop(); return; }
            long elapsed = (Stopwatch.GetTimestamp() - raiseFrom) * 1000 / Stopwatch.Frequency;
            stackingTimer.Interval = (int)Math.Max(10, RaiseSchedule[raiseStep] - elapsed);
        };
        statusPath = status;
        settings = owner != null ? owner.settings : LoadSettings();
        if (owner == null && !Program.SelfTest) {
            // A changed version number means the app was just updated: What's new shows once. A new install is not an update.
            // A copy that saves nothing (portable, as administrator) could never remember having shown these: it shows neither.
            announce = NoteVersion(settings, settingsExisted) && settingsPath.Length > 0;
            if (settingsPath.Length > 0 && Tour.ShouldShow(settingsExisted, settings.TourSeen, announce)) tourAt = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 2;
            Updates.Changed += delegate { try { if (IsHandleCreated) BeginInvoke(new Action(UpdatesChanged)); } catch (Exception) { } };
            nextUpdateCheck = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 20;   // first check 20 s after start, so signing in is not slowed
        }
        Text = "TaskbarNet"; FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false; StartPosition = FormStartPosition.Manual;
        AutoScaleMode = AutoScaleMode.None;
        DoubleBuffered = true;
        BackColor = Color.Black; ForeColor = Color.White;
        if (owner == null) {
        if (isAdmin) Native.HearNewTaskbar();
        RefreshTheme(Stopwatch.GetTimestamp()); UpdateTrayIcon();
        tray.Text = "TaskbarNet — MB/s"; tray.Visible = !Program.TestQuiet && !Program.SelfTest;   // a test shows no tray icon
        tray.ContextMenuStrip = menu;
        tray.MouseMove += delegate { if (!menuOpen && Stopwatch.GetTimestamp() - trayToldAt >= Stopwatch.Frequency) TellTray(); };
        // A left click on the tray icon opens the menu too. NotifyIcon only does that for a right click, so ask it through its
        // own (private) method, which also lets the menu close when the user clicks elsewhere.
        tray.MouseUp += delegate(object sender, MouseEventArgs e) {
            if (e.Button != MouseButtons.Left) return;
            try { typeof(NotifyIcon).GetMethod("ShowContextMenu", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic).Invoke(tray, null); } catch (Exception) { }
        };
        }
        ContextMenuStrip = owner != null ? owner.menu : menu;
        if (owner == null) {
            menu.DropShadowEnabled = false;
            menu.Renderer = fluent;
            menu.Padding = new Padding(0, 4, 0, 4);
            menu.Opened += delegate { Fluent.Round(menu.Handle, Fluent.Line(fluent.Dark)); };
            menuWatch.Interval = 30;
            menuWatch.Tick += delegate { MenuWatchTick(); };
            // WinForms pre-cancels opening a menu that has no items yet, which made the first right-click
            // after start do nothing. The items are built here, so the menu may open.
            menu.Opening += delegate(object sender, System.ComponentModel.CancelEventArgs e) { CloseDataWindow(); menuOpen = true; menuScale = MenuScaleFor(menu.SourceControl as Meter); BuildMenu(); RefreshAdapters(); e.Cancel = false; };
            menu.Opened += delegate { menuWatch.Start(); TakeKeyboard(menu.SourceControl); };
            menu.Closing += delegate(object sender, ToolStripDropDownClosingEventArgs e) { GiveKeyboardBack(e.CloseReason); };
            menu.Closed += delegate { menuOpen = false; menuWatch.Stop(); };
            RefreshAdapters();
            if (isAdmin && !Program.SelfTest) ThreadPool.QueueUserWorkItem(delegate { try { NetworkTrace.StopLeftover(); } catch (Exception) { } });
        }
        // A left click on the upload or download number opens "Data used by apps", on any other number its page in Task Manager
        // (see Clicked); the menu is on the right click. Pressing and moving drags the meter (unless its position is locked);
        // it only counts as a drag once the pointer has moved as far as Windows' own drag distance.
        MouseDown += delegate(object sender, MouseEventArgs e) {
            if (e.Button != MouseButtons.Left) return;
            pressed = true; moved = false; dragStart = Cursor.Position; originalOffset = Left - anchorX;
            if (!settings.Locked) { dragging = true; Capture = true; }
        };
        MouseMove += delegate {
            if (dragging && !ButtonDown()) EndDrag();   // the button came up where the meter didn't hear of it
            if (dragging && !moved && DragStarted(dragStart, Cursor.Position)) { moved = true; Cursor = Cursors.SizeWE; PointAt(-1); }
            if (dragging && moved) { MyOffset = originalOffset + Cursor.Position.X - dragStart.X; Place(); FollowTour(); }
            else if (!dragging) PointAt(HitCell(Cursor.Position));
        };
        MouseUp += delegate(object sender, MouseEventArgs e) {
            if (e.Button != MouseButtons.Left) return;
            bool click = pressed && !moved;
            EndDrag();
            pressed = false; moved = false;
            if (click) Clicked(Cursor.Position);
        };
        MouseLeave += delegate { PointAt(-1); };
        timer.Interval = settings.Interval;
        if (primary == null) DataRecord.FreeHours = settings.FreeOn ? DataRecord.HoursKey(settings.FreeFrom, settings.FreeUntil) : "";
        timer.Tick += delegate { UpdateMeter(); };
        layoutTimer.Interval = 250;
        layoutTimer.Tick += delegate {
            Place();
            RestartDone();
            if (tourAt != 0 && Visible && Stopwatch.GetTimestamp() > tourAt) { tourAt = 0; StartTour(); }
            FollowTour();
        };
        layoutTimer.Start();
        hoverTimer.Interval = 60;
        hoverTimer.Tick += delegate { HoverTick(); };
        // Hover detection only runs while the pointer is over the meter.
        MouseMove += delegate { if (!hoverTimer.Enabled) hoverTimer.Start(); };
        MouseLeave += delegate { HoverTick(); };
        if (owner == null && !Program.SelfTest) {
            Thread ready = new Thread(delegate() { try { Thread.Sleep(5000); if (settings.HoverDetails) ProcessUsage.WarmUp(); } catch (Exception) { } });   // then the first popup takes its time, as before
            ready.IsBackground = true; ready.Priority = ThreadPriority.BelowNormal; ready.Start();
        }
        if (owner == null && !Program.SelfTest) ThreadPool.QueueUserWorkItem(delegate {
            PrivateFile.KeepAll();
            try { if (isAdmin && !Program.StartupOffAsked) MoveOldTask(); } catch (Exception) { }   // not while "Off" is taking the same task away
            for (int attempt = 0; attempt < 4 && !LookAtStartup(); attempt++) Thread.Sleep(15000);   // right after sign-in Windows may not answer yet
        });
        if (owner == null) Program.TestLog("start: installed=" + Install.Installed + " admin=" + isAdmin + " selfUpdating=" + Updates.SelfUpdating + " settings=" + settingsPath + " existed=" + settingsExisted + " interval=" + settings.Interval + " from=" + Install.Folder);
        Shown += delegate {
            // Restarted from "Show which apps use the network…" with the tick box on: start this way at every sign-in.
            if (primary == null && MakeTaskOnStart(Program.KeepAdminAsked, Install.Installed, isAdmin)) BeginInvoke(new Action(delegate { SetStartup("admin"); }));
            if (primary == null && Program.StartupOffAsked && isAdmin) BeginInvoke(new Action(delegate { SetStartup("off"); }));
            string missed = primary == null && !Program.SelfTest ? UpdateMissed(settings) : "";
            if (missed.Length > 0) { SaveSettings(); BeginInvoke(new Action(delegate { AppDialog.Show(Say.UpdateFailed(missed), DarkText()); })); }
            if (announce) { announce = false; SaveSettings(); BeginInvoke(new Action(delegate { AppDialog.Show(MyNews(settings.NewsFrom), DarkText()); })); }
        };
        Shown += delegate {
            if (primary == null) { UpdateMeter(); timer.Start(); } else Place();
            if (shellHooks.Count == 0) {
                shellHooks.Add(Native.SetWinEventHook(3, 7, IntPtr.Zero, shellEvent, 0, 0, 2));
                shellHooks.Add(Native.SetWinEventHook(0x8002, 0x8004, IntPtr.Zero, shellEvent, 0, 0, 2));
            }
        };
        FormClosed += delegate {
            foreach (IntPtr hook in shellHooks) if (hook != IntPtr.Zero) Native.UnhookWinEvent(hook);
            stackingTimer.Stop(); stackingTimer.Dispose();
            FreeSurface();
        };
        FormClosed += delegate {
            timer.Stop(); timer.Dispose(); layoutTimer.Stop(); layoutTimer.Dispose();
            hoverTimer.Stop(); hoverTimer.Dispose(); card.Dispose();
            if (tour != null && !tour.IsDisposed) tour.Close();
            if (dataWindow != null && !dataWindow.IsDisposed) dataWindow.Close();
            if (meterFont != null) meterFont.Dispose();
            if (menuFont != null) menuFont.Dispose();
            if (primary == null) {
                foreach (Meter other in secondaries.ToArray()) other.Close();
                menuWatch.Stop(); menuWatch.Dispose();
                tray.Visible = false; if (tray.Icon != null) tray.Icon.Dispose(); tray.Dispose();
                try { network.Close(); } catch (Exception) { }
                menu.Dispose();
                closing = true;
                if (!Program.SelfTest) SaveNow();   // keeps today's data total
            } else { menuWatch.Dispose(); tray.Dispose(); menu.Dispose(); primary.secondaries.Remove(this); }
        };
    }
    internal Func<bool> ButtonDown = delegate { return (MouseButtons & MouseButtons.Left) != 0; };   // a test has no mouse
    // The drag is over, however it ended: the meter stays where it is, and that place is saved.
    void EndDrag() {
        if (!dragging) return;
        dragging = false; Capture = false; Cursor = Cursors.Default;
        if (moved) { MyOffset = Left - anchorX; SaveSettings(); }
    }
    internal bool Dragging { get { return dragging; } }
    internal void Grab() { OnMouseDown(new MouseEventArgs(MouseButtons.Left, 1, 1, 1, 0)); }   // self-test
    internal void LoseMouse() { OnMouseCaptureChanged(EventArgs.Empty); }                        // self-test
    internal bool Pressed { get { return pressed; } }                                            // self-test
    // Windows takes the mouse away without a button-up when something else grabs it (a permission question, the lock screen).
    protected override void OnMouseCaptureChanged(EventArgs e) { base.OnMouseCaptureChanged(e); EndDrag(); pressed = false; }
    // Tray icon: the app's LED-meter mark in one colour, white on a dark taskbar and near-black on a light one,
    // drawn at the taskbar's DPI.
    internal static Icon MakeTrayIcon(int size, bool lightTaskbar) {
        using (Bitmap bitmap = AppIcon.DrawMark(size, lightTaskbar ? Color.FromArgb(28, 28, 30) : Color.White)) return AppIcon.ToIcon(bitmap);
    }
    int trayIconSize;
    bool trayIconLight;
    bool trayDirty = true;
    // Redraws the tray icon when the taskbar theme or display scaling changes.
    void UpdateTrayIcon() {
        if (primary != null || !trayDirty) return;
        trayDirty = false;
        IntPtr bar = Native.FindWindow("Shell_TrayWnd", null);
        uint dpi = 96;
        try { if (bar != IntPtr.Zero) dpi = Native.GetDpiForWindow(bar); } catch (Exception) { }
        if (dpi == 0) dpi = 96;
        int size = Math.Max(16, (int)Math.Round(16 * dpi / 96.0));
        if (tray.Icon != null && size == trayIconSize && systemLightTaskbar == trayIconLight) return;
        Icon old = tray.Icon;
        tray.Icon = MakeTrayIcon(size, systemLightTaskbar);
        trayIconSize = size; trayIconLight = systemLightTaskbar;
        if (old != null) old.Dispose();
    }
    readonly int startedAt = Environment.TickCount | 1;   // never 0, which reads as "not set"; the same for every window it makes
    protected override void OnHandleCreated(EventArgs e) {
        base.OnHandleCreated(e);
        if (primary != null) return;
        Native.SetProp(Handle, Native.MeterProperty, new IntPtr(1));
        Native.SetProp(Handle, Native.StartedProperty, new IntPtr(startedAt));
        // Lets a non-elevated "--exit" (for example from the build script) close a meter running as administrator.
        try { if (Native.ExitMessage != 0) Native.ChangeWindowMessageFilterEx(Handle, Native.ExitMessage, 1, IntPtr.Zero); } catch (Exception) { }
    }
    protected override void WndProc(ref Message m) {
        if (Native.ExitMessage != 0 && m.Msg == (int)Native.ExitMessage) { if (primary == null) BeginInvoke(new Action(Close)); return; }
        // WM_SETTINGCHANGE, WM_DISPLAYCHANGE, WM_DPICHANGED, WM_THEMECHANGED, WM_DWMCOLORIZATIONCOLORCHANGED
        if (m.Msg == 0x001A || m.Msg == 0x007E || m.Msg == 0x02E0 || m.Msg == 0x031A || m.Msg == 0x0320) themeDirty = true;
        base.WndProc(ref m);
    }
    protected override bool ShowWithoutActivation { get { return true; } }
    // 0x8 = always on top, set as a window style and not through Form.TopMost (see HoverCard: TopMost takes the keyboard).
    // A quiet live test (test builds only) adds 0x20: the mouse passes through the unseen test meter to whatever is under it.
    protected override CreateParams CreateParams { get { CreateParams c = base.CreateParams; c.ExStyle |= 0x08000000 | 0x80 | 0x00080000 | 0x8 | (Program.TestQuiet || Program.SelfTest ? 0x20 : 0); return c; } }
    bool settingsExisted;
    Settings LoadSettings() {
        bool found;
        Settings loaded = ReadSettings(Program.SelfTest ? new string[0] : SettingsPlaces(settingsPath), settingsPath, out found);
        settingsExisted = found;
        return loaded;
    }
    // Reads the newest readable settings file. A damaged file never wins over a good older one; a damaged file in the
    // place this copy saves to is kept as settings.bad.xml instead of being overwritten by the next save.
    internal static Settings ReadSettings(IEnumerable<string> places, string saved, out bool found) {
        found = false;
        Settings loaded = null;
        List<string> newestFirst = new List<string>();
        foreach (string place in places) { try { if (File.Exists(place)) newestFirst.Add(place); } catch (Exception) { } }
        newestFirst = newestFirst.OrderByDescending(p => { try { return File.GetLastWriteTimeUtc(p); } catch (Exception) { return DateTime.MinValue; } }).ToList();
        foreach (string place in newestFirst) {
            try {
                using (Stream s = File.OpenRead(place)) loaded = (Settings)SettingsXml.Deserialize(s);
                if (loaded != null) { found = true; break; }
            } catch (Exception) {
                loaded = null;
                if (saved.Length > 0 && string.Equals(place, saved, StringComparison.OrdinalIgnoreCase))
                    try { File.Copy(place, Path.Combine(Path.GetDirectoryName(place), "settings.bad.xml"), true); } catch (Exception) { }
            }
        }
        if (loaded == null) loaded = new Settings();
        loaded.Version = SettingsFormat;
        if (loaded.MonitorOffsets == null) loaded.MonitorOffsets = new List<MonitorOffset>();
        if (loaded.Interval != 500 && loaded.Interval != 1000 && loaded.Interval != 2000) loaded.Interval = 1000;
        if (DataRecord.HoursKey(loaded.FreeFrom, loaded.FreeUntil).Length == 0) { loaded.FreeFrom = 23; loaded.FreeUntil = 7; }
        loaded.LeftOut = (loaded.LeftOut ?? new List<string>()).Where(name => !string.IsNullOrEmpty(name)).Distinct(StringComparer.Ordinal).ToList();
        loaded.Disks = DiskList.Tidy(loaded.Disks);
        if (!loaded.ShowNetwork && !loaded.ShowCpuGpu && !loaded.ShowMemory && !loaded.ShowPower && loaded.Disks.Count == 0) loaded.ShowNetwork = loaded.ShowCpuGpu = loaded.ShowMemory = true;
        return loaded;
    }
    bool closing;   // while closing, a failed save is not announced (the app is going away; a dialog would hold it open)
    readonly SettingsKeeper keeper = new SettingsKeeper();
    // The file is written away from the meter's own thread: forcing it onto a busy disk can take a second or more.
    void SaveSettings() {
        if (settingsPath.Length == 0) return;
        if (primary != null) { primary.SaveSettings(); return; }   // one file, one keeper
        keeper.Save(settingsPath, Packed(settings), delegate(Exception e) {
            // Say so once per run: repeating it after every drag would be worse than losing the position.
            try { BeginInvoke(new Action(delegate { if (!saveWarned && !closing) { saveWarned = true; AppDialog.Show(Say.SaveFailed(e.Message), DarkText()); } })); } catch (InvalidOperationException) { }
        });
    }
    void SaveNow() { if (settingsPath.Length > 0) try { keeper.SaveNow(settingsPath, Packed(settings)); } catch (Exception) { } }
    // The settings as they are at this moment, as the file will hold them.
    internal static byte[] Packed(Settings values) { lock (SettingsXml) using (MemoryStream s = new MemoryStream()) { SettingsXml.Serialize(s, values); return s.ToArray(); } }
    internal static void WriteSettings(string path, Settings values) { WriteFile(path, Packed(values)); }
    // Writes a complete new file and forces it onto the disk, then swaps it in, so neither a crash nor a power cut
    // mid-save leaves a damaged or empty settings file.
    internal static void WriteFile(string path, byte[] content) {
        string temp = path + ".tmp";
        lock (WriteGate) {
            try {
                using (FileStream s = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None)) { PrivateFile.Keep(temp); s.Write(content, 0, content.Length); s.Flush(true); }
                PrivateFile.Keep(path);
                if (File.Exists(path)) File.Replace(temp, path, null); else File.Move(temp, path);
            } catch (Exception) {
                try { File.Delete(temp); } catch (Exception) { }
                throw;
            }
        }
    }
    static readonly object WriteGate = new object();
    // Windows' own Startup lists (Task Manager, Settings) don't remove an entry that is switched off there: they write that
    // down in another key. The first byte is odd when it is off.
    internal const string ApprovedPath = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
    internal static bool EntryOn(object entry, byte[] approved) { return entry != null && (approved == null || approved.Length == 0 || (approved[0] & 1) == 0); }
    bool StartupEnabled() {
        using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RunPath)) using (RegistryKey said = Registry.CurrentUser.OpenSubKey(ApprovedPath))
            return EntryOn(k == null ? null : k.GetValue(Program.Id), said == null ? null : said.GetValue(Program.Id) as byte[]);
    }
    volatile bool startupTask;   // an elevated "run at logon" scheduled task exists
    readonly object startupGate = new object();
    int startupChanges;          // counts the changes made here, so an answer from before one is never put over it
    // Asks Windows (not on the meter's thread). False: it could not say, and what was known stays.
    bool LookAtStartup() {
        int before;
        lock (startupGate) before = startupChanges;
        bool found;
        try { found = HasTask(); } catch (Exception) { return false; }
        lock (startupGate) if (before == startupChanges) { startupTask = found; startupKnown = true; }
        return true;
    }
    volatile bool startupKnown;  // Windows has said whether there is one
    void StartupIs(bool task) { lock (startupGate) { startupChanges++; startupTask = task; startupKnown = true; } }
    internal const string RunPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    // Windows' own schtasks.exe by its full path (never one found in the current folder), with a 15-second limit that
    // really applies: both outputs are read in the background while the limit runs.
    internal static int RunSchtasks(string arguments, out string output) { return RunTool(Path.Combine(Environment.SystemDirectory, "schtasks.exe"), arguments, 15000, out output); }
    internal static int RunTool(string program, string arguments, int limit, out string output) {
        ProcessStartInfo info = new ProcessStartInfo(program, arguments);
        info.UseShellExecute = false; info.CreateNoWindow = true; info.RedirectStandardOutput = true; info.RedirectStandardError = true;
        info.WorkingDirectory = Environment.SystemDirectory;
        using (Process process = Process.Start(info)) {
            System.Threading.Tasks.Task<string> said = process.StandardOutput.ReadToEndAsync(), complained = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(limit)) { try { process.Kill(); } catch (Exception) { } output = "Windows' Task Scheduler didn't answer in time."; return -1; }
            process.WaitForExit();
            output = said.Result + complained.Result;
            return process.ExitCode;
        }
    }
    // ---- The sign-in task ----
    // One task per person ("TaskbarNet (name)"), so on a PC with two people neither replaces nor removes the other's.
    // Until 1.3.0 there was one task for the whole PC, named just "TaskbarNet" (OldTaskName); it is moved to the
    // person's own name the next time the installed copy runs as administrator for them, or at the next install.
    internal static string TaskNameFor(string user) {
        string clean = new string((user ?? "").Where(c => c >= ' ' && "\\/:*?\"<>|".IndexOf(c) < 0).ToArray()).Trim();
        return Program.Id + " (" + (clean.Length > 0 ? clean : "user") + ")";
    }
    internal static readonly string TaskName = TaskNameFor(Environment.UserName);
    internal const string OldTaskName = Program.Id;
    // Windows' description of a task; "" when there is none. When Windows can't say, that is an error and never "none".
    // Asked through Task Scheduler's own interface: schtasks.exe gives the same answer for both.
    internal static Func<string, string> ReadTask = TaskFromWindows;   // the self-test puts its own answers here
    internal static string TaskXml(string name) { return ReadTask(name); }
    static object Ask(object of, string what, BindingFlags kind, params object[] with) { return of.GetType().InvokeMember(what, kind, null, of, with, CultureInfo.InvariantCulture); }
    // Windows' answer has 20 seconds: the installer and the uninstaller wait for this.
    static T WithTasks<T>(Func<object, T> use) {
        System.Threading.Tasks.Task<T> asked = System.Threading.Tasks.Task.Factory.StartNew(delegate { return AskTasks(use); }, CancellationToken.None, System.Threading.Tasks.TaskCreationOptions.LongRunning, System.Threading.Tasks.TaskScheduler.Default);
        try { if (!asked.Wait(20000)) { asked.ContinueWith(late => { object seen = late.Exception; }, System.Threading.Tasks.TaskContinuationOptions.OnlyOnFaulted); throw new TimeoutException("no answer in 20 seconds"); } }
        catch (AggregateException e) { throw new IOException(e.InnerException.Message, e.InnerException); }
        return asked.Result;
    }
    static T AskTasks<T>(Func<object, T> use) {
        object service = null, root = null;
        try {
            service = Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("0f87369f-a4e5-4cfc-bd3e-73e6154572dd"), true));   // TaskScheduler
            Ask(service, "Connect", BindingFlags.InvokeMethod, Type.Missing, Type.Missing, Type.Missing, Type.Missing);
            root = Ask(service, "GetFolder", BindingFlags.InvokeMethod, "\\");
            return use(root);
        } finally { foreach (object part in new[] { root, service }) if (part != null) Marshal.ReleaseComObject(part); }
    }
    static string TaskFromWindows(string name) {
        try {
            return WithTasks(delegate(object root) {
                object task;
                try { task = Ask(root, "GetTask", BindingFlags.InvokeMethod, name); }
                catch (TargetInvocationException e) { if (NoSuchTask(e.InnerException)) return ""; throw; }
                try { return Convert.ToString(Ask(task, "Xml", BindingFlags.GetProperty)); } finally { Marshal.ReleaseComObject(task); }
            });
        } catch (Exception e) { throw new IOException("Windows' Task Scheduler didn't answer. " + (e.InnerException ?? e).Message, e); }
    }
    internal static bool NoSuchTask(Exception e) { return e is FileNotFoundException || e is DirectoryNotFoundException || (e != null && (uint)Marshal.GetHRForException(e) == 0x80070002); }
    // The names of all tasks in Windows' main list.
    static List<string> TaskNames() {
        return WithTasks(delegate(object root) {
            List<string> names = new List<string>();
            object all = Ask(root, "GetTasks", BindingFlags.InvokeMethod, 1);   // 1 = hidden ones too
            try {
                int count = Convert.ToInt32(Ask(all, "Count", BindingFlags.GetProperty));
                for (int i = 1; i <= count; i++) { object task = Ask(all, "Item", BindingFlags.GetProperty, i); try { names.Add(Convert.ToString(Ask(task, "Name", BindingFlags.GetProperty))); } finally { Marshal.ReleaseComObject(task); } }
            } finally { Marshal.ReleaseComObject(all); }
            return names;
        });
    }
    // The account a task runs as, from its description.
    internal static string TaskUser(string xml) {
        xml = xml ?? "";
        int principal = xml.IndexOf("<Principal", StringComparison.Ordinal);
        int start = xml.IndexOf("<UserId>", principal < 0 ? 0 : principal, StringComparison.Ordinal), end = start < 0 ? -1 : xml.IndexOf("</UserId>", start, StringComparison.Ordinal);
        return start >= 0 && end > start ? System.Net.WebUtility.HtmlDecode(xml.Substring(start + 8, end - start - 8)).Trim() : "";
    }
    internal static bool RunsElevated(string xml) { return (xml ?? "").IndexOf("<RunLevel>HighestAvailable</RunLevel>", StringComparison.Ordinal) >= 0; }
    // A task's account is this person when it names their account id or their account name ("PC\name" or just "name").
    internal static bool SameAccount(string taskUser, string myName, string mySid) {
        taskUser = (taskUser ?? "").Trim();
        if (taskUser.Length == 0) return false;
        if (string.Equals(taskUser, mySid, StringComparison.OrdinalIgnoreCase) || string.Equals(taskUser, myName, StringComparison.OrdinalIgnoreCase)) return true;
        string shortTask = taskUser.Substring(taskUser.LastIndexOf('\\') + 1), shortMine = (myName ?? "").Substring((myName ?? "").LastIndexOf('\\') + 1);
        return (taskUser.IndexOf('\\') < 0 || (myName ?? "").IndexOf('\\') < 0) && string.Equals(shortTask, shortMine, StringComparison.OrdinalIgnoreCase);
    }
    internal static bool IsMine(string xml) { string name; try { using (WindowsIdentity me = WindowsIdentity.GetCurrent()) name = me.Name; } catch (Exception) { name = ""; } return SameAccount(TaskUser(xml), name, MySid()); }
    // A task that is switched off (itself, or its start at sign-in), or whose program is gone, starts nothing.
    internal static bool SwitchedOn(string xml) {
        return new[] { "Settings", "Triggers" }.All(delegate(string part) {
            int from = (xml ?? "").IndexOf("<" + part + ">", StringComparison.Ordinal), to = from < 0 ? -1 : xml.IndexOf("</" + part + ">", from, StringComparison.Ordinal);
            return to < 0 || xml.IndexOf("<Enabled>false</Enabled>", from, to - from, StringComparison.Ordinal) < 0;
        });
    }
    internal static bool StartsAtSignIn(string xml) { return xml.Length > 0 && IsMine(xml) && RunsElevated(xml) && SwitchedOn(xml) && File.Exists(Install.TaskCommand(xml)); }
    // Does this person have a sign-in task: their own, or the old one made for them.
    internal static bool HasTask() { return StartsAtSignIn(TaskXml(TaskName)) || StartsAtSignIn(TaskXml(OldTaskName)); }
    // The task from before 1.3.1 that starts THIS copy for THIS person moves to their own name. Administrator only.
    internal static void MoveOldTask() {
        if (!Install.Installed || !IsAdmin()) return;
        string old = TaskXml(OldTaskName);
        if (old.Length == 0 || !IsMine(old) || !RunsElevated(old) || !SwitchedOn(old) || !string.Equals(Install.Clean(Install.TaskCommand(old)), Install.Clean(Application.ExecutablePath), StringComparison.OrdinalIgnoreCase)) return;
        string o;
        if (CreateElevatedTask() == null) RunSchtasks("/Delete /TN \"" + OldTaskName + "\" /F", out o);
    }
    // Removes this person's sign-in task (and the old one, when it was theirs). Null on success, otherwise the reason.
    internal static string DeleteTask() {
        string output, mine = TaskXml(TaskName);
        if (mine.Length > 0 && IsMine(mine) && RunSchtasks("/Delete /TN \"" + TaskName + "\" /F", out output) != 0) return output.Trim();
        string old = TaskXml(OldTaskName);
        if (old.Length > 0 && IsMine(old) && RunSchtasks("/Delete /TN \"" + OldTaskName + "\" /F", out output) != 0) return output.Trim();
        return null;
    }
    // Run by the uninstaller (see Install.Leave): every person's sign-in task that starts this copy is removed.
    internal static int RemoveAllTasks() {
        string o;
        int left = 0;
        foreach (string name in TaskNames()) {
            if (name != OldTaskName && !name.StartsWith(Program.Id + " (", StringComparison.Ordinal)) continue;
            try { if (Install.StartsCopy(Install.TaskCommand(TaskXml(name)), Install.Exe) && RunSchtasks("/Delete /TN \"" + name + "\" /F", out o) != 0) left = 1; } catch (Exception) { left = 1; }
        }
        return left;
    }
    void SetRunKey(bool on) {
        using (RegistryKey key = Registry.CurrentUser.CreateSubKey(RunPath)) {
            if (on) key.SetValue(Program.Id, "\"" + Application.ExecutablePath + "\"");
            else key.DeleteValue(Program.Id, false);
        }
        // Chosen here, so an "off" from Task Manager no longer counts.
        if (on) using (RegistryKey said = Registry.CurrentUser.OpenSubKey(ApprovedPath, true)) if (said != null) said.DeleteValue(Program.Id, false);
    }
    // Returns null on success, otherwise the reason. Needs administrator rights.
    internal static string CreateElevatedTask() {
        string user = WindowsIdentity.GetCurrent().Name, exe = Application.ExecutablePath, folder = AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\');
        string xml = "<?xml version=\"1.0\" encoding=\"UTF-16\"?>\r\n" +
            "<Task version=\"1.2\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\">\r\n" +
            "  <Triggers><LogonTrigger><Enabled>true</Enabled><UserId>" + System.Security.SecurityElement.Escape(user) + "</UserId></LogonTrigger></Triggers>\r\n" +
            "  <Principals><Principal id=\"Author\"><UserId>" + System.Security.SecurityElement.Escape(user) + "</UserId><LogonType>InteractiveToken</LogonType><RunLevel>HighestAvailable</RunLevel></Principal></Principals>\r\n" +
            "  <Settings><MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy><DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries><StopIfGoingOnBatteries>false</StopIfGoingOnBatteries><AllowHardTerminate>true</AllowHardTerminate><StartWhenAvailable>true</StartWhenAvailable><ExecutionTimeLimit>PT0S</ExecutionTimeLimit><Enabled>true</Enabled></Settings>\r\n" +
            "  <Actions Context=\"Author\"><Exec><Command>" + System.Security.SecurityElement.Escape(exe) + "</Command><WorkingDirectory>" + System.Security.SecurityElement.Escape(folder) + "</WorkingDirectory></Exec></Actions>\r\n</Task>";
        // Windows reads the task's description from a file. It is written into the install folder, where only
        // administrators can write (the task is only ever made by the installed copy, as administrator), and never
        // into the temp folder, where another program could swap it before Windows reads it.
        // Two accounts with the same name (PC\ali and WORK\ali) would share one task name: never replace the other's.
        string existing = TaskXml(TaskName);
        if (existing.Length > 0 && !IsMine(existing)) return "Another account on this PC already uses the name " + TaskName + ".";
        string file = Path.Combine(Install.Folder, Program.Id + "-task-" + MySid() + ".xml"), output;   // one per person: two can set it up at the same time
        File.WriteAllText(file, xml, System.Text.Encoding.Unicode);
        int code = RunSchtasks("/Create /TN \"" + TaskName + "\" /XML \"" + file + "\" /F", out output);
        try { File.Delete(file); } catch (Exception) { }
        return code == 0 ? null : output.Trim();
    }
    // The startup task runs the program with full rights at every sign-in, so it is only ever made for the installed copy,
    // whose folder Windows protects (see MakeTaskOnStart and StartupMode).
    // mode: "off"; "on" (the way this copy runs now: as administrator for the installed copy running with those rights,
    // otherwise as the user); or "admin" (as administrator at sign-in, asked for from "Show which apps use the network…").
    // Since 1.3.0 the menu offers only Off and On; the administrator start is set up in that one step.
    internal static string StartupMode(string asked, bool installed, bool admin) { return asked == "on" && installed && admin ? "admin" : asked; }
    volatile bool startupBusy;   // Task Scheduler is being asked; another choice waits until it answers
    // Runs slow work (Task Scheduler) off the meter's thread, then the rest back on it. work returns null or a reason.
    void OffThread(Func<string> work, Action<string> then) {
        startupBusy = true;
        ThreadPool.QueueUserWorkItem(delegate {
            string result;
            try { result = work(); } catch (Exception e) { result = e.Message; }
            try { BeginInvoke(new Action(delegate { startupBusy = false; then(result); })); } catch (Exception) { startupBusy = false; }
        });
    }
    void SetStartup(string asked) {
        if (startupBusy) return;
        // Nobody knows yet whether a sign-in task exists (just started, or Windows didn't answer): ask first, or "Off" would leave it.
        if (!startupKnown && !isAdmin) {
            OffThread(delegate { return LookAtStartup() ? null : ""; }, delegate(string unknown) {
                if (unknown != null) { AppDialog.Show(Say.StartupFailed(asked == "off", "Windows' Task Scheduler didn't answer. Try again in a minute."), DarkText()); return; }
                SetStartup(asked);
            });
            return;
        }
        lock (startupGate) startupChanges++;
        string mode = StartupMode(asked, Install.Installed, isAdmin);
        try {
            if (mode == "on" && startupTask) return;   // already starts at sign-in, as administrator
            if (mode == "admin") {
                if (!Install.Installed || !isAdmin) return;
                OffThread(CreateElevatedTask, delegate(string error) {
                    if (error != null) { AppDialog.Show(Say.StartupFailed(false, error), DarkText()); return; }
                    StartupIs(true);
                    try { SetRunKey(false); } catch (Exception) { }
                });
                return;
            }
            // As administrator "Off" always asks Windows for the task itself: right after a restart nobody has looked yet.
            if (startupTask || (isAdmin && mode == "off")) {
                if (!isAdmin) { if (AppDialog.Show(Say.StartupNeedsAdmin(), DarkText()) == 0) RestartElevated(StartupOffSwitch); return; }
                OffThread(DeleteTask, delegate(string error) {
                    if (error != null) { AppDialog.Show(Say.StartupLocked(error), DarkText()); return; }
                    StartupIs(false);
                    try { SetRunKey(mode == "on"); } catch (Exception e) { AppDialog.Show(Say.StartupFailed(mode == "off", e.Message), DarkText()); }
                });
                return;
            }
            SetRunKey(mode == "on");
        } catch (Exception e) { AppDialog.Show(Say.StartupFailed(mode == "off", e.Message), DarkText()); }
    }
    void RefreshAdapters() {
        if (Interlocked.CompareExchange(ref refreshingAdapters, 1, 0) != 0) return;
        ThreadPool.QueueUserWorkItem(delegate {
            try { adapterCache = Sampler.Interfaces().Where(n => n.NetworkInterfaceType != NetworkInterfaceType.Loopback).ToArray(); }
            catch (Exception) { }
            finally { Interlocked.Exchange(ref refreshingAdapters, 0); }
        });
    }
    // Menu size (audit finding 12): Windows 11's own menus, 14 px Segoe UI Variable Text in rows of 32 px, at the
    // scaling of the taskbar the menu was opened from (the popups already follow it), not of the main screen.
    float menuScale = 1f;
    Font menuFont;
    internal const int MenuRowPx = 32, MenuTextPx = 14;
    internal static int MenuRow(float scale) { return (int)Math.Round(MenuRowPx * scale); }
    float MenuScaleFor(Meter from) {
        IntPtr bar = from != null && from.primary != null ? from.ownTaskbar : Native.FindWindow("Shell_TrayWnd", null);
        float scale = 0;
        try { if (bar != IntPtr.Zero) scale = Native.GetDpiForWindow(bar) / 96f; } catch (Exception) { }
        return scale > 0 ? scale : 1f;
    }
    void DressMenu(ToolStripDropDown drop) {
        if (menuFont == null || Math.Abs(menuFont.Size - MenuTextPx * menuScale) > 0.01f) { if (menuFont != null) menuFont.Dispose(); menuFont = Fluent.Text(MenuTextPx * menuScale, FontStyle.Regular); }
        fluent.Scale = menuScale;
        drop.Font = menuFont;
        drop.ImageScalingSize = new Size((int)Math.Round(16 * menuScale), (int)Math.Round(16 * menuScale));
        drop.Padding = new Padding(0, (int)Math.Round(4 * menuScale), 0, (int)Math.Round(4 * menuScale));
    }
    // Pads each row to exactly MenuRow: WinForms works out a row's height from its text, so measure it bare first.
    internal static void SizeRow(ToolStripMenuItem item, float scale) { SizeRow(item, MenuRow(scale)); }
    internal static void SizeRow(ToolStripMenuItem item, int height) {
        item.Padding = Padding.Empty;
        int bare = item.GetPreferredSize(Size.Empty).Height, extra = Math.Max(0, height - bare);
        item.Padding = new Padding(0, extra / 2, 0, extra - extra / 2);
    }
    // Keyboard in the menu (audit finding 10). The meter never takes the keyboard, so a menu opened from it could not
    // hear the arrow keys, Enter or Escape. While the menu is open it holds the keyboard; when it closes, the keyboard
    // goes back to the window that had it, unless the user has clicked into another app in the meantime.
    IntPtr keyboardBefore;
    internal static Func<IntPtr, bool> Foreground = Native.SetForegroundWindow;   // a test records the calls instead
    internal void TakeKeyboard(Control openedFrom) {
        keyboardBefore = IntPtr.Zero;
        if (!(openedFrom is Meter)) return;   // the tray icon's menu: Windows already gives it the keyboard
        keyboardBefore = Native.GetForegroundWindow();
        if (!Program.TestQuiet) Foreground(menu.Handle);
    }
    void GiveKeyboardBack(ToolStripDropDownCloseReason reason) {
        IntPtr back = keyboardBefore;
        keyboardBefore = IntPtr.Zero;
        uint owner = 0;
        IntPtr now = Native.GetForegroundWindow();
        if (now != IntPtr.Zero) Native.GetWindowThreadProcessId(now, out owner);
        if (HandBack(reason, owner == (uint)OwnPid, back != IntPtr.Zero && Native.IsWindow(back))) Foreground(back);
    }
    // Self-test helpers: the menu built at a scaling, every row and its font checked; the text colour picked by hand.
    internal ContextMenuStrip RightClickMenu { get { return menu; } }
    internal bool MenuFits(float scale) {
        menuScale = scale; BuildMenu();
        if (Math.Abs(fluent.Scale - scale) > 0.001f) return false;
        Func<ToolStripItemCollection, bool> rows = null;
        rows = delegate(ToolStripItemCollection items) {
            foreach (ToolStripItem item in items) {
                ToolStripMenuItem entry = item as ToolStripMenuItem;
                if (entry == null) continue;
                if (entry.GetPreferredSize(Size.Empty).Height != (int)Math.Round(32 * scale) || Math.Abs(entry.Font.Size - 14 * scale) > 0.01f || entry.Font.Unit != GraphicsUnit.Pixel || !entry.Font.Name.StartsWith("Segoe UI", StringComparison.Ordinal)) return false;
                if (entry.DropDownItems.Count > 0 && (entry.DropDown.Font != menuFont || !rows(entry.DropDownItems))) return false;
            }
            return true;
        };
        return menu.Font == menuFont && rows(menu.Items);
    }
    internal void TextColour(bool dark) { settings.AutoTheme = false; settings.Light = dark; lastRenderKey = null; }
    // Give the keyboard back only if the menu still holds it: not when the user clicked into another app, and not when nothing had it.
    internal static bool HandBack(ToolStripDropDownCloseReason reason, bool menuHoldsKeyboard, bool hadOne) {
        return hadOne && menuHoldsKeyboard && reason != ToolStripDropDownCloseReason.AppFocusChange;
    }
    // The overlay never takes focus, so Windows does not close the menu on an outside click. Watch the mouse instead.
    static bool CursorInMenus(ToolStripDropDown drop, Point point) {
        if (drop.Visible && drop.Bounds.Contains(point)) return true;
        foreach (ToolStripItem item in drop.Items) {
            ToolStripMenuItem child = item as ToolStripMenuItem;
            if (child != null && child.DropDown.Visible && CursorInMenus(child.DropDown, point)) return true;
        }
        return false;
    }
    void MenuWatchTick() {
        if (!menu.Visible) { menuWatch.Stop(); return; }
        bool pressed = (Native.GetAsyncKeyState(0x01) & 0x8000) != 0 || (Native.GetAsyncKeyState(0x02) & 0x8000) != 0 || (Native.GetAsyncKeyState(0x04) & 0x8000) != 0;
        if (pressed && !CursorInMenus(menu, Cursor.Position)) menu.Close(ToolStripDropDownCloseReason.AppClicked);
    }
    void ChooseAdapter(string id) { settings.Adapter = id; sampler.Reset(); rate = new Rate(); SaveSettings(); Place(); }
    ToolStripMenuItem Toggle(string text, bool on, Action flip) {
        ToolStripMenuItem item = new ToolStripMenuItem(text); item.Checked = on;
        item.Click += delegate { flip(); Changed(); };
        return item;
    }
    void Changed() {
        SaveSettings(); lastSync = 0;
        foreach (Meter m in new[] { this }.Concat(secondaries)) { m.lastRenderKey = null; m.lastMeasureKey = null; m.hardwareWidth = m.diskWidth = 0; m.Place(); }
    }
    // Pick-one lists are marked with a dot, on/off switches with a tick, as Windows does.
    internal const string PickOne = "pick-one";
    ToolStripMenuItem Choice(string text, bool on, Action choose) { ToolStripMenuItem item = Toggle(text, on, choose); item.Tag = PickOne; return item; }
    void AddInterval(ToolStripMenuItem parent, string text, int milliseconds) {
        parent.DropDownItems.Add(Choice(text, settings.Interval == milliseconds, delegate { settings.Interval = milliseconds; timer.Interval = milliseconds; sampler.Reset(); }));
    }
    // "Restart Explorer": asks first, because folder windows can close and a file copy can stop. The work happens on its own
    // thread. Whatever would close the app meanwhile (Exit, an update, more rights) waits until Explorer is back.
    internal const string RestartMenuText = "Restart Explorer";
    internal static Func<bool> RestartShell = delegate { return ShellRestart.Run(new ShellSteps()); };   // the self-test restarts nothing
    volatile int restarting;   // 0 no, 1 under way, 2 it is back, 3 it isn't
    Action afterRestart;
    internal bool Restarting { get { return restarting != 0; } }
    internal void RestartExplorer() {
        if (Restarting || AppDialog.Show(Say.RestartExplorer(), DarkText()) != 0 || Restarting) return;
        restarting = 1;
        Thread work = new Thread(delegate() {
            bool back = false;
            try { back = RestartShell(); } catch (Exception e) { Program.Trouble("restart Explorer", e); }
            restarting = back ? 2 : 3;
        });
        work.Start();   // not a background thread: signing out aside, the app never ends without a taskbar
    }
    // Asked by the layout timer and not sent by the thread: the meter may get a new window meanwhile, and a message to the old one is lost.
    void RestartDone() {
        if (restarting < 2) return;
        bool back = restarting == 2;
        restarting = 0;
        if (!back) AppDialog.Show(Say.ExplorerFailed(), DarkText());
        Action next = afterRestart; afterRestart = null;
        if (next != null) next();
    }
    // True: Explorer is being restarted, and this is done right after.
    internal bool Later(Action what) { if (!Restarting) return false; afterRestart = what; return true; }
    protected override void OnFormClosing(FormClosingEventArgs e) {
        if (primary == null && e.CloseReason != CloseReason.WindowsShutDown && e.CloseReason != CloseReason.TaskManagerClosing && Later(Close)) { e.Cancel = true; return; }
        base.OnFormClosing(e);
    }
    void OpenFolder() {
        try { Process opened = Process.Start(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"), "\"" + AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\') + "\""); if (opened != null) opened.Dispose(); }
        catch (Exception) { }
    }
    // The PC's disks with a tick for each one on the meter. With two ticked the others wait until one is unticked.
    // Opening the list looks for the disks, and fills it again when they are known.
    internal ToolStripMenuItem DiskMenu() {
        ToolStripMenuItem list = new ToolStripMenuItem("Show disk activity");
        FillDisks(list);
        list.DropDownOpening += delegate { LookForDisks(list); };
        return list;
    }
    void LookForDisks(ToolStripMenuItem list) {
        DiskList.Refresh(delegate { BeginInvoke(new Action(delegate {
            if (list.IsDisposed || (string)list.Tag == DisksShown()) return;
            // Closed and opened again when there is something new, so that Windows' menu finds a place where all of it fits.
            bool open = list.DropDown.Visible;
            if (open) list.HideDropDown();
            FillDisks(list); DressMenu(list.DropDown);
            foreach (ToolStripMenuItem item in list.DropDownItems) SizeRow(item, menuScale);
            if (open) list.ShowDropDown();
        })); });
    }
    static string DisksShown() { return DiskList.Read + string.Join("|", DiskList.Known.Select(disk => disk.Name).ToArray()); }
    void FillDisks(ToolStripMenuItem list) {
        list.Tag = DisksShown();
        List<string> chosen = settings.Disks;
        DiskList.Entry[] known = DiskList.Known;
        List<DiskList.Entry> all = known.Concat(chosen.Where(key => !known.Any(disk => disk.Letters.Contains(key))).Select(delegate(string key) { DiskList.Entry gone = new DiskList.Entry(); gone.Key = key; gone.Letters = new[] { key }; gone.Name = DiskList.Read ? key + " (not connected)" : key; return gone; })).ToList();
        while (list.DropDownItems.Count > 0) { ToolStripItem old = list.DropDownItems[0]; list.DropDownItems.RemoveAt(0); old.Dispose(); }
        ToolStripMenuItem head = new ToolStripMenuItem(!DiskList.Read ? "Looking for disks…" : all.Count == 0 ? "No disks found" : "Choose up to two"); head.Enabled = false;
        list.DropDownItems.Add(head);
        list.Checked = chosen.Count > 0;
        bool only = ColumnCount() - (ColumnShown(4) ? 1 : 0) == 1 && chosen.Count > 0;
        foreach (DiskList.Entry one in all) {
            DiskList.Entry disk = one;
            ToolStripMenuItem item = Toggle(disk.Name.Replace("&", "&&"), disk.In(chosen), delegate { settings.Disks = DiskList.With(settings.Disks, disk); });
            // The last thing on the meter can't be switched off.
            item.Enabled = item.Checked ? !(only && DiskList.With(chosen, disk).Count == 0) : chosen.Count < DiskList.Most;
            list.DropDownItems.Add(item);
        }
    }
    internal const string CoolerMenuText = "Show the Cooler Boost button";
    internal void FillMenu() { BuildMenu(); }   // self-test
    void BuildMenu() {
        // Dispose removed items so rebuilding the adapter list does not leak handles.
        while (menu.Items.Count > 0) { ToolStripItem item = menu.Items[0]; menu.Items.RemoveAt(0); item.Dispose(); }
        fluent.Dark = !DarkText();
        DressMenu(menu);
        menu.ShowImageMargin = false;   // nothing in the main menu has a tick or a picture: no empty column on the left
        ToolStripMenuItem title = new ToolStripMenuItem("TaskbarNet " + Program.Version + "   ↑ " + Format(rate.Up) + "  ↓ " + Format(rate.Down) + " MB/s"); title.Enabled = false; menu.Items.Add(title);
        if (Updates.MenuLine().Length > 0) menu.Items.Add(Updates.MenuLine(), null, delegate { ShowAbout(); });
        if (HiddenReason(placement).Length > 0) { ToolStripMenuItem why = new ToolStripMenuItem(HiddenReason(placement)); why.Enabled = false; menu.Items.Add(why); }
        ToolStripMenuItem current = new ToolStripMenuItem(rate.Name + (isAdmin ? "  ·  administrator" : "")); current.Enabled = false; menu.Items.Add(current);
        menu.Items.Add(new ToolStripSeparator());

        ToolStripMenuItem adapters = new ToolStripMenuItem("Network connection");
        AddAdapter(adapters, "Automatic (recommended)", "auto");
        AddAdapter(adapters, "All connections added together", "physical");
        adapters.DropDownItems.Add(new ToolStripSeparator());
        foreach (NetworkInterface n in adapterCache.OrderBy(n => n.OperationalStatus == OperationalStatus.Up ? 0 : 1).ThenBy(n => n.Name))
            AddAdapter(adapters, n.Name + (n.OperationalStatus == OperationalStatus.Up ? "" : " (disconnected)"), n.Id);
        if (adapterCache.Length > 0 && Sampler.Existing(settings.Adapter, adapterCache.Select(n => n.Id)) != settings.Adapter) AddAdapter(adapters, AdapterGone, settings.Adapter);
        menu.Items.Add(adapters);

        ToolStripMenuItem display = new ToolStripMenuItem("Display");
        ToolStripMenuItem showNet = Toggle("Show upload and download", settings.ShowNetwork, delegate { settings.ShowNetwork = !settings.ShowNetwork; });
        ToolStripMenuItem showHw = Toggle("Show CPU and GPU", settings.ShowCpuGpu, delegate { settings.ShowCpuGpu = !settings.ShowCpuGpu; });
        ToolStripMenuItem showMem = Toggle("Show RAM and VRAM", settings.ShowMemory, delegate { settings.ShowMemory = !settings.ShowMemory; });
        ToolStripMenuItem showPower = Toggle("Show power use", settings.ShowPower, delegate { settings.ShowPower = !settings.ShowPower; });
        ToolStripMenuItem showDisks = DiskMenu();
        // The last thing on the meter can't be switched off.
        List<ToolStripMenuItem> ticked = new[] { showNet, showHw, showPower, showMem }.Where(one => one.Checked).ToList();
        if (ticked.Count <= 1 && settings.Disks.Count == 0) foreach (ToolStripMenuItem one in ticked) one.Enabled = false;
        display.DropDownItems.Add(showNet); display.DropDownItems.Add(showHw); display.DropDownItems.Add(showPower); display.DropDownItems.Add(showMem); display.DropDownItems.Add(showDisks);
        if (CoolerBoost.Supported) display.DropDownItems.Add(Toggle(CoolerMenuText, settings.ShowCoolerBoost, delegate { settings.ShowCoolerBoost = !settings.ShowCoolerBoost; }));
        display.DropDownItems.Add(new ToolStripSeparator());
        ToolStripMenuItem speed = new ToolStripMenuItem("Update speed");
        AddInterval(speed, "Fast (0.5 s)", 500); AddInterval(speed, "Normal (1 s)", 1000); AddInterval(speed, "Slow (2 s)", 2000);
        display.DropDownItems.Add(speed);
        ToolStripMenuItem colour = new ToolStripMenuItem("Text colour");
        colour.DropDownItems.Add(Choice("Follow Windows taskbar theme", settings.AutoTheme, delegate { settings.AutoTheme = true; }));
        colour.DropDownItems.Add(Choice("Light text (dark taskbar)", !settings.AutoTheme && !settings.Light, delegate { settings.AutoTheme = false; settings.Light = false; }));
        colour.DropDownItems.Add(Choice("Dark text (light taskbar)", !settings.AutoTheme && settings.Light, delegate { settings.AutoTheme = false; settings.Light = true; }));
        display.DropDownItems.Add(colour);
        display.DropDownItems.Add(Toggle("Colour high readings amber and red", settings.ColorAlerts, delegate { settings.ColorAlerts = !settings.ColorAlerts; }));
        display.DropDownItems.Add(Toggle("Show top 3 apps when I point at a number", settings.HoverDetails, delegate { settings.HoverDetails = !settings.HoverDetails; }));
        display.DropDownItems.Add(Toggle("Show on every screen's taskbar", settings.AllTaskbars, delegate { settings.AllTaskbars = !settings.AllTaskbars; }));
        display.DropDownItems.Add(new ToolStripSeparator());
        ToolStripMenuItem defaults = new ToolStripMenuItem("Restore display defaults");
        defaults.Click += delegate {
            Settings d = new Settings();
            settings.AutoTheme = d.AutoTheme; settings.Light = d.Light; settings.ColorAlerts = d.ColorAlerts; settings.HoverDetails = d.HoverDetails;
            settings.ShowNetwork = d.ShowNetwork; settings.ShowCpuGpu = d.ShowCpuGpu; settings.ShowMemory = d.ShowMemory; settings.ShowPower = d.ShowPower; settings.Disks = d.Disks; settings.ShowCoolerBoost = d.ShowCoolerBoost; settings.Interval = d.Interval; settings.AllTaskbars = d.AllTaskbars;
            timer.Interval = settings.Interval; Changed();
        };
        display.DropDownItems.Add(defaults);
        menu.Items.Add(display);

        ToolStripMenuItem position = new ToolStripMenuItem("Position");
        position.DropDownItems.Add(Toggle("Lock position", settings.Locked, delegate { settings.Locked = !settings.Locked; }));
        ToolStripMenuItem reset = new ToolStripMenuItem("Reset position");
        reset.Click += delegate { settings.Offset = 0; settings.SecondaryOffset = 0; settings.MonitorOffsets.Clear(); Changed(); };
        position.DropDownItems.Add(reset);
        menu.Items.Add(position);
        menu.Items.Add(new ToolStripSeparator());

        menu.Items.Add(DataMenuText, null, delegate { ShowDataWindow(); });
        menu.Items.Add(RestartMenuText, null, delegate { RestartExplorer(); });
        menu.Items.Add(new ToolStripSeparator());

        ToolStripMenuItem startup = new ToolStripMenuItem("Start with Windows");
        bool on = startupTask || StartupEnabled();
        startup.DropDownItems.Add(Choice("Off", !on, delegate { SetStartup("off"); }));
        startup.DropDownItems.Add(Choice("On", on, delegate { SetStartup("on"); }));
        menu.Items.Add(startup);
        if (!isAdmin) menu.Items.Add(NetworkMenuText, null, delegate { AskForNetwork(); });
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("About TaskbarNet…", null, delegate { ShowAbout(); });
        menu.Items.Add("Exit", null, delegate { Close(); });
        OpenSubmenusOnHover(menu.Items);
    }
    // Open a submenu as soon as it is pointed at, and close any sibling submenu at the same level,
    // so only one branch of the menu is ever open.
    void OpenSubmenusOnHover(ToolStripItemCollection items) {
        foreach (ToolStripItem item in items) {
            ToolStripItem current = item;
            ToolStripItemCollection siblings = items;
            ToolStripMenuItem entry = item as ToolStripMenuItem;
            if (entry != null) SizeRow(entry, menuScale);   // Windows 11 menu rows are taller than WinForms' default
            current.MouseEnter += delegate {
                foreach (ToolStripItem other in siblings) {
                    ToolStripMenuItem open = other as ToolStripMenuItem;
                    if (open != null && open != current && open.DropDown.Visible) open.HideDropDown();
                }
                if (entry != null && entry.DropDownItems.Count > 0 && !entry.DropDown.Visible) entry.ShowDropDown();
            };
            if (entry != null && entry.DropDownItems.Count > 0) {
                entry.DropDown.DropShadowEnabled = false;
                entry.DropDown.Renderer = fluent;
                ToolStripDropDown drop = entry.DropDown;
                DressMenu(drop);
                drop.Opened += delegate { Fluent.Round(drop.Handle, Fluent.Line(fluent.Dark)); };
                OpenSubmenusOnHover(entry.DropDownItems);
            }
        }
    }
    internal const string AdapterGone = "Your choice isn't connected (using automatic)";
    void AddAdapter(ToolStripMenuItem parent, string name, string id) {
        ToolStripMenuItem item = new ToolStripMenuItem(name.Replace("&", "&&")); item.Checked = settings.Adapter == id; item.Tag = PickOne;
        item.Click += delegate { ChooseAdapter(id); }; parent.DropDownItems.Add(item);
    }
    // About, the update check and What's new.
    AppDialog about;
    bool announce;
    long nextUpdateCheck;
    // Going back to an older version is not an update: there is nothing new in it.
    internal static bool ShouldAnnounce(string lastVersion, bool settingsExisted) { return settingsExisted && lastVersion != Program.Version && !Updates.Newer(lastVersion, Program.Version); }
    // Settings without a readable version come from before 1.2.0, the first to write it down; 1.1.1 was the last of those.
    const string BeforeVersions = "1.1.1";
    // Writes down which version runs now and, right after an update, which one it was updated from. True: just updated.
    internal static bool NoteVersion(Settings kept, bool settingsExisted) {
        bool updated = ShouldAnnounce(kept.LastVersion, settingsExisted);
        if (updated) kept.NewsFrom = Updates.Newer(Program.Version, kept.LastVersion) ? kept.LastVersion : BeforeVersions;
        kept.LastVersion = Program.Version;
        return updated;
    }
    void UpdatesChanged() {
        if (about != null && !about.IsDisposed) about.SetRows(AboutRows());
        if (Program.TestQuiet) {   // a quiet live test (test builds only): record each step, and press "Restart to update" by itself when asked to
            Program.TestLog("update: " + Updates.Now + " " + Updates.Percent + "% | " + Updates.StatusText() + " | news: " + string.Join(" ", Updates.News.Select(v => v.Version).ToArray()));
            if (Updates.Now == Updates.Phase.Ready && Program.TestSetting("AutoUpdate") == "1") AboutRows().First(row => row.Kind == DialogRow.Sort.MainButton).Run();   // what the button in About does
        }
    }
    List<DialogRow> AboutRows() {
        return Say.AboutRows(delegate { Updates.Check(); }, delegate { OpenPage(Updates.Page + "/releases/latest"); }, delegate { RestartToUpdate(); }, delegate { ShowNews(); }, delegate { OpenPage(Updates.Page); }, delegate { OpenFolder(); }, delegate { TourAfterAbout(); });
    }
    // An update that was started by this app and is not here at the next start did not go through. Asked once.
    internal static string UpdateMissed(Settings kept) {
        string wanted = kept.UpdatingTo ?? "";
        kept.UpdatingTo = "";
        return Updates.Newer(wanted, Program.Version) ? wanted : "";
    }
    // Hands over to the downloaded installer and closes, so the installer can replace the app and start it again.
    // If Windows' permission question is declined, nothing changes and "Restart to update" stays where it is.
    void RestartToUpdate() {
        if (Later(RestartToUpdate) || !Updates.RunSetup()) return;
        settings.UpdatingTo = Updates.Latest;
        Program.TestLog("restart to update: installer started");
        if (about != null && !about.IsDisposed) about.Close();
        if (dataWindow != null && !dataWindow.IsDisposed) dataWindow.Close();
        BeginInvoke(new Action(Close));
    }
    // "Data used by apps…": one window at a time; choosing it again brings the open one forward.
    internal const string DataMenuText = "Data used by apps…";
    DataWindow dataWindow;
    internal void SetFreeHours(bool on, int from, int until) {
        settings.FreeOn = on; settings.FreeFrom = from; settings.FreeUntil = until;
        DataRecord.FreeHours = on ? DataRecord.HoursKey(from, until) : "";
        if (!Program.SelfTest) SaveSettings();
    }
    internal void SetLeftOut(List<string> names) {
        settings.LeftOut = names;
        if (!Program.SelfTest) SaveSettings();
    }
    internal DataWindow MakeDataWindow() {
        DataWindow window = new DataWindow(DarkText(), 0f);
        if (!Program.SelfTest) window.Source = DataWindow.FromWindows;
        window.SetFree(settings.FreeOn, settings.FreeFrom, settings.FreeUntil);
        window.FreeChanged = SetFreeHours;
        window.SetLeftOut(settings.LeftOut);
        window.LeftOutChanged = SetLeftOut;
        window.SetDays(DataRecord.Known(DataRecord.Now().Date), DataRecord.Now().Date, false);   // opens with the figures that are known already; Windows is asked for newer ones right after
        return window;
    }
    // An ordinary window and not a dialog: a dialog would keep the mouse from the meter, and a click there must close it.
    internal void ShowDataWindow() {
        if (dataWindow != null) { dataWindow.Activate(); return; }
        if (Program.SelfTest && !AppDialog.Quiet) return;
        if (Program.TestQuiet) { Program.TestLog("window: " + DataWindow.Heading); return; }   // a quiet live test (test builds only) shows nothing
        DataWindow window = MakeDataWindow();
        dataWindow = window;
        window.FormClosed += delegate { if (dataWindow == window) dataWindow = null; };   // closing it also disposes it
        if (!AppDialog.Quiet) window.TopMost = true;
        window.Show();
        if (!AppDialog.Quiet) window.Activate();
    }
    internal DataWindow OpenData { get { return dataWindow; } }
    // True: it was open.
    internal bool CloseDataWindow() {
        DataWindow open = dataWindow;
        if (open != null) open.Close();
        return open != null;
    }
    void ShowAbout() {
        if (about != null) return;   // already open: the tray icon's menu still works while a dialog is up
        if (Updates.Now == Updates.Phase.Never) Updates.Check();
        tourAfterAbout = false;
        try { AppDialog.Show(Say.About(GpuAdapter.Main != null && GpuAdapter.Main.IsAmd, AboutRows()), DarkText(), delegate(AppDialog opened) { about = opened; }); }
        finally { about = null; }
        if (tourAfterAbout) { tourAfterAbout = false; StartTour(); }
    }
    // The first-run tour (audit finding 3; look A, "a card by the meter", chosen by Ali on 2026-12-03). It shows once,
    // on a fresh install only (no settings yet), never after an update and never together with What's new, about two
    // seconds after the meter first appears. It is marked as seen the moment it opens, so closing it early or quitting
    // never brings it back; About can replay it. While it is open, the pair it talks about wears the hover highlight.
    TourCard tour;
    int tourCell = -1;
    long tourAt;   // when the first-run tour is due (0 = not due)
    internal TourCard OpenTour { get { return tour; } }
    internal int TourCell { get { return tourCell; } }
    internal bool TourSeen { get { return settings.TourSeen; } }
    internal bool MenuHas(string text) { return menu.Items.Cast<ToolStripItem>().Any(item => item.Text == text); }
    internal string[] StartupChoices() { ToolStripMenuItem startup = menu.Items.OfType<ToolStripMenuItem>().FirstOrDefault(item => item.Text == "Start with Windows"); return startup == null ? new string[0] : startup.DropDownItems.Cast<ToolStripItem>().Select(item => item.Text).ToArray(); }
    internal void StartTour() {
        if (primary != null) return;
        if (tour != null && !tour.IsDisposed) tour.Close();
        settings.TourSeen = true; if (!Program.SelfTest) SaveSettings();
        if (Program.TestQuiet) { Program.TestLog("tour: start"); return; }   // a quiet live test (test builds only) shows nothing
        Rectangle icon;
        TourCard opened = new TourCard(Tour.Steps(startupTask || StartupEnabled(), !TrayIconBounds(out icon)), DarkText(), BarScale());
        tour = opened;
        opened.StepShown = delegate(TourStep step) {
            tourCell = step.Target >= 0 && step.Target < 6 && CellVisible(step.Target) ? step.Target : -1;
            lastRenderKey = null;
            if (Visible && IsHandleCreated) RenderLayered();
            FollowTour();
        };
        opened.Finished = delegate(bool start) { if (start) { SetStartup("on"); if (StartupEnabled() || startupTask) ShowNotice("TaskbarNet will start with Windows"); } };
        opened.FormClosed += delegate {
            if (tour == opened) tour = null;
            tourCell = -1; lastRenderKey = null;
            if (Visible && IsHandleCreated && !IsDisposed) RenderLayered();
        };
        opened.Begin();
    }
    // Keeps the card over what it points at: the meter moves when dragged, and hides behind full-screen apps.
    void FollowTour() {
        if (tour == null || tour.IsDisposed || !tour.Started) return;
        IntPtr bar = Native.FindWindow("Shell_TrayWnd", null);
        Native.Rect r;
        if (!Visible || bar == IntPtr.Zero || !Native.GetWindowRect(bar, out r)) { tour.Away(); return; }
        Rectangle barBounds = Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom);
        int target = tour.Current.Target, x;
        Rectangle icon;
        if (target == Tour.TrayIcon) x = TrayIconBounds(out icon) ? icon.Left + icon.Width / 2 : ArrowX(bar, barBounds);
        else if (target >= 0 && target < 6 && CellVisible(target)) x = Left + CellCenterX(target);
        else x = Left + Width / 2;
        tour.MoveTo(x, barBounds, Screen.FromHandle(bar).Bounds);
    }
    static float BarScale() {
        float scale = 0;
        try { IntPtr bar = Native.FindWindow("Shell_TrayWnd", null); if (bar != IntPtr.Zero) scale = Native.GetDpiForWindow(bar) / 96f; } catch (Exception) { }
        return scale > 0 ? scale : 1f;
    }
    // Where the tray icon sits, if it shows on the taskbar itself (not tucked away under the ^ arrow).
    bool TrayIconBounds(out Rectangle where) {
        where = Rectangle.Empty;
        try {
            object window = typeof(NotifyIcon).GetField("window", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(tray);
            Native.NotifyIconId id = new Native.NotifyIconId();
            id.Size = Marshal.SizeOf(typeof(Native.NotifyIconId));
            id.Window = ((NativeWindow)window).Handle;
            id.Id = (uint)(int)typeof(NotifyIcon).GetField("id", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(tray);
            Native.Rect r, b;
            IntPtr bar = Native.FindWindow("Shell_TrayWnd", null);
            if (!tray.Visible || id.Window == IntPtr.Zero || Native.Shell_NotifyIconGetRect(ref id, out r) != 0 || !Native.GetWindowRect(bar, out b)) return false;
            where = Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom);
            return where.Width > 0 && Rectangle.FromLTRB(b.Left, b.Top, b.Right, b.Bottom).Contains(where);
        } catch (Exception) { return false; }
    }
    // The ^ arrow at the left end of the notification area, for when the icon is tucked away under it.
    static int ArrowX(IntPtr bar, Rectangle barBounds) {
        IntPtr notify = Native.FindWindowEx(bar, IntPtr.Zero, "TrayNotifyWnd", null);
        Native.Rect r;
        float scale = BarScale();
        if (notify != IntPtr.Zero && Native.GetWindowRect(notify, out r) && r.Left > barBounds.Left) return r.Left + (int)Math.Round(12 * scale);
        return barBounds.Right - (int)Math.Round(240 * scale);
    }
    // "Show the tour again" in About: About closes first, so the tour card is the only thing asking for attention.
    bool tourAfterAbout;
    void TourAfterAbout() { tourAfterAbout = true; if (about != null && !about.IsDisposed) about.Close(); }
    // What's new in this version and every one since the version it was updated from: shown once after an update, and again from About.
    static DialogText MyNews(string from) { return Say.WhatsNew(Program.Version, from, Changelog.Mine(from)); }
    // What About's link opens. While an update waits: everything it brings, or null when GitHub gave no list (its page opens instead).
    internal static DialogText NewsText(string from) {
        bool waiting = Updates.Now == Updates.Phase.Available || Updates.Now == Updates.Phase.Downloading || Updates.Now == Updates.Phase.Ready;
        List<VersionNews> news = Updates.News;
        return !waiting ? MyNews(from) : news.Count == 0 ? null : Say.WhatsNew(Updates.Latest, Updates.Running, news);
    }
    void ShowNews() {
        DialogText text = NewsText(settings.NewsFrom);
        if (text == null) OpenPage(Updates.Page + "/releases/latest"); else AppDialog.Show(text, DarkText());
    }
    // Through Explorer, so the browser opens with the user's ordinary rights even when the meter runs as administrator.
    static void OpenPage(string address) {
        try { Process opened = Process.Start(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"), "\"" + address + "\""); if (opened != null) opened.Dispose(); }
        catch (Exception) { }
    }
    static string Format(double n) { return n.ToString("0.00", CultureInfo.InvariantCulture); }
    string RateText(double mb) { return rate.Error.Length > 0 ? "—" : Format(mb); }
    // With the menu open the readings, the day's total, saving and the update check go on; only what would move or redraw
    // something under the menu waits.
    void UpdateMeter() {
        AskFor(); hardware.Refresh();
        if (MaySwitch && ColumnShown(4)) CoolerBoost.Look(CoolerBoost.Now == CoolerBoost.State.Unknown ? 60 : 10);
        long nowStamp = Stopwatch.GetTimestamp();
        if (nextUpdateCheck != 0 && nowStamp > nextUpdateCheck) { nextUpdateCheck = nowStamp + Stopwatch.Frequency * 86400; Updates.Check(); }   // once a day
        if (network.Running && nowStamp - network.LastUse > Stopwatch.Frequency * 30) { network.LastUse = nowStamp; ThreadPool.QueueUserWorkItem(delegate { try { network.Stop(); } catch (Exception e) { Program.Trouble("network stop", e); } }); }
        if (!menuOpen) { SyncSecondaries(); RefreshTheme(nowStamp); UpdateTrayIcon(); }
        if (Interlocked.CompareExchange(ref sampling, 1, 0) == 0) {
            // Enumerating network adapters can take tens of milliseconds, so it never runs on the UI thread.
            string selected = settings.Adapter;
            ThreadPool.QueueUserWorkItem(delegate {
                try { Rate fresh = sampler.Read(selected); AddUsage(fresh); rate = fresh; }
                catch (Exception) { }
                finally { Interlocked.Exchange(ref sampling, 0); }
            });
        }
        if (lastUsageSave == 0) { lastUsageSave = nowStamp; KeepDays(20000); }
        else if (nowStamp - lastUsageSave > Stopwatch.Frequency * 300) { lastUsageSave = nowStamp; SaveSettings(); KeepDays(0); }
        if (menuOpen) return;
        Place();
        if (TrayDue(HiddenReason(placement), nowStamp)) TellTray();
        if (statusPath != null && ++tick % 2 == 0) {
            try { File.WriteAllText(statusPath, "time=" + DateTime.Now.ToString("o") + "\nadapter=" + rate.Name + "\nuploadMBps=" + Format(rate.Up) + "\ndownloadMBps=" + Format(rate.Down) + "\nvisible=" + Visible + "\nbounds=" + Bounds + "\nplacement=" + placement + "\nerror=" + rate.Error); } catch { }
        }
    }
    // Windows cuts tooltips at 63 characters. A screen reader reads this, so it carries every reading;
    // when the meter cannot be shown it says why instead, because otherwise the app just looks dead.
    void TellTray() {
        string hidden = HiddenReason(placement);
        string text = hidden.Length > 0 ? "TaskbarNet · " + hidden : TrayReadings();
        text = text.Substring(0, Math.Min(63, text.Length));
        if (tray.Text != text) tray.Text = text;
        trayToldAt = Stopwatch.GetTimestamp(); trayReason = hidden;
    }
    // Every change of these words is work for Explorer, and they show only while somebody points at the icon: then they are
    // fresh to the second (see the tray's MouseMove). Otherwise twice a minute is enough, and at once when the meter hides or is back.
    long trayToldAt;
    string trayReason;
    internal bool TrayDue(string hidden, long now) { return trayReason == null || hidden != trayReason || now - trayToldAt >= Stopwatch.Frequency * 30; }
    // Data moved today on the measured adapter, while the meter runs. Kept in settings.xml so a restart
    // does not lose it (saved every 5 minutes and on exit); starts again from zero each local day.
    long lastUsageSave;
    // Every five minutes: today's figures, and the finished days of the per-app record (see DataRecord). For those Windows
    // is asked only when a day is missing: at the first start, and once soon after each midnight.
    static int keeping;
    void KeepDays(int wait) {
        if (primary != null || Program.SelfTest || Interlocked.Exchange(ref keeping, 1) == 1) return;
        ThreadPool.QueueUserWorkItem(delegate {
            try {
                if (wait > 0) Thread.Sleep(wait);
                try { DataRecord.ReadToday(60); } catch (Exception) { }   // tried again in five minutes, and when a popup opens
                if (DataRecord.MissedLately) return;
                DataRecord.Past(DataFile, DataPlaces, DateTime.Now);
                if (Install.Installed) DataRecord.DropOthers(DataFile, DataPlaces);
            } catch (Exception e) { Program.Trouble("daily record", e); }
            finally { Interlocked.Exchange(ref keeping, 0); }
        });
    }
    internal static string DataFile { get { return DataRecord.FileFor(SettingsPath); } }
    internal static IEnumerable<string> DataPlaces { get { return SettingsPlaces(SettingsPath).Select(DataRecord.FileFor); } }
    internal void Count(long down, long up) { Rate one = new Rate(); one.BytesDown = down; one.BytesUp = up; AddUsage(one); AddUsage(one); }   // self-test; twice, as the first one of a day only starts the count
    void AddUsage(Rate fresh) {
        string today = DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        lock (SettingsXml) {
            if (settings.UsageDate != today) { settings.UsageDate = today; settings.UsageUp = 0; settings.UsageDown = 0; return; }
            settings.UsageUp += fresh.BytesUp; settings.UsageDown += fresh.BytesDown;
        }
    }
    // Decimal units, like the speeds: 1 MB = 1,000,000 bytes.
    internal static string DataAmount(double bytes) {
        if (bytes >= 1e9) return (bytes / 1e9).ToString("0.0", CultureInfo.InvariantCulture) + " GB";
        if (bytes >= 1e6) return (bytes / 1e6).ToString("0", CultureInfo.InvariantCulture) + " MB";
        return (bytes / 1e3).ToString("0", CultureInfo.InvariantCulture) + " KB";
    }
    // The same figures as the "Data used by apps" window (Windows' record of every connection since midnight). Until
    // they have been read, or where Windows has no such record: what the meter itself has counted.
    internal string TodayText() {
        DayUse known = DataRecord.Today;
        List<string> leftOut = settings.LeftOut;
        DayUse shown = known == null ? null : known.Without(leftOut);
        const string lead = "Today: ";   // without the apps that are left out; the data window names them (Ali, 2026-12-20: not here)
        long up, down;
        lock (SettingsXml) {
            bool current = settings.UsageDate == DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            up = current ? settings.UsageUp : 0; down = current ? settings.UsageDown : 0;
        }
        if (known != null && UseRecord(known.Down + known.Up, known.Partial ? double.MaxValue : DataRecord.TodayAge, down + up)) return lead + DataWindow.Whole(shown);
        // The meter's own count can't tell apps apart, so it never stands in for a total that leaves one out.
        if (shown != known) return lead + DataWindow.Amounts(shown) + " (may be incomplete)";
        return (leftOut.Count > 0 ? "Today, all apps: " : "Today: ") + DataAmount(down) + " down, " + DataAmount(up) + " up";
    }
    // Windows' figures, unless the meter counted more while they are empty, incomplete or a quarter of an hour old.
    internal static bool UseRecord(long recorded, double age, long counted) { return recorded >= counted || (recorded > 0 && age < 900); }
    // While the upload or download popup is open, with or without administrator rights: reads today's figures again when
    // they are a minute old.
    static int readingToday;
    internal static int Freshened;   // self-test: how often the popup asked
    internal static bool FreshenInTest;   // self-test: with made-up figures in Windows' place it is really done
    internal static bool Freshening { get { return Thread.VolatileRead(ref readingToday) == 1; } }
    static void FreshenToday() {
        if (Program.SelfTest) { Freshened++; if (!FreshenInTest) return; }
        if (Interlocked.Exchange(ref readingToday, 1) == 1) return;
        ThreadPool.QueueUserWorkItem(delegate { try { DataRecord.ReadToday(60); } catch (Exception) { } finally { Interlocked.Exchange(ref readingToday, 0); } });
    }
    string GpuTemperatureText() { int t = hardware.GpuTemperature; return t >= 0 ? t.ToString(CultureInfo.InvariantCulture) + " °C" : ""; }
    // Whole readings only, as many as fit: first what the meter shows, then the rest of the six main ones.
    internal string TrayReadings() {
        string network = "↑" + RateText(rate.Up) + " ↓" + RateText(rate.Down) + " MB/s";
        List<string> parts = new List<string>(), rest = new List<string>();
        (settings.ShowNetwork ? parts : rest).Add(network);
        (settings.ShowCpuGpu ? parts : rest).AddRange(new[] { "CPU " + hardware.Cpu, "GPU " + hardware.Gpu });
        (settings.ShowMemory ? parts : rest).AddRange(new[] { "RAM " + hardware.Ram, "VRAM " + hardware.Vram });
        for (int row = 0; row < settings.Disks.Count; row++) parts.Add(DiskKey(row) + " " + DiskAt(row).Busy);
        if (settings.ShowPower) parts.AddRange(new[] { "CPU " + hardware.CpuPower, "GPU " + hardware.GpuPower });
        string text = "";
        foreach (string part in parts.Concat(rest)) { if (text.Length + part.Length + 2 > 63) break; text += (text.Length > 0 ? ", " : "") + part; }
        return text;
    }
    // Only what is shown is read; the temperature more often while somebody points at CPU.
    internal void AskFor() {
        string[] twice = hardware.DoubleDisks;
        if (twice != null) { hardware.DoubleDisks = null; if (settings.Disks.SequenceEqual(twice)) settings.Disks = settings.Disks.Take(1).ToList(); }   // not when something else was chosen meanwhile
        hardware.DiskKeys = settings.Disks.ToArray(); hardware.WantPower = settings.ShowPower; hardware.WantHeat = settings.HoverDetails;
        hardware.WatchHeat = hoverCell == 2 || secondaries.Any(other => other.hoverCell == 2);
    }
    string CpuTemperatureText() { int t = hardware.CpuTemperature; return t >= 0 ? t.ToString(CultureInfo.InvariantCulture) + " °C" : ""; }
    // Cells: 0 upload, 1 download, 2 CPU, 3 GPU, 4 RAM, 5 VRAM, 6 and 7 the chosen disks. Two to a column, top and bottom.
    // Power has no cell of its own: the watts stand behind CPU and GPU, in the same rows.
    // Cell 8 is no number but the fan button: both rows high, after the last column.
    const int Columns = 5, FanCell = 8;
    bool ColumnShown(int column) { return column == 0 ? settings.ShowNetwork : column == 1 ? settings.ShowCpuGpu || settings.ShowPower : column == 2 ? settings.ShowMemory : column == 3 ? settings.Disks.Count > 0 : settings.ShowCoolerBoost && CoolerBoost.Supported; }
    int ColumnWidth(int column) { return column == 0 ? arrowWidthCache + valueWidthCache : column == 1 ? hardwareWidth : column == 2 ? memoryWidth : column == 3 ? diskWidth : fanWidth; }
    int ColumnCount() { return Enumerable.Range(0, Columns).Count(ColumnShown); }
    string ColumnKey() { return (settings.ShowNetwork ? "N" : "-") + (settings.ShowCpuGpu ? "C" : "-") + (settings.ShowPower ? "P" : "-") + (settings.ShowMemory ? "M" : "-") + (ColumnShown(4) ? "F" : "-") + string.Join("", settings.Disks.ToArray()); }
    // Left/right edges of the columns, relative to the window; hidden ones are -1.
    void ColumnEdges(out int[] left, out int[] right) {
        left = new int[Columns]; right = new int[Columns];
        int edge = Width - outerPx;
        for (int column = Columns - 1; column >= 0; column--) {
            left[column] = right[column] = -1;
            if (!ColumnShown(column)) continue;
            right[column] = edge; left[column] = edge - ColumnWidth(column); edge = left[column] - colGapPx;
        }
    }
    internal bool CellVisible(int cell) { return ColumnShown(cell / 2) && (cell != 7 || settings.Disks.Count > 1) && cell <= FanCell; }
    internal int HitCell(Point screenPoint) {
        int x = screenPoint.X - Left, y = screenPoint.Y - Top, half = colGapPx / 2;
        int[] left, right;
        ColumnEdges(out left, out right);
        int first = Enumerable.Range(0, Columns).First(column => left[column] >= 0 || column == Columns - 1), at = first;
        for (int column = first; column < Columns; column++) if (left[column] >= 0 && x >= left[column] - half) at = column;
        int cell = at * 2 + (y >= Height / 2 ? 1 : 0);
        if (cell > FanCell) return FanCell;
        return cell == 7 && !CellVisible(7) ? 6 : cell;   // one disk: the empty row below it belongs to it
    }
    internal int CellCenterX(int cell) {
        int[] left, right;
        ColumnEdges(out left, out right);
        return (left[cell / 2] + right[cell / 2]) / 2;
    }
    string DiskKey(int row) { List<string> chosen = settings.Disks; return row < chosen.Count ? chosen[row] : ""; }
    DiskUse DiskAt(int row) { string key = DiskKey(row); return hardware.Disks.FirstOrDefault(disk => disk.Key == key) ?? new DiskUse(); }
    internal int FreshWidth(float scale) {                         // self-test: as if nothing was measured before
        valueWidthCache = hardwareWidth = memoryWidth = diskWidth = 0; lastMeasureKey = null;
        return MeasureWidth(scale, "0.00", "0.00");
    }
    internal Settings Choices { get { return settings; } }          // self-test
    internal HardwareUsage Readings { get { return hardware; } }    // self-test
    // A second copy that was started by hand says where the first one is. It stays silent while the first copy is still
    // starting (no meter window yet) and in its first 15 seconds, so two startup entries at sign-in never show a message.
    internal const int QuietStartMs = 15000;
    internal static bool SayAlreadyRunning(bool meterFound, int startedAt, int now) { uint passed = unchecked((uint)(now - startedAt)); return meterFound && passed >= QuietStartMs && passed != uint.MaxValue; }   // its own start time can be a millisecond ahead (see startedAt)
    // Finds the running meter and when it started (Environment.TickCount of that copy).
    internal static bool RunningSince(out int started) {
        started = 0;
        foreach (IntPtr window in Native.Meters()) {
            started = Native.GetProp(window, Native.StartedProperty).ToInt32();
            if (started != 0) return true;
        }
        return false;
    }
    // Whether Windows draws the taskbar light, for a window shown before any meter exists.
    internal static bool LightTaskbar() {
        try { using (RegistryKey key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize")) { object v = key == null ? null : key.GetValue("SystemUsesLightTheme"); return v is int && (int)v != 0; } }
        catch (Exception) { return false; }
    }
    // Plain words for why the meter is not on the taskbar; empty while it is showing.
    public static string HiddenReason(string placement) {
        switch (placement) {
            case "No empty taskbar space": return "Hidden: no free space on the taskbar";
            case "Fullscreen app": return "Hidden while a full-screen app is in front";
            case "Waiting for taskbar layout": return "Waiting for Windows to report the taskbar";
            case "Taskbar hidden": return "Hidden while the taskbar is hidden";
            case "Vertical taskbar unsupported": return "Hidden: side taskbars aren't supported";
            case "Taskbar unavailable": return "Hidden: Windows has no taskbar right now";
            default: return "";
        }
    }
    internal static Func<Point> Pointer = delegate { return Cursor.Position; };   // a test points without moving the real mouse
    internal HoverCard Card { get { return card; } }
    bool hushed;   // the number was clicked: no popup over the window that opened, until the pointer moves to another number or away
    internal bool OpensData(Point at) { return CellVisible(0) && HitCell(at) < 2; }
    internal void Clicked(Point at) {
        if (!Bounds.Contains(at)) return;   // let go just beside the meter
        int cell = HitCell(at);
        if (!CellVisible(cell)) { if (ContextMenuStrip != null) ContextMenuStrip.Show(this, PointToClient(at)); return; }   // no number is shown at all
        hushed = true; hoverCell = cell; hoverGeneration++; cardShown = false; querying = false;
        card.FadeOut();
        if (cell == FanCell) { TaskManager.Forget(); (primary ?? this).CloseDataWindow(); PressFan(); return; }
        CoolerBoost.Forget();
        if (!OpensData(at)) { (primary ?? this).CloseDataWindow(); ShowInTaskManager(cell); return; }
        TaskManager.Forget();
        if (!(primary ?? this).CloseDataWindow()) (primary ?? this).ShowDataWindow();   // a second click closes it again
    }
    internal bool? FanRights;   // self-test
    internal string DrawnFor { get { return lastRenderKey ?? ""; } }   // self-test
    CoolerBoost.State fanDrawn; int fanVersion = -1;   // what this meter's button shows, and since when
    bool MaySwitch { get { return FanRights ?? isAdmin; } }
    void PressFan() {
        if (!MaySwitch) { AskForNetwork(Say.CoolerAccess(Install.Installed, delegate { OpenPage(Updates.Page + "/releases/latest"); })); return; }
        int click = 0;
        click = CoolerBoost.Toggle(delegate(bool on, bool worked) {
            // Not when it was clicked again meanwhile, and not over something the person opened.
            try { BeginInvoke(new Action(delegate { Place(); if (!worked && CoolerBoost.IsNewest(click) && ColumnShown(4) && !menuOpen && (primary ?? this).OpenData == null) ShowNotice(Say.CoolerFailed(on), 4); })); } catch (InvalidOperationException) { }   // the meter closed meanwhile
        }, fanDrawn, fanVersion);
        Place();
    }
    // The page of Task Manager that belongs to a number, and what it is called there. VRAM is on the graphics card's page.
    internal string PageOf(int cell, out string name) {
        if (cell == 2) { name = "CPU"; return TaskManager.Processor; }
        if (cell == 4) { name = "Memory"; return TaskManager.Memory; }
        if (cell < 6) { name = GpuAdapter.All.Length > 1 && GpuAdapter.ShortName != null ? GpuAdapter.ShortName : "GPU"; return TaskManager.Graphics(GpuAdapter.Key); }
        int number = DiskAt(cell - 6).Number;
        name = number < 0 ? "disk " + DiskKey(cell - 6) : "Disk " + number.ToString(CultureInfo.InvariantCulture) + " (" + DiskKey(cell - 6) + ")";
        return TaskManager.Disk(number);
    }
    void ShowInTaskManager(int cell) {
        string name, page = PageOf(cell, out name);
        int click = 0;
        click = TaskManager.Show(page, delegate(TaskManager.Answer answer) {
            string said = Say.TaskManager(answer, name);
            // Not over something the person opened meanwhile.
            if (said.Length > 0) try { BeginInvoke(new Action(delegate { Meter main = primary ?? this; if (TaskManager.IsNewest(click) && !menuOpen && main.OpenData == null) ShowNotice(said, 5); })); } catch (InvalidOperationException) { }   // the meter closed meanwhile
        });
    }
    internal void HoverTick() {
        long now = Stopwatch.GetTimestamp();
        if (noticeUntil != 0) {
            if (now < noticeUntil) return;
            noticeUntil = 0; if (!hushed) hoverCell = -1;
            card.FadeOut();
        }
        int cell = -1;
        Point at = Pointer();
        if (Visible && IsHandleCreated && !menuOpen && !dragging && Bounds.Contains(at)) cell = HitCell(at);
        if (!settings.HoverDetails && cell != FanCell) cell = -1;   // the button always says what it does
        if (cell != hoverCell) {
            hushed = false; hoverCell = cell; hoverSince = now; hoverGeneration++; cardShown = false; querying = false; measured = false; lastQuery = 0;
            card.FadeOut();
            if (cell < 0) hoverTimer.Stop();
            return;
        }
        if (cell < 0) { hoverTimer.Stop(); return; }
        if (hushed) return;
        // Measuring starts as soon as the pointer rests on a number, before the popup opens, so the popup has figures in it
        // from the start. When they take longer than usual it opens with "Measuring…".
        if (!querying && (lastQuery == 0 || now - lastQuery > Stopwatch.Frequency * 3 / 2)) {
            lastQuery = now;
            if (cell < 2 && cardShown) FreshenToday();
            if (cell == FanCell) { if (MaySwitch) CoolerBoost.Look(1); Deliver(cell, null, ""); }   // its words are chosen when they are shown
            else if (cell < 2 && !isAdmin) Deliver(cell, null, AdminNote);
            else StartQuery(cell);
        }
        if (!cardShown) {
            if (now - hoverSince < Stopwatch.Frequency * (measured ? 4 : 7) / 10) return;
            cardShown = true;
            if (cell < 2) FreshenToday();
            if (measured) ShowReport(cell, readyRows, readyNote); else ShowReport(cell, null, "Measuring…");
        }
    }
    void Deliver(int cell, List<UsageRow> rows, string note) {
        querying = false; lastQuery = Stopwatch.GetTimestamp();
        if (cardShown) { ShowReport(cell, rows, note); return; }
        measured = true; readyRows = rows; readyNote = note;
    }
    internal Func<int, List<UsageRow>> Measure;   // a test stands in for the readings
    internal bool Measured { get { return measured; } }
    const string AdminNote = Say.AdminNote;
    internal const string NetworkMenuText = "Show which apps use the network…";
    // AMD graphics memory is new and has never been run on a real AMD card (Ali, 2026-12-03: label it Experimental).
    public static string VramFootnote(GpuAdapter.Info adapter, string reading) {
        return adapter != null && adapter.IsAmd && reading != "—" ? "Experimental: not yet tested on AMD cards" : "";
    }
    readonly object[] turns = Enumerable.Range(0, Columns * 2).Select(i => new object()).ToArray();
    void StartQuery(int cell) {
        querying = true;
        int generation = hoverGeneration;
        object turn = turns[cell];
        double ramTotal = hardware.RamTotal, vramTotal = hardware.VramTotal, vramUsed = hardware.VramUsed;
        ThreadPool.QueueUserWorkItem(delegate {
            List<UsageRow> rows = null; string note = "";
            lock (turn) try {
                // One at a time per number, and not at all when the pointer has moved on while this one waited for its turn.
                if (Thread.VolatileRead(ref hoverGeneration) != generation) return;
                if (Measure != null) rows = Measure(cell);
                else if (cell < 2) {
                    string error = network.Start();
                    if (error != null) note = error;
                    else rows = usage.Network(network, cell == 0, cell == 0 ? rate.Up : rate.Down);
                }
                else if (cell == 2) rows = usage.Cpu();
                else if (cell == 3) rows = usage.Gpu();
                else if (cell == 4) rows = usage.Memory(ramTotal);
                else if (cell >= 6) {
                    if (DiskAt(cell - 6).Busy == "—") { rows = new List<UsageRow>(); note = "Windows has no reading for this disk."; }
                    else rows = usage.Disk();
                }
                else if (hardware.Vram == "—") { rows = new List<UsageRow>(); note = "Windows isn't reporting graphics memory for this card."; }
                else rows = usage.Vram(vramTotal, vramUsed);
                if (rows != null && rows.Count == 0 && note.Length == 0) note = "No significant activity";
            } catch (Exception) { rows = null; note = "Couldn't read this just now."; }
            try {
                BeginInvoke(new Action(delegate {
                    if (generation != hoverGeneration) return;
                    Deliver(cell, rows, note);
                    if (!cardShown) HoverTick();   // opens it now if it was only waiting for this
                }));
            } catch (InvalidOperationException) { } // also covers ObjectDisposedException
        });
    }
    // Popup title: "GPU · 93%" leads in bold; anything after the line break (card name, temperature, amounts)
    // is drawn after it in grey, joined with " · ".
    public static string CardTitle(string name, string reading, params string[] details) {
        string rest = string.Join(" · ", (details ?? new string[0]).Where(d => !string.IsNullOrEmpty(d)).ToArray());
        return name + " · " + reading + (rest.Length > 0 ? "\n" + rest : "");
    }
    // A short confirmation above the meter ("TaskbarNet will start with Windows"), in the popup's look, gone after 1.5 s.
    long noticeUntil;
    internal bool Noticing { get { return noticeUntil != 0; } }                                  // self-test
    internal void EndNotice() { noticeUntil = 1; }                                               // self-test: its time is up
    void ShowNotice(string text, double seconds = 1.5) {
        if (!Visible || !IsHandleCreated) return;
        float px = meterFont != null ? meterFont.Size : 12f, scale = px / 12f;
        if (!hushed) hoverCell = -1;   // a clicked number stays without its popup afterwards too
        hoverGeneration++; cardShown = false; querying = false;
        card.SetNotice(text, px + scale, DarkText(), scale);
        Rectangle area = Screen.FromRectangle(Bounds).Bounds;
        int x = Math.Max(area.Left + 4, Math.Min(Left + Width / 2 - card.Width / 2, area.Right - card.Width - 4));
        int gap = (int)(8 * scale);
        card.Location = new Point(x, Top > area.Top + area.Height / 2 ? Top - card.Height - gap : Bottom + gap);
        card.ShowOnTop();
        card.Invalidate();
        noticeUntil = Stopwatch.GetTimestamp() + (long)(Stopwatch.Frequency * seconds);
        hoverTimer.Start();
    }
    string FanTitle(CoolerBoost.State state) { return !MaySwitch || state == CoolerBoost.State.Unknown ? CellNames[FanCell] : CardTitle(CellNames[FanCell], state == CoolerBoost.State.On ? "On" : "Off"); }
    internal string TitleFor(int cell) {
        string title;
        switch (cell) {
            // The connection belongs to the speed: the apps below it are those of all connections (see FooterFor).
            case 0: case 1: title = rate.Error.Length > 0 ? CardTitle(CellNames[cell], "—") : CardTitle(CellNames[cell], Format(cell == 0 ? rate.Up : rate.Down) + " MB/s", rate.Name); break;
            case 2: title = CardTitle(CellNames[cell], hardware.Cpu, CpuTemperatureText()); break;
            case 3: title = CardTitle(CellNames[cell], hardware.Gpu, GpuAdapter.ShortName, GpuTemperatureText()); break;
            case 4: title = hardware.Ram == "—" ? CardTitle(CellNames[cell], "—") : CardTitle(CellNames[cell], hardware.Ram, ProcessUsage.Bytes(hardware.RamUsed) + " of " + ProcessUsage.Bytes(hardware.RamTotal)); break;
            case FanCell: title = FanTitle(CoolerBoost.Now); break;
            case 6: case 7:
                DiskUse disk = DiskAt(cell - 6);
                title = disk.Busy == "—" ? CardTitle(CellNames[cell] + " " + DiskKey(cell - 6), disk.Busy) : CardTitle(CellNames[cell] + " " + DiskKey(cell - 6), disk.Busy + " busy", "reading " + ProcessUsage.DiskSpeed(disk.Read), "writing " + ProcessUsage.DiskSpeed(disk.Written)); break;
            default: title = CardTitle(CellNames[cell], hardware.Vram, hardware.Vram != "—" && hardware.VramTotal > 0 ? ProcessUsage.Bytes(hardware.VramUsed) + " of " + ProcessUsage.Bytes(hardware.VramTotal) + (hardware.VramShared ? " shared" : "") : null); break;
        }
        return title;
    }
    // The grey line at the bottom of the popup.
    internal string FooterFor(int cell, int listed) {
        return cell < 2 ? (listed > 0 ? "Apps: all connections · " : "") + TodayText() : cell == 5 ? VramFootnote(GpuAdapter.Main, hardware.Vram) : cell >= 6 && cell != FanCell && listed > 0 ? "Apps: all disks together, and some network use" : "";
    }
    void ShowReport(int cell, List<UsageRow> rows, string note) {
        if (!Visible || cell != hoverCell) return;
        string title = TitleFor(cell);
        if (cell == FanCell) { CoolerBoost.State state = CoolerBoost.Now; title = FanTitle(state); note = Say.CoolerNote(state, MaySwitch, CoolerBoost.Silent); }   // both from one look
        float px = meterFont != null ? meterFont.Size : 12f, scale = px / 12f;
        card.NoteBright = (rows == null || rows.Count == 0) && (note == AdminNote || cell == FanCell);
        card.SetContent(title, rows ?? new List<UsageRow>(), note, FooterFor(cell, rows == null ? 0 : rows.Count), px + scale, DarkText(), scale);
        Rectangle area = Screen.FromRectangle(Bounds).Bounds;
        int x = Left + CellCenterX(cell) - card.Width / 2;
        x = Math.Max(area.Left + 4, Math.Min(x, area.Right - card.Width - 4));
        int gap = (int)(8 * scale);
        int y = Top > area.Top + area.Height / 2 ? Top - card.Height - gap : Bottom + gap;
        card.Location = new Point(x, y);
        noticeUntil = 0;
        card.ShowOnTop();
        card.Invalidate();
    }
    // Sizes the groups and returns the meter's width. Text is measured by the engine that draws it (WPF):
    // measuring with GDI came out 7-8 px wider per word, and that slack sat between each label and its own number,
    // so labels looked attached to the neighbouring number. Now a label ends innerPx before its number and
    // groups are colGapPx apart. Room for "100%" is always kept, so labels never shift when a reading hits 100.
    internal int MeasureWidth(float scale, string upText, string downText) {
        float systemSize = 12f * scale;
        if (meterFont == null || Math.Abs(meterFont.Size - systemSize) > 0.1) {
            if (meterFont != null) meterFont.Dispose();
            meterFont = new Font("Segoe UI Variable Small", systemSize, FontStyle.Regular, GraphicsUnit.Pixel);
        }
        int padding = Math.Max(3, (int)(4 * scale));
        outerPx = Math.Max(2, padding / 2); innerPx = Math.Max(2, (int)Math.Round(4 * scale)); colGapPx = Math.Max(6, (int)Math.Round(12 * scale)); fanWidth = (int)Math.Round(28 * scale);
        string cpuText = hardware.Cpu, gpuText = hardware.Gpu, ramText = hardware.Ram, vramText = hardware.Vram;
        string measureKey = meterFont.Size.ToString("R", CultureInfo.InvariantCulture) + "|" + innerPx + "|" + ColumnKey() + "|" + ShownKey(upText, downText);
        if (measureKey != lastMeasureKey) {
            // Text measurement is slow; only repeat it when the font or the displayed text changes.
            float size = meterFont.Size;
            Func<string, int> W = t => (int)Math.Ceiling(new Media.FormattedText(t, CultureInfo.InvariantCulture, Wpf.FlowDirection.LeftToRight, MeterTypeface, size, Media.Brushes.White, 1.0).WidthIncludingTrailingWhitespace);
            int percent = W("100%");
            neededValue = new[] { W("0.00"), W(upText), W(downText) }.Max();
            labelHardware = Math.Max(W("CPU"), W("GPU")); labelMemory = Math.Max(W("RAM"), W("VRAM"));
            int share = new[] { percent, W(cpuText), W(gpuText) }.Max(), watts = new[] { W("100 W"), W(hardware.CpuPower), W(hardware.GpuPower) }.Max();
            neededHardware = labelHardware + innerPx + (settings.ShowCpuGpu ? share : 0) + (settings.ShowCpuGpu && settings.ShowPower ? innerPx : 0) + (settings.ShowPower ? watts : 0);
            labelDisk = Math.Max(W(DiskKey(0)), W(DiskKey(1)));
            neededDisk = labelDisk + innerPx + new[] { percent, W(DiskAt(0).Busy), W(DiskAt(1).Busy) }.Max();
            neededMemory = labelMemory + innerPx + new[] { percent, W(ramText), W(vramText) }.Max();
            arrowWidthCache = Math.Max(W("↑"), W("↓")) + Math.Max(2, (int)Math.Round(3 * scale));
            lastMeasureKey = measureKey;
        }
        valueWidthCache = Settle(neededValue, valueWidthCache, ref shrinkValue);
        hardwareWidth = Settle(neededHardware, hardwareWidth, ref shrinkHardware);
        memoryWidth = Settle(neededMemory, memoryWidth, ref shrinkMemory);
        diskWidth = Settle(neededDisk, diskWidth, ref shrinkDisk);
        return outerPx * 2 + Math.Max(0, ColumnCount() - 1) * colGapPx + Enumerable.Range(0, Columns).Where(ColumnShown).Sum(column => ColumnWidth(column));
    }
    // The readings that are on the meter. One that is switched off doesn't make it measure or draw again.
    internal string ShownKey(string upText, string downText) {
        List<string> shown = new List<string>();
        if (settings.ShowNetwork) { shown.Add(upText); shown.Add(downText); }
        if (settings.ShowCpuGpu) { shown.Add(hardware.Cpu); shown.Add(hardware.Gpu); }
        if (settings.ShowPower) { shown.Add(hardware.CpuPower); shown.Add(hardware.GpuPower); }
        if (settings.ShowMemory) { shown.Add(hardware.Ram); shown.Add(hardware.Vram); }
        for (int row = 0; row < settings.Disks.Count; row++) shown.Add(DiskAt(row).Busy);
        return string.Join("|", shown.ToArray());
    }
    void Place() {
        if (menuOpen) return;
        IntPtr taskbar = primary == null ? Native.FindWindow("Shell_TrayWnd", null) : ownTaskbar;
        Native.Rect r;
        if (taskbar == IntPtr.Zero || !Native.GetWindowRect(taskbar, out r) || !Native.IsWindowVisible(taskbar)) { layout.Forget(); if (Visible) Hide(); placement = "Taskbar unavailable"; return; }
        Rectangle barBounds = Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom);
        Screen screen = Screen.FromHandle(taskbar);
        Rectangle bounds = screen.Bounds;
        if (r.Bottom - r.Top > r.Right - r.Left) { if (Visible) Hide(); placement = "Vertical taskbar unsupported"; return; }
        // Explorer slides auto-hidden taskbars off screen; do not leave the meter floating on the desktop.
        int visibleHeight = Math.Min(r.Bottom, bounds.Bottom) - Math.Max(r.Top, bounds.Top);
        if (visibleHeight < 16) { if (Visible) Hide(); placement = "Taskbar hidden"; return; }
        IntPtr foreground = Native.GetForegroundWindow(); uint pid;
        Native.GetWindowThreadProcessId(foreground, out pid);
        Native.Rect full;
        System.Text.StringBuilder foregroundClass = new System.Text.StringBuilder(256);
        Native.GetClassName(foreground, foregroundClass, foregroundClass.Capacity);
        // A test meter is see-through and lets clicks pass: it stays, so a test ends the same whatever is open on the PC.
        if (!Program.SelfTest && !Program.TestQuiet && !menuOpen && !dragging && !(AutoHides(barBounds, screen.WorkingArea) && Native.IsZoomed(foreground)) && Native.GetWindowRect(foreground, out full)
            && HidesFor(foregroundClass.ToString(), foreground == taskbar || pid == OwnPid, Rectangle.FromLTRB(full.Left, full.Top, full.Right, full.Bottom), bounds, delegate { return IsShellFlyout(pid); })) { if (Visible) Hide(); placement = "Fullscreen app"; return; }
        ScanTaskbar(taskbar, barBounds);   // only now: under a full-screen app Explorer is left in peace
        float scale = 1f;
        try { scale = Native.GetDpiForWindow(taskbar) / 96f; } catch (Exception) { }
        if (scale <= 0) scale = 1f;
        string upText = RateText(rate.Up), downText = RateText(rate.Down);
        int width = MeasureWidth(scale, upText, downText), height = Math.Min(r.Bottom - r.Top, (int)(34 * scale));
        IntPtr notification = Native.FindWindowEx(taskbar, IntPtr.Zero, "TrayNotifyWnd", null);
        Native.Rect nr;
        int edge = notification != IntPtr.Zero && Native.GetWindowRect(notification, out nr) && nr.Left > r.Left ? nr.Left : r.Right - (int)((primary == null ? 235 : 120) * scale);
        int y = r.Top + ((r.Bottom - r.Top) - height) / 2;
        Rectangle[] controls = layout.For(taskbar, barBounds, Milliseconds);
        if (controls == null) { if (Visible) Hide(); placement = "Waiting for taskbar layout"; return; }
        List<Rectangle> obstacles = new List<Rectangle>(controls);
        // Keep the entire notification area free, including spaces between its buttons.
        obstacles.Add(Rectangle.FromLTRB(edge, r.Top, r.Right, r.Bottom));
        anchorX = edge - width - (int)(8 * scale);
        int x = TaskbarSpace.Fit(Rectangle.FromLTRB(r.Left,r.Top,r.Right,r.Bottom), y, height, width,
            anchorX + MyOffset, obstacles, dragging ? (int?)Left : null);
        if (x == int.MinValue) { if (Visible) Hide(); placement = "No empty taskbar space"; return; }
        Rectangle nextBounds = new Rectangle(x, y, width, height);
        if (Bounds != nextBounds) Bounds = nextBounds;
        // An owned top-level window stays above its owner when Explorer raises the taskbar.
        // Keep a separate layered window; do not reparent it into Explorer's child hierarchy.
        bool attached = Attach(Handle, taskbar);
        // Never in the middle of a drag; a drag whose end was missed (the button is up again) doesn't count.
        if ((!dragging || MouseButtons == MouseButtons.None) && attachment.Renew(attached, Milliseconds)) { MakeWindowAgain(); Attach(Handle, taskbar); }
        placement = "Primary taskbar overlay";
        // Redraw only when something visible changed (previously every 250 ms).
        RefreshTheme(Stopwatch.GetTimestamp());
        if (trayDirty && primary == null) UpdateTrayIcon();
        string renderKey = string.Join("|", new[] { nextBounds.ToString(), DarkText().ToString(), ColumnKey(), pointCell.ToString(CultureInfo.InvariantCulture), tourCell.ToString(CultureInfo.InvariantCulture), FanKey(), ShownKey(upText, downText) });
        if (!Visible || renderKey != lastRenderKey) lastRenderKey = RenderLayered() ? renderKey : null;
        if (!Visible) Show();
        RaiseMeter();
    }
    // A new window for the same meter (see Attachment). Hidden first, so Place() draws and shows it the usual way.
    void MakeWindowAgain() {
        Program.TestLog("the meter's window is made again");
        if (Visible) Hide();
        if (dragging) Cursor = Cursors.Default;
        dragging = pressed = moved = false;
        RecreateHandle();
        lastRenderKey = null;
        hoverGeneration++; querying = false; lastQuery = 0;   // figures on their way to the old window may never arrive: measured again
    }
    // A taskbar that hides by itself reserves no room, so every maximized window covers the whole screen and looks like a
    // full-screen app. There the taskbar itself tells: it is on the screen only when somebody asked for it.
    internal static bool AutoHides(Rectangle bar, Rectangle work) { return Rectangle.Intersect(bar, work).Height > bar.Height / 2; }
    // Hide for a fullscreen app on this monitor, but keep the meter over ordinary maximized windows, the desktop, the
    // taskbar, the app's own windows and Windows' own panels (Start, Search; asked only when everything else fits).
    internal static bool HidesFor(string cls, bool own, Rectangle window, Rectangle screen, Func<bool> shellFlyout) {
        if (own || cls == "Progman" || cls == "WorkerW" || cls == "Shell_TrayWnd" || cls == "Shell_SecondaryTrayWnd") return false;
        return window.Left <= screen.Left && window.Top <= screen.Top && window.Right >= screen.Right && window.Bottom >= screen.Bottom && !shellFlyout();
    }
    // Asked 4 times a second while a full-screen app is in front, so the answer for the same program is remembered.
    static uint flyoutPid;
    static bool flyoutAnswer;
    static bool IsShellFlyout(uint pid) {
        if (pid == flyoutPid && pid != 0) return flyoutAnswer;
        bool answer = false;
        try {
            using (Process process = Process.GetProcessById((int)pid)) {
                string name = process.ProcessName;
                answer = name == "StartMenuExperienceHost" || name == "SearchHost" || name == "ShellExperienceHost";
            }
        } catch (Exception) { return false; }   // the program closed in between: not a flyout, and nothing to remember
        flyoutPid = pid; flyoutAnswer = answer;
        return answer;
    }
    void OnShellEvent(IntPtr hook, uint eventType, IntPtr window, int objectId, int childId, uint thread, uint time) {
        if (window == IntPtr.Zero || childId != 0 || IsDisposed) return;
        var name = new System.Text.StringBuilder(128);
        Native.GetClassName(window, name, name.Capacity);
        string cls = name.ToString();
        if (eventType != 3 && cls != "ForegroundStaging" && cls != "Shell_TrayWnd" && cls != "Windows.UI.Core.CoreWindow" && cls != "#32768") return;
        layout.Want();
        RaiseMeter();
        raiseFrom = Stopwatch.GetTimestamp(); raiseStep = 0;
        stackingTimer.Stop(); stackingTimer.Interval = RaiseSchedule[0]; stackingTimer.Start();
    }
    internal int raiseCalls;   // SetWindowPos calls actually made (for measuring)
    void RaiseMeter() {
        if (!Visible || !IsHandleCreated || menuOpen) return;
        // GW_HWNDPREV (3): nothing above us means we are already the top window, so there is nothing to do.
        if (Native.GetWindow(Handle, 3) == IntPtr.Zero) return;
        raiseCalls++;
        Native.Raise(Handle);
    }
    void ScanTaskbar(IntPtr taskbar, Rectangle barBounds) {
        // Each scan costs Explorer and this app about 18 ms; TaskbarLayout decides when the next one is due.
        int scan = layout.Begin(taskbar, barBounds, Milliseconds);
        if (scan == 0) return;
        ThreadPool.QueueUserWorkItem(delegate {
            Rectangle[] found = null;
            try { found = TaskbarScan.Controls(taskbar, OwnPid).ToArray(); }
              catch (COMException) { }              // the usual answers of a busy Explorer: try again at the next scan
              catch (InvalidCastException) { }
              catch (InvalidOperationException) { }
              catch (TimeoutException) { }
              catch (ArgumentException) { }
              catch (Exception e) { Program.Trouble("taskbar scan", e); }   // anything else is recorded, and never ends the app
            finally { layout.End(scan, barBounds, found, Milliseconds); }
        });
    }
    internal bool Settled { get { return Visible && layout.Known; } }
    public bool VerifyLayout(int offset) {
        MyOffset = offset; Place();
        Rectangle[] controls = layout.Latest;
        return Visible && controls != null && !controls.Any(r => r.IntersectsWith(Bounds));
    }
    // One drawing surface per meter, kept between frames and rebuilt only when the size changes
    // (previously a new WPF bitmap, pixel array, GDI+ bitmap and GDI bitmap were made for every redraw).
    System.Windows.Media.Imaging.RenderTargetBitmap surface;
    byte[] surfacePixels;
    IntPtr surfaceDc, surfaceBitmap, surfaceOld, surfaceBits;
    int surfaceWidth, surfaceHeight;
    void EnsureSurface() {
        if (surface != null && surfaceWidth == Width && surfaceHeight == Height) return;
        FreeSurface();
        surface = new System.Windows.Media.Imaging.RenderTargetBitmap(Width, Height, 96, 96, Media.PixelFormats.Pbgra32);
        surfacePixels = new byte[Width * 4 * Height];
        surfaceWidth = Width; surfaceHeight = Height;
        IntPtr screen = Native.GetDC(IntPtr.Zero);
        try {
            surfaceDc = Native.CreateCompatibleDC(screen);
            if (surfaceDc == IntPtr.Zero) throw new System.ComponentModel.Win32Exception();
            Native.BitmapInfoHeader info = new Native.BitmapInfoHeader();
            info.Size = Marshal.SizeOf(typeof(Native.BitmapInfoHeader));
            info.Width = Width; info.Height = -Height;   // negative: rows run top to bottom, like the WPF pixels
            info.Planes = 1; info.BitCount = 32;
            surfaceBitmap = Native.CreateDIBSection(screen, ref info, 0, out surfaceBits, IntPtr.Zero, 0);
            if (surfaceBitmap == IntPtr.Zero || surfaceBits == IntPtr.Zero) throw new System.ComponentModel.Win32Exception();
            surfaceOld = Native.SelectObject(surfaceDc, surfaceBitmap);
            if (surfaceOld == IntPtr.Zero) throw new System.ComponentModel.Win32Exception();
        } catch (Exception) {
            // Windows refused (for example while graphics memory is short). Leave nothing half-built, so the
            // next frame asks again instead of failing on every redraw from now on.
            FreeSurface();
            throw;
        } finally { Native.ReleaseDC(IntPtr.Zero, screen); }
    }
    void FreeSurface() {
        if (surfaceOld != IntPtr.Zero) Native.SelectObject(surfaceDc, surfaceOld);
        if (surfaceBitmap != IntPtr.Zero) Native.DeleteObject(surfaceBitmap);
        if (surfaceDc != IntPtr.Zero) Native.DeleteDC(surfaceDc);
        surfaceOld = surfaceBitmap = surfaceDc = surfaceBits = IntPtr.Zero;
        surface = null; surfacePixels = null; surfaceWidth = surfaceHeight = 0;
    }
    // Draws the meter into the reused surface and returns its premultiplied BGRA pixels.
    byte[] RenderPixels() {
        EnsureSurface();
        var visual = new Media.DrawingVisual();
        Media.TextOptions.SetTextFormattingMode(visual, Media.TextFormattingMode.Display);
        Media.TextOptions.SetTextRenderingMode(visual, Media.TextRenderingMode.Grayscale);
        using (Media.DrawingContext drawing = visual.RenderOpen()) DrawMeter(drawing);
        surface.Clear();
        surface.Render(visual);
        byte[] pixels = surfacePixels;
        surface.CopyPixels(pixels, Width * 4, 0);
        // The compositor can round very low alpha down at glyph boundaries.
        // Preserve the full rectangular mouse target after rasterization.
        for (int alpha = 3; alpha < pixels.Length; alpha += 4) {
            if (pixels[alpha] == 0) pixels[alpha] = 1;
        }
        return pixels;
    }
    // Self-test: the reused surface must hold exactly what a fresh render produces.
    internal bool SurfaceMatches() {
        RenderLayered(); RenderLayered();   // twice, so the second frame is drawn over a used surface
        byte[] shown = new byte[surfacePixels.Length];
        Native.GdiFlush();
        Marshal.Copy(surfaceBits, shown, 0, shown.Length);
        byte[] fresh = (byte[])RenderPixels().Clone();
        if (shown.Length != fresh.Length) return false;
        for (int i = 0; i < shown.Length; i++) if (shown[i] != fresh[i]) return false;
        return true;
    }
    public Bitmap RenderBitmap() {
        byte[] pixels = RenderPixels();
        int stride = Width * 4;
        Bitmap bitmap = new Bitmap(Width, Height, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
        var data = bitmap.LockBits(new Rectangle(0, 0, Width, Height), System.Drawing.Imaging.ImageLockMode.WriteOnly, bitmap.PixelFormat);
        try {
            for (int row = 0; row < Height; row++) Marshal.Copy(pixels, row * stride, IntPtr.Add(data.Scan0, row * data.Stride), stride);
        } finally { bitmap.UnlockBits(data); }
        return bitmap;
    }
    // UpdateLayeredWindow presents the complete alpha bitmap atomically. Ordinary
    // WinForms background/paint passes must not erase it during mouse interactions.
    protected override void OnPaintBackground(PaintEventArgs e) { }
    protected override void OnPaint(PaintEventArgs e) { }
    // False when this frame could not be drawn; the next one tries again.
    bool RenderLayered() {
        if (!IsHandleCreated || Width <= 0 || Height <= 0) return false;
        byte[] pixels;
        try { pixels = RenderPixels(); }
        catch (Exception e) { Program.Trouble("drawing", e); return false; }
        Native.GdiFlush();
        Marshal.Copy(pixels, 0, surfaceBits, pixels.Length);
        IntPtr screen = Native.GetDC(IntPtr.Zero);
        try {
            Native.Position position = new Native.Position(Left, Top), origin = new Native.Position(0,0);
            Native.Dimensions size = new Native.Dimensions(Width,Height);
            Native.Blend blend = new Native.Blend { Operation=0, Flags=0, Alpha=(byte)(Program.TestQuiet || Program.SelfTest ? 0 : 255), Format=1 };   // a quiet live test and the self-test draw nothing on screen
            // Windows can refuse for a moment (a display change, a locked screen): skip this frame, the next one draws again.
            return Native.UpdateLayeredWindow(Handle, screen, ref position, ref size, surfaceDc, ref origin, 0, ref blend, 2);
        } finally { Native.ReleaseDC(IntPtr.Zero, screen); }
    }
    static readonly Dictionary<uint, Media.SolidColorBrush> Brushes = new Dictionary<uint, Media.SolidColorBrush>();
    static Media.SolidColorBrush Solid(byte a, byte r, byte g, byte b) {
        uint key = ((uint)a << 24) | ((uint)r << 16) | ((uint)g << 8) | b;
        lock (Brushes) {
            Media.SolidColorBrush brush;
            if (!Brushes.TryGetValue(key, out brush)) {
                brush = new Media.SolidColorBrush(Media.Color.FromArgb(a, r, g, b));
                brush.Freeze();
                Brushes[key] = brush;
            }
            return brush;
        }
    }
    // Values turn amber from 80% and red from 92% so heavy load stands out at a glance.
    Media.Brush LoadBrush(string text, Media.Brush normal) {
        int value;
        if (!int.TryParse(text.TrimEnd('%'), NumberStyles.Integer, CultureInfo.InvariantCulture, out value)) return normal;
        if (!settings.ColorAlerts) return normal;
        if (value >= 92) return DarkText() ? Solid(255, 200, 30, 30) : Solid(255, 255, 95, 95);
        if (value >= 80) return DarkText() ? Solid(255, 150, 80, 0) : Solid(255, 255, 185, 60);   // darker amber on light: 5.3:1 (was 4.2:1)
        return normal;
    }
    // Hover highlight (audit finding 11): the Windows 11 taskbar's own highlight behind the pair under the mouse, so the
    // meter shows it can be pointed at. Redrawn only when the pointer moves to another pair.
    int pointCell = -1;
    internal void PointAt(int cell) {
        if (dragging || !Visible) cell = -1;
        if (cell == pointCell) return;
        pointCell = cell;
        if (IsHandleCreated && Width > 0 && Height > 0) { RenderLayered(); lastRenderKey = null; }
    }
    // Where the highlight sits: the pair's own column, one row, 4 px beyond the words on each side (half the gap to the next pair).
    internal Rectangle HighlightBounds(int cell) {
        int[] lefts, rights;
        ColumnEdges(out lefts, out rights);
        int left = lefts[cell / 2], right = rights[cell / 2];
        if (cell == FanCell) { int high = Math.Min(Height, right - left); return new Rectangle(left, (Height - high) / 2, right - left, high); }   // the button itself
        int side = Math.Max(1, Math.Min(colGapPx / 2 - 1, (int)Math.Round(4 * (meterFont != null ? meterFont.Size / 12f : 1f)))), half = Height / 2;
        return Rectangle.FromLTRB(Math.Max(0, left - side), cell % 2 == 0 ? 0 : half, Math.Min(Width, right + side), cell % 2 == 0 ? half : Height);
    }
    string FanKey() { return !ColumnShown(4) ? "" : CoolerBoost.Now + (CoolerBoost.Busy ? "+" : "") + (CoolerBoost.Silent ? "?" : "") + (CoolerBoost.Now == CoolerBoost.State.On ? Fluent.Accent(!DarkText()).ToArgb().ToString(CultureInfo.InvariantCulture) : ""); }
    // The fan button. Off: a fan as grey as the labels; pointed at or being switched: Windows' highlight and full strength;
    // on: a tile in the accent colour, as a switched-on tile in Windows' own quick settings; no answer: a question mark in place of the blades.
    static readonly Media.Geometry Blade = Media.Geometry.Parse("M-1.1,-1.2 C-4.2,-2.6 -5,-6 -2.2,-6.9 C1,-7.8 4.4,-6.3 4.9,-3.4 C3.4,-4.3 1.6,-3.4 1.4,-0.8 Z");
    void DrawFan(Media.DrawingContext drawing, Media.Brush bright, Media.Brush dim) {
        Rectangle tile = HighlightBounds(FanCell);
        double round = 4 * (meterFont != null ? meterFont.Size / 12f : 1f), size = tile.Height * 19 / 28.0;
        fanVersion = CoolerBoost.Version; fanDrawn = CoolerBoost.Now;
        bool on = fanDrawn == CoolerBoost.State.On, awake = pointCell == FanCell || CoolerBoost.Busy;
        Wpf.Rect area = new Wpf.Rect(tile.X, tile.Y, tile.Width, tile.Height);
        Media.Brush ink = awake ? bright : dim;
        if (on) {
            Color accent = Fluent.Accent(!DarkText());
            drawing.DrawRoundedRectangle(Solid((byte)(awake ? 215 : 255), accent.R, accent.G, accent.B), null, area, round, round);
            ink = BlackOn(accent, !DarkText()) ? Solid(255, 0, 0, 0) : Solid(255, 255, 255, 255);
        } else if (awake) drawing.DrawRoundedRectangle(DarkText() ? Solid(10, 0, 0, 0) : Solid(15, 255, 255, 255), null, area, round, round);
        drawing.PushTransform(new Media.TranslateTransform(tile.X + tile.Width / 2.0, tile.Y + tile.Height / 2.0));
        drawing.PushTransform(new Media.ScaleTransform(size / 20, size / 20));
        drawing.DrawEllipse(null, new Media.Pen(ink, 1.35), new Wpf.Point(0, 0), 9.2, 9.2);
        if (CoolerBoost.Silent && !CoolerBoost.Busy) {
            Media.FormattedText mark = new Media.FormattedText("?", CultureInfo.InvariantCulture, Wpf.FlowDirection.LeftToRight, MeterTypeface, 13, ink, 1.0);
            drawing.DrawText(mark, new Wpf.Point(-mark.Width / 2, -mark.Height / 2));
        } else {
            for (int i = 0; i < 3; i++) { drawing.PushTransform(new Media.RotateTransform(i * 120)); drawing.DrawGeometry(ink, null, Blade); drawing.Pop(); }
            drawing.DrawEllipse(ink, null, new Wpf.Point(0, 0), 1.7, 1.7);
        }
        drawing.Pop(); drawing.Pop();
    }
    // Black on the accent colour of a dark taskbar and white on that of a light one, as Windows does, unless the accent is so
    // dark or so light that an icon would drop under 3:1 (WCAG's relative luminance 0.1 and 0.3).
    internal static bool BlackOn(Color c, bool dark) {
        Func<byte, double> line = delegate(byte part) { double v = part / 255.0; return v <= 0.03928 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4); };
        return 0.2126 * line(c.R) + 0.7152 * line(c.G) + 0.0722 * line(c.B) > (dark ? 0.1 : 0.3);
    }
    void DrawMeter(Media.DrawingContext drawing) {
        Media.Color ink = DarkText() ? Media.Color.FromRgb(20,20,25) : Media.Colors.White;
        Media.Brush brush = Solid(255, ink.R, ink.G, ink.B);
        // Labels and arrows are dimmed so the numbers carry the emphasis.
        // On a light taskbar 59% strength measured 4.4:1, under the 4.5:1 minimum for small text; 69% gives 6.1:1.
        Media.Brush dim = Solid((byte)(DarkText() ? 175 : 150), ink.R, ink.G, ink.B);
        // Windows passes clicks through zero-alpha pixels in layered windows.
        // Alpha 1 (out of 255) keeps the whole rectangle interactive while the
        // background remains visually transparent, including between the rows.
        drawing.DrawRectangle(new Media.SolidColorBrush(Media.Color.FromArgb(1,0,0,0)), null, new Wpf.Rect(0,0,Width,Height));
        int lit = pointCell >= 0 ? pointCell : tourCell;   // the pair under the pointer, or the one the tour is talking about
        if (ColumnShown(4)) DrawFan(drawing, brush, dim);
        if (lit >= 0 && lit != FanCell && CellVisible(lit)) {
            // White at 6% on a dark taskbar, black at 4% on a light one, corners rounded 4 px: as Windows draws it.
            Rectangle spot = HighlightBounds(lit);
            double round = 4 * (meterFont != null ? meterFont.Size / 12f : 1f);
            drawing.DrawRoundedRectangle(DarkText() ? Solid(10, 0, 0, 0) : Solid(15, 255, 255, 255), null, new Wpf.Rect(spot.X, spot.Y, spot.Width, spot.Height), round, round);
        }
        Font font = meterFont ?? Font;
        int half = Height / 2;
        string up = RateText(rate.Up);
        string down = RateText(rate.Down);
        string cpu = hardware.Cpu, gpu = hardware.Gpu, ram = hardware.Ram, vram = hardware.Vram;
        int[] left, right;
        ColumnEdges(out left, out right);
        int netLeft = left[0], netRight = right[0], hwLeft = left[1], hwRight = right[1], memLeft = left[2];
        if (settings.ShowNetwork) {
            DrawText(drawing, "↑", netLeft, 0, half, font.Size, dim, false);
            DrawText(drawing, "↓", netLeft, half, half, font.Size, dim, false);
            DrawText(drawing, up, netRight, 0, half, font.Size, brush, true);
            DrawText(drawing, down, netRight, half, half, font.Size, brush, true);
        }
        if (ColumnShown(1)) {
            // Labels end on one shared line; each number starts innerPx after its own label.
            int labelEnd = hwLeft + labelHardware, valueStart = labelEnd + innerPx;
            DrawText(drawing, "CPU", labelEnd, 0, half, font.Size, dim, true);
            DrawText(drawing, "GPU", labelEnd, half, half, font.Size, dim, true);
            if (settings.ShowCpuGpu) {
                DrawText(drawing, cpu, valueStart, 0, half, font.Size, LoadBrush(cpu, brush), false);
                DrawText(drawing, gpu, valueStart, half, half, font.Size, LoadBrush(gpu, brush), false);
            }
            if (settings.ShowPower) {   // behind the percentages the watts line up on the right; alone they follow their label
                bool after = settings.ShowCpuGpu;
                DrawText(drawing, hardware.CpuPower, after ? hwRight : valueStart, 0, half, font.Size, brush, after);
                DrawText(drawing, hardware.GpuPower, after ? hwRight : valueStart, half, half, font.Size, brush, after);
            }
        }
        if (settings.ShowMemory) {
            int labelEnd = memLeft + labelMemory, valueStart = labelEnd + innerPx;
            DrawText(drawing, "RAM", labelEnd, 0, half, font.Size, dim, true);
            DrawText(drawing, "VRAM", labelEnd, half, half, font.Size, dim, true);
            DrawText(drawing, ram, valueStart, 0, half, font.Size, LoadBrush(ram, brush), false);
            DrawText(drawing, vram, valueStart, half, half, font.Size, LoadBrush(vram, brush), false);
        }
        for (int row = 0; row < settings.Disks.Count; row++) {
            int labelEnd = left[3] + labelDisk;
            string busy = DiskAt(row).Busy;
            DrawText(drawing, DiskKey(row), labelEnd, row * half, half, font.Size, dim, true);
            DrawText(drawing, busy, labelEnd + innerPx, row * half, half, font.Size, LoadBrush(busy, brush), false);
        }
    }
    static void DrawText(Media.DrawingContext drawing, string value, double x, double y, int rowHeight, float size, Media.Brush brush, bool alignRight) {
        var typeface = MeterTypeface;
        var text = new Media.FormattedText(value, CultureInfo.InvariantCulture, Wpf.FlowDirection.LeftToRight, typeface, size, brush, 1.0);
        text.TextAlignment = alignRight ? Wpf.TextAlignment.Right : Wpf.TextAlignment.Left;
        drawing.DrawText(text, new Wpf.Point(Math.Round(x), Math.Round(y + (rowHeight - text.Height) / 2)));
    }
}
// One step of the first-run tour: a sentence and what it points at.
public sealed class TourStep {
    public string Text = "";
    public int Target = Tour.WholeMeter;   // the whole meter, a pair (0 upload ... 5 VRAM), or the tray icon
    public bool Question;                  // the last step asks whether to start with Windows
}
// The first-run tour's steps, when it shows and where its card goes (look A, chosen by Ali on 2026-12-03).
public static class Tour {
    public const int WholeMeter = -1, TrayIcon = 6;
    public const string StartButton = "Start with Windows", NotNow = "Not now";
    // Four steps, plus a fifth that offers Start with Windows when it is still off. The icon step names the ^ arrow
    // when Windows has tucked the icon away under it.
    public static List<TourStep> Steps(bool startsWithWindows, bool iconTuckedAway) {
        List<TourStep> steps = new List<TourStep>();
        Action<string, int> add = delegate(string text, int target) { TourStep step = new TourStep(); step.Text = text; step.Target = target; steps.Add(step); };
        add("This is TaskbarNet. Top row: upload, processor, memory. Bottom row: download, graphics card, graphics memory.", WholeMeter);
        add("Point at any number to see the top three apps using it.", 1);
        add("Right-click the meter for settings. Drag it to move it.", WholeMeter);
        add(iconTuckedAway ? "If the meter ever hides, TaskbarNet's icon under the ^ arrow still shows every number." : "If the meter ever hides, this icon by the clock still shows every number.", TrayIcon);
        if (!startsWithWindows) { add("Want it here every time you sign in?", WholeMeter); steps[steps.Count - 1].Question = true; }
        return steps;
    }
    // Only on a fresh install: no settings yet, never seen, and not on a start that shows What's new.
    internal static bool ShouldShow(bool settingsExisted, bool seen, bool whatsNew) { return !settingsExisted && !seen && !whatsNew; }
    // The card sits centred over its target and inside the screen, with a gap for the pointer between it and the
    // taskbar; the pointer's tip sits right over the target, or as near as the card's rounded corners allow.
    internal static Rectangle Place(Size card, int targetX, Rectangle bar, Rectangle screen, float scale, out Point tip, out bool above) {
        above = bar.Top > screen.Top + screen.Height / 2;
        int edge = (int)Math.Round(8 * scale), notch = TourNotch.Tall(scale), corner = (int)Math.Round(8 * scale) + TourNotch.Wide(scale) / 2;
        int x = Math.Max(screen.Left + edge, Math.Min(targetX - card.Width / 2, screen.Right - edge - card.Width));
        int tipY = above ? bar.Top - (int)Math.Round(2 * scale) : bar.Bottom + (int)Math.Round(2 * scale);
        int y = above ? tipY - notch - card.Height : tipY + notch;
        tip = new Point(Math.Max(x + corner, Math.Min(targetX, x + card.Width - corner)), tipY);
        return new Rectangle(x, y, card.Width, card.Height);
    }
}
// The tour card's pointer: a small triangle in the card's colour, its slanted sides in the card's border colour.
// A separate see-through window (per-pixel alpha), so the card can keep Windows' rounded corners and border.
// Clicks pass through it.
sealed class TourNotch : Form {
    public static int Wide(float scale) { return (int)Math.Round(18 * scale); }
    public static int Tall(float scale) { return (int)Math.Round(9 * scale); }
    public TourNotch() { FormBorderStyle = FormBorderStyle.None; ShowInTaskbar = false; StartPosition = FormStartPosition.Manual; AutoScaleMode = AutoScaleMode.None; }
    protected override bool ShowWithoutActivation { get { return true; } }
    protected override CreateParams CreateParams { get { CreateParams c = base.CreateParams; c.ExStyle |= 0x00080000 | 0x20 | 0x08000000 | 0x80 | 0x8; return c; } }
    // The triangle as a picture (also used by the self-test): pointing down when the card is above the taskbar.
    internal static Bitmap Picture(bool dark, float scale, bool down) {
        int w = Wide(scale), h = Tall(scale) + 1;   // one extra row overlaps the card's edge, hiding its border there
        Bitmap picture = new Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using (Graphics g = Graphics.FromImage(picture)) {
            g.SmoothingMode = SmoothingMode.AntiAlias; g.PixelOffsetMode = PixelOffsetMode.Half;
            PointF a = new PointF(0, down ? 0 : h), b = new PointF(w, down ? 0 : h), apex = new PointF(w / 2f, down ? h - 1 : 1);
            using (SolidBrush fill = new SolidBrush(Fluent.Back(dark))) g.FillPolygon(fill, new[] { a, b, apex });
            using (Pen line = new Pen(Fluent.Line(dark), Math.Max(1f, (float)Math.Round(scale)))) { g.DrawLine(line, a, apex); g.DrawLine(line, b, apex); }
        }
        return picture;
    }
    public void Draw(Point at, bool dark, float scale, bool down) {
        using (Bitmap picture = Picture(dark, scale, down)) {
            Bounds = new Rectangle(at, picture.Size);
            if (!IsHandleCreated) CreateHandle();
            IntPtr screen = Native.GetDC(IntPtr.Zero), memory = Native.CreateCompatibleDC(screen), bitmap = picture.GetHbitmap(Color.FromArgb(0)), old = Native.SelectObject(memory, bitmap);
            try {
                Native.Position position = new Native.Position(at.X, at.Y), origin = new Native.Position(0, 0);
                Native.Dimensions size = new Native.Dimensions(picture.Width, picture.Height);
                Native.Blend blend = new Native.Blend { Operation = 0, Flags = 0, Alpha = (byte)(TourCard.Quiet ? 0 : 255), Format = 1 };
                Native.UpdateLayeredWindow(Handle, screen, ref position, ref size, memory, ref origin, 0, ref blend, 2);
            } finally { Native.SelectObject(memory, old); Native.DeleteObject(bitmap); Native.DeleteDC(memory); Native.ReleaseDC(IntPtr.Zero, screen); }
        }
    }
}
// The tour card: the hover popup's look (Windows 11 surface, rounded corners, 14 px text), a sentence, then "Skip tour",
// the step dots, Back and Next. On the last step: "Not now" and "Start with Windows". It does not take the keyboard
// when it appears; once clicked it answers to the arrow keys, Enter and Escape like any window.
public sealed class TourCard : Form {
    readonly List<TourStep> steps;
    readonly bool light;
    readonly float scale;
    Font bodyFont, smallFont;
    internal readonly DialogLabel sentence = new DialogLabel();
    internal readonly DialogButton skip = new DialogButton(), back = new DialogButton(), next = new DialogButton(), notNow = new DialogButton(), start = new DialogButton();
    readonly TourNotch notch = new TourNotch();
    internal Rectangle dots;
    internal bool keyboardUsed, Started;
    int index;
    public Action<TourStep> StepShown;
    public Action<bool> Finished;   // true: "Start with Windows" was chosen
    // Test-only: the card really opens and runs, but see-through and off-screen.
    internal static bool Quiet;
    public int Index { get { return index; } }
    public TourStep Current { get { return steps[index]; } }
    public int Count { get { return steps.Count; } }
    int S(float v) { return (int)Math.Round(v * scale); }
    internal TourCard(List<TourStep> tourSteps, bool lightTheme, float fixedScale) {
        steps = tourSteps; light = lightTheme; scale = fixedScale > 0 ? fixedScale : 1f;
        bool dark = !light;
        FormBorderStyle = FormBorderStyle.None; StartPosition = FormStartPosition.Manual; AutoScaleMode = AutoScaleMode.None;
        ShowInTaskbar = false; DoubleBuffered = true; Text = "TaskbarNet tour"; BackColor = Fluent.Back(dark);
        AccessibleRole = AccessibleRole.Dialog; AccessibleName = "TaskbarNet tour";
        bodyFont = Fluent.Text(14 * scale, FontStyle.Regular); smallFont = Fluent.Text(13 * scale, FontStyle.Regular);
        sentence.Font = bodyFont; sentence.ForeColor = Fluent.Ink(dark);
        skip.Text = "Skip tour"; skip.Kind = DialogButton.Look.Link; skip.AccessibleRole = AccessibleRole.Link; skip.Cursor = Cursors.Hand; skip.Font = smallFont;
        back.Text = "Back"; next.Text = "Next"; notNow.Text = Tour.NotNow; start.Text = Tour.StartButton;
        next.Kind = start.Kind = DialogButton.Look.Main;
        foreach (DialogButton button in new[] { back, next, notNow, start }) button.Font = bodyFont;
        skip.Click += delegate { Finish(false); };
        back.Click += delegate { Go(index - 1); };
        next.Click += delegate { if (index < steps.Count - 1) Go(index + 1); else Finish(false); };
        notNow.Click += delegate { Finish(false); };
        start.Click += delegate { Finish(true); };
        int order = 0;
        foreach (Control control in new Control[] { sentence, skip, back, next, notNow, start }) {
            control.BackColor = Fluent.Back(dark); control.TabIndex = order++; Controls.Add(control);
            DialogButton button = control as DialogButton;
            if (button != null) { button.Light = light; button.Zoom = scale; button.KeyboardUsed = delegate { return keyboardUsed; }; }
        }
        if (Quiet) Opacity = 0;
        Arrange();
    }
    protected override bool ShowWithoutActivation { get { return true; } }
    // Always on top through the window style, not Form.TopMost, which would take the keyboard (see HoverCard).
    protected override CreateParams CreateParams { get { CreateParams c = base.CreateParams; c.ExStyle |= 0x80 | 0x8 | (Quiet ? 0x08000000 : 0); return c; } }
    internal bool TakesKeyboardWhenShown { get { return !ShowWithoutActivation || TopMost; } }
    protected override void OnHandleCreated(EventArgs e) { base.OnHandleCreated(e); Fluent.Round(Handle, Fluent.Line(!light)); }
    protected override void Dispose(bool disposing) {
        if (disposing) { notch.Dispose(); bodyFont.Dispose(); smallFont.Dispose(); }
        base.Dispose(disposing);
    }
    protected override void OnFormClosed(FormClosedEventArgs e) { notch.Hide(); base.OnFormClosed(e); }
    // Shows the first step. The meter places the card through MoveTo, which also shows it.
    public void Begin() { Started = true; Go(0); }
    internal void GoTo(int step) { Go(step); }
    void Go(int step) {
        index = Math.Max(0, Math.Min(steps.Count - 1, step));
        Arrange();
        AccessibleDescription = "Step " + (index + 1) + " of " + steps.Count + ". " + Current.Text;
        if (StepShown != null) StepShown(Current);
        if (ContainsFocus && keyboardUsed) { DialogButton main = Current.Question ? start : next; main.Select(); }
    }
    void Finish(bool startWithWindows) {
        if (IsDisposed) return;
        Action<bool> done = Finished; Finished = null;
        Close();
        if (done != null) done(startWithWindows);
    }
    // Places the card over targetX, its pointer touching the taskbar.
    public void MoveTo(int targetX, Rectangle bar, Rectangle screen) {
        Point tip; bool above;
        Rectangle where = Tour.Place(Size, targetX, bar, screen, scale, out tip, out above);
        if (Quiet) where.Location = new Point(-32000, -32000);
        if (Bounds != where) Bounds = where;
        if (!Visible) Show();
        int w = TourNotch.Wide(scale);
        Point at = Quiet ? new Point(-32000, -32000) : new Point(tip.X - w / 2, above ? where.Bottom - 1 : tip.Y);
        // Redrawn only when it moves (the meter calls this four times a second).
        if (!notch.Visible || at != notchAt || above != NotchAbove) {
            notch.Draw(at, !light, scale, above);
            if (!notch.Visible) notch.Show();
            // The pointer sits on top of the card's lower edge.
            Native.SetWindowPos(notch.Handle, new IntPtr(-1), 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010);
            notchAt = at;
        }
        NotchTip = tip; NotchAbove = above;
    }
    Point notchAt;
    internal Point NotchTip; internal bool NotchAbove;
    internal int NotchTipX { get { return NotchTip.X; } }
    // Hidden while the meter is hidden (a full-screen app in front), and back with it.
    public void Away() { if (Visible) Hide(); if (notch.Visible) notch.Hide(); }
    void Arrange() {
        int pad = S(16), width = S(380), inner = width - pad * 2, ring = DialogButton.Ring(scale);
        TourStep step = steps[index];
        sentence.Text = sentence.AccessibleName = step.Text;
        sentence.Bounds = new Rectangle(pad, pad, inner, DialogLabel.HeightOf(step.Text, bodyFont, inner));
        int y = sentence.Bottom + S(16), right = width - pad + ring;
        bool last = index == steps.Count - 1;
        next.Text = last ? "Done" : "Next";
        foreach (DialogButton button in new[] { skip, back, next, notNow, start }) button.Visible = VisibleWanted(button);
        foreach (DialogButton button in new[] { step.Question ? start : next, step.Question ? notNow : back }) {
            if (!VisibleWanted(button)) continue;
            int wide = Math.Max(S(80), TextRenderer.MeasureText(button.Text, bodyFont, Size.Empty, TextFormatFlags.NoPadding | TextFormatFlags.SingleLine).Width + S(32)) + ring * 2;
            right -= wide;
            button.Bounds = new Rectangle(right, y - ring, wide, S(32) + ring * 2);
            right -= S(8) - ring * 2;
        }
        int left = pad;
        if (VisibleWanted(skip)) {
            int words = TextRenderer.MeasureText(skip.Text, smallFont, Size.Empty, TextFormatFlags.NoPadding | TextFormatFlags.SingleLine).Width;
            skip.Bounds = new Rectangle(pad - ring - S(4), y, words + ring * 2 + S(8), S(32));
            left = skip.Right + S(8);
        }
        // The step dots: the current one a wider pill in the accent colour, so it differs in shape as well as colour.
        int dot = S(6), gap = S(6), across = (steps.Count - 1) * (dot + gap) + S(16);
        int room = right + ring - S(8) - left;
        int start0 = VisibleWanted(skip) ? left + Math.Max(0, (room - across) / 2) : pad;
        dots = new Rectangle(start0, y + S(16) - dot / 2, across, dot);
        ClientSize = new Size(width, y + S(32) + pad);
        Invalidate(true);
    }
    // Self-test: everything inside the card, nothing overlapping, no text cut off, the dots in the free space.
    internal bool LayoutOk() {
        int ring = DialogButton.Ring(scale);
        Rectangle all = new Rectangle(Point.Empty, ClientSize);
        List<Rectangle> footer = new List<Rectangle> { dots };
        foreach (DialogButton button in new[] { skip, back, next, notNow, start }) if (VisibleWanted(button)) footer.Add(Rectangle.Inflate(button.Bounds, button.Kind == DialogButton.Look.Link ? 0 : -ring, button.Kind == DialogButton.Look.Link ? 0 : -ring));
        if (!all.Contains(sentence.Bounds) || footer.Any(r => !all.Contains(r) || r.Top < sentence.Bottom)) return false;
        for (int i = 0; i < footer.Count; i++) for (int j = i + 1; j < footer.Count; j++) if (footer[i].IntersectsWith(footer[j])) return false;
        if (sentence.Height < DialogLabel.HeightOf(sentence.Text, sentence.Font, sentence.Width)) return false;
        foreach (string line in DialogLabel.Lines(sentence.Text, sentence.Font, sentence.Width))
            if (TextRenderer.MeasureText(line, sentence.Font, Size.Empty, TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix).Width > sentence.Width) return false;
        foreach (DialogButton button in new[] { back, next, notNow, start })
            if (VisibleWanted(button) && TextRenderer.MeasureText(button.Text, button.Font, Size.Empty, TextFormatFlags.NoPadding | TextFormatFlags.SingleLine).Width > button.Width - ring * 2 - S(8)) return false;
        return true;
    }
    // Control.Visible reads false for every child of a window never shown, so the self-test asks the layout's own rule.
    internal bool VisibleWanted(DialogButton button) {
        TourStep step = steps[index]; bool last = index == steps.Count - 1;
        if (button == skip) return !step.Question && !last;
        if (button == back) return !step.Question && index > 0;
        if (button == next) return !step.Question;
        return step.Question;
    }
    internal void Press(DialogButton button) { button.Press(); }
    protected override bool ProcessCmdKey(ref Message msg, Keys keyData) {
        if (keyData == Keys.Tab || keyData == (Keys.Tab | Keys.Shift)) { if (!keyboardUsed) { keyboardUsed = true; Invalidate(true); } return base.ProcessCmdKey(ref msg, keyData); }
        if (keyData == Keys.Escape) { Finish(false); return true; }
        if (keyData == Keys.Right && !Current.Question) { keyboardUsed = true; next.Press(); return true; }
        if (keyData == Keys.Left && index > 0 && !Current.Question) { keyboardUsed = true; back.Press(); return true; }
        if (keyData == Keys.Enter) { DialogButton focused = ActiveControl as DialogButton; if (focused != null && focused.Visible) focused.Press(); else (Current.Question ? start : next).Press(); return true; }
        return base.ProcessCmdKey(ref msg, keyData);
    }
    protected override void OnPaint(PaintEventArgs e) {
        Graphics g = e.Graphics;
        bool dark = !light;
        g.Clear(Fluent.Back(dark));
        g.SmoothingMode = SmoothingMode.AntiAlias; g.PixelOffsetMode = PixelOffsetMode.Half;
        int dot = dots.Height, gap = S(6), x = dots.Left;
        for (int i = 0; i < steps.Count; i++) {
            int w = i == index ? S(16) : dot;
            using (GraphicsPath pill = Fluent.Rounded(new RectangleF(x, dots.Top, w, dot), dot / 2f))
            using (SolidBrush brush = new SolidBrush(i == index ? Fluent.Accent(dark) : Fluent.Dim(dark))) g.FillPath(brush, pill);
            x += w + gap;
        }
    }
    // A picture of the card without showing it (self-test and the off-screen picture helper).
    internal Bitmap Snapshot() {
        IntPtr own = Handle;
        foreach (Control control in Controls) { IntPtr h = control.Handle; }
        Bitmap picture = new Bitmap(ClientSize.Width, ClientSize.Height, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        DrawToBitmap(picture, new Rectangle(Point.Empty, ClientSize));
        return picture;
    }
}
// The installer's pictures, drawn by the same code as the icon so they always match it. Build.ps1 asks the fresh
// build for them (--make-installer-art) and hands them to NSIS. The look Ali chose ("On your taskbar", 2026-12-03):
// a light Windows page whose top is a close-up of a dark taskbar with the meter on it, a thin ice-blue line under
// it, and colour only in the icon. Each picture is drawn once per Windows scaling, so it stays sharp; the installer
// picks the one for the screen (installer\LookPages.nsh). Sizes are those of the NSIS window at 100%.
public static class InstallerArt {
    public static readonly Color Graphite = Color.FromArgb(0x1E, 0x22, 0x27), Desk = Color.FromArgb(0x2D, 0x33, 0x3B), Edge = Color.FromArgb(0x47, 0x4F, 0x5A), Quiet = Color.FromArgb(0xC3, 0xCB, 0xD3);
    public static readonly int[] Scales = { 100, 125, 150, 175, 200, 250 };
    public const int BannerWidth = 497, BannerHeight = 111, TileSize = 56, HeaderWidth = 150, HeaderHeight = 57;
    public static void Write(string folder) {
        Directory.CreateDirectory(folder);
        foreach (int percent in Scales) {
            float scale = percent / 100f;
            using (Bitmap banner = Banner(scale)) banner.Save(Path.Combine(folder, "banner-" + percent + ".bmp"), System.Drawing.Imaging.ImageFormat.Bmp);
            using (Bitmap tile = Tile(scale)) tile.Save(Path.Combine(folder, "icon-" + percent + ".bmp"), System.Drawing.Imaging.ImageFormat.Bmp);
            using (Bitmap header = Header(scale)) header.Save(Path.Combine(folder, "header-" + percent + ".bmp"), System.Drawing.Imaging.ImageFormat.Bmp);
        }
    }
    // NSIS wants 24-bit pictures without see-through parts. Everything is drawn in 100% measures and scaled as it is drawn.
    static Bitmap Canvas(int width, int height, float scale, Color back, out Graphics g) {
        Bitmap picture = new Bitmap(Math.Max(1, (int)Math.Round(width * scale)), Math.Max(1, (int)Math.Round(height * scale)), System.Drawing.Imaging.PixelFormat.Format24bppRgb);
        g = Graphics.FromImage(picture);
        g.SmoothingMode = SmoothingMode.AntiAlias; g.PixelOffsetMode = PixelOffsetMode.Half; g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
        g.Clear(back);
        g.ScaleTransform(scale, scale);
        return picture;
    }
    static readonly StringFormat Tight = MakeTight();
    static StringFormat MakeTight() { StringFormat format = new StringFormat(StringFormat.GenericTypographic); format.FormatFlags |= StringFormatFlags.MeasureTrailingSpaces | StringFormatFlags.NoWrap; return format; }
    // Draws words with their left edge at x (or their right edge, when rightEdge is set) and returns where they end.
    static float Put(Graphics g, string words, Font font, Color colour, float x, float y, bool rightEdge) {
        float width = g.MeasureString(words, font, 10000, Tight).Width;
        if (rightEdge) x -= width;
        using (SolidBrush brush = new SolidBrush(colour)) g.DrawString(words, font, brush, x, y, Tight);
        return x + width;
    }
    // The top of the first and the last page: the meter as it will sit on a dark taskbar, with sample readings.
    internal static Bitmap Banner(float scale) {
        Graphics g;
        Bitmap picture = Canvas(BannerWidth, BannerHeight, scale, Desk, out g);
        using (g)
        using (Font number = new Font("Segoe UI", 16.5f, FontStyle.Bold, GraphicsUnit.Pixel))
        using (Font label = new Font("Segoe UI", 15f, FontStyle.Regular, GraphicsUnit.Pixel)) {
            const float top = 44, first = 53, second = 77;   // where the taskbar starts, and its two rows of words
            using (GraphicsPath bar = Fluent.Rounded(new RectangleF(-30, top, BannerWidth + 30, 120), 12)) {
                using (SolidBrush fill = new SolidBrush(Graphite)) g.FillPath(fill, bar);
                using (Pen rim = new Pen(Edge, 1f)) g.DrawPath(rim, bar);
            }
            // Upload and download.
            float x = Put(g, "↑", label, Color.White, 28, first, false) + 6;
            x = Put(g, "0.42", number, Color.White, x, first - 1, false);
            Put(g, " MB/s", label, Color.White, x, first, false);
            x = Put(g, "↓", label, Color.White, 28, second, false) + 6;
            x = Put(g, "12.80", number, Color.White, x, second - 1, false);
            Put(g, " MB/s", label, Color.White, x, second, false);
            // Processor and graphics card, then memory: labels end on one line, the numbers start right after it.
            Put(g, "CPU", label, Quiet, 166, first, true); Put(g, "23%", number, Color.White, 172, first - 1, false);
            Put(g, "GPU", label, Quiet, 166, second, true); Put(g, "41%", number, Color.White, 172, second - 1, false);
            Put(g, "RAM", label, Quiet, 257, first, true); Put(g, "58%", number, Color.White, 263, first - 1, false);
            Put(g, "VRAM", label, Quiet, 257, second, true); Put(g, "13%", number, Color.White, 263, second - 1, false);
            // The corner of the taskbar every Windows user knows: the arrow, two small icons and the time.
            using (Pen divider = new Pen(Edge, 1.5f)) g.DrawLine(divider, 308, 56, 308, 100);
            using (Font icons = new Font("Segoe Fluent Icons", 19f, FontStyle.Regular, GraphicsUnit.Pixel)) {
                if (icons.Name == "Segoe Fluent Icons") {
                    Put(g, ((char)0xE70E).ToString(), icons, Color.White, 322, 68, false);   // arrow up
                    Put(g, ((char)0xE7F4).ToString(), icons, Color.White, 352, 68, false);   // screen
                    Put(g, ((char)0xE767).ToString(), icons, Color.White, 382, 68, false);   // sound
                }
            }
            Put(g, "10:24 AM", label, Color.White, BannerWidth - 16, 67, true);
        }
        return picture;
    }
    // The app icon on the page's white, beside the name.
    internal static Bitmap Tile(float scale) {
        Graphics g;
        Bitmap picture = Canvas(TileSize, TileSize, scale, Color.White, out g);
        using (g) using (Bitmap icon = AppIcon.Draw(picture.Width)) { g.ResetTransform(); g.DrawImageUnscaled(icon, 0, 0); }
        return picture;
    }
    // The strip across the top of the "Installing" and "Remove" pages: graphite, with the icon at its right end.
    internal static Bitmap Header(float scale) {
        Graphics g;
        Bitmap picture = Canvas(HeaderWidth, HeaderHeight, scale, Graphite, out g);
        int edge = (int)Math.Round(36 * scale);
        using (g) using (Bitmap icon = AppIcon.Draw(edge)) { g.ResetTransform(); g.DrawImageUnscaled(icon, picture.Width - edge - (int)Math.Round(14 * scale), (picture.Height - edge) / 2); }
        return picture;
    }
}
static class Program {
    // Version history is in PROJECT.md. 1.0.0 = first build, 1.0.1 = taskbar-scan memory leak fix.
    public const string Version = "1.7.0";
    public const string Author = "Ali Chehade Farhat";
    // The app's page on GitHub (owner/name). The update check and the links in About use it, and nothing else goes online.
    public const string Repo = "alistotleLB/TaskbarNet";
    public static bool SelfTest;
    public static bool KeepAdminAsked;   // started with --keep-admin (see Meter.AskForNetwork)
    public static bool StartupOffAsked;   // started with --startup-off (see Meter.SetStartup)
    static bool OffAsked(string[] args) { return args.Length > 1 && args[0] == "--relaunch" && args.Contains(Meter.StartupOffSwitch); }
    static bool KeepAsked(string[] args) { return args.Length > 1 && args[0] == "--relaunch" && args.Contains(Meter.KeepAdminSwitch); }
    // The one name Windows knows the app by: the single-copy lock, the startup entries, the settings folder and the
    // installer's record. A test build (Build.ps1 -TestId) gets another name, so it can be installed, updated and
    // removed beside the real app without touching it. The words people read stay "TaskbarNet".
#if TESTID
    public const string Id = "TaskbarNetTest";
    // Switches for a live test, kept in HKCU\Software\TaskbarNetTest. They exist only in a test build:
    // Quiet=0 (show the test meter; without it a test build never puts anything on screen), Root (a folder that
    // counts as protected), Feed (a local address in place of GitHub), AutoUpdate=1 (press "Restart to update" by
    // itself), Log (a file that records what happened).
    public static string TestSetting(string name) {
        try { using (RegistryKey key = Registry.CurrentUser.OpenSubKey(@"Software\" + Id)) return key == null ? "" : Convert.ToString(key.GetValue(name, "")); }
        catch (Exception) { return ""; }
    }
    public static readonly bool TestQuiet = TestSetting("Quiet") != "0";
    public static readonly bool TestBuild = true;
    public static void TestLog(string line) {
        try { string file = TestSetting("Log"); if (file.Length > 0) File.AppendAllText(file, DateTime.Now.ToString("HH:mm:ss.fff") + " " + Version + " " + line + "\r\n"); } catch (Exception) { }
    }
#else
    public const string Id = "TaskbarNet";
    public static string TestSetting(string name) { return ""; }
    public static readonly bool TestQuiet = false;
    public static readonly bool TestBuild = false;
    public static void TestLog(string line) { }
#endif
    // ---- The safety net's record ----
    // Unexpected errors are written to errors.log beside the settings (at most five a day from each place, so that one that
    // keeps coming back never hides another; the file is kept under 100 KB).
    // A portable copy running as administrator saves nothing, so it writes nothing either. The self-test only counts them.
    public static int Troubles;
    public static string LastTrouble = "", LastStack = "";
    public static void Trouble(string where, Exception e) {
        Interlocked.Increment(ref Troubles);
        LastStack = e == null ? "" : e.ToString(); LastTrouble = where + ": " + (e == null ? "unknown" : e.GetType().Name + ": " + e.Message);
        TestLog("trouble: " + LastTrouble);
        if (SelfTest || !Worth(noted, where, DateTime.Now)) return;
        try {
            string settings = Meter.SettingsPath;
            if (settings.Length == 0) return;
            string log = Path.Combine(Path.GetDirectoryName(settings), "errors.log");
            if (File.Exists(log) && new FileInfo(log).Length > 100000) File.Delete(log);
            if (!File.Exists(log)) { File.WriteAllText(log, ""); PrivateFile.Keep(log); }
            File.AppendAllText(log, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + " " + Version + " " + where + "\r\n" + (e == null ? "" : e.ToString()) + "\r\n\r\n");
        } catch (Exception) { }
    }
    static readonly Dictionary<string, int> noted = new Dictionary<string, int>();
    internal static bool Worth(Dictionary<string, int> counts, string where, DateTime now) {
        string day = now.ToString("yyyy-MM-dd ", CultureInfo.InvariantCulture);
        lock (counts) {
            foreach (string old in counts.Keys.Where(key => !key.StartsWith(day, StringComparison.Ordinal)).ToArray()) counts.Remove(old);
            int had;
            counts.TryGetValue(day + where, out had);
            counts[day + where] = had + 1;
            return had < 5;
        }
    }
    // ---- Whose taskbar this is ----
    [DllImport("wtsapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool WTSQuerySessionInformationW(IntPtr server, int session, int what, out IntPtr buffer, out int bytes);
    [DllImport("wtsapi32.dll")] static extern void WTSFreeMemory(IntPtr memory);
    // The account name of the person signed in to this Windows session (WTSUserName = 5); "" when Windows can't say.
    static string SignedInPerson() {
        try {
            int session;
            using (Process me = Process.GetCurrentProcess()) session = me.SessionId;
            IntPtr buffer; int bytes;
            if (!WTSQuerySessionInformationW(IntPtr.Zero, session, 5, out buffer, out bytes) || buffer == IntPtr.Zero) return "";
            try { return Marshal.PtrToStringUni(buffer) ?? ""; } finally { WTSFreeMemory(buffer); }
        } catch (Exception) { return ""; }
    }
    // Compares account names without the PC or domain part. When Windows can't say who is signed in, the meter runs.
    internal static bool SamePerson(string signedIn, string running) {
        if (string.IsNullOrEmpty(signedIn) || string.IsNullOrEmpty(running)) return true;
        string mine = running.Substring(running.LastIndexOf('\\') + 1);
        return string.Equals(signedIn.Trim(), mine.Trim(), StringComparison.OrdinalIgnoreCase);
    }
    [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr OpenProcess(uint access, bool inherit, uint id);
    [DllImport("advapi32.dll", SetLastError = true)] static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr handle);
    // The account id of the program that draws the taskbar (Explorer); null when Windows doesn't let us see it.
    internal static SecurityIdentifier TaskbarOwner() {
        IntPtr bar = Native.FindWindow("Shell_TrayWnd", null), process = IntPtr.Zero, token = IntPtr.Zero;
        if (bar == IntPtr.Zero) return null;
        try {
            uint pid;
            Native.GetWindowThreadProcessId(bar, out pid);
            process = OpenProcess(0x1000, false, pid);   // PROCESS_QUERY_LIMITED_INFORMATION
            if (process == IntPtr.Zero || !OpenProcessToken(process, 0x0008, out token)) return null;   // TOKEN_QUERY
            using (WindowsIdentity owner = new WindowsIdentity(token)) return owner.User;
        } catch (Exception) { return null; }
        finally { if (token != IntPtr.Zero) CloseHandle(token); if (process != IntPtr.Zero) CloseHandle(process); }
    }
    // By account id when Windows shows whose taskbar it is (a renamed account still matches); otherwise by the account
    // name of the session; when neither can be told, the meter runs.
    static bool ForSignedInPerson() {
        string running; SecurityIdentifier me;
        try { using (WindowsIdentity identity = WindowsIdentity.GetCurrent()) { running = identity.Name; me = identity.User; } } catch (Exception) { return true; }
        SecurityIdentifier owner = TaskbarOwner();
        if (owner != null && me != null) return owner.Equals(me);
        return SamePerson(SignedInPerson(), running);
    }
    // Code 27: the fixes from the technical audit of 4 December 2026 (1.3.1).
    // Code 37: what the audit of 1.5.0 found, without a meter.
    static int SecondAuditCheck() {
        // An app's share of the graphics card: its processes together on the busiest part of it, and never above 100%.
        Func<int, string> game = pid => pid < 10 ? "game" : "other";
        string card = "_luid_0x0_0x1_phys_0_eng_";
        Dictionary<string, ProcessUsage.Group> shares = ProcessUsage.GpuByApp(Counted("pid_1" + card + "0_engtype_3D", 60, "pid_2" + card + "1_engtype_Copy", 50, "pid_3" + card + "0_engtype_3D", 20, "pid_11" + card + "0_engtype_3D", 90, "pid_12" + card + "0_engtype_3D", 40), game);
        if (Math.Abs(shares["game"].Sum - 80) > 0.01 || shares["game"].Count != 3 || shares["other"].Sum != 100 || shares["other"].Count != 2) return 37;
        // A taskbar that hides by itself reserves no room on its screen.
        Rectangle bar = new Rectangle(0, 1040, 1920, 40);
        if (!Meter.AutoHides(bar, new Rectangle(0, 0, 1920, 1080)) || !Meter.AutoHides(bar, new Rectangle(0, 0, 1920, 1078)) || Meter.AutoHides(bar, new Rectangle(0, 0, 1920, 1040))) return 37;
        // Mobile broadband is a real connection, after cable and Wi-Fi. A chosen adapter that is gone gives way to the automatic choice.
        if (Sampler.Rank(NetworkInterfaceType.Ethernet) != 0 || Sampler.Rank(NetworkInterfaceType.Wireless80211) != 1 || Sampler.Rank(NetworkInterfaceType.Wwanpp) != 2 || Sampler.Rank(NetworkInterfaceType.Wwanpp2) != 2 || Sampler.Rank(NetworkInterfaceType.Tunnel) != 3) return 37;
        string[] here = { "{a}", "{b}" };
        if (Sampler.Existing("{b}", here) != "{b}" || Sampler.Existing("{c}", here) != "auto" || Sampler.Existing("physical", here) != "physical" || Sampler.Existing("auto", new string[0]) != "auto") return 37;
        // Two drive letters of one disk; not two disks, nor a drive that is only partly on the other one's disk.
        if (DiskList.Double(new[] { "C:", "D:" }, new[] { "0 C: D:", "1 E:" }) != "D:" || DiskList.Double(new[] { "C:", "E:" }, new[] { "0 C: D:", "1 E:" }) != "" || DiskList.Double(new[] { "C:", "D:" }, new[] { "0 C: D:", "1 D:" }) != "" || DiskList.Double(new[] { "C:", "D:" }, new[] { "0 C: D:", "1 C:" }) != "" || DiskList.Double(new[] { "C:", "Z:" }, new[] { "0 C:" }) != "") return 37;
        // Switched off in Task Manager is off.
        if (!Meter.EntryOn("x", null) || !Meter.EntryOn("x", new byte[] { 2, 0 }) || Meter.EntryOn("x", new byte[] { 3, 0 }) || Meter.EntryOn(null, null)) return 37;
        // The sign-in task: there, switched off, for a program that is gone, and Windows not answering (which is never "none").
        string me = Meter.MySid(), exe = Application.ExecutablePath;
        Func<string, string, string> task = (program, on) => "<Task><Triggers><LogonTrigger><Enabled>true</Enabled></LogonTrigger></Triggers><Principals><Principal id=\"Author\"><UserId>" + me + "</UserId><RunLevel>HighestAvailable</RunLevel></Principal></Principals><Settings><Enabled>" + on + "</Enabled></Settings><Actions><Exec><Command>" + program + "</Command></Exec></Actions></Task>";
        Func<string, string> asked = Meter.ReadTask;
        try {
            Meter.ReadTask = name => name == Meter.TaskName ? task(exe, "true") : ""; if (!Meter.HasTask()) return 37;
            Meter.ReadTask = name => name == Meter.TaskName ? task(exe, "false") : ""; if (Meter.HasTask()) return 37;
            Meter.ReadTask = name => name == Meter.TaskName ? task(exe + ".gone", "true") : ""; if (Meter.HasTask()) return 37;
            Meter.ReadTask = delegate { throw new IOException("busy"); };
            bool threw = false; try { Meter.HasTask(); } catch (IOException) { threw = true; }
            if (!threw) return 37;
        } finally { Meter.ReadTask = asked; }
        if (!Meter.SwitchedOn(task(exe, "true")) || Meter.SwitchedOn(task(exe, "true").Replace("<LogonTrigger><Enabled>true", "<LogonTrigger><Enabled>false"))) return 37;
        if (Meter.TaskXml("TaskbarNet self-test, no such task") != "" || !Meter.NoSuchTask(new FileNotFoundException()) || Meter.NoSuchTask(new UnauthorizedAccessException()) || Meter.NoSuchTask(null)) return 37;
        if (!OffAsked(new[] { "--relaunch", Meter.StartupOffSwitch }) || OffAsked(new[] { "--relaunch" }) || OffAsked(new[] { Meter.StartupOffSwitch })) return 37;
        if (!Install.StartsCopy("\"C:\\A\\TaskbarNet.exe\"", @"c:\a\taskbarnet.exe") || Install.StartsCopy("\"C:\\B\\TaskbarNet.exe\"", @"C:\A\TaskbarNet.exe") || Install.StartsCopy("", "")) return 37;
        // An update that was started and didn't arrive is told once.
        Settings kept = new Settings();
        if (Meter.UpdateMissed(kept) != "") return 37;
        kept.UpdatingTo = "99.0.0"; if (Meter.UpdateMissed(kept) != "99.0.0" || Meter.UpdateMissed(kept) != "") return 37;
        kept.UpdatingTo = Program.Version; if (Meter.UpdateMissed(kept) != "" || kept.UpdatingTo != "") return 37;
        // A meter that has run for 25 days and more is still "already running"; one that starts this very moment is not.
        if (!Meter.SayAlreadyRunning(true, 0, unchecked((int)(25L * 86400000))) || Meter.SayAlreadyRunning(true, 1001, 1000)) return 37;
        // errors.log: five a day from one place, whatever else happens.
        Dictionary<string, int> counts = new Dictionary<string, int>(); DateTime noon = new DateTime(2026, 12, 24, 12, 0, 0);
        for (int i = 0; i < 9; i++) if (Worth(counts, "scan", noon) != (i < 5)) return 37;
        if (!Worth(counts, "other", noon) || !Worth(counts, "scan", noon.AddDays(1)) || counts.Count != 1) return 37;
        // Which files the app may set permissions on: its own, in its own folder.
        string home = @"C:\Program Files\TaskbarNet", person = "S-1-5-21-1-2-3-1001";
        if (!PrivateFile.Ours(home + @"\settings-" + person + ".xml", home) || !PrivateFile.Ours(home + @"\data-use-" + person + ".xml.tmp", home) || !PrivateFile.Ours(home + @"\errors.log", home)
            || PrivateFile.Ours(home, home) || PrivateFile.Ours(home + @"\TaskbarNet.exe", home) || PrivateFile.Ours(home + @"\sub\errors.log", home) || PrivateFile.Ours(@"C:\Users\Sam\errors.log", home) || PrivateFile.Ours("errors.log", "")) return 37;
        if (PrivateFile.PersonOf(home + @"\settings-" + person + ".xml") != person || PrivateFile.PersonOf(home + @"\errors.log") != me) return 37;
        string folder = Path.Combine(Path.GetTempPath(), "TaskbarNet-selftest2-" + Process.GetCurrentProcess().Id), real = Path.Combine(folder, "real"), link = Path.Combine(folder, "link");
        try {
            Directory.CreateDirectory(real);
            string secret = Path.Combine(real, "secret.xml");
            using (new FileStream(secret, FileMode.Create, FileAccess.Write, FileShare.None)) PrivateFile.Limit(secret, new SecurityIdentifier(me));   // while it is being written, before there is anything in it
            System.Security.AccessControl.AuthorizationRuleCollection rules = File.GetAccessControl(secret).GetAccessRules(true, true, typeof(SecurityIdentifier));
            List<string> who = rules.Cast<System.Security.AccessControl.AuthorizationRule>().Select(rule => rule.IdentityReference.Value).ToList();
            if (who.Count != 3 || rules.Cast<System.Security.AccessControl.AuthorizationRule>().Any(rule => rule.IsInherited) || !who.Contains(me) || !who.Contains("S-1-5-18") || !who.Contains("S-1-5-32-544")) return 37;
            // Removing: a file, an empty folder; never through a folder that was pointed somewhere else, and never a full folder.
            string victim = Path.Combine(real, "data-use.xml"), plain = Path.Combine(folder, "plain.xml");
            File.WriteAllText(victim, "x"); File.WriteAllText(plain, "x");
            ProcessStartInfo join = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/c mklink /J \"" + link + "\" \"" + real + "\""); join.UseShellExecute = false; join.CreateNoWindow = true; join.RedirectStandardOutput = true;
            using (Process made = Process.Start(join)) { made.StandardOutput.ReadToEnd(); made.WaitForExit(); }
            if (!File.Exists(Path.Combine(link, "data-use.xml"))) return 37;
            if (SureDelete.Remove(Path.Combine(link, "data-use.xml")) || !File.Exists(victim)) return 37;
            if (!SureDelete.Remove(plain) || File.Exists(plain) || SureDelete.Remove(plain) || SureDelete.Remove(real) || !File.Exists(victim) || SureDelete.Remove("")) return 37;
            // What the uninstaller takes from the person's folders, and what it leaves.
            string roaming = Path.Combine(folder, "roaming"), local = Path.Combine(folder, "local"), mine = Path.Combine(roaming, Program.Id), update = Path.Combine(local, Program.Id, "update");
            Directory.CreateDirectory(mine); Directory.CreateDirectory(update);
            foreach (string name in new[] { "data-use.xml", "data-use.xml.tmp", "settings.xml" }) File.WriteAllText(Path.Combine(mine, name), "x");
            File.WriteAllText(Path.Combine(update, "TaskbarNet-Setup-9.9.9.exe"), "x");
            Install.LeaveFolders(roaming, local);
            if (Directory.GetFiles(mine).Length != 1 || !File.Exists(Path.Combine(mine, "settings.xml")) || Directory.Exists(Path.Combine(local, Program.Id)) || !Directory.Exists(local)) return 37;
            // Downloads of two accounts in one folder: each clears away its own and the old kind, never the other's.
            Directory.CreateDirectory(update);
            foreach (string name in new[] { "TaskbarNet-Setup-" + me + "-1.5.1.exe", "TaskbarNet-Setup-1.4.0.exe", "TaskbarNet-Setup-S-1-5-21-9-9-9-9-1.5.1.exe" }) File.WriteAllText(Path.Combine(update, name), "x");
            if (Updates.OwnSetups(update).Count != 2 || Updates.OwnSetups(update).Any(file => file.Contains("S-1-5-21-9-9-9-9-"))) return 37;
        } finally { try { if (Directory.Exists(link)) Directory.Delete(link); Directory.Delete(folder, true); } catch (Exception) { } }
        // Saving away from the window's thread, on a slow disk: nobody waits, the newest always wins, nothing older follows it,
        // the same twice is written once, and a save that failed is tried again.
        SettingsKeeper keeper = new SettingsKeeper(); List<int> written = new List<int>(); bool full = false; int complaints = 0;
        using (ManualResetEvent disk = new ManualResetEvent(false)) {
            keeper.Write = delegate(string to, byte[] content) { disk.WaitOne(5000); if (content[0] == 10) Thread.Sleep(150); if (full) throw new IOException("full"); lock (written) written.Add(content[0]); };
            Action<Exception> failed = delegate { Interlocked.Increment(ref complaints); };
            Action settled = delegate { for (int i = 0; i < 500 && !keeper.Idle; i++) Thread.Sleep(10); };
            Stopwatch quick = Stopwatch.StartNew();
            keeper.Save("x", new byte[] { 1 }, failed);
            Thread.Sleep(50); for (byte i = 2; i < 9; i++) keeper.Save("x", new[] { i }, failed);
            if (quick.ElapsedMilliseconds > 2000) return 37;
            disk.Set(); settled();
            if (written.Count > 2 || written.Last() != 8) return 37;
            int had = written.Count; keeper.Save("x", new byte[] { 8 }, failed); settled(); if (written.Count != had) return 37;
            full = true; keeper.Save("x", new byte[] { 9 }, failed); settled(); full = false;
            keeper.Save("x", new byte[] { 9 }, failed); settled(); if (complaints != 1 || written.Last() != 9) return 37;
            // The app ends while a save is under way and another one waits.
            disk.Reset(); keeper.Save("x", new byte[] { 10 }, failed); Thread.Sleep(50); keeper.Save("x", new byte[] { 11 }, failed);
            ThreadPool.QueueUserWorkItem(delegate { Thread.Sleep(100); disk.Set(); });
            keeper.SaveNow("x", new byte[] { 12 }); settled();
            if (written.Last() != 12) return 37;
        }
        // An "&" in a name takes its place in the popup.
        using (HoverCard popup = new HoverCard()) using (Font words = new Font("Segoe UI Variable Small", 13f, FontStyle.Regular, GraphicsUnit.Pixel)) {
            string ands = new string('&', 60);
            popup.SetContent("Download · 1.00 MB/s", new List<UsageRow>(), "", ands, 13f, false, 1f);
            if (popup.Width < TextRenderer.MeasureText(ands, words, Size.Empty, TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix).Width) return 37;
        }
        // Midnight passes with the window open: what was read before it is only a part of that day, and says so.
        bool quietBefore = AppDialog.Quiet; AppDialog.Quiet = true;
        try {
            using (DataWindow window = new DataWindow(false, 1f)) {
                DateTime day = new DateTime(2026, 12, 20); DayUse[] days = new DayUse[DayChart.Columns];
                days[DayChart.Columns - 1] = new DayUse { Day = "2026-12-20", Down = 5000000 };
                window.SetDays(days, day, true);
                if (window.chart.Days[DayChart.Columns - 1].Partial) return 37;
                window.SetDays(new DayUse[DayChart.Columns], day.AddDays(1), true);
                DayUse yesterday = window.chart.Days[DayChart.Columns - 2];
                if (yesterday == null || !yesterday.Partial || days[DayChart.Columns - 1].Partial) return 37;
                // The look once a minute: a day that couldn't be read keeps "Try again" meanwhile, and pressing it says "reading".
                ManualResetEvent hold = new ManualResetEvent(false);   // not disposed: the reading may still wait for it
                window.Source = delegate { hold.WaitOne(5000); };
                if (!window.CanRetry) return 37;
                window.Read(true); if (!window.CanRetry) return 37;
                window.Read(false); if (window.CanRetry) return 37;
                hold.Set();
            }
        } finally { AppDialog.Quiet = quietBefore; }
        return 0;
    }
    // Code 37 too: what needs a meter.
    static int MeterFixesCheck(Meter m) {
        // A drag whose end nobody told: over, and the meter no longer follows the pointer.
        bool locked = m.Choices.Locked; m.Choices.Locked = false;
        try {
            m.Grab(); if (!m.Dragging) return 37;
            m.LoseMouse(); if (m.Dragging) return 37;
            if (m.Pressed) return 37;   // and letting go later is no click
        } finally { m.Choices.Locked = locked; }
        // A reading that is switched off changes nothing on the meter.
        Settings s = m.Choices; HardwareUsage h = m.Readings;
        bool net = s.ShowNetwork, hw = s.ShowCpuGpu, mem = s.ShowMemory, power = s.ShowPower; string ram = h.Ram, cpu = h.Cpu;
        try {
            s.ShowNetwork = true; s.ShowCpuGpu = true; s.ShowMemory = false; s.ShowPower = false;
            string before = m.ShownKey("1", "2");
            h.Ram = "77%"; if (m.ShownKey("1", "2") != before) return 37;
            h.Cpu = before.Contains("3%") ? "88%" : "3%"; if (m.ShownKey("1", "2") == before || m.ShownKey("1", "3") == m.ShownKey("1", "2")) return 37;
            s.ShowNetwork = false; if (m.ShownKey("1", "3") != m.ShownKey("1", "2")) return 37;
            // Memory unknown is a dash, without "0.0 GB of 0.0 GB".
            h.Ram = "—"; if (m.TitleFor(4) != "RAM · —") return 37;
        } finally { s.ShowNetwork = net; s.ShowCpuGpu = hw; s.ShowMemory = mem; s.ShowPower = power; h.Ram = ram; h.Cpu = cpu; }
        if (m.FooterFor(1, 3).IndexOf("Apps: all connections · Today", StringComparison.Ordinal) != 0 || m.FooterFor(1, 0).IndexOf("Today", StringComparison.Ordinal) != 0) return 37;
        return 0;
    }
    static int AuditFixesCheck() {
        // The safety net records an error and lets the caller carry on.
        int before = Troubles;
        Trouble("self-test", new TimeoutException("a made-up error"));
        if (Troubles != before + 1 || LastTrouble.IndexOf("TimeoutException", StringComparison.Ordinal) < 0) return 27;
        Troubles = before; LastTrouble = "";
        // Settings: the newest READABLE file wins; a damaged one in the saving place is kept as settings.bad.xml.
        string folder = Path.Combine(Path.GetTempPath(), "TaskbarNet-selftest-" + Process.GetCurrentProcess().Id);
        try {
            Directory.CreateDirectory(folder);
            string good = Path.Combine(folder, "good.xml"), broken = Path.Combine(folder, "settings.xml"), empty = Path.Combine(folder, "empty.xml");
            Settings values = new Settings(); values.Offset = 123; values.Version = 0;
            Meter.WriteSettings(good, values);
            if (File.Exists(good + ".tmp") || new Settings().Version != Meter.SettingsFormat) return 27;
            File.SetLastWriteTimeUtc(good, DateTime.UtcNow.AddMinutes(-10));
            File.WriteAllText(broken, "<Settings><Offset>9");   // cut off half-way, and newer
            File.WriteAllText(empty, "");
            bool found;
            Settings read = Meter.ReadSettings(new[] { broken, good, empty }, broken, out found);
            if (!found || read.Offset != 123 || read.Version != Meter.SettingsFormat || !File.Exists(Path.Combine(folder, "settings.bad.xml"))) return 27;
            read = Meter.ReadSettings(new[] { broken, empty }, "", out found);
            if (found || read.Offset != 0 || read.MonitorOffsets == null) return 27;
            // Of two good files the newer one wins, wherever it stands in the list.
            string second = Path.Combine(folder, "second.xml");
            values.Offset = 456; Meter.WriteSettings(second, values);
            foreach (bool secondNewer in new[] { true, false }) {
                File.SetLastWriteTimeUtc(second, DateTime.UtcNow.AddMinutes(secondNewer ? -5 : -15));   // the first one is ten minutes old
                foreach (string[] order in new[] { new[] { good, second }, new[] { second, good } })
                    if (Meter.ReadSettings(order, "", out found).Offset != (secondNewer ? 456 : 123) || !found) return 27;
            }
            bool threw = false;
            try { Meter.WriteSettings(Path.Combine(folder, "missing", "settings.xml"), values); } catch (Exception) { threw = true; }
            if (!threw || File.Exists(Path.Combine(folder, "missing", "settings.xml.tmp"))) return 27;
        } finally { try { Directory.Delete(folder, true); } catch (Exception) { } }
        // Sign-in tasks: one per person, read from Windows' description.
        if (Meter.TaskNameFor("Ali") != Id + " (Ali)" || Meter.TaskNameFor("a:b*c") != Id + " (abc)" || Meter.TaskNameFor("") != Id + " (user)") return 27;
        string xml = "<Task><Principals><Principal id=\"Author\"><UserId>S-1-5-21-1</UserId><LogonType>InteractiveToken</LogonType><RunLevel>HighestAvailable</RunLevel></Principal></Principals></Task>";
        if (Meter.TaskUser(xml) != "S-1-5-21-1" || !Meter.RunsElevated(xml) || Meter.RunsElevated("<RunLevel>LeastPrivilege</RunLevel>")) return 27;
        if (!Meter.SameAccount("S-1-5-21-1", @"PC\ali", "S-1-5-21-1") || !Meter.SameAccount(@"pc\ALI", @"PC\ali", "S-1") || !Meter.SameAccount("ali", @"PC\ali", "S-1")
            || Meter.SameAccount(@"PC\bob", @"PC\ali", "S-1") || Meter.SameAccount(@"OTHER\ali", @"PC\ali", "S-1") || Meter.SameAccount("", @"PC\ali", "S-1")) return 27;
        // Whose taskbar: the account name without the PC part; when Windows can't say, the meter runs.
        if (!SamePerson("ali", @"PC\Ali") || SamePerson("bob", @"PC\ali") || !SamePerson("", @"PC\ali")) return 27;
        // A test release ("v1.4.0-rc1") is never offered, and never makes the check fail.
        string[] keep = { Updates.Tag, Updates.Latest, Updates.Notes };
        try { if (Updates.Read("{\"tag_name\":\"v99.0.0-rc1\",\"body\":\"x\"}") != Updates.Phase.Current || !Updates.SkippedTestTag || Updates.Latest == "99.0.0-rc1") return 27; }
        catch (Exception) { return 27; }
        Updates.Tag = keep[0]; Updates.Latest = keep[1]; Updates.Notes = keep[2];
        // Loopback written the IPv6 way (::ffff:127.0.0.1 and ::1) is not internet traffic; another address is.
        IntPtr data = Marshal.AllocHGlobal(40);
        try {
            Func<byte[], bool> loop = delegate(byte[] address) {
                for (int i = 0; i < 40; i++) Marshal.WriteByte(data, i, 0);
                for (int i = 0; i < 16; i++) Marshal.WriteByte(data, 8 + i, address[i]);
                return NetworkTrace.IsLoopback(26, data, 40);
            };
            byte[] mapped = new byte[16]; mapped[10] = 0xFF; mapped[11] = 0xFF; mapped[12] = 127; mapped[15] = 1;
            byte[] one = new byte[16]; one[15] = 1;
            byte[] outside = new byte[16]; outside[10] = 0xFF; outside[11] = 0xFF; outside[12] = 8; outside[13] = 8;
            if (!loop(mapped) || !loop(one) || loop(outside)) return 27;
        } finally { Marshal.FreeHGlobal(data); }
        // A long link in release text is cut so it never runs past the edge.
        using (Font font = new Font("Segoe UI", 14f, FontStyle.Regular, GraphicsUnit.Pixel)) {
            List<string> lines = DialogLabel.Lines("See https://github.com/alistotleLB/TaskbarNet/releases/tag/v1.3.1-with-a-very-long-address-indeed for details", font, 200);
            if (lines.Count < 3 || lines.Any(line => TextRenderer.MeasureText(line, font, Size.Empty, TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix).Width > 200)) return 27;
        }
        // A program that does not answer is stopped when the time is up (Task Scheduler's 15 s), not waited for without end.
        Stopwatch waited = Stopwatch.StartNew();
        string said;
        int code = Meter.RunTool(Path.Combine(Environment.SystemDirectory, "PING.EXE"), "-n 8 127.0.0.1", 400, out said);
        if (code != -1 || waited.ElapsedMilliseconds > 4000) return 27;
        return 0;
    }
    // Code 40: the meter goes easy on Explorer's taskbar.
    static int TestTaskbarCare() {
        IntPtr bar = new IntPtr(1), newBar = new IntPtr(2);
        Rectangle place = new Rectangle(0, 1392, 2560, 48);
        Rectangle[] some = { new Rectangle(10, 1392, 40, 48) }, none = new Rectangle[0];
        // Nothing happens: every 2.5 s. Windows open and close all the time: twice a second, never more.
        Func<bool, bool, int> asks = delegate(bool events, bool answers) {
            TaskbarLayout one = new TaskbarLayout(); int count = 0;
            for (long now = 0; now < 20000; now += 50) {
                if (events) one.Want();
                int scan = one.Begin(bar, place, now);
                if (scan != 0) { count++; one.End(scan, place, answers ? some : none, now + 18); }
            }
            return count;
        };
        if (asks(false, true) != 8 || asks(true, true) != 40) return 40;
        // No answers: at 0, 1 and 3 s, then every 2.5 s, whatever happens on the PC.
        if (asks(false, false) != 9 || asks(true, false) != 9) return 40;
        // One question at a time, and an event during it is not lost.
        TaskbarLayout layout = new TaskbarLayout();
        int first = layout.Begin(bar, place, 0);
        layout.Want();
        if (first == 0 || layout.Begin(bar, place, 9000) != 0) return 40;
        layout.End(first, place, some, 9000);
        int second = layout.Begin(bar, place, 9050);
        if (second == 0 || layout.For(bar, place, 9050) != some || layout.For(newBar, place, 9050) != null || layout.For(bar, new Rectangle(0, 0, 9, 9), 9050) != null) return 40;
        // Explorer restarts while that question is still open: the new taskbar is asked about at once (within the usual
        // half second), and the late answer about the old one changes nothing.
        if (layout.Begin(newBar, place, 9100) != 0 || layout.Known) return 40;
        int third = layout.Begin(newBar, place, 9600);
        if (third == 0 || third == second) return 40;
        layout.End(second, place, some, 9700);
        if (layout.Known || layout.Begin(newBar, place, 20000) != 0) return 40;
        layout.End(third, place, some, 20000);
        if (layout.For(newBar, place, 20000) != some) return 40;
        layout.Forget();
        if (layout.Known || layout.For(newBar, place, 20000) != null) return 40;
        // The last answer stays in use while Explorer is silent, but not for good. A pause in asking is not silence.
        layout = new TaskbarLayout(); layout.End(layout.Begin(bar, place, 0), place, some, 0);
        if (layout.For(bar, place, 3600000) != some) return 40;
        for (long now = 2500; now <= 40000; now += 250) {
            int scan = layout.Begin(bar, place, now);
            if (scan != 0) layout.End(scan, place, null, now);
            if ((layout.For(bar, place, now) != null) != (now <= 30000)) return 40;
        }
        // The same when one question hangs, and the answer is welcome when it comes after all.
        layout = new TaskbarLayout(); layout.End(layout.Begin(bar, place, 0), place, some, 0);
        int hanging = layout.Begin(bar, place, 2500);
        if (layout.For(bar, place, 32000) != some || layout.For(bar, place, 33000) != null) return 40;
        layout.End(hanging, place, some, 34000);
        if (layout.For(bar, place, 34000) != some) return 40;
        // The taskbar slides in or changes size: asked again after half a second instead of 2.5.
        layout = new TaskbarLayout(); layout.End(layout.Begin(bar, place, 0), place, some, 0);
        if (layout.Begin(bar, place, 600) != 0 || layout.Begin(bar, new Rectangle(0, 1400, 2560, 48), 650) == 0) return 40;
        // A new window only when the refusal lasts 2 s, and again only after half a minute.
        Attachment tie = new Attachment(); List<long> made = new List<long>();
        for (long now = 0; now < 70000; now += 250) if (tie.Renew(now < 5000 || now == 6000, now)) made.Add(now);
        if (string.Join(",", made.Select(t => t.ToString(CultureInfo.InvariantCulture)).ToArray()) != "8250,38250,68250") return 40;
        // Raising a window leaves the window it belongs to where it is. Three windows that are never shown.
        NativeWindow owner = new NativeWindow(), owned = new NativeWindow(), other = new NativeWindow();
        try {
            foreach (NativeWindow window in new[] { owner, owned, other }) {
                CreateParams p = new CreateParams();
                p.Style = unchecked((int)0x80000000); p.ExStyle = 0x08000088; p.X = p.Y = -9000; p.Width = p.Height = 10;   // a popup: topmost, never active, no taskbar button
                window.CreateHandle(p);
            }
            if (!Native.Attach(owned.Handle, owner.Handle) || Native.GetWindow(owned.Handle, 4) != owner.Handle) return 40;
            Func<IntPtr, IntPtr, bool> above = delegate(IntPtr upper, IntPtr lower) {
                for (int i = 0; i < 20000 && upper != IntPtr.Zero; i++) { upper = Native.GetWindow(upper, 2); if (upper == lower) return true; }
                return false;
            };
            Native.Raise(other.Handle);
            if (!above(other.Handle, owned.Handle) || !above(owned.Handle, owner.Handle)) return 40;
            Native.Raise(owned.Handle);
            if (!above(owned.Handle, other.Handle) || !above(other.Handle, owner.Handle)) return 40;
        } finally { foreach (NativeWindow window in new[] { owned, other, owner }) if (window.Handle != IntPtr.Zero) window.DestroyHandle(); }
        return 0;
    }
    // What's new covers every version since the one the user has or had (code 33), before and after updating.
    static int TestNews() {
        Func<List<VersionNews>, string> versions = delegate(List<VersionNews> list) { return string.Join(" ", list.Select(v => v.Version + ":" + v.Items.Count).ToArray()); };
        // One paragraph per word: H = a version's heading, - = a change, G = the general line among the changes, E = the same at the very end.
        Func<DialogText, string> shape = delegate(DialogText text) { return string.Join(" ", text.News.Select(l => l.Kind == NewsLine.Sort.Heading ? l.Text.Replace("TaskbarNet ", "H") : l.Text != Changelog.General ? "-" : l.Kind == NewsLine.Sort.Closing ? "E" : "G").ToArray()); };
        // Out of order on purpose, with a version after the new one, a heading that is no version, and numbers that sort wrongly as text.
        string log = "# What's new\n\n- not in a version\n\n## 2.1.0 (later)\n\n- z\n\n## 1.9.0 (then)\r\n\r\n- **Nine:** one.\r\n- two\r\n- General performance and stability improvements.\r\n\n## 2.0.0\n\n- ten\n- General performance and stability improvements\n\n## Notes\n\n- not a version\n\n## 1.10.0 (then)\n\n- General performance and stability improvements.\n\n## 1.8.0\n\n- eight\n";
        if (versions(Changelog.Since(log, "1.8.0", "2.0.0")) != "2.0.0:2 1.10.0:1 1.9.0:3" || versions(Changelog.Since(log, "1.9.0", "2.0.0")) != "2.0.0:2 1.10.0:1") return 33;
        if (versions(Changelog.Since(log, "", "1.9.0")) != "1.9.0:3" || versions(Changelog.Since(log, null, "1.9.0")) != "1.9.0:3" || Changelog.Since(log, "2.0.0", "2.0.0").Count != 0 || Changelog.Since(log, "soon", "2.0.0").Count != 0 || Changelog.Since(null, "1.0", "2.0").Count != 0) return 33;
        if (Changelog.Since(log, "", "1.9.0")[0].Items[0] != "Nine: one.") return 33;
        // The words: a heading for each version that has something to say, the general line once and last.
        DialogText said = Say.WhatsNew("2.0.0", "1.8.0", Changelog.Since(log, "1.8.0", "2.0.0"));
        if (said.Heading != "What's new in TaskbarNet 2.0.0" || said.Body != "Everything that's changed since 1.8.0:" || shape(said) != "H2.0.0 - H1.9.0 - - E") return 33;
        if (shape(Say.WhatsNew("1.10.0", "1.8.0", Changelog.Since(log, "1.8.0", "1.10.0"))) != "H1.9.0 - - E") return 33;   // the newest has only the general line
        said = Say.WhatsNew("1.9.0", "1.8.0", Changelog.Since(log, "1.8.0", "1.9.0"));
        if (said.Body.Length != 0 || shape(said) != "- - G") return 33;   // a single version, as before
        if (shape(Say.WhatsNew("1.8.0", "", Changelog.Since(log, "", "1.8.0"))) != "-" || shape(Say.WhatsNew("1.10.0", "1.9.0", Changelog.Since(log, "1.9.0", "1.10.0"))) != "G" || shape(Say.WhatsNew("3.0.0", "", new List<VersionNews>())) != "G") return 33;
        List<VersionNews> quiet = new List<VersionNews> { new VersionNews("1.2", new List<string> { Changelog.General }), new VersionNews("1.1", new List<string>()) };
        if (shape(Say.WhatsNew("1.2", "1.0", quiet)) != "G" || Say.WhatsNew("1.2", "1.0", quiet).Body.Length != 0) return 33;
        said = Say.WhatsNew("1.2", "", new List<VersionNews> { new VersionNews("1.2", new List<string> { new string('x', 900000) }) });
        if (said.News.Count != 1 || said.News[0].Text.Length != 601) return 33;
        // After an update the version before it is written down, and it stays at later starts. Never on a fresh install, nor after going back.
        Settings kept = new Settings();
        if (Meter.NoteVersion(kept, false) || kept.NewsFrom.Length != 0 || kept.LastVersion != Program.Version) return 33;
        kept.LastVersion = "1.2.0";
        if (!Meter.NoteVersion(kept, true) || kept.NewsFrom != "1.2.0" || kept.LastVersion != Program.Version || Meter.NoteVersion(kept, true) || kept.NewsFrom != "1.2.0") return 33;
        kept.LastVersion = "99.0.0";
        if (Meter.NoteVersion(kept, true) || kept.NewsFrom != "1.2.0" || kept.LastVersion != Program.Version) return 33;
        foreach (string unreadable in new[] { "", "soon" }) { Settings old = new Settings(); old.LastVersion = unreadable; if (!Meter.NoteVersion(old, true) || old.NewsFrom != "1.1.1") return 33; }
        string file = Path.Combine(Path.GetTempPath(), "TaskbarNet-selftest-news-" + Process.GetCurrentProcess().Id + ".xml");
        try { bool found; Meter.WriteSettings(file, kept); if (Meter.ReadSettings(new[] { file }, "", out found).NewsFrom != "1.2.0" || !found) return 33; }
        finally { try { File.Delete(file); } catch (Exception) { } }
        // About opens the same list again: the app's own CHANGELOG.md, from this version down to the one after 1.2.0.
        Updates.Reset();
        said = Meter.NewsText("1.2.0");
        List<string> heads = said.News.Where(l => l.Kind == NewsLine.Sort.Heading).Select(l => l.Text).ToList();
        // A version with only the general line has no heading of its own, so the first heading can be an older one.
        string firstHead = Changelog.Since(Changelog.Text, "1.2.0", Program.Version).First(v => v.Items.Any(item => !Changelog.IsGeneral(item))).Version;
        if (said.Heading != "What's new in TaskbarNet " + Program.Version || heads.Count < 5 || Changelog.Since(Changelog.Text, "", Program.Version).Count != 1 || heads[0] != "TaskbarNet " + firstHead || heads[heads.Count - 1] != "TaskbarNet 1.3.0" || !heads.Contains("TaskbarNet 1.4.0") || !heads.Contains("TaskbarNet 1.3.1")) return 33;
        if (said.News.Count(l => Changelog.IsGeneral(l.Text)) != 1 || !Changelog.IsGeneral(said.News[said.News.Count - 1].Text)) return 33;
        foreach (string never in new[] { "", Program.Version, "99.0.0" }) if (Meter.NewsText(never).News.Any(l => l.Kind == NewsLine.Sort.Heading) || Meter.NewsText(never).News.Count == 0) return 33;
        int tall = NewsDialogCheck(said);
        if (tall != 0) return tall;
        // Before updating: the new version's own CHANGELOG.md, asked for once at its tag. When it can't be read, or doesn't name
        // the version, the release text; with neither, GitHub's page. Nothing is asked for when there is nothing newer.
        string answer = "{ \"tag_name\": \"v2.0.0\", \"body\": \"- From the release: one line.\" }", asked = "", served = log;
        int times = 0;
        Func<bool> check = delegate {
            Updates.Fetch = delegate { return answer; };
            Updates.Check();
            Stopwatch patience = Stopwatch.StartNew();
            while (Updates.Now == Updates.Phase.Checking && patience.ElapsedMilliseconds < 5000) Thread.Sleep(5);
            return Updates.Now == Updates.Phase.Available;
        };
        Action nothing = delegate { };
        Func<string> link = delegate { return Say.AboutRows(nothing, nothing, nothing, nothing, nothing, nothing)[2].Text; };
        bool before = Updates.SelfUpdating;
        try {
            Updates.SelfUpdating = false; Updates.Running = "1.8.0";
            Updates.FetchChanges = delegate(string address) { times++; asked = address; if (served == null) throw new System.Net.WebException("offline"); return served; };
            if (!check() || asked != "https://raw.githubusercontent.com/" + Repo + "/v2.0.0/CHANGELOG.md" || !Updates.Trusted(new Uri(asked)) || versions(Updates.News) != "2.0.0:2 1.10.0:1 1.9.0:3" || link() != "See what's new in 2.0.0") return 33;
            said = Meter.NewsText("1.2.0");   // what waits counts from the version that runs, not from the one before it
            if (said.Heading != "What's new in TaskbarNet 2.0.0" || said.Body != "Everything that's changed since 1.8.0:" || shape(said) != "H2.0.0 - H1.9.0 - - E") return 33;
            if (!check() || times != 1 || Updates.News.Count != 3) return 33;
            foreach (string useless in new[] { null, "<html>Not found</html>", "## 1.9.0\n\n- older\n" }) {
                Updates.Reset(); served = useless;
                if (!check() || versions(Updates.News) != "2.0.0:1" || shape(Meter.NewsText("")) != "-" || link() != "See what's new in 2.0.0") return 33;
            }
            served = log;   // readable again at the next check: the full list takes over
            if (!check() || Updates.News.Count != 3) return 33;
            Updates.Reset(); served = null; answer = "{ \"tag_name\": \"v2.0.0\", \"body\": \"\" }";
            if (!check() || Updates.News.Count != 0 || Meter.NewsText("") != null || link() != "See what's new on GitHub") return 33;
            Updates.Reset(); times = 0; served = log; Updates.Running = "2.0.0";
            if (check() || Updates.Now != Updates.Phase.Current || times != 0) return 33;
        } finally {
            Updates.Reset(); Updates.Running = Program.Version; Updates.SelfUpdating = before;
            Updates.FetchChanges = delegate { throw new System.Net.WebException("offline"); };
        }
        // Never read without end: too long or too slow is an error, so the release text stands in.
        if (Updates.ReadAll(new StringReader(new string('x', 20000)), 20000, 5000).Length != 20000) return 33;
        bool refused = false;
        try { Updates.ReadAll(new StringReader(new string('x', 20001)), 20000, 5000); } catch (InvalidDataException) { refused = true; }
        if (!refused) return 33;
        refused = false;
        try { Updates.ReadAll(new SlowText(), 1000000, 40); } catch (TimeoutException) { refused = true; }
        return refused ? 0 : 33;
    }
    // Gives one letter every 10 ms, and ends by itself after 3 seconds so a test can never hang on it.
    sealed class SlowText : TextReader {
        int left = 300;
        public override int Read(char[] buffer, int index, int count) { if (left-- <= 0) return 0; Thread.Sleep(10); buffer[index] = 'x'; return 1; }
    }
    // The dialog itself: a short list fits without scrolling; a long one scrolls by wheel and keys to its very end, keeps
    // its button, and stays on a small screen. In dark and light, at each scaling.
    static int NewsDialogCheck(DialogText longText) {
        DialogText shortText = Say.WhatsNew("1.3.2", "1.3.1", Changelog.Since(Changelog.Text, "1.3.1", "1.3.2"));
        foreach (bool lightTheme in new[] { false, true }) foreach (float scale in new[] { 1f, 1.5f, 2f }) {
            using (AppDialog dialog = new AppDialog(shortText, lightTheme, scale)) {
                if (!dialog.LayoutOk() || dialog.news == null || dialog.news.Scrolls || dialog.news.labels.Count != shortText.News.Count || dialog.HandleKey(Keys.Down, null)) return 33;
                dialog.FitTo((int)(260 * scale));
                if (!dialog.news.Scrolls || !dialog.LayoutOk()) return 33;
            }
            using (AppDialog dialog = new AppDialog(longText, lightTheme, scale)) {
                using (Bitmap first = dialog.Snapshot()) {
                    DialogNews list = dialog.news;
                    DialogLabel last = list.labels[list.labels.Count - 1];
                    if (!dialog.LayoutOk() || !list.Scrolls || list.Offset != 0 || last.Top < list.Height) return 33;
                    if (list.labels[0].Font.Bold == list.labels[1].Font.Bold || last.ForeColor == list.labels[1].ForeColor || dialog.AccessibleDescription.IndexOf(last.Text, StringComparison.Ordinal) < 0 || last.AccessibleName != last.Text) return 33;
                    if (!dialog.HandleKey(Keys.Down, dialog.buttons[0]) || list.Offset <= 0 || dialog.Result != -1 || !dialog.HandleKey(Keys.Up, null) || list.Offset != 0) return 33;
                    if (!dialog.HandleKey(Keys.PageDown, null) || list.Offset <= list.Height / 2 || list.Offset >= list.Height || !dialog.HandleKey(Keys.PageUp, null) || list.Offset != 0) return 33;
                    list.Wheel(-120);
                    int notch = list.Offset;
                    if (notch <= 0) return 33;
                    for (int i = 0; i < 12; i++) list.Wheel(10);   // a touchpad's small steps add up to the same notch
                    if (Math.Abs(list.Offset) > 1) return 33;
                    if (!dialog.HandleKey(Keys.End, null) || last.Bottom - list.Offset > list.Height || last.Bottom - list.Offset < list.Height - 20 * scale) return 33;
                    using (Bitmap end = dialog.Snapshot()) {
                        bool differs = false;
                        for (int y = list.Top; y < list.Bottom && !differs; y += 2) for (int x = list.Left; x < list.Left + 200 && !differs; x++) differs = first.GetPixel(x, y) != end.GetPixel(x, y);
                        if (!differs || (end.GetPixel(4, list.Bottom).ToArgb() & 0xFFFFFF) != (Fluent.Line(!lightTheme).ToArgb() & 0xFFFFFF)) return 33;
                    }
                    if (!dialog.HandleKey(Keys.Home, null) || list.Offset != 0 || dialog.HandleKey(Keys.Tab, null)) return 33;
                    dialog.FitTo((int)(320 * scale));
                    if (!dialog.LayoutOk() || dialog.ClientSize.Height > (int)(320 * scale) || !list.Scrolls) return 33;
                    if (Native.GetForegroundWindow() == dialog.Handle || dialog.TopMost) return 18;
                    if (!dialog.HandleKey(Keys.Enter, null) || dialog.Result != 0) return 33;
                }
            }
        }
        return 0;
    }
    // Data used by apps, per day (code 29): the sums, both top threes, the names, the seven days kept, the file.
    static int TestDataRecord() {
        Func<string, long, long, bool, DataRecord.Raw> raw = delegate(string id, long down, long up, bool isVirtual) { DataRecord.Raw r = new DataRecord.Raw(); r.Id = id; r.Down = down; r.Up = up; r.Virtual = isVirtual; return r; };
        Func<string, string> last = id => id.Substring(id.LastIndexOf('\\') + 1);
        DateTime day = new DateTime(2026, 12, 19);
        List<DataRecord.Raw> seen = new List<DataRecord.Raw> {
            raw(@"\a\one", 3000000, 10, false), raw(@"\b\one", 2000000, 4000000, false), raw(@"\a\two", 4000000, 1, false), raw(@"\a\three", 1000000, 9000000, false),
            raw(@"\a\four", 500000, 2000000, false), raw("", 90000000, 90000000, false), raw(@"\a\two", 2000000, 0, true) };
        DayUse built = DataRecord.Build(day, seen, last);
        // "two" also went through a VPN: its own figure counts it, the day's total does not count it twice. The nameless traffic is in the total only.
        if (built.Day != "2026-12-19" || built.Down != 100500000 || built.Up != 105000011) return 29;
        if (string.Join(" ", built.MostDown.Select(a => a.Name + "=" + a.Down).ToArray()) != "two=6000000 one=5000000 three=1000000") return 29;
        if (string.Join(" ", built.MostUp.Select(a => a.Name + "=" + a.Up).ToArray()) != "three=9000000 one=4000010 four=2000000") return 29;
        if (DataRecord.Build(day, new List<DataRecord.Raw> { raw(@"\a\vm", 5000, 0, true) }, last).Down != 5000 || DataRecord.Build(day, new List<DataRecord.Raw>(), last).MostUp.Count != 0) return 29;
        // An incomplete answer in which an app lost figures does not replace a better one, although its total is higher.
        DayUse lopsided = DataRecord.Build(day, new List<DataRecord.Raw> { raw(@"\a\two", 900000000, 900000000, false) }, last);
        if (DataRecord.Worse(lopsided, built)) return 29;
        lopsided.Partial = true;
        if (!DataRecord.Worse(lopsided, built)) return 29;
        // Left out: an app's share goes from the total (not what it moved through the VPN, which was never in it) and from the
        // free part, the next app moves up, and the day itself stays whole.
        DayUse night = DataRecord.Build(day, new List<DataRecord.Raw> { raw(@"\a\two", 3000000, 0, false), raw(@"\a\one", 1000000, 0, false) }, last);
        DataRecord.SetFree(built, "23-7", night.Down, night.Up, new[] { night });
        DayUse rest = built.Without(new[] { "two", "nobody" });
        if (rest.Down != 96500000 || rest.Up != 105000010 || rest.FreeHours != "23-7" || rest.FreeDown != 1000000 || string.Join(" ", rest.MostDown.Select(a => a.Name).ToArray()) != "one three four") return 29;
        if (built.Down != 100500000 || built.FreeDown != 4000000 || built.MostDown[0].Name != "two" || built.Without(new string[0]) != built || built.Without(new[] { "nobody" }) != built) return 29;
        // A day is read for good only once it is over, not at the stroke of midnight and never while it runs.
        if (DataRecord.Over(day, day.AddHours(23.9)) || DataRecord.Over(day, day.AddDays(1).AddMinutes(1)) || !DataRecord.Over(day, day.AddDays(1).AddMinutes(3))) return 29;
        if (DataRecord.PlainName(@"\device\harddiskvolume3\x\fdm.exe") != "fdm" || DataRecord.PlainName("5319275A.WhatsAppDesktop_cv1g1gvanyjgm") != "WhatsAppDesktop" || DataRecord.PlainName(@"System\IPv6 Control Message") != "Windows") return 29;
        if (DataRecord.BestName(@"C:\Apps\studio64.exe", "Android Studio", "Android Studio (GUI launcher)", @"C:\Windows") != "Android Studio" || DataRecord.BestName(@"C:\Windows\System32\curl.exe", "The curl executable", "curl", @"C:\Windows") != "curl"
            || DataRecord.BestName(@"C:\Windows\System32\svchost.exe", "Microsoft® Windows® Operating System", "Host Process for Windows Services", @"C:\Windows") != "Windows services" || DataRecord.BestName(@"C:\Apps\agy.exe", "", null, @"C:\Windows") != "agy") return 29;
        if (DataRecord.StoreFamily(@"\device\harddiskvolume3\program files\windowsapps\openai.codex_26.1.0.0_x64__2p2nqsd0c76g0\app\codex.exe") != "openai.codex_2p2nqsd0c76g0" || DataRecord.StoreFamily(@"\device\harddiskvolume3\x\a.exe") != "") return 29;
        if (DataRecord.FileFor(@"C:\x\settings.xml") != @"C:\x\data-use.xml" || DataRecord.FileFor(@"C:\x\settings-S-1-5.xml") != @"C:\x\data-use-S-1-5.xml" || DataRecord.FileFor("") != "") return 29;
        // Free hours across midnight are two stretches of one day, cut off at now; they never come to more than the day itself.
        Func<DateTime, string, string> stretches = (end, hours) => string.Join(" ", DataRecord.FreeParts(day, end, hours).Select(part => (part[0] - day).TotalHours + "-" + (part[1] - day).TotalHours).ToArray());
        if (stretches(day.AddDays(1), "23-7") != "0-7 23-24" || stretches(day.AddDays(1), "1-6") != "1-6" || stretches(day.AddDays(1), "23-0") != "23-24" || stretches(day.AddHours(5), "23-7") != "0-5" || stretches(day.AddDays(1), "") != "") return 29;
        if (DataRecord.HoursKey(23, 7) != "23-7" || DataRecord.HoursKey(7, 7) != "" || DataRecord.HoursKey(24, 7) != "") return 29;
        DataRecord.SetFree(built, "23-7", 60000000, 999000000);
        if (built.FreeHours != "23-7" || built.FreeDown != 60000000 || built.FreeUp != built.Up) return 29;
        string folder = Path.Combine(Path.GetTempPath(), "TaskbarNet-data-" + Guid.NewGuid().ToString("N"));
        try {
            string old = Path.Combine(folder, @"app\1.2.3\x1\tool.exe"), current = Path.Combine(folder, @"app\1.3.0\y2\tool.exe");
            Directory.CreateDirectory(Path.GetDirectoryName(current));
            File.WriteAllText(current, "");
            if (DataRecord.NewerCopy(old) != current || DataRecord.NewerCopy(Path.Combine(folder, @"other\setup\tool.exe")) != null) return 29;
            // The apps left out are kept in the settings; a hand-edited list is tidied.
            Settings chosen = new Settings(); chosen.LeftOut = new List<string> { "Jellyfin", "", "Jellyfin", "A & B" };
            bool there; string kept = Path.Combine(folder, "settings.xml");
            Meter.WriteSettings(kept, chosen);
            if (string.Join("|", Meter.ReadSettings(new[] { kept }, "", out there).LeftOut.ToArray()) != "Jellyfin|A & B") return 29;
            string file = Path.Combine(folder, "data-use.xml"), damaged = Path.Combine(folder, "damaged.xml");
            File.WriteAllText(damaged, "<DayUseFile><Days><DayUse>");
            List<DayUse> days = new List<DayUse>();
            foreach (int back in new[] { 0, 1, 7, 8 }) { DayUse d = DataRecord.Build(day.AddDays(-back), seen, last); days.Add(d); }
            DataRecord.SetFree(days[1], "23-7", 60000000, 5, new[] { night });
            if (!DataRecord.Prune(days, day.AddHours(5)) || string.Join(" ", days.Select(d => d.Day).ToArray()) != "2026-12-18 2026-12-12") return 29;   // today itself is never kept, nor day eight
            DataRecord.Save(file, days);
            DataRecord.Save(file, days);   // again, over the first one
            List<DayUse> read = DataRecord.Load(new[] { damaged, Path.Combine(folder, "none.xml"), file, file });
            if (read.Count != 2 || File.Exists(file + ".tmp") || read[0].Day != "2026-12-18" || read[0].Down != 100500000 || read[0].MostDown.Count != 3 || read[0].MostUp[0].Name != "three" || read[0].MostUp[0].Up != 9000000 || read[0].FreeHours != "23-7" || read[0].FreeDown != 60000000 || read[0].FreeUp != 5) return 29;
            if (read[0].Without(new[] { "two" }).FreeDown != 57000000 || read[0].Without(new[] { "one" }).FreeDown != 59000000 || read[0].Without(new[] { "two" }).Down != 96500000 || read[0].Without(new[] { "two" }).MostDown.Count != 3) return 29;   // all apps are kept, not only the top three
            File.WriteAllText(file, File.ReadAllText(file).Replace("<Version>2</Version>", "<Version>1</Version>"));
            if (DataRecord.Load(new[] { file }).Count != 0) return 29;   // from a trial build, with three apps a day: read from Windows again
        } finally { try { Directory.Delete(folder, true); } catch (Exception) { } }
        return 0;
    }
    // How the days are read and kept (code 29 as well), with made-up answers in Windows' place: only a finished day from a
    // complete answer is saved, a bad answer never replaces a good one, and midnight may pass at any moment.
    static int TestKeepingDays() {
        foreach (uint kind in new uint[] { 6, 71, 243, 244 }) if (DataRecord.IsVirtual(kind, "") || DataRecord.IsVirtual(kind, "Realtek USB GbE Family Controller")) return 29;
        if (!DataRecord.IsVirtual(6, "Ethernet 3 TAP-Windows Adapter V9") || !DataRecord.IsVirtual(6, "vEthernet (Default Switch)") || !DataRecord.IsVirtual(53, "") || !DataRecord.IsVirtual(0, "")) return 29;
        if (Meter.UseRecord(0, 0, 5) || !Meter.UseRecord(10, 60, 50) || Meter.UseRecord(10, 2000, 50) || !Meter.UseRecord(60, 2000, 50)) return 29;
        string folder = Path.Combine(Path.GetTempPath(), "TaskbarNet-days-" + Guid.NewGuid().ToString("N")), file = Path.Combine(folder, "data-use.xml"), other = Path.Combine(folder, "other.xml"), late = Path.Combine(folder, @"later\data-use.xml"), late0 = Path.Combine(folder, "extra.xml");
        string[] places = { file, other };
        Func<DateTime, DateTime, DataRecord.Reading> realAsk = DataRecord.Ask;
        Func<DateTime> realNow = DataRecord.Now;
        string realPc = DataRecord.Pc, realHours = DataRecord.FreeHours;
        DateTime clock = new DateTime(2026, 12, 20, 10, 0, 0), noTraffic = DateTime.MinValue;
        bool complete = true, silent = false, broken = false, midnight = false;
        int asked = 0;
        DataRecord.Now = delegate { return clock; };
        DataRecord.Ask = delegate(DateTime from, DateTime to) {   // an hour is 1 MB down; an incomplete answer is half of that
            asked++;
            if (midnight) { midnight = false; clock = clock.AddSeconds(2); }
            if (broken) throw new TimeoutException();
            DataRecord.Reading reading = new DataRecord.Reading(); reading.Complete = complete;
            DataRecord.Raw one = new DataRecord.Raw(); one.Id = @"\a\one"; one.Up = complete ? 0 : 20000000; one.Down = silent || from.Date == noTraffic ? 0 : (long)((to - from).TotalHours * (complete ? 1000000 : 500000));
            reading.Rows.Add(one);
            return reading;
        };
        Func<int> inFile = delegate { return DataRecord.Load(new[] { file }).Count; };
        try {
            Directory.CreateDirectory(folder); DataRecord.FreeHours = ""; DataRecord.Forget();
            // Windows answers with nothing at all: that is no record, not a week without data.
            silent = true;
            try { DataRecord.ReadToday(0); return 29; } catch (InvalidOperationException) { }
            if (DataRecord.Past(file, places, clock).Any(d => d != null) || DataRecord.Today != null || File.Exists(file) || !DataRecord.MissedLately) return 29;
            // One connection did not answer: shown as incomplete, not kept.
            silent = false; complete = false;
            DayUse[] past = DataRecord.Past(file, places, clock);
            if (past.Any(d => d == null || !d.Partial || d.Down != 12000000 || d.Up != 20000000) || File.Exists(file)) return 29;
            // All answered: kept, and not asked for again.
            complete = true; past = DataRecord.Past(file, places, clock);
            if (past.Any(d => d.Partial || d.Down != 24000000) || inFile() != 7 || DataRecord.MissedLately) return 29;
            asked = 0; DataRecord.Past(file, places, clock); DataRecord.Forget(); DataRecord.Past(file, places, clock);
            if (asked != 0) return 29;
            // What is known is there without asking Windows; after a start the saved days come from the file. The window gets
            // that first, then today, and the days that still have to be read one by one.
            DataRecord.Forget();
            if (DataRecord.Known(clock).Any(d => d != null)) return 29;
            DataRecord.Open(file, places);
            if (asked != 0 || DataRecord.Known(clock).Count(d => d != null) != 7 || DataRecord.Known(clock)[6].Day != "2026-12-19") return 29;
            List<int> steps = new List<int>(); List<int> askedBy = new List<int>();
            Action<DayUse[], DateTime, bool> note = delegate(DayUse[] days, DateTime day, bool last) { steps.Add(days.Count(d => d != null)); askedBy.Add(asked); };
            DataWindow.FromRecord(note, file, places);
            if (!steps.SequenceEqual(new[] { 7, 8, 8 }) || askedBy[0] != 0 || DataRecord.Known(clock)[7] != DataRecord.Today || DataRecord.Today.ReadAt != clock) return 29;
            steps.Clear(); File.Delete(file); DataRecord.Forget();
            DataWindow.FromRecord(note, file, places);
            if (!steps.SequenceEqual(new[] { 1, 2, 3, 4, 5, 6, 7, 8, 8 }) || inFile() != 7) return 29;
            DataRecord.Forget(); DataRecord.Open(file, places); asked = 0;
            // Today: a worse answer or none leaves the last good figures alone.
            if (DataRecord.ReadToday(0).Down != 10000000) return 29;
            complete = false; if (DataRecord.ReadToday(0).Partial || DataRecord.Today.Down != 10000000) return 29;
            complete = true; silent = true; DataRecord.ReadToday(0);   // Windows forgets everything in the middle of a run
            if (DataRecord.Today == null || DataRecord.Today.Down != 10000000) return 29;
            silent = false; broken = true;
            try { DataRecord.ReadToday(0); return 29; } catch (TimeoutException) { }
            if (DataRecord.Today == null || DataRecord.Today.Down != 10000000) return 29;
            broken = false;
            // Free hours: a part that is missing a connection is not written into a day that is kept.
            DataRecord.FreeHours = "23-7"; complete = false;
            if (DataRecord.Past(file, places, clock).Any(d => d.FreeHours.Length > 0) || !DataRecord.MissedLately) return 29;
            complete = true;
            if (DataRecord.Past(file, places, clock).Any(d => d.FreeHours != "23-7" || d.FreeDown != 8000000) || DataRecord.Load(new[] { file }).Any(d => d.FreeDown != 8000000)) return 29;
            if (DataRecord.Load(new[] { file }).Select(d => d.Without(new[] { "one" })).Any(d => d.Down != 0 || d.FreeDown != 0 || d.FreeHours != "23-7")) return 29;
            DataRecord.FreeHours = "";
            // Yesterday without any traffic, asked for first: believed as soon as another day shows that Windows keeps a record.
            File.Delete(file); DataRecord.Forget(); noTraffic = new DateTime(2026, 12, 19);
            past = DataRecord.Past(file, places, clock);
            if (past[0] == null || past[0].Down != 0 || inFile() != 7) return 29;
            noTraffic = DateTime.MinValue;
            // Just after midnight yesterday is shown but not kept yet; a few minutes later it is, and the oldest day goes.
            clock = new DateTime(2026, 12, 21, 0, 1, 0); past = DataRecord.Past(file, places, clock);
            if (past[0] == null || past[0].Day != "2026-12-20" || inFile() != 6) return 29;
            clock = clock.AddMinutes(4); DataRecord.Past(file, places, clock);
            if (inFile() != 7) return 29;
            // Days that only the other way of running had saved are taken over, and its file goes.
            DataRecord.Save(other, DataRecord.Load(new[] { file })); File.Delete(file); DataRecord.Forget(); asked = 0;
            DataRecord.Past(file, places, clock);
            if (asked != 0 || inFile() != 7) return 29;
            // Not while it is in use by something else, and not while it holds a day that this copy does not have.
            using (new FileStream(other, FileMode.Open, FileAccess.ReadWrite, FileShare.Delete)) DataRecord.DropOthers(file, places);
            if (!File.Exists(other)) return 29;
            DayUse extra = new DayUse(); extra.Day = "2026-12-21"; DataRecord.Save(late0, new List<DayUse> { extra }); DataRecord.DropOthers(file, new[] { file, late0 });
            if (!File.Exists(late0)) return 29;
            DataRecord.DropOthers(file, places);
            if (File.Exists(other) || !File.Exists(file)) return 29;
            // Another PC's days are not this PC's.
            DataRecord.Pc = "ANOTHER-PC"; if (inFile() != 0) return 29;
            DataRecord.Pc = realPc; if (inFile() != 7) return 29;
            // A save that failed is made up for.
            DataRecord.Forget(); DataRecord.Past(late, places, clock); Directory.CreateDirectory(Path.GetDirectoryName(late)); DataRecord.Past(late, places, clock);
            if (DataRecord.Load(new[] { late }).Count != 7) return 29;
            // Midnight passes between reading today and reading the days before it: every column still gets its own day.
            clock = new DateTime(2026, 12, 21, 23, 59, 59); midnight = true;
            DayUse[] shown = null; DateTime newest = DateTime.MinValue; int finals = 0;
            DataRecord.Forget();
            DataWindow.FromRecord(delegate(DayUse[] days, DateTime day, bool last) { shown = days; newest = day; if (last) finals++; }, file, places);
            if (finals != 1 || newest != new DateTime(2026, 12, 22)) return 29;
            for (int i = 0; i < shown.Length; i++) if (shown[i] == null || shown[i].Day != DataRecord.Key(newest.AddDays(i - shown.Length + 1))) return 29;
        } finally {
            DataRecord.Ask = realAsk; DataRecord.Now = realNow; DataRecord.Pc = realPc; DataRecord.FreeHours = realHours; DataRecord.Forget();
            try { Directory.Delete(folder, true); } catch (Exception) { }
        }
        return 0;
    }
    static Mutex taskbarTurn;
    [DllImport("user32.dll")] static extern bool IsWindowEnabled(IntPtr window);
    [DllImport("user32.dll")] static extern IntPtr SendMessageW(IntPtr window, int message, IntPtr w, IntPtr l);
    // The "Data used by apps" window (code 31): the scale's numbers, a click and the arrow keys, a day that can't be read, midnight.
    // The popup's fade: in from nothing, out to nothing, turned round halfway without a jump, and none when Windows' animations are off.
    static bool TestFade() {
        using (HoverCard card = new HoverCard()) {
            Func<float, bool> reaches = delegate(float goal) {
                Stopwatch wait = Stopwatch.StartNew();
                while (card.Level != goal && wait.ElapsedMilliseconds < 5000) { Application.DoEvents(); Thread.Sleep(2); }
                return card.Level == goal;
            };
            card.SetContent("CPU · 7%", new List<UsageRow>(), "Sample", "", 13f, false, 1f);
            card.Location = new Point(-32000, -32000);
            card.ShowOnTop();
            if (!card.Open || card.Level != 0 || !reaches(1)) return false;
            card.FadeOut();
            if (card.Open || !card.Visible || card.Level != 1) return false;
            Thread.Sleep(30); Application.DoEvents();
            float halfway = card.Level;
            if (card.Visible) {   // on a very busy PC it may be gone already
                card.ShowOnTop();
                if (!card.Open || card.Level != halfway || !reaches(1)) return false;
                card.FadeOut();
            }
            if (!reaches(0) || card.Visible) return false;
            HoverCard.Animate = delegate { return false; };
            card.ShowOnTop();
            if (!card.Open || card.Level != 1) return false;
            card.FadeOut();
            return !card.Visible && card.Level == 0;
        }
    }
    // How long the popup's readings wait: short where that is enough, never so short that the figures mean nothing.
    static bool TestReadings() {
        int waited = 0;
        ProcessUsage.Pause = delegate(int ms) { waited += ms; };
        try {
            ProcessUsage usage = new ProcessUsage();
            usage.Cpu();
            if (waited < 1 || waited > ProcessUsage.Gap) return false;
            waited = 0; ProcessUsage.WaitSince(Stopwatch.GetTimestamp() - Stopwatch.Frequency);
            if (waited != 0) return false;   // the last reading is old enough
            // Per-app network: Windows hands over what has come in when asked.
            Func<bool, long, NetworkTrace> trace = delegate(bool works, long bytes) {
                NetworkTrace made = new NetworkTrace(); int calls = 0;
                made.Flusher = delegate { if (++calls == 2) made.Count(7, 0, bytes); return works; };
                return made;
            };
            waited = 0; NetworkTrace quick = trace(true, 5000000);
            Dictionary<int, double> rates = quick.Rate(false);
            if (!rates.ContainsKey(7) || waited > ProcessUsage.Gap + 100) return false;
            waited = 0; rates = quick.Rate(false);
            if (rates.Count != 0 || waited < 1 || waited > ProcessUsage.Gap + 100) return false;   // straight after: not measured over no time at all
            waited = 0; if (trace(true, 0).Rate(false).Count != 0 || waited < 900) return false;   // nothing yet: a whole second
            waited = 0; trace(false, 5000000).Rate(false);
            if (waited < 900) return false;   // Windows can't be asked: as before
            // Events as Windows sends them: each of the eight kinds counts for its own direction (the process id here is the
            // kind), traffic inside the PC and other kinds count for neither.
            foreach (bool upload in new[] { true, false }) {
                NetworkTrace heard = new NetworkTrace(); int calls = 0;
                heard.Flusher = delegate {
                    if (++calls == 2) {
                        foreach (int kind in new[] { 10, 26, 42, 58, 11, 27, 43, 59, 12 }) MadeUpEvent(heard, kind, kind, 8);
                        MadeUpEvent(heard, 10, 1, 127); MadeUpEvent(heard, 11, 1, 127);
                    }
                    return true;
                };
                if (!heard.Rate(upload).Keys.OrderBy(id => id).SequenceEqual(upload ? new[] { 10, 26, 42, 58 } : new[] { 11, 27, 43, 59 })) return false;
            }
            return true;
        } finally { ProcessUsage.Pause = Thread.Sleep; }
    }
    // One network event in the shape Windows hands it over: 5 MB by a process, to an address that starts with the given number.
    static void MadeUpEvent(NetworkTrace trace, int kind, int pid, byte address) {
        IntPtr record = Marshal.AllocHGlobal(112), data = Marshal.AllocHGlobal(40);
        try {
            for (int i = 0; i < 112; i++) Marshal.WriteByte(record, i, 0);
            for (int i = 0; i < 40; i++) Marshal.WriteByte(data, i, 0);
            Marshal.WriteInt16(record, 40, (short)kind); Marshal.WriteInt16(record, 86, 40); Marshal.WriteIntPtr(record, 96, data);
            Marshal.WriteInt32(data, 0, pid); Marshal.WriteInt32(data, 4, 5000000); Marshal.WriteByte(data, 8, address);
            trace.OnRecord(record);
        } finally { Marshal.FreeHGlobal(record); Marshal.FreeHGlobal(data); }
    }
    static int TestDataWindow() {
        long tick; int above, below;
        DayChart.Fit(41000000000, 8800000000, out tick, out above, out below);
        if (tick != 10000000000 || above != 5 || below != 1) return 31;
        DayChart.Fit(81800000000, 19800000000, out tick, out above, out below);
        if (tick != 20000000000 || above != 5 || below != 1) return 31;
        DayChart.Fit(45000000, 0, out tick, out above, out below);
        if (tick != 10000000 || above != 5 || below != 1) return 31;
        if (DayChart.TickText(0) != "0" || DayChart.TickText(20000000000) != "20 GB" || DayChart.TickText(500000000) != "500 MB") return 31;
        if (DayChart.Lit(0, 10, 0) != 0 || DayChart.Lit(5, 10, 1) != 1 || DayChart.Lit(5, 10, 2) != 0.5 || DayChart.Lit(5, 10, 3) != 0) return 31;
        if (DataWindow.NoApps(true, 0) != "Nothing uploaded" || DataWindow.NoApps(true, 9000000) == DataWindow.NoApps(true, 0)) return 31;
        DateTime newest = new DateTime(2026, 12, 20);
        bool quiet = AppDialog.Quiet;
        AppDialog.Quiet = true;
        try {
            foreach (float size in new[] { 1f, 1.5f, 2f }) foreach (bool free in new[] { false, true })
                using (DataWindow window = new DataWindow(false, size)) {
                    window.SetFree(free, 23, 7);
                    if (!window.LegendFits(free)) return 31;
                    window.SetDays(DataWindow.Sample(newest), newest, true);
                    foreach (int room in new[] { 2000, (int)(560 * size) }) {
                        window.FitTo(room);
                        DayChart c = window.chart;
                        // Each number of the scale sits exactly where that many segments end, and the numbers keep clear of each other.
                        for (int n = 1; n <= c.Up; n++) if (Math.Abs(c.TickY(n) - c.Segment(0, false, n * DayChart.PerTick - 1).Top) > 1) return 31;
                        for (int n = 1; n <= c.Down; n++) if (Math.Abs(c.TickY(-n) - c.Segment(0, true, n * DayChart.PerTick - 1).Bottom) > 1) return 31;
                        if (c.TickY(0) - c.TickY(1) < TextRenderer.MeasureText("0", c.NameFont).Height - 1 || c.TickY(c.Up) < 0 || c.TickY(-c.Down) > c.Height) return 31;
                        // The note, the link after it and Close share one line, whatever is left out.
                        foreach (string[] names in new[] { new[] { "Contoso Enterprise Synchronisation Service Host" }, new[] { "Contoso Synchronisation Svc" }, new[] { "Jellyfin Server" }, new[] { "Zoom", "Steam" }, new string[0] }) {
                            window.SetLeftOut(names);
                            if (window.leave.Right > window.close.Left || !window.ClientRectangle.Contains(window.leave.Bounds) || window.leave.Left < DataWindow.Wide(window.NoteText, window.leave.Font)) return 31;
                        }
                        if (!window.ClientRectangle.Contains(c.Bounds) || !window.ClientRectangle.Contains(window.close.Bounds) || window.close.Top <= c.Bottom) return 31;
                    }
                    if (window.ClientSize.Height > (int)(560 * size)) return 31;
                    // A large scaling on a small screen: drawn smaller instead of running off the screen, and back again.
                    window.FitTo((int)(455 * size));
                    if (size > 1f && (window.ClientSize.Height > (int)(455 * size) || !window.ClientRectangle.Contains(window.close.Bounds))) return 31;
                    window.FitTo(2000);
                    if (window.ClientSize.Width != (int)Math.Round(640 * size)) return 31;
                }
            using (DataWindow window = new DataWindow(false, 1f)) {
                DayChart c = window.chart;
                if (window.AccessibleDescription != DataWindow.Note || window.CanRetry || window.SpokenDay.IndexOf("reading", StringComparison.Ordinal) < 0) return 31;   // still reading is not an error
                DayUse[] days = DataWindow.Sample(newest);
                window.SetDays(days, newest, true);
                window.Show();
                if (Native.GetForegroundWindow() == window.Handle) return 18;
                if (c.Selected != 7 || !window.SpokenDay.StartsWith("Today: 6.8 GB down, 2.1 GB up. Downloaded most: Google Chrome 3.9 GB, Steam 1.6 GB, OneDrive 640 MB. Uploaded most: OneDrive 1.4 GB", StringComparison.Ordinal)) return 31;
                // When the figures are from: in words, spoken, and drawn at the top right. A day without figures says nothing.
                if (window.UpdatedText != "Last updated 4:32 pm" || !window.SpokenDay.EndsWith(" Last updated 4:32 pm.", StringComparison.Ordinal)) return 31;
                using (Bitmap top = window.Snapshot()) if (!Enumerable.Range(500, 116).Any(px => Enumerable.Range(16, 24).Any(py => top.GetPixel(px, py).R > 100))) return 31;
                Rectangle column = c.ColumnAt(4);
                IntPtr at = new IntPtr(((column.Top + 60) << 16) | (column.Left + column.Width / 2));
                SendMessageW(c.Handle, 0x0201, new IntPtr(1), at); SendMessageW(c.Handle, 0x0202, IntPtr.Zero, at);   // a left click
                if (c.Selected != 4 || !window.SpokenDay.StartsWith("Thursday 17 December: 41.0 GB down, 1.2 GB up. Downloaded most: Steam 35.0 GB", StringComparison.Ordinal)) return 31;
                foreach (Keys key in new[] { Keys.Left, Keys.Left, Keys.Right }) SendMessageW(c.Handle, 0x0100, new IntPtr((int)key), IntPtr.Zero);
                if (c.Selected != 3) return 31;
                // Free hours: Thursday's 41 GB were 8 GB that count, next to the line, and 33 GB free, paler. Off: one colour.
                foreach (bool free in new[] { true, false }) {
                    window.SetFree(free, 23, 7);
                    using (Bitmap seenNow = window.Snapshot()) {
                        Func<int, bool, Color> at4 = (k, upload) => { Rectangle r = c.Segment(4, upload, k); return seenNow.GetPixel(c.Left + r.Left + r.Width / 2, c.Top + r.Top + r.Height / 2); };
                        Func<Color, Color, bool> same = (x, y) => Math.Abs(x.R - y.R) + Math.Abs(x.G - y.G) + Math.Abs(x.B - y.B) <= 6;
                        Color full = DayChart.Tone(true), pale = DayChart.Pale(true, Fluent.Back(true));
                        Rectangle up = c.Segment(1, true, 0);   // Monday's uploads: the same colour as the downloads
                        if (!same(seenNow.GetPixel(c.Left + up.Left + up.Width / 2, c.Top + up.Top + up.Height / 2), full)) return 31;
                        if (same(full, pale) || !same(at4(1, false), full) || !same(at4(10, false), free ? pale : full)) return 31;
                    }
                    if (window.SpokenDay.Contains("Free, 11 pm to 7 am: ") != free) return 31;
                }
                int told = 0;
                window.FreeChanged = delegate(bool on, int from, int until) { told++; if (!on || from != 23 || until != 8) told = 99; };
                using (ContextMenuStrip menu = window.HoursMenu()) {
                    ToolStripMenuItem until = (ToolStripMenuItem)menu.Items[3];
                    if (menu.Items[2].Text != "Free from: 11 pm" || until.Text != "Free until: 7 am" || until.DropDownItems.Count != 24 || until.DropDownItems[23].Enabled || !((ToolStripMenuItem)until.DropDownItems[7]).Checked) return 31;
                    until.DropDownItems[8].PerformClick();   // picking an hour also switches the free hours on
                }
                if (told != 1 || c.FreeHours != "23-8" || !window.SpokenDay.Contains("Free, 11 pm to 8 am: couldn't be read")) return 31;
                window.FreeChanged = null; window.SetFree(false, 23, 7);
                // Steam left out on Thursday, through a right-click on its row: its 35 GB go, the next app moves up and the chart
                // measures what is left. Then the link's menu, which also brings it back.
                c.Choose(4);
                long coarse = c.Tick;
                List<string> sent = null;
                window.LeftOutChanged = delegate(List<string> names) { sent = names; };
                Point steam = Point.Empty;
                for (int y = c.Bottom; y < window.close.Top && steam.IsEmpty; y++) if (window.RowAt(new Point(60, y)) == "Steam") steam = new Point(60, y + 10);
                if (steam.IsEmpty || window.RowAt(steam) != "Steam" || window.RowAt(new Point(window.Width - 60, steam.Y)) != "Zoom" || window.RowAt(new Point(4, steam.Y)) != null || window.RowAt(new Point(60, steam.Y + 95)) != null) return 31;
                Point onScreen = window.PointToScreen(steam);
                SendMessageW(window.Handle, 0x00A5, new IntPtr(2), new IntPtr(((onScreen.Y & 0xFFFF) << 16) | (onScreen.X & 0xFFFF)));
                if (window.OpenMenu == null || window.OpenMenu.Items.Count != 1 || window.OpenMenu.Items[0].Text != "Leave out Steam") return 31;
                window.OpenMenu.Items[0].PerformClick();
                if (sent == null || string.Join(",", sent.ToArray()) != "Steam" || c.Tick >= coarse || window.AccessibleDescription != "Left out: Steam. Other home network data is included.") return 31;
                if (!window.SpokenDay.StartsWith("Thursday 17 December: 6.0 GB down, 1.2 GB up. Downloaded most: Windows services 3.6 GB, Google Chrome 1.8 GB, Discord 60 MB", StringComparison.Ordinal) || !window.SpokenDay.EndsWith("Left out: Steam. Last updated 4:32 pm.", StringComparison.Ordinal)) return 31;
                window.SetDays(days, newest, true);   // a refresh brings whole days: Steam stays out
                if (!window.SpokenDay.Contains("6.0 GB down")) return 31;
                // An app that is small over the week is still in the menu on the day that lists it.
                DayUse[] busy = DataWindow.Sample(newest);
                for (int i = 0; i < 14; i++) { AppUse big = new AppUse(); big.Name = "Big " + i; big.Down = 90000000000; busy[0].Apps.Add(big); }
                window.SetDays(busy, newest, true);
                using (ContextMenuStrip menu = window.LeaveMenu()) if (!menu.Items.Cast<ToolStripItem>().Any(item => item.Text == "Dropbox") || menu.Items.Cast<ToolStripItem>().Any(item => item.Text == "Notion")) return 31;
                window.SetDays(days, newest, true);
                window.leave.Press();
                ToolStripMenuItem first = (ToolStripMenuItem)window.OpenMenu.Items[1];
                if (window.OpenMenu.Items[0].Enabled || first.Text != "Steam" || !first.Checked || ((ToolStripMenuItem)window.OpenMenu.Items[2]).Checked || window.OpenMenu.Items.Count < 8) return 31;
                first.PerformClick();
                if (sent.Count != 0 || !window.SpokenDay.StartsWith("Thursday 17 December: 41.0 GB down", StringComparison.Ordinal) || window.AccessibleDescription != DataWindow.Note) return 31;
                window.LeftOutChanged = null; c.Choose(3);
                // Midnight passes while the window is open: it stays on the same day, one column further left.
                DayUse[] next = days.Skip(1).Concat(new[] { new DayUse() }).ToArray();
                window.SetDays(next, newest.AddDays(1), true);
                if (c.Selected != 2 || !window.SpokenDay.StartsWith("Wednesday 16 December: 7.7 GB down", StringComparison.Ordinal)) return 31;
                // A refresh that fails leaves the figures alone; a day that never could be read offers to try again.
                next = (DayUse[])next.Clone(); next[2] = null;
                window.SetDays(next, newest.AddDays(1), true);
                if (window.CanRetry || !window.SpokenDay.StartsWith("Wednesday 16 December: 7.7 GB down", StringComparison.Ordinal)) return 31;
                // A screen reader is told about another day, not about every minute that the figures grow.
                int said = c.Announced;
                DayUse more = new DayUse(); more.Down = 7900000000; next = (DayUse[])next.Clone(); next[2] = more;
                window.SetDays(next, newest.AddDays(1), true);
                if (c.Announced != said || !window.SpokenDay.Contains("7.9 GB down")) return 31;
                c.Choose(3);
                if (c.Announced != said + 1 || window.AccessibleDescription != DataWindow.Note) return 31;
                c.Choose(2); said = c.Announced;
                DayUse part = new DayUse(); part.Partial = true; part.Down = 1000000; next = (DayUse[])next.Clone(); next[2] = part;
                window.SetDays(next, newest.AddDays(1), true);   // less, and incomplete: the better figures stay
                if (!window.SpokenDay.Contains("7.9 GB down, 0 KB up.") || c.Announced != said) return 31;
                part.Down = 8100000000; window.SetDays(next, newest.AddDays(1), true);
                if (!window.SpokenDay.Contains("8.1 GB down, 0 KB up (may be incomplete)") || c.Announced != said + 1) return 31;
                window.SetDays(new DayUse[8], newest.AddDays(20), true);
                if (!window.CanRetry || !window.again.Visible) return 31;
                window.close.AccessibilityObject.DoDefaultAction();   // as a screen reader presses it
                Application.DoEvents();
                if (window.Visible) return 31;
            }
        } finally { AppDialog.Quiet = quiet; }
        return 0;
    }
    // An adapter's counters as Windows would give them (self-test).
    sealed class MadeUpCounters : IPInterfaceStatistics {
        readonly long sent, received;
        public MadeUpCounters(long up, long down) { sent = up; received = down; }
        public override long BytesSent { get { return sent; } }
        public override long BytesReceived { get { return received; } }
        public override long IncomingPacketsDiscarded { get { return 0; } }
        public override long IncomingPacketsWithErrors { get { return 0; } }
        public override long IncomingUnknownProtocolPackets { get { return 0; } }
        public override long NonUnicastPacketsReceived { get { return 0; } }
        public override long NonUnicastPacketsSent { get { return 0; } }
        public override long OutgoingPacketsDiscarded { get { return 0; } }
        public override long OutgoingPacketsWithErrors { get { return 0; } }
        public override long OutputQueueLength { get { return 0; } }
        public override long UnicastPacketsReceived { get { return 0; } }
        public override long UnicastPacketsSent { get { return 0; } }
    }
    // The self-test (--self-test <picture.png>): exit code 0 when every check passes, otherwise the number of the check.
    static int SelfTestRun(string[] args) {
        SelfTest = true;
        // An error inside a running test must end the test with its own code (30), never open WinForms' error window,
        // which would wait for an answer that no one gives. The error goes to <picture file>.error.txt.
        string errorFile = args[1] + ".error.txt";
        try { File.Delete(errorFile); } catch (Exception) { }
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += delegate(object sender, ThreadExceptionEventArgs e) {
            try { File.WriteAllText(errorFile, e.Exception.ToString()); } catch (Exception) { }
            Environment.Exit(30);
        };
        Updates.FetchChanges = delegate { throw new System.Net.WebException("offline"); };   // no check ever goes online
        int dataRecord = TestDataRecord();
        if (dataRecord == 0) dataRecord = TestKeepingDays();
        if (dataRecord != 0) return dataRecord;
        if (!TestReadings()) return 28;
        int dataWindow = TestDataWindow();
        if (dataWindow != 0) return dataWindow;
        if (Sampler.Speed(0, 1000000, 1) != 1 || Sampler.Speed(200,100,1) != 0 || Sampler.Speed(0,100,0) != 0 || Sampler.Speed(0,2000000,2) != 1) return 2;
        // Two readings of an adapter two seconds apart: upload stays upload, two adapters add up, and a counter that starts again counts as nothing.
        Rate step = new Rate();
        Sampler.Add(step, Sampler.Counted(new MadeUpCounters(1000000, 5000000)), Sampler.Counted(new MadeUpCounters(3000000, 15000000)), 2);
        if (step.Up != 1 || step.Down != 5 || step.BytesUp != 2000000 || step.BytesDown != 10000000) return 2;
        Sampler.Add(step, new Counter(0, 0), new Counter(4000000, 2000000), 2);
        Sampler.Add(step, new Counter(9000000, 9000000), new Counter(10, 20), 2);
        if (step.Up != 3 || step.Down != 6 || step.BytesUp != 6000000 || step.BytesDown != 12000000) return 2;
        Application.EnableVisualStyles();
        Rectangle testBar = new Rectangle(0,0,1000,48);
        Rectangle[] testBlocks = {new Rectangle(300,0,200,48),new Rectangle(800,0,200,48)};
        if (TaskbarSpace.Fit(testBar,7,34,46,350,testBlocks,null) != 251 || TaskbarSpace.Fit(testBar,7,34,46,950,testBlocks,600) != 751 || TaskbarSpace.Fit(testBar,7,34,46,0,new[]{testBar},null) != int.MinValue) return 5;
        int shrink = 0, settled = Meter.Settle(50, 0, ref shrink);
        for (int i = 0; i < 19; i++) settled = Meter.Settle(40, settled, ref shrink);
        if (settled != 50 || Meter.Settle(40, settled, ref shrink) != 40) return 7;
        if (ProcessUsage.PidOf("pid_1234_luid_0x00000000_0x0000E5C1_phys_0") != 1234 || ProcessUsage.PidOf("luid_0x0") != -1) return 7;
        if (GpuAdapter.Format(0, 0xE5C1) != "luid_0x00000000_0x0000E5C1") return 7;
        // Code 34: the meter hides for a full-screen video or game on its own screen, and for nothing else.
        Rectangle film = new Rectangle(0, 0, 2560, 1440), beside = new Rectangle(2560, 0, 1920, 1080);
        Func<bool> yes = delegate { return true; }, no = delegate { return false; };
        if (!Meter.HidesFor("Chrome_WidgetWin_1", false, film, film, no) || !Meter.HidesFor("UnityWndClass", false, new Rectangle(-8, -8, 2576, 1456), film, no) || !Meter.HidesFor("x", false, beside, beside, no)) return 34;
        if (Meter.HidesFor("Chrome_WidgetWin_1", false, new Rectangle(-8, -8, 2576, 1408), film, no) || Meter.HidesFor("x", false, new Rectangle(0, 0, 2560, 1439), film, no)) return 34;   // maximized: the taskbar stays free
        if (Meter.HidesFor("x", false, beside, film, no) || Meter.HidesFor("x", false, film, beside, no) || Meter.HidesFor("x", false, film, film, yes) || Meter.HidesFor("x", true, film, film, no)) return 34;   // another screen, Start or Search, the app itself
        foreach (string part in new[] { "Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd" }) if (Meter.HidesFor(part, false, film, film, no)) return 34;   // the desktop and the taskbar
        // Wording helpers: every hidden state has a reason short enough for the 63-character tooltip; popup titles split lead and detail.
        foreach (string state in new[] { "No empty taskbar space", "Fullscreen app", "Waiting for taskbar layout", "Taskbar hidden", "Vertical taskbar unsupported", "Taskbar unavailable" })
            if (Meter.HiddenReason(state).Length == 0 || ("TaskbarNet · " + Meter.HiddenReason(state)).Length > 63) return 14;
        if (Meter.HiddenReason("Primary taskbar overlay") != "" || Meter.CardTitle("GPU", "93%", "RTX 5080", "") != "GPU · 93%\nRTX 5080" || Meter.CardTitle("CPU", "42%") != "CPU · 42%" || Meter.CardTitle("VRAM", "—", (string)null) != "VRAM · —") return 14;
        // Code 22: starting a second copy. By hand (the first has run 15 s or more) it says where the meter is; while the
        // first is still starting, or two startup entries fire together at sign-in, it stays silent. TickCount wraps after 24.9 days.
        if (Meter.SayAlreadyRunning(false, 0, 100000) || Meter.SayAlreadyRunning(true, 1000, 1000 + Meter.QuietStartMs - 1) || !Meter.SayAlreadyRunning(true, 1000, 1000 + Meter.QuietStartMs) || !Meter.SayAlreadyRunning(true, int.MaxValue - 10, unchecked(int.MaxValue + 20000))) return 22;
        DialogText running = Say.AlreadyRunning();
        if (running.Heading != "TaskbarNet is already running" || running.Body.IndexOf("clock", StringComparison.Ordinal) < 0 || running.Body.IndexOf("^ arrow", StringComparison.Ordinal) < 0 || running.Buttons.Length != 1) return 22;
        foreach (bool lightTheme in new[] { false, true }) foreach (float scale in new[] { 1f, 1.5f, 2f })
            using (AppDialog dialog = new AppDialog(running, lightTheme, scale)) if (!dialog.LayoutOk()) return 22;
        // Code 25: the first-run tour. Its steps, when it shows (a fresh install only: never after an update, never with
        // What's new), where its card and pointer go, and that every step fits in dark and light at each scaling.
        List<TourStep> five = Tour.Steps(false, false), four = Tour.Steps(true, false), tucked = Tour.Steps(false, true);
        if (five.Count != 5 || four.Count != 4 || !five[4].Question || four.Any(t => t.Question) || five.Take(4).Any(t => t.Question)) return 25;
        if (!five.Select(t => t.Target).SequenceEqual(new[] { Tour.WholeMeter, 1, Tour.WholeMeter, Tour.TrayIcon, Tour.WholeMeter }) || tucked[3].Text.IndexOf("^ arrow", StringComparison.Ordinal) < 0 || five[3].Text.IndexOf("clock", StringComparison.Ordinal) < 0) return 25;
        if (five.Concat(tucked).Any(t => t.Text.Length == 0 || t.Text.Length > 120 || !(t.Text.EndsWith(".", StringComparison.Ordinal) || t.Text.EndsWith("?", StringComparison.Ordinal)))) return 25;
        foreach (bool existed in new[] { false, true }) foreach (bool seen in new[] { false, true }) foreach (bool news in new[] { false, true })
            if (Tour.ShouldShow(existed, seen, news) != (!existed && !seen && !news)) return 25;
        Rectangle wide = new Rectangle(0, 0, 2560, 1440);
        foreach (float scale in new[] { 1f, 1.5f, 2f }) foreach (bool barAtTop in new[] { false, true }) {
            int barHigh = (int)(48 * scale);
            Rectangle bar = barAtTop ? new Rectangle(0, 0, 2560, barHigh) : new Rectangle(0, 1440 - barHigh, 2560, barHigh);
            Size cardSize = new Size((int)(360 * scale), (int)(120 * scale));
            foreach (int target in new[] { 0, 300, 1280, 2200, 2559 }) {
                Point tip; bool above;
                Rectangle placed = Tour.Place(cardSize, target, bar, wide, scale, out tip, out above);
                int edge = (int)Math.Round(8 * scale), corner = (int)Math.Round(8 * scale) + TourNotch.Wide(scale) / 2;
                if (above == barAtTop || placed.Size != cardSize || placed.Left < edge || placed.Right > 2560 - edge || placed.IntersectsWith(bar)) return 25;
                if (above ? placed.Bottom + TourNotch.Tall(scale) != tip.Y || tip.Y >= bar.Top : placed.Top - TourNotch.Tall(scale) != tip.Y || tip.Y <= bar.Bottom) return 25;
                if (tip.X < placed.Left + corner || tip.X > placed.Right - corner) return 25;
                if ((target == 300 || target == 1280 || target == 2200) && tip.X != target) return 25;   // within reach: the tip is right over the target
            }
        }
        foreach (bool darkCard in new[] { false, true }) foreach (bool down in new[] { false, true })
            using (Bitmap pointer = TourNotch.Picture(darkCard, 1f, down)) {
                int baseRow = down ? 0 : pointer.Height - 1, apexRow = down ? pointer.Height - 2 : 1, mid = pointer.Width / 2;
                if ((pointer.GetPixel(mid, baseRow).ToArgb() & 0xFFFFFF) != (Fluent.Back(darkCard).ToArgb() & 0xFFFFFF) || pointer.GetPixel(mid, baseRow).A != 255) return 25;
                if (pointer.GetPixel(mid, apexRow).A == 0 || pointer.GetPixel(0, apexRow).A != 0 || pointer.GetPixel(pointer.Width - 1, apexRow).A != 0) return 25;
            }
        foreach (List<TourStep> steps in new[] { five, four, tucked }) foreach (bool lightTheme in new[] { false, true }) foreach (float scale in new[] { 1f, 1.25f, 1.5f, 2f })
            using (TourCard trial = new TourCard(steps, lightTheme, scale)) {
                for (int i = 0; i < steps.Count; i++) {
                    trial.GoTo(i);
                    if (trial.Index != i || !trial.LayoutOk() || trial.VisibleWanted(trial.skip) == (steps[i].Question || i == steps.Count - 1) || trial.VisibleWanted(trial.back) != (i > 0 && !steps[i].Question)) return 25;
                    if (trial.VisibleWanted(trial.start) != steps[i].Question || trial.start.Text != Tour.StartButton || trial.notNow.Text != Tour.NotNow) return 25;
                }
                if (trial.TakesKeyboardWhenShown || trial.TopMost) return 18;
                if (scale == 1f) {
                    trial.GoTo(1);
                    using (Bitmap picture = trial.Snapshot()) {
                        Rectangle words = trial.sentence.Bounds;
                        bool inked = false;
                        for (int y = words.Top; y < words.Bottom && !inked; y++) for (int x = words.Left; x < words.Right && !inked; x++) inked = (picture.GetPixel(x, y).ToArgb() & 0xFFFFFF) == (Fluent.Ink(!lightTheme).ToArgb() & 0xFFFFFF);
                        Rectangle main = trial.next.Bounds;
                        if (!inked || (picture.GetPixel(main.Left + main.Width / 2, main.Top + DialogButton.Ring(scale) + 2).ToArgb() & 0xFFFFFF) != (Fluent.Accent(!lightTheme).ToArgb() & 0xFFFFFF)) return 25;
                    }
                }
            }
        // Code 26: seeing which apps use the network, in one step. The installed copy offers to keep it at every sign-in
        // (ticked), a portable copy explains and offers the installer; the restarted copy only makes the sign-in task
        // when asked, installed and really an administrator; "On" in the menu means as administrator only for such a copy.
        Action nothing = delegate { };
        DialogText installedAsk = Say.NetworkAccess(true, nothing), portableAsk = Say.NetworkAccess(false, nothing);
        if (installedAsk.Buttons.Length != 2 || installedAsk.Buttons[0] != "Restart as administrator" || installedAsk.Buttons[1] != "Cancel" || installedAsk.Heading.Length > 48) return 26;
        if (installedAsk.Rows.Count(r => r.Kind == DialogRow.Sort.Check) != 1 || !installedAsk.Rows.First(r => r.Kind == DialogRow.Sort.Check).Checked || installedAsk.Rows.First(r => r.Kind == DialogRow.Sort.Check).Text != Say.KeepAdmin) return 26;
        if (portableAsk.Rows.Any(r => r.Kind == DialogRow.Sort.Check) || !portableAsk.Rows.Any(r => r.Kind == DialogRow.Sort.Link && r.Text == "Get the installer") || !portableAsk.Rows.Any(r => r.Kind == DialogRow.Sort.Text && r.Text.IndexOf("installed", StringComparison.Ordinal) >= 0)) return 26;
        foreach (bool asked in new[] { false, true }) foreach (bool installed in new[] { false, true }) foreach (bool admin in new[] { false, true }) {
            if (Meter.MakeTaskOnStart(asked, installed, admin) != (asked && installed && admin)) return 26;
            if (Meter.StartupMode("on", installed, admin) != (installed && admin ? "admin" : "on") || Meter.StartupMode("off", installed, admin) != "off") return 26;
        }
        foreach (DialogText ask in new[] { installedAsk, portableAsk, Say.StartupNeedsAdmin(), Say.CoolerAccess(false, nothing) }) foreach (bool lightTheme in new[] { false, true }) foreach (float scale in new[] { 1f, 1.5f, 2f })
            using (AppDialog dialog = new AppDialog(ask, lightTheme, scale)) {
                if (!dialog.LayoutOk() || !dialog.HandleKey(Keys.Escape, null) || dialog.Result != 1) return 26;
                DialogCheck tick = dialog.rowControls.OfType<DialogCheck>().FirstOrDefault();
                if ((tick != null) != (ask == installedAsk)) return 26;
                if (tick == null || scale != 1f) continue;
                DialogRow row = ask.Rows.First(r => r.Kind == DialogRow.Sort.Check);
                Func<Color> boxMiddle = delegate { using (Bitmap picture = dialog.Snapshot()) return picture.GetPixel(tick.Left + DialogButton.Ring(scale) + 6, tick.Top + (tick.Height - 20) / 2 + 5); };   // inside the box, clear of the tick mark
                Func<Color, Color, bool> same = (x, y) => (x.ToArgb() & 0xFFFFFF) == (y.ToArgb() & 0xFFFFFF);
                if (!tick.Checked || !tick.TabStop || !same(boxMiddle(), Fluent.Accent(!lightTheme))) return 26;
                tick.Toggle();
                if (tick.Checked || row.Checked || !same(boxMiddle(), Fluent.Back(!lightTheme))) return 26;
                tick.Toggle();
                if (!row.Checked) return 26;
            }
        string[] adminLines = Say.AdminNote.Split('\n');
        if (adminLines.Length != 2 || adminLines.Any(line => line.Length == 0 || line.Length > 48) || Meter.NetworkMenuText != "Show which apps use the network…") return 26;
        using (HoverCard popup = new HoverCard()) {
            popup.SetContent("Upload · 0.02 MB/s", new List<UsageRow>(), Say.AdminNote, "Wi-Fi · Today: 3.8 GB down, 410 MB up", 13f, false, 1f);
            if (popup.Width > 320 || popup.Height < 5 * 26) return 26;   // two plain lines, no longer stretched to about 380 px
            if (popup.BodyLines != 2 || popup.FooterTop + 26 > popup.Height) return 26;   // "Wi-Fi · Today" never on top of "Click the meter…"
        }
        // Graphics memory on any brand: which adapter is the main one, shared or own memory, counter matching, names.
        GpuAdapter.Info integrated = new GpuAdapter.Info { Name = "i", Vendor = 0x8086, Dedicated = 128UL << 20, Shared = 16UL << 30 };
        GpuAdapter.Info card = new GpuAdapter.Info { Name = "c", Vendor = 0x1002, Dedicated = 8UL << 30, Shared = 16UL << 30 };
        GpuAdapter.Info bare = new GpuAdapter.Info { Name = "b", Vendor = 0x8086, Dedicated = 0, Shared = 32UL << 30 };
        if (!integrated.UsesShared || integrated.Total != (128UL << 20) + (16UL << 30) || card.UsesShared || card.Total != 8UL << 30 || !card.IsAmd || card.IsNvidia || integrated.IsAmd) return 11;
        if (GpuAdapter.Pick(new[] { integrated, card, bare }) != card || GpuAdapter.Pick(new[] { integrated, bare }) != integrated || GpuAdapter.Pick(new[] { bare }) != bare || GpuAdapter.Pick(new GpuAdapter.Info[0]) != null) return 11;
        if (GpuAdapter.CleanName("Intel(R) Arc(TM) A770 Graphics") != "Intel Arc A770 Graphics" || GpuAdapter.CleanName("AMD Radeon(TM) Graphics") != "Radeon Graphics" || GpuAdapter.CleanName("AMD Radeon RX 7900 XT") != "Radeon RX 7900 XT" || GpuAdapter.CleanName("NVIDIA GeForce RTX 5080 Laptop GPU") != "RTX 5080 Laptop GPU" || GpuAdapter.CleanName(null) != "") return 11;
        var counters = new Dictionary<string, double> { { "luid_0x00000000_0x0000E5C1_phys_0", 5 }, { "LUID_0x00000000_0x0000e5c1_phys_1", 2 }, { "luid_0x00000000_0x0000AAAA_phys_0", 9 } };
        bool matched;
        if (HardwareUsage.SumFor(counters, "luid_0x00000000_0x0000E5C1", out matched) != 7 || !matched || HardwareUsage.SumFor(counters, "luid_0x00000000_0x0000BBBB", out matched) != 0 || matched) return 11;
        if (Meter.VramFootnote(card, "34%") == "" || Meter.VramFootnote(card, "—") != "" || Meter.VramFootnote(integrated, "34%") != "" || Meter.VramFootnote(null, "34%") != "") return 11;
        // Every real graphics card in this PC must give a reading through Windows, whatever its brand.
        GpuAdapter.Info realMain = GpuAdapter.Main;
        foreach (GpuAdapter.Info adapter in GpuAdapter.All) {
            if (adapter.Total == 0) continue;
            GpuAdapter.Use(adapter);
            HardwareUsage reader = new HardwareUsage();
            if (reader.ReadVramNow(true) == "—" || reader.VramTotal != adapter.Total || reader.VramUsed > reader.VramTotal || reader.VramShared != adapter.UsesShared) return 12;
        }
        GpuAdapter.Use(realMain);
        // A stale card id (as after a graphics driver restart) must heal itself: five misses, then the cards are found again.
        if (realMain != null && realMain.Total > 0) {
            GpuAdapter.Use(new GpuAdapter.Info { Key = "luid_0x7FFFFFFF_0x7FFFFFFF", Name = "gone", Dedicated = 4UL << 30 });
            HardwareUsage healer = new HardwareUsage();
            for (int i = 0; i < 5; i++) if (healer.ReadVramNow(true) != "—") return 13;
            if (GpuAdapter.Main == null || GpuAdapter.Main.Key != realMain.Key || healer.ReadVramNow(true) == "—") return 13;
        }
        var groups = new Dictionary<string, ProcessUsage.Group>();
        ProcessUsage.Add(groups, "chrome", 10); ProcessUsage.Add(groups, "chrome", 5); ProcessUsage.Add(groups, "code", 3); ProcessUsage.Add(groups, "x", 20); ProcessUsage.Add(groups, "y", 1);
        List<UsageRow> top = ProcessUsage.Top(groups, ProcessUsage.Percent1, 100, 0);
        if (top.Count != 3 || top[0].Name != "x" || top[1].Name != "chrome ×2" || top[1].Value != "15.0%" || top[2].Name != "code") return 7;
        using (Icon trayIcon = Meter.MakeTrayIcon(24, false)) if (trayIcon.Width != 24) return 9;
        // The app icon (code 15): every size Windows asks for, segments on whole pixels and fat at the small sizes,
        // the three colours present, a well-formed .ico, and that icon plus the author's name built into this very file.
        foreach (int size in AppIcon.Sizes) {
            AppIcon.Grid grid = AppIcon.Layout(size, true);
            int across = grid.Count * grid.W + (grid.Count - 1) * grid.Gap;
            if (grid.X < 1 || grid.X + across > size - 1 || grid.Y < 1 || grid.W < grid.H || (size <= 24 && (grid.Count > 4 || grid.W < 4))) return 15;
            using (Bitmap picture = AppIcon.Draw(size)) {
                if (picture.Width != size || picture.Height != size || picture.GetPixel(0, 0).A != 0 || picture.GetPixel(size / 2, 1).A != 255) return 15;
                bool ice = false, coral = false, unlit = false;
                for (int y = 0; y < size; y++) for (int x = 0; x < size; x++) { int c = picture.GetPixel(x, y).ToArgb(); ice |= c == AppIcon.Ice.ToArgb(); coral |= c == AppIcon.Coral.ToArgb(); unlit |= c == AppIcon.Unlit.ToArgb(); }
                if (!ice || !coral || !unlit) return 15;
            }
        }
        if (!AppIcon.SizesIn(AppIcon.Ico()).SequenceEqual(AppIcon.Sizes)) return 15;
        List<int> builtIn = AppIcon.SizesInFile(Application.ExecutablePath); builtIn.Sort();
        if (!builtIn.SequenceEqual(AppIcon.Sizes)) return 15;
        FileVersionInfo about = FileVersionInfo.GetVersionInfo(Application.ExecutablePath);
        if (about.CompanyName != Program.Author || (about.LegalCopyright ?? "").IndexOf(Program.Author, StringComparison.Ordinal) < 0) return 15;
        // The tray mark: one colour only, white or near-black with the taskbar, at each scaling.
        foreach (int size in new[] { 16, 20, 24, 32 }) foreach (bool lightBar in new[] { false, true }) {
            Color ink = lightBar ? Color.FromArgb(28, 28, 30) : Color.White;
            using (Bitmap mark = AppIcon.DrawMark(size, ink)) {
                int solid = 0;
                for (int y = 0; y < size; y++) for (int x = 0; x < size; x++) {
                    Color c = mark.GetPixel(x, y);
                    if (c.A < 128) continue;
                    if (Math.Abs(c.R - ink.R) > 2 || Math.Abs(c.G - ink.G) > 2 || Math.Abs(c.B - ink.B) > 2) return 15;
                    if (c.A == 255) solid++;
                }
                if (solid < size) return 15;
            }
            using (Icon trayIcon = Meter.MakeTrayIcon(size, lightBar)) if (trayIcon.Width != size) return 15;
        }
        // The app's own dialog (code 16): nothing cut off or overlapping in dark and light at each scaling, details open
        // and close, Enter and Escape choose the right button, and the picture has the surface, accent and focus colours.
        DialogText sample = new DialogText("Couldn't set TaskbarNet to start with Windows", "A long sentence that has to wrap on to a second line whatever the scaling, so the layout is tested with it.", "ERROR: Access is denied.\r\nA second line of raw text.");
        sample.Note = "A quieter note."; sample.Buttons = new[] { "Restart as administrator", "Cancel" };
        foreach (bool lightTheme in new[] { false, true }) foreach (float scale in new[] { 1f, 1.25f, 1.5f, 2f }) {
            using (AppDialog dialog = new AppDialog(sample, lightTheme, scale)) {
                if (!dialog.LayoutOk()) return 16;
                int closed = dialog.Height;
                if (!dialog.HandleKey(Keys.Enter, dialog.link) || !dialog.detailsOpen || dialog.Result != -1 || dialog.Height <= closed || !dialog.LayoutOk()) return 16;
                dialog.buttons[1].PictureFocus = true;
                Rectangle well = dialog.panel;
                using (Bitmap picture = dialog.Snapshot()) {
                    DialogButton main = dialog.buttons[0], other = dialog.buttons[1];
                    Func<int, int, Color, bool> shows = (x, y, colour) => (picture.GetPixel(x, y).ToArgb() & 0xFFFFFF) == (colour.ToArgb() & 0xFFFFFF);
                    if (!shows(2, 2, Fluent.Back(!lightTheme)) || !shows(main.Left + main.Width / 2, main.Top + DialogButton.Ring(scale) + 2, Fluent.Accent(!lightTheme))) return 16;
                    if (!shows(other.Left + other.Width / 2, other.Top, Fluent.Ink(!lightTheme)) || !shows(well.Left + well.Width / 2, well.Top + 2, Fluent.Well(!lightTheme))) return 16;
                }
                // Code 18: a dialog made only for a test or a picture must never come to the front (it would take the keyboard from whoever is working).
                if (Native.GetForegroundWindow() == dialog.Handle || dialog.TopMost) return 18;
                dialog.ToggleDetails();
                if (dialog.Height != closed || dialog.detailsOpen) return 16;
                DialogButton tried = dialog.buttons[0];
                if (!tried.WouldPress(MouseButtons.Left, new Point(tried.Width / 2, tried.Height / 2)) || tried.WouldPress(MouseButtons.Right, new Point(tried.Width / 2, tried.Height / 2)) || tried.WouldPress(MouseButtons.Left, new Point(-5, -5))) return 16;
                if (!dialog.HandleKey(Keys.Enter, null) || dialog.Result != 0 || !dialog.HandleKey(Keys.Escape, null) || dialog.Result != 1) return 16;
                dialog.Result = -1;
                if (!dialog.HandleKey(Keys.Enter, dialog.buttons[1]) || dialog.Result != 1 || dialog.HandleKey(Keys.Tab, null) || !dialog.keyboardUsed) return 16;
            }
        }
        // Every real message: a short heading without a full stop, a body, a layout that fits, and no window in a test run.
        foreach (DialogText said in new[] { Say.SaveFailed("x"), Say.UpdateFailed("1.5.1"), Say.OtherAccount(true), Say.OtherAccount(false), Say.AlreadyRunning(), Say.StartupFailed(false, "x"), Say.StartupFailed(true, "x"), Say.StartupLocked("x"), Say.WhatsNew("1.2.0", "", new List<VersionNews> { new VersionNews("1.2.0", new List<string> { "Easier to read: every label now sits right next to its own number, with clear gaps between the groups.", "Plainer menu: simpler words." }) }), Say.WhatsNew("1.1.1", "", new List<VersionNews>()) }) {
            if (said.Heading.Length == 0 || said.Heading.Length > 48 || said.Heading.EndsWith(".", StringComparison.Ordinal) || said.Body.Length + said.News.Count == 0 || said.Buttons.Length != 1) return 16;
            using (AppDialog dialog = new AppDialog(said, false, 1f)) {
                if (!dialog.LayoutOk()) return 16;
                dialog.ToggleDetails();
                Rectangle opened = dialog.panel;
                if ((said.Details.Length > 0) != (opened.Height > 0) || !dialog.LayoutOk() || !dialog.HandleKey(Keys.Escape, null) || dialog.Result != 0) return 16;
            }
            if (AppDialog.Show(said, false) != 0) return 16;
        }
        // Where the app runs from decides what it may do (code 20). Only the copy the installer put inside a folder that
        // Windows protects counts as installed: look-alike folders, a record that points somewhere else, a protected
        // place with no record and paths with tricks in them do not. Only that copy may be set to start as
        // administrator; a portable copy is told why, and nothing about its folder changes.
        string programFiles = @"C:\Program Files", home = @"C:\Program Files\TaskbarNet";
        string[] safe = { programFiles, @"C:\Program Files (x86)" };
        if (!Install.Within(home, programFiles) || !Install.Within(@"c:\program files\TaskbarNet\", programFiles + "\\") || !Install.Within("C:/Program Files/TaskbarNet/update", programFiles)) return 20;
        if (Install.Within(programFiles, programFiles) || Install.Within(@"C:\Program Files Extra\TaskbarNet", programFiles) || Install.Within(@"C:\Program Files\..\Users\Sam\Downloads", programFiles) || Install.Within(@"C:\Users\Sam\Desktop", programFiles)) return 20;
        if (Install.Within(home, @"C:\") || Install.Within(home, "") || Install.Within("", programFiles) || Install.Within(null, programFiles) || Install.Within(@"\\server\Program Files\TaskbarNet", programFiles) || Install.Within(@"Program Files\TaskbarNet", programFiles)) return 20;
        if (!Install.IsInstalled(home, home, safe) || !Install.IsInstalled(home + "\\", @"c:\PROGRAM FILES\taskbarnet", safe)) return 20;
        foreach (string elsewhere in new[] { @"C:\Users\Sam\Downloads", @"C:\Users\Sam\Desktop\TaskbarNet", @"D:\Portable\TaskbarNet", @"C:\Program Files Extra\TaskbarNet", @"C:\Program Files\..\Users\Sam\Downloads" })
            if (Install.IsInstalled(elsewhere, elsewhere, safe) || Install.IsInstalled(elsewhere, home, safe) || Install.IsInstalled(home, elsewhere, safe)) return 20;
        if (Install.IsInstalled(home, "", safe) || Install.IsInstalled(home, null, safe) || Install.IsInstalled(home, home, new string[0]) || Install.IsInstalled(home, home, null) || Install.IsInstalled(programFiles, programFiles, safe)) return 20;
        // This very copy: outside Program Files it never counts as installed, whatever any record says.
        if (Install.Installed && (Install.Folder.Length == 0 || !Install.ProtectedRoots().Any(root => Install.Within(Install.Folder, root)))) return 20;
        // Where settings are saved: a copy running as administrator never saves into the user's own folders
        // (which other programs control), and a portable copy keeps them beside itself when it can.
        string roamingFile = @"C:\Users\Sam\AppData\Roaming\TaskbarNet\settings.xml";
        string adminFile = Meter.SettingsFile(true, true, home, roamingFile, false);
        if (!adminFile.StartsWith(home + @"\settings-S-1-", StringComparison.OrdinalIgnoreCase) || !adminFile.EndsWith(".xml", StringComparison.Ordinal) || Meter.SettingsFile(true, false, home, roamingFile, true) != roamingFile) return 20;
        if (Meter.SettingsFile(false, false, @"D:\Portable\TaskbarNet", roamingFile, true) != @"D:\Portable\TaskbarNet\settings.xml" || Meter.SettingsFile(false, true, @"D:\Portable\TaskbarNet", roamingFile, true) != "" || Meter.SettingsFile(false, false, @"D:\Portable\TaskbarNet", roamingFile, false) != roamingFile) return 20;

        // A startup entry left by a copy somewhere else is recognised (the installed copy takes it over), and nothing else is.
        string installedExe = home + @"\TaskbarNet.exe";
        if (Install.TaskCommand("<Task><Actions Context=\"Author\"><Exec><Command>C:\\Portable Apps\\TaskbarNet\\TaskbarNet.exe</Command><WorkingDirectory>x</WorkingDirectory></Exec></Actions></Task>") != @"C:\Portable Apps\TaskbarNet\TaskbarNet.exe") return 20;
        if (Install.TaskCommand("<Command>\"C:\\A &amp; B\\TaskbarNet.exe\"</Command>") != @"C:\A & B\TaskbarNet.exe" || Install.TaskCommand("ERROR: The system cannot find the file specified.") != "" || Install.TaskCommand(null) != "") return 20;
        if (!Install.ShouldAdopt(@"C:\Portable Apps\TaskbarNet\TaskbarNet.exe", installedExe) || !Install.ShouldAdopt("\"D:\\Old\\taskbarnet.exe\"", installedExe)) return 20;
        if (Install.ShouldAdopt(installedExe, installedExe) || Install.ShouldAdopt(installedExe.ToUpperInvariant(), installedExe) || Install.ShouldAdopt("", installedExe) || Install.ShouldAdopt(null, installedExe) || Install.ShouldAdopt(@"C:\Windows\System32\cmd.exe", installedExe)) return 20;
        Updates.SelfUpdating = false;   // the checks of code 19 are those of a portable copy; code 21 covers the installed one
        // Updates, What's new and About (code 19): version numbers compare as numbers, GitHub's answer is read without
        // tripping over nested parts, CHANGELOG.md is inside this file, a check ends in the right state without going
        // online, and About fits and says the right thing in every state.
        if (!Updates.Newer("1.10.0", "1.9.9") || !Updates.Newer("v2.0", "1.9.9") || Updates.Newer("1.2.0", "1.2.0") || Updates.Newer("1.2", "1.2.0") || Updates.Newer("soon", "1.0.0") || Updates.Newer("1.1.9", "1.2.0")) return 19;
        string answer = "{ \"url\": \"x\", \"author\": { \"login\": \"someone\", \"tag_name\": \"v0.0.1\", \"list\": [1, {\"body\": \"no\"}] }, \"prerelease\": false, \"tag_name\": \"v9.9.9\", \"assets\": [], \"body\": \"## What's new\\r\\n- Faster: opens \\\"at once\\\".\\n- **Tidier:** less clutter.\\n\\nThanks \\u00e9\" }";
        Dictionary<string, string> release = Json.Strings(answer);
        if (release["tag_name"] != "v9.9.9" || !release["body"].Contains("opens \"at once\".") || !release["body"].EndsWith("Thanks \u00e9", StringComparison.Ordinal) || release.ContainsKey("author") || release.ContainsKey("login")) return 19;
        if (Changelog.Bullets(release["body"]).Count != 2 || Changelog.Bullets(release["body"])[1] != "Tidier: less clutter.") return 19;
        if (Changelog.Text.Length == 0 || Changelog.Since(Changelog.Text, "", "1.1.0").Sum(v => v.Items.Count) != 5 || Changelog.Since(Changelog.Text, "", Program.Version).Sum(v => v.Items.Count) == 0 || Changelog.Since("## 1.0\n- a\n## 1.0.1 (today)\n- b\n- c\n", "", "1.0").Sum(v => v.Items.Count) != 1) return 19;
        if (Meter.ShouldAnnounce("", false) || Meter.ShouldAnnounce(Program.Version, true) || !Meter.ShouldAnnounce("", true) || !Meter.ShouldAnnounce("1.0.0", true)) return 19;
        int raised = 0, pressed = 0;
        Action counted = delegate { Interlocked.Increment(ref raised); }, tap = delegate { pressed++; };
        Updates.Changed += counted;
        foreach (string fake in new[] { answer, "{ \"tag_name\": \"v" + Program.Version + "\", \"body\": \"\" }", "not json" }) {
            string served = fake;
            Updates.Fetch = delegate { return served; };
            Updates.Check();
            Stopwatch patience = Stopwatch.StartNew();
            while (Updates.Now == Updates.Phase.Checking && patience.ElapsedMilliseconds < 3000) Thread.Sleep(5);
            Updates.Phase wanted = fake == answer ? Updates.Phase.Available : fake == "not json" ? Updates.Phase.Failed : Updates.Phase.Current;
            if (Updates.Now != wanted || (wanted == Updates.Phase.Available && Updates.Latest != "9.9.9")) return 19;
            List<DialogRow> shown = Say.AboutRows(tap, tap, tap, tap, tap, tap, tap);
            if (shown[0].Kind != DialogRow.Sort.Text || shown[0].Text != Updates.StatusText() || shown[0].Text.Length == 0) return 19;
            if (shown.Any(r => r.Kind == DialogRow.Sort.MainButton) != (wanted == Updates.Phase.Available) || shown.Count(r => r.Kind == DialogRow.Sort.Link) != 4 || shown[1].Busy) return 19;
            foreach (bool lightTheme in new[] { false, true }) foreach (float scale in new[] { 1f, 1.5f, 2f }) {
                using (AppDialog box = new AppDialog(Say.About(true, shown), lightTheme, scale)) {
                    if (!box.LayoutOk() || box.rowControls.Count != shown.Count) return 19;
                    // A row's button does its job and leaves the dialog open; the Close button below is quiet but still answers Enter.
                    int before = pressed;
                    ((DialogButton)box.rowControls[1]).Press();
                    if (pressed != before + 1 || box.Result != -1 || box.buttons[0].Kind != DialogButton.Look.Plain) return 19;
                    // While a check runs the button cannot be pressed, and swapping the rows keeps everything in place.
                    Updates.Phase real = Updates.Now; Updates.Now = Updates.Phase.Checking;
                    box.SetRows(Say.AboutRows(tap, tap, tap, tap, tap, tap, tap));
                    Updates.Now = real;
                    if (!box.LayoutOk() || box.rowControls[1].Enabled || box.rowControls[0].Text != "Checking for updates…") return 19;
                    if (scale == 1f) using (Bitmap picture = box.Snapshot()) {
                        if ((picture.GetPixel(48, 26).ToArgb() & 0xFFFFFF) == (Fluent.Back(!lightTheme).ToArgb() & 0xFFFFFF)) return 19;   // the large icon is drawn
                        if (Native.GetForegroundWindow() == box.Handle) return 18;
                    }
                    if (!box.HandleKey(Keys.Enter, null) || box.Result != 0) return 19;
                }
                // The button was pressed with the keyboard and is busy now: Enter pressed again doesn't close the dialog, and
                // when the answer is there the button has the keyboard back.
                using (AppDialog box = new AppDialog(Say.About(true, shown), lightTheme, scale)) {
                    Updates.Phase real = Updates.Now;
                    box.ActiveControl = box.rowControls[1];
                    Updates.Now = Updates.Phase.Checking; box.SetRows(Say.AboutRows(tap, tap, tap, tap, tap, tap, tap)); Updates.Now = real;
                    if (!box.Waiting || !box.HandleKey(Keys.Enter, null) || box.Result != -1) return 19;
                    box.SetRows(Say.AboutRows(tap, tap, tap, tap, tap, tap, tap));
                    if (box.Waiting) return 19;
                }
            }
        }
        Stopwatch settle = Stopwatch.StartNew();
        while (raised < 6 && settle.ElapsedMilliseconds < 1000) Thread.Sleep(5);
        Updates.Changed -= counted;
        if (raised != 6) return 19;
        Updates.Now = Updates.Phase.Never;
        // Downloading an update and "Restart to update" (code 21), with a made-up answer and download, never online and
        // never starting an installer. A portable copy only points to the download page. The installed copy fetches
        // the new version by itself, shows the percentage, checks that the file is TaskbarNet's installer for exactly
        // that version, keeps it from being swapped, and only then offers "Restart to update". A download that fails
        // or brings the wrong file says so and offers "Try again".
        string updateFolder = Path.Combine(Path.GetTempPath(), "TaskbarNet-selftest-" + Process.GetCurrentProcess().Id);
        string newer = "{ \"tag_name\": \"v" + Program.Version + "\", \"body\": \"- Faster: opens at once.\" }", askedFor = "";
        int downloads = 0;
        ManualResetEvent midway = new ManualResetEvent(false), carryOn = new ManualResetEvent(false);
        Func<bool> finished = delegate {
            Stopwatch limit = Stopwatch.StartNew();
            while ((Updates.Now == Updates.Phase.Checking || Updates.Now == Updates.Phase.Downloading) && limit.ElapsedMilliseconds < 5000) Thread.Sleep(5);
            return Updates.Now != Updates.Phase.Checking && Updates.Now != Updates.Phase.Downloading;
        };
        try {
            Updates.Reset();
            Updates.Running = "0.0.1"; Updates.SetupFolder = delegate { return updateFolder; }; Updates.Fetch = delegate { return newer; };
            byte[] standIn = File.ReadAllBytes(Application.ExecutablePath);   // a real Windows program named TaskbarNet with this version stands in for the installer
            Updates.Download = delegate(string address, Stream to, Action<int> progress) {
                downloads++; askedFor = address;
                progress(0); progress(42);
                midway.Set(); carryOn.WaitOne(30000);
                to.Write(standIn, 0, standIn.Length);
                progress(100);
            };
            // A portable copy: told about the version, sent to the download page, nothing fetched, nothing to restart into.
            Updates.SelfUpdating = false; carryOn.Set();
            Updates.Check();
            List<DialogRow> offer = finished() ? Say.AboutRows(tap, tap, tap, tap, tap, tap, tap) : null;
            if (offer == null || Updates.Now != Updates.Phase.Available || downloads != 0 || offer[1].Text != "Get the update" || offer[1].Kind != DialogRow.Sort.MainButton || Updates.RunSetup()) return 21;
            if (Say.About(false, offer).Note.IndexOf("doesn't update itself", StringComparison.Ordinal) < 0 || Updates.MenuLine().IndexOf("is available", StringComparison.Ordinal) < 0) return 21;
            // The installed copy, halfway through the download: the percentage shows, and the button is there but cannot be pressed yet.
            Updates.Reset(); Updates.SelfUpdating = true; carryOn.Reset(); midway.Reset();
            Updates.Check();
            if (!midway.WaitOne(5000) || Updates.Now != Updates.Phase.Downloading || Updates.Percent != 42 || Updates.StatusText() != "Downloading version " + Program.Version + "… 42%") return 21;
            offer = Say.AboutRows(tap, tap, tap, tap, tap, tap, tap);
            if (offer[1].Text != "Restart to update" || !offer[1].Busy || offer[1].Kind != DialogRow.Sort.MainButton || offer[2].Kind != DialogRow.Sort.Link || offer.Count != 6 || Updates.RunSetup()) return 21;
            if (Say.About(false, offer).Note.IndexOf("doesn't update itself", StringComparison.Ordinal) >= 0) return 21;
            List<AppDialog> open = new List<AppDialog>();
            try {
                foreach (bool lightTheme in new[] { false, true }) foreach (float scale in new[] { 1f, 1.5f, 2f }) {
                    AppDialog box = new AppDialog(Say.About(true, offer), lightTheme, scale); open.Add(box);
                    if (!box.LayoutOk() || box.rowControls[1].Enabled || box.rowControls[0].Text.IndexOf("42%", StringComparison.Ordinal) < 0) return 21;
                }
                // The download completes: the same About windows change in place to "ready" and the button wakes up.
                carryOn.Set();
                if (!finished() || Updates.Now != Updates.Phase.Ready || Updates.Percent != 100 || downloads != 1 || Updates.StatusText() != "Version " + Program.Version + " is ready to install.") return 21;
                offer = Say.AboutRows(tap, tap, tap, tap, tap, tap, tap);
                if (offer[1].Text != "Restart to update" || offer[1].Busy || offer[1].Kind != DialogRow.Sort.MainButton || offer[2].Text != "See what's new in " + Program.Version) return 21;
                // Every button and link does its own job.
                string did = "";
                foreach (DialogRow row in Say.AboutRows(delegate { did += "check "; }, delegate { did += "get "; }, delegate { did += "restart "; }, delegate { did += "news "; }, delegate { did += "page "; }, delegate { did += "folder "; }, delegate { did += "tour "; })) if (row.Run != null) row.Run();
                if (did != "restart news tour page folder ") return 21;
                foreach (AppDialog box in open) {
                    Control button = box.rowControls[1];
                    box.SetRows(offer);
                    int before = pressed;
                    if (box.rowControls[1] != button || !button.Enabled || !box.LayoutOk() || box.rowControls[0].Text != Updates.StatusText()) return 21;
                    ((DialogButton)button).Press();
                    if (pressed != before + 1 || box.Result != -1) return 21;
                }
            } finally { foreach (AppDialog box in open) box.Dispose(); }
            if (Updates.MenuLine().IndexOf("restart to update", StringComparison.Ordinal) < 0) return 21;
            // It was asked for at the release's own address, it is the checked file, and while it waits nobody can swap or change it.
            if (askedFor != "https://github.com/" + Program.Repo + "/releases/download/v" + Program.Version + "/TaskbarNet-Setup.exe") return 21;
            if (Path.GetFileName(Updates.SetupPath) != "TaskbarNet-Setup-" + Meter.MySid() + "-" + Program.Version + ".exe" || !File.Exists(Path.Combine(updateFolder, Path.GetFileName(Updates.SetupPath))) || !File.ReadAllBytes(Updates.SetupPath).SequenceEqual(standIn) || !Updates.IsSetup(Updates.SetupPath, Program.Version)) return 21;
            bool swapped = true;
            try { File.Delete(Updates.SetupPath); } catch (IOException) { swapped = false; } catch (UnauthorizedAccessException) { swapped = false; }
            if (!swapped) { swapped = true; try { File.WriteAllText(Updates.SetupPath, "something else"); } catch (IOException) { swapped = false; } catch (UnauthorizedAccessException) { swapped = false; } }
            if (swapped) return 21;
            // Checking again, or a check that cannot reach GitHub, keeps the waiting update and does not fetch it twice.
            Updates.Check();
            if (!finished() || Updates.Now != Updates.Phase.Ready || downloads != 1) return 21;
            Updates.Fetch = delegate { throw new System.Net.WebException("offline"); };
            Updates.Check();
            if (!finished() || Updates.Now != Updates.Phase.Ready || downloads != 1) return 21;
            // A download that breaks off: said plainly, with "Try again", and no half file is left to run.
            Updates.Reset(); Updates.Fetch = delegate { return newer; };
            Updates.Download = delegate(string address, Stream to, Action<int> progress) { to.Write(standIn, 0, 5000); progress(30); throw new IOException("The connection was lost."); };
            Updates.Check();
            offer = finished() ? Say.AboutRows(tap, tap, tap, tap, tap, tap, tap) : null;
            if (offer == null || Updates.Now != Updates.Phase.Available || !Updates.DownloadFailed || Updates.StatusText().IndexOf("didn't finish", StringComparison.Ordinal) < 0 || offer[1].Text != "Try again" || offer[1].Kind != DialogRow.Sort.MainButton || Updates.RunSetup() || Updates.SetupPath.Length != 0 || Directory.GetFiles(updateFolder).Length != 0) return 21;
            using (AppDialog box = new AppDialog(Say.About(true, offer), false, 2f)) if (!box.LayoutOk()) return 21;
            // The wrong file (a web page, or TaskbarNet in another version) is refused and removed.
            Updates.Download = delegate(string address, Stream to, Action<int> progress) { byte[] page = System.Text.Encoding.ASCII.GetBytes("<html>" + new string('x', 40000) + "</html>"); to.Write(page, 0, page.Length); progress(100); };
            Updates.Check();
            if (!finished() || Updates.Now != Updates.Phase.Available || !Updates.DownloadFailed || Directory.GetFiles(updateFolder).Length != 0) return 21;
            // What runs must be what was sent. Another program that changes the file at the one moment it can, or
            // that keeps it open for writing, gets the download refused and removed.
            Updates.Download = delegate(string address, Stream to, Action<int> progress) { to.Write(standIn, 0, standIn.Length); progress(100); };
            Updates.Between = delegate(string file) { using (FileStream meddler = new FileStream(file, FileMode.Open, FileAccess.Write, FileShare.ReadWrite)) { meddler.Seek(-1, SeekOrigin.End); meddler.WriteByte((byte)(standIn[standIn.Length - 1] ^ 1)); } };
            Updates.Check();
            if (!finished() || Updates.Now != Updates.Phase.Available || !Updates.DownloadFailed || Directory.GetFiles(updateFolder).Length != 0) return 21;
            FileStream lurker = null;
            Updates.Between = delegate(string file) { lurker = new FileStream(file, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete); };
            Updates.Check();
            bool refused = finished() && Updates.Now == Updates.Phase.Available && Updates.DownloadFailed;
            if (lurker != null) lurker.Dispose();
            Updates.Between = null;
            if (!refused) return 21;
            // And with nobody meddling, the same download is accepted.
            Updates.Check();
            if (!finished() || Updates.Now != Updates.Phase.Ready) return 21;
            if (!Updates.IsSetup(Application.ExecutablePath, Program.Version) || Updates.IsSetup(Application.ExecutablePath, "9.9.9") || Updates.IsSetup(Application.ExecutablePath, "soon") || Updates.IsSetup(Path.Combine(updateFolder, "missing.exe"), Program.Version)) return 21;
            // Only GitHub's own servers, and only encrypted.
            if (!Updates.Trusted(new Uri("https://github.com/x/y/releases/download/v1/TaskbarNet-Setup.exe")) || !Updates.Trusted(new Uri("https://release-assets.githubusercontent.com/a")) || !Updates.Trusted(new Uri("https://api.github.com/repos/x/y"))) return 21;
            if (Updates.Trusted(new Uri("http://github.com/x")) || Updates.Trusted(new Uri("https://github.com.example.net/x")) || Updates.Trusted(new Uri("https://notgithub.com/x")) || Updates.Trusted(new Uri("https://example.net/github.com/x")) || Updates.Trusted(null)) return 21;
        } finally {
            carryOn.Set(); finished();   // let a download that is still under way end before its folder is removed
            Updates.Between = null;
            Updates.Reset(); Updates.Running = Program.Version; Updates.SelfUpdating = false;
            try { if (Directory.Exists(updateFolder)) Directory.Delete(updateFolder, true); } catch (Exception) { }
        }
        // The dialog really running (code 17), quietly: a key press sent to it travels through the real message loop,
        // Enter answers with the main button, Escape with the last one, and the dialog closes by itself.
        AppDialog.Quiet = true;
        foreach (Keys key in new[] { Keys.Enter, Keys.Escape }) {
            using (AppDialog live = new AppDialog(sample, false, 1f))
            using (System.Windows.Forms.Timer guard = new System.Windows.Forms.Timer()) {
                Keys press = key;
                bool late = false, inFront = false;
                live.Activated += delegate { inFront = true; };
                int tries = 0;
                live.Shown += delegate { inFront |= Native.GetForegroundWindow() == live.Handle; Native.PostMessage(live.buttons[0].Handle, 0x0100, new IntPtr((int)press), IntPtr.Zero); };
                // A key only counts without Shift, Ctrl or Alt held, and whoever is at the PC may be typing right now:
                // send it again every 100 ms, and give up after 3 s so a test run can never hang.
                guard.Interval = 100;
                guard.Tick += delegate {
                    if (++tries >= 30) { guard.Stop(); late = true; live.Close(); }
                    else if (live.Visible) Native.PostMessage(live.buttons[0].Handle, 0x0100, new IntPtr((int)press), IntPtr.Zero);
                };
                guard.Start(); live.ShowDialog(); guard.Stop();
                if (late || live.Result != (key == Keys.Enter ? 0 : 1) || live.Visible) return 17;
                if (inFront) return 18;
            }
        }
        AppDialog.Quiet = false;
        // From here on the test uses the one real taskbar. Self-tests running side by side take turns for this part (they
        // pushed each other's meter and popup about: codes 6 and 28 at random). Windows frees the turn when the test ends.
        taskbarTurn = new Mutex(false, @"Local\TaskbarNet.SelfTest.Taskbar");
        try { if (!taskbarTurn.WaitOne(180000)) return 32; } catch (AbandonedMutexException) { }   // 32: no turn in three minutes
        using (Meter m = new Meter(null)) { m.Show(); Stopwatch wait = Stopwatch.StartNew();
            // Code 18 again: the test meter stays on top of the taskbar but never comes to the front or takes the keyboard.
            // On a busy PC the first look at the taskbar can take longer than 0.9 s.
            while(wait.ElapsedMilliseconds < 900 || (wait.ElapsedMilliseconds < 15000 && !m.Settled)) { Application.DoEvents(); Thread.Sleep(10); if (Native.GetForegroundWindow() == m.Handle) return 18; }
            if ((Native.GetWindowLong(m.Handle, -20) & 0x8) == 0 || m.TopMost) return 18;
            foreach(int offset in new[]{-10000,-1150,-1050,-950,0,10000}) if(!m.VerifyLayout(offset)) return 6;
            // Each visible value must be hit by the pointer at its own centre.
            for (int cell = 0; cell < 6; cell++) {
                if (!m.CellVisible(cell)) continue;
                Point centre = new Point(m.Left + m.CellCenterX(cell), m.Top + (cell % 2 == 0 ? m.Height / 4 : m.Height * 3 / 4));
                if (m.HitCell(centre) != cell) return 8;
            }
            if (!m.SurfaceMatches()) return 10;
            // Code 40: Windows refuses to tie the meter's window to the taskbar, as after an Explorer crash. The meter gets a
            // new window by itself, tied to the taskbar and complete; every check below then runs on that new window.
            IntPtr stuck = m.Handle, began = Native.GetProp(stuck, Native.StartedProperty);
            Func<IntPtr, IntPtr, bool> realAttach = Meter.Attach;
            try {
                Meter.Attach = delegate(IntPtr window, IntPtr owner) { return window != stuck && realAttach(window, owner); };
                Stopwatch again = Stopwatch.StartNew();
                while ((m.Handle == stuck || !m.Settled) && again.ElapsedMilliseconds < 15000) { Application.DoEvents(); Thread.Sleep(10); if (Native.GetForegroundWindow() == m.Handle) return 18; }
                TestLog("new window after " + again.ElapsedMilliseconds + " ms");
                if (m.Handle == stuck || !m.Settled || Native.IsWindow(stuck) || again.ElapsedMilliseconds < 1500) return 40;
                if (Native.GetWindow(m.Handle, 4) != Native.FindWindow("Shell_TrayWnd", null) || Native.GetProp(m.Handle, Native.MeterProperty) == IntPtr.Zero || Native.GetProp(m.Handle, Native.StartedProperty) != began) return 40;
                if ((Native.GetWindowLong(m.Handle, -20) & 0x8) == 0 || m.TopMost || !m.SurfaceMatches()) return 40;
            } finally { Meter.Attach = realAttach; }
            // Code 22: a second copy finds this one and when it started (to stay silent at sign-in, speak when started by hand).
            int since;
            IntPtr ownStart = Native.GetProp(m.Handle, Native.StartedProperty);
            if (!Meter.RunningSince(out since) || ownStart == IntPtr.Zero || unchecked(Environment.TickCount - ownStart.ToInt32()) > 60000) return 22;
            // And wherever Windows keeps it: the search also sees a window in a layer that EnumWindows leaves out.
            List<IntPtr> everything = Native.TopWindows();
            IntPtr shell = Native.FindWindow("ApplicationManager_ImmersiveShellWindow", null);
            if (!everything.Contains(m.Handle) || (shell != IntPtr.Zero && !everything.Contains(shell))) return 22;
            // Windows close and move while it looks: it starts again, and stops only after a round without anything new.
            int[][] rounds = { new[] { 1, 2, -1 }, new[] { 1, 3, 0 }, new[] { 1, 3, 4, 0 }, new[] { 1, 3, 4, 0 } }; int turn = -1, place = 0;
            if (Native.Walk(delegate(IntPtr after) { if (after == IntPtr.Zero) { turn++; place = 0; } return new IntPtr(rounds[turn][place++]); }).Count != 4) return 22;
            // Code 24: the hover highlight sits behind the pair under the pointer, and only there, in both taskbar colours.
            foreach (bool darkText in new[] { false, true }) {
                m.TextColour(darkText);
                for (int cell = 0; cell < 6; cell++) {
                    if (!m.CellVisible(cell)) continue;
                    Rectangle spot = m.HighlightBounds(cell);
                    Point centre = new Point(m.CellCenterX(cell), cell % 2 == 0 ? m.Height / 4 : m.Height * 3 / 4);
                    int other = cell % 2 == 0 ? cell + 1 : cell - 1;   // the pair above or below it
                    Rectangle otherSpot = m.HighlightBounds(other);
                    Point inSpot = new Point(spot.Left + 1, spot.Top + spot.Height / 2), inOther = new Point(otherSpot.Left + 1, otherSpot.Top + otherSpot.Height / 2);
                    if (!spot.Contains(centre) || spot.IntersectsWith(otherSpot)) return 24;
                    m.PointAt(-1);
                    using (Bitmap plain = m.RenderBitmap()) {
                        m.PointAt(cell);
                        using (Bitmap lit = m.RenderBitmap()) {
                            int glow = lit.GetPixel(inSpot.X, inSpot.Y).A, low = darkText ? 8 : 12, high = darkText ? 14 : 20;
                            if (plain.GetPixel(inSpot.X, inSpot.Y).A != 1 || glow < low || glow > high || lit.GetPixel(inOther.X, inOther.Y).A != 1) return 24;
                            Color shade = lit.GetPixel(inSpot.X, inSpot.Y);
                            if (darkText ? shade.R > 40 : shade.R < 200) return 24;   // black on a light taskbar, white on a dark one
                        }
                    }
                }
                m.PointAt(-1);
            }
            m.TextColour(false);
            // Code 28: pointing at a number really opens the top-3 popup (the pointer is faked; the popup is see-through).
            HoverCard.Quiet = true;
            Func<Point> realPointer = Meter.Pointer;
            try {
                int aim = m.CellVisible(2) ? 2 : 0;
                // The pointer follows the meter, and the popup gets a few seconds to be on top: this runs on a PC in use, where
                // the meter moves when a taskbar button comes or goes, and other windows open and close.
                Meter.Pointer = delegate { return aim < 0 ? new Point(m.Left - 50, m.Top - 50) : new Point(m.Left + m.CellCenterX(aim), m.Top + m.Height / 4); };
                Stopwatch hover = Stopwatch.StartNew();
                // As on Ali's PC: the hidden popup filed under ordinary windows (HWND_BOTTOM). Showing it must still put it on top.
                Native.SetWindowPos(m.Card.Handle, new IntPtr(1), 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010 | 0x0400);
                while (!(m.Card.Open && m.Card.OnTop()) && hover.ElapsedMilliseconds < 5000) { m.HoverTick(); Application.DoEvents(); Thread.Sleep(60); }
                Program.TestLog("hover: card=" + m.Card.Open + " onTop=" + m.Card.OnTop() + " after " + hover.ElapsedMilliseconds + " ms");
                if (!m.Card.Open || !m.Card.OnTop()) return 28;
                // Measuring starts before the popup opens, which then has the figures in it from the start...
                Func<List<UsageRow>> one = delegate { UsageRow row = new UsageRow(); row.Name = "Sample app"; row.Value = "1.0%"; return new List<UsageRow> { row }; };
                if (m.CellVisible(2)) try {
                    bool asked = false, early = false;
                    m.Measure = delegate { asked = true; return one(); };
                    aim = -1; m.HoverTick(); aim = 2; hover = Stopwatch.StartNew();
                    while (!asked && !m.Card.Open && hover.ElapsedMilliseconds < 5000) { m.HoverTick(); Thread.Sleep(10); }
                    early = asked && !m.Card.Open;
                    while (!m.Measured && !m.Card.Open && hover.ElapsedMilliseconds < 5000) { Application.DoEvents(); Thread.Sleep(10); }
                    while (!m.Card.Open && hover.ElapsedMilliseconds < 5000) { m.HoverTick(); Thread.Sleep(10); }
                    Program.TestLog("hover: early=" + early + " opened with " + m.Card.Shown);
                    if (!early || !m.Card.Open || m.Card.Shown != "Sample app") return 28;
                    // ...and when they take long it opens without them, and gets them when they are there.
                    using (ManualResetEvent done = new ManualResetEvent(false)) {
                        m.Measure = delegate { done.WaitOne(10000); return one(); };
                        aim = -1; m.HoverTick(); aim = 2; hover = Stopwatch.StartNew();
                        while (!m.Card.Open && hover.ElapsedMilliseconds < 5000) { m.HoverTick(); Application.DoEvents(); Thread.Sleep(10); }
                        string first = m.Card.Open ? m.Card.Shown : "";
                        done.Set(); hover = Stopwatch.StartNew();
                        while (m.Card.Shown != "Sample app" && hover.ElapsedMilliseconds < 5000) { Application.DoEvents(); Thread.Sleep(10); }
                        if (first != "Measuring…" || m.Card.Shown != "Sample app") return 28;
                    }
                } finally { m.Measure = null; }
                // Upload and download: today's total is read again while the popup is open, also without administrator rights.
                if (m.CellVisible(0)) {
                    aim = 0;
                    Meter.Freshened = 0; hover = Stopwatch.StartNew();
                    while (Meter.Freshened == 0 && hover.ElapsedMilliseconds < 5000) { m.HoverTick(); Application.DoEvents(); Thread.Sleep(60); }
                    if (Meter.Freshened == 0) return 28;
                    // And the new figure arrives in the popup's total (made-up figures in Windows' place).
                    Func<DateTime, DateTime, DataRecord.Reading> windowsAsk = DataRecord.Ask;
                    DataRecord.Ask = delegate { DataRecord.Reading reading = new DataRecord.Reading(); reading.Complete = true; DataRecord.Raw row = new DataRecord.Raw(); row.Id = @"\a\one"; row.Down = 987000000000000; reading.Rows.Add(row); return reading; };
                    try {
                        DataRecord.Forget(); Meter.FreshenInTest = true; hover = Stopwatch.StartNew();
                        while (!m.TodayText().StartsWith("Today: 987000.0 GB down", StringComparison.Ordinal) && hover.ElapsedMilliseconds < 5000) { m.HoverTick(); Application.DoEvents(); Thread.Sleep(60); }
                        if (!m.TodayText().StartsWith("Today: 987000.0 GB down", StringComparison.Ordinal)) return 28;
                    } finally {
                        Meter.FreshenInTest = false;
                        while (Meter.Freshening && hover.ElapsedMilliseconds < 10000) Thread.Sleep(5);   // a reading under way ends with the made-up figures
                        DataRecord.Ask = windowsAsk; DataRecord.Forget();
                    }
                }
                aim = -1;
                Func<bool> realAnimate = HoverCard.Animate; HoverCard.Animate = delegate { return true; };
                try {
                    m.HoverTick();
                    if (m.Card.Open || !m.Card.Visible) return 28;   // on its way out, not gone at once
                    hover = Stopwatch.StartNew();
                    while (m.Card.Visible && hover.ElapsedMilliseconds < 5000) { Application.DoEvents(); Thread.Sleep(5); }
                    if (m.Card.Visible || !TestFade()) return 28;
                } finally { HoverCard.Animate = realAnimate; }
            } finally { Meter.Pointer = realPointer; HoverCard.Quiet = false; }
            // Code 23: the menu at Windows 11's size (14 px text, 32 px rows) at each scaling, and the keyboard while it is open.
            foreach (float scale in new[] { 1f, 1.25f, 1.5f, 2f }) if (!m.MenuFits(scale)) return 23;
            // A left click on upload or download opens "Data used by apps" (see code 31), on the other numbers Task Manager (code 38).
            for (int cell = 0; cell < 6; cell++) if (m.CellVisible(cell) && m.OpensData(new Point(m.Left + m.CellCenterX(cell), m.Top + m.Height / 4 + (cell % 2) * m.Height / 2)) != (cell < 2)) return 23;
            // Only a move past Windows' drag distance is a drag. The main menu has no empty left column.
            if (Meter.DragStarted(new Point(100, 100), new Point(101, 100)) || !Meter.DragStarted(new Point(100, 100), new Point(130, 100)) || m.RightClickMenu.ShowImageMargin) return 23;
            foreach (ToolStripDropDownCloseReason reason in Enum.GetValues(typeof(ToolStripDropDownCloseReason)))
                if (Meter.HandBack(reason, true, true) != (reason != ToolStripDropDownCloseReason.AppFocusChange) || Meter.HandBack(reason, false, true) || Meter.HandBack(reason, true, false)) return 23;
            List<IntPtr> handed = new List<IntPtr>();
            Func<IntPtr, bool> realForeground = Meter.Foreground;
            Meter.Foreground = delegate(IntPtr window) { handed.Add(window); return true; };   // recorded, never done: a test never takes the keyboard
            // Opened from the meter, the menu asks for the keyboard with its own window; opened from the tray icon it does
            // not (Windows gives it the keyboard there). The menu is not really opened here: a test opening it made
            // WinForms watch the thread in ways that outlived the test, and the real keyboard is on Ali's checklist.
            try {
                m.TakeKeyboard(m);
                if (handed.Count != 1 || handed[0] != m.RightClickMenu.Handle) return 23;
                m.TakeKeyboard(null);
                if (handed.Count != 1) return 23;
            } finally { Meter.Foreground = realForeground; }
            // Code 26 again: the menu offers the one-step item (to a copy without administrator rights) and Start with Windows has only Off and On.
            m.MenuFits(1f);
            if (!m.MenuHas(Meter.DataMenuText)) return 31;
            // "Data used by apps" is open (see-through, off the screen): the meter still takes the mouse, and picked free hours arrive.
            AppDialog.Quiet = true;
            System.Windows.Forms.Timer wayOut = new System.Windows.Forms.Timer();   // only if it opened as a dialog, which would hold the test here
            wayOut.Interval = 2000; wayOut.Tick += delegate { wayOut.Stop(); if (m.OpenData != null) m.OpenData.Close(); };
            string hoursBefore = DataRecord.FreeHours;
            try {
                wayOut.Start();
                if (m.CellVisible(0)) {   // a click on the download number; no popup over the window while the pointer stays there
                    Func<Point> pointer = Meter.Pointer; HoverCard.Quiet = true;
                    try {
                        Meter.Pointer = delegate { return new Point(m.Left + m.CellCenterX(1), m.Top + m.Height * 3 / 4); };
                        m.Clicked(Meter.Pointer());
                        for (int i = 0; i < 12; i++) { Thread.Sleep(60); m.HoverTick(); }
                        if (m.Card.Open) return 31;
                    } finally { Meter.Pointer = pointer; HoverCard.Quiet = false; m.HoverTick(); }
                } else m.ShowDataWindow();
                wayOut.Stop();
                DataWindow open = m.OpenData;
                if (open == null || !open.Visible || !IsWindowEnabled(m.Handle) || open.FreeChanged == null || open.LeftOutChanged == null) return 31;
                if (Native.GetForegroundWindow() == open.Handle) return 18;
                open.FreeChanged(true, 22, 6);
                if (DataRecord.FreeHours != "22-6") return 31;
                // A click elsewhere closes it; one in its own menu or in a list inside that menu doesn't. Which
                // window is in front is made up: nothing here really gets the keyboard.
                Func<IntPtr> realFront = DataWindow.Front;
                using (Form other = new Form()) try {
                    IntPtr front = open.Handle;
                    DataWindow.Front = delegate { return front; };
                    Action leave = delegate { open.LoseKeyboard(); Application.DoEvents(); };
                    leave();
                    if (m.OpenData != open) return 31;   // still in front: only its own parts changed places
                    open.hours.Press();
                    front = open.OpenMenu.Handle; leave();
                    if (m.OpenData != open) return 31;
                    front = open.OpenMenu.Items.OfType<ToolStripMenuItem>().First(i => i.DropDownItems.Count > 0).DropDown.Handle; leave();
                    if (m.OpenData != open) return 31;
                    front = m.RightClickMenu.Handle;   // the meter's menu is not the window's own
                    if (!open.IsLeftFor(front) || !open.IsLeftFor(IntPtr.Zero)) return 31;
                    front = other.Handle; leave();
                    if (m.OpenData != null || !open.IsDisposed) return 31;
                    if (Native.GetForegroundWindow() == other.Handle) return 18;
                } finally { DataWindow.Front = realFront; }
                // The meter never takes the keyboard: a second click on the number closes the window.
                if (m.CellVisible(0)) {
                    Point number = new Point(m.Left + m.CellCenterX(1), m.Top + m.Height * 3 / 4);
                    HoverCard.Quiet = true;
                    try {
                        m.Clicked(number);
                        open = m.OpenData;
                        if (open == null) return 31;
                        m.Clicked(number);
                        if (m.OpenData != null || !open.IsDisposed) return 31;
                    } finally { HoverCard.Quiet = false; m.HoverTick(); }
                }
                // The popup's total is Windows' figure; an incomplete one that is lower than the meter's own count is not used.
                Func<DateTime, DateTime, DataRecord.Reading> realAsk = DataRecord.Ask;
                long moved = 987000000000000; bool whole = true;
                DataRecord.Ask = delegate { DataRecord.Reading reading = new DataRecord.Reading(); reading.Complete = whole; DataRecord.Raw one = new DataRecord.Raw(); one.Id = @"\a\one"; one.Down = moved; reading.Rows.Add(one); return reading; };
                try {
                    DataRecord.Forget(); DataRecord.ReadToday(0);
                    if (!m.TodayText().StartsWith("Today: 987000.0 GB down", StringComparison.Ordinal)) return 31;
                    // The window opens with the figures that are known already, before Windows is asked again.
                    using (DataWindow ready = m.MakeDataWindow()) if (!ready.SpokenDay.StartsWith("Today: 987000.0 GB down", StringComparison.Ordinal) || ready.UpdatedText.Length == 0) return 31;
                    // An app that is left out is not in the popup's total either; the meter's own count never stands in for it.
                    m.SetLeftOut(new List<string> { "one" });
                    if (m.TodayText() != "Today: 0 KB down, 0 KB up") return 31;
                    DataRecord.Forget();
                    if (!m.TodayText().StartsWith("Today, all apps: ", StringComparison.Ordinal)) return 31;
                    m.SetLeftOut(new List<string>());
                    DataRecord.Forget(); m.Count(5000000, 1000000); whole = false; moved = 2000000; DataRecord.ReadToday(0);
                    if (m.TodayText().StartsWith("Today: 2 MB down", StringComparison.Ordinal)) return 31;
                    m.SetLeftOut(new List<string> { "one" });
                    if (m.TodayText() != "Today: 0 KB down, 0 KB up (may be incomplete)") return 31;
                    m.SetLeftOut(new List<string>());
                    moved = 987000000000000; DataRecord.ReadToday(0);   // more than the meter counted (its real count of today is in there: never a small number here), but a connection is missing: it says so
                    if (m.TodayText() != "Today: 987000.0 GB down, 0 KB up (may be incomplete)") return 31;
                } finally { DataRecord.Ask = realAsk; DataRecord.Forget(); m.SetLeftOut(new List<string>()); }
            } finally { AppDialog.Quiet = false; wayOut.Dispose(); DataRecord.FreeHours = hoursBefore; }
            if (m.MenuHas("Restart as administrator…") || m.MenuHas(Meter.NetworkMenuText) == Meter.IsAdmin() || !m.StartupChoices().SequenceEqual(new[] { "Off", "On" })) return 26;
            // The tick box decides what the restarted copy is told. Windows' permission question is "declined" here: nothing
            // starts, and this meter stays.
            string started = "";
            Meter.StartProcess = delegate(ProcessStartInfo info) { started = info.Verb + " " + info.Arguments; throw new System.ComponentModel.Win32Exception(1223); };
            try {
                foreach (bool keep in new[] { true, false }) {
                    bool wanted = keep; started = "";
                    AppDialog.Answer = delegate(DialogText text) {
                        using (AppDialog dialog = new AppDialog(text, false, 1f)) { DialogCheck tick = dialog.rowControls.OfType<DialogCheck>().First(); if (tick.Checked != wanted) tick.Toggle(); }
                        return 0;
                    };
                    m.AskForNetwork(Say.NetworkAccess(true, nothing));
                    if (started != (keep ? "runas --relaunch --keep-admin" : "runas --relaunch") || KeepAsked(started.Split(' ').Skip(1).ToArray()) != keep) return 26;
                }
                AppDialog.Answer = delegate { return 1; }; started = "";
                m.AskForNetwork(Say.NetworkAccess(true, nothing));
                if (started != "") return 26;   // Cancel
            } finally { AppDialog.Answer = null; Meter.StartProcess = Process.Start; }
            int restart = RestartTest(m);
            if (restart != 0) return restart;
            int round = MeterFixesCheck(m);
            if (round != 0) return round;
            int sensors = SensorTest(m);
            if (sensors != 0) return sensors;
            int pages = PageTest(m);
            if (pages != 0) return pages;
            int cooler = CoolerTest(m, Path.GetDirectoryName(Path.GetFullPath(args[1])));
            if (cooler != 0) return cooler;
            // Code 25 again: the tour really running, see-through and off-screen. It marks itself seen, follows its steps
            // with the highlight and the pointer, answers Next, Back, the arrow keys and Escape, and can be skipped.
            TourCard.Quiet = true;
            try {
                Action<int> pump = delegate(int times) { for (int i = 0; i < times; i++) { Application.DoEvents(); Thread.Sleep(10); } };
                m.StartTour(); pump(5);
                TourCard open = m.OpenTour;
                if (open == null || !m.TourSeen || open.Index != 0 || m.TourCell != -1 || !open.Visible) return 25;
                if (Native.GetForegroundWindow() == open.Handle || open.TakesKeyboardWhenShown) return 18;
                open.Press(open.next); pump(3);
                // The meter may move at any moment on a PC in use; the pointer follows it at the next update, within a second or two.
                Func<bool> aimed = delegate { return !m.CellVisible(1) || Math.Abs(open.NotchTipX - m.Left - m.CellCenterX(1)) <= 1; };
                Stopwatch follow = Stopwatch.StartNew();
                while (!aimed() && follow.ElapsedMilliseconds < 5000) pump(3);
                if (open.Index != 1 || m.TourCell != (m.CellVisible(1) ? 1 : -1) || !aimed()) return 25;
                if (m.CellVisible(1)) {
                    Rectangle spot = m.HighlightBounds(1);
                    using (Bitmap lit = m.RenderBitmap()) if (lit.GetPixel(spot.Left + 1, spot.Top + spot.Height / 2).A < 8) return 25;
                }
                open.Press(open.back); pump(3);
                if (open.Index != 0) return 25;
                Stopwatch keys = Stopwatch.StartNew();
                while (open.Index == 0 && keys.ElapsedMilliseconds < 3000) { Native.PostMessage(open.Handle, 0x0100, new IntPtr((int)Keys.Right), IntPtr.Zero); pump(10); }
                if (open.Index != 1) return 25;
                while (!open.IsDisposed && keys.ElapsedMilliseconds < 6000) { Native.PostMessage(open.Handle, 0x0100, new IntPtr((int)Keys.Escape), IntPtr.Zero); pump(10); }
                if (!open.IsDisposed || m.OpenTour != null || m.TourCell != -1) return 25;
                // Again, through to the last step, then "Skip tour" on the way: it closes at once.
                m.StartTour(); pump(3);
                open = m.OpenTour;
                if (open == null) return 25;
                open.GoTo(open.Count - 2); pump(2);
                if (!open.VisibleWanted(open.next) || open.next.Text != "Next") return 25;
                open.Press(open.skip); pump(3);
                if (!open.IsDisposed || m.OpenTour != null) return 25;
            } finally { TourCard.Quiet = false; if (m.OpenTour != null) m.OpenTour.Close(); }
            int second = SecondAuditCheck();
            if (second != 0) return second;
            int fixes = AuditFixesCheck();
            if (fixes == 0) fixes = TestNews();
            if (fixes == 0) fixes = TestTaskbarCare();
            if (fixes != 0) return fixes;
            // Nothing in the whole test ran into the safety net (it would hide a real error from the test).
            if (Troubles != 0) { try { File.WriteAllText(args[1] + ".error.txt", "safety net: " + LastTrouble + "\r\n" + LastStack); } catch (Exception) { } return 27; }
            using (Bitmap b = m.RenderBitmap()) {
            bool transparent=false, smooth=false;
            for (int y=0;y<b.Height;y++) for(int x=0;x<b.Width;x++) { int alpha=b.GetPixel(x,y).A; if(alpha==0) return 4; if(alpha==1) transparent=true; if(alpha>1 && alpha<255) smooth=true; }
            if (!transparent || !smooth) return 3;
            b.Save(args[1]);
        } m.Close(); }
        return 0;
    }
#if TESTID
    // The real steps, written down.
    sealed class NotedSteps : ShellSteps {
        readonly Action<string> note;
        public NotedSteps(Action<string> write) { note = write; }
        public override bool Ask(uint pid) { bool done = base.Ask(pid); note("asked to close: " + done); return done; }
        public override void End() { note("ended"); base.End(); }
        public override void Start() { note("started by the app"); base.Start(); }
    }
    // The real Task Manager, kept below every other window.
    sealed class BehindTaskManager : TaskManagerSteps {
        public long SeenAt = -1;
        static IntPtr mine;   // the one this test opened: no other is touched
        public override IntPtr Window() {
            IntPtr window = base.Window();
            if (window == IntPtr.Zero) return window;
            if (mine == IntPtr.Zero) mine = window;
            if (window != mine) return IntPtr.Zero;
            Native.SetWindowPos(window, new IntPtr(1), 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010);   // HWND_BOTTOM
            if (SeenAt < 0) SeenAt = Now();
            return window;
        }
        public string Title() {
            string title = "?";
            try { foreach (string part in new[] { "resourceTitle", "resourceName" }) With(Window(), part, delegate(IUIAutomationElement text) { title = (title == "?" ? "" : title + " · ") + text.GetCurrentPropertyValue(30005); return true; }); } catch (Exception error) { title += error.Message; }
            return title;
        }
        public void Minimize() { IntPtr window = Window(); if (window != IntPtr.Zero) Native.PostMessage(window, 0x0112, new IntPtr(0xF020), IntPtr.Zero); }   // WM_SYSCOMMAND, SC_MINIMIZE
        public void Leave() { IntPtr window = Window(); if (window != IntPtr.Zero) Native.PostMessage(window, 0x0010, IntPtr.Zero, IntPtr.Zero); }   // WM_CLOSE
    }
#endif
    // A made-up Explorer (number 1) and clock. Times are in milliseconds; -1 = never.
    sealed class MadeUpShell : ShellSteps {
        const long Never = long.MaxValue;
        public bool Agrees = true, Shows = true;   // Shows: a new one can be seen starting before it has a taskbar
        public int ClosesAfterAsk = 300, ClosesAfterEnd = 200, WindowsStarts = 500, AppStarts = 800, CrashesAfter = -1;
        public string Did = "";
        long time, gone = Never, back = Never;
        static long At(long from, int after) { return after < 0 ? Never : from + after; }
        public override long Now() { return time; }
        public override void Wait(int milliseconds) { time += milliseconds; }
        public override uint Shell() {
            if (time < gone) return 1;
            if (time < back) return 0;
            if (CrashesAfter < 0 || time < back + CrashesAfter) return 2;
            return time < back + CrashesAfter + 700 ? 0u : 3u;
        }
        public bool Holds = true;     // Windows lets the app watch it
        public int AskTakes;          // how long Windows is busy with the question
        public override bool Hold(uint pid) { return Holds; }
        public override bool Running() { return Holds && time < gone; }
        public override bool Coming(uint old) { return Shows && back != Never && time < back; }
        void Close(int after) { gone = At(time, after); back = gone == Never ? Never : At(gone, WindowsStarts); }
        public override bool Ask(uint pid) { Did += "ask "; time += AskTakes; if (Agrees) Close(ClosesAfterAsk); return Agrees; }
        public override void End() { Did += "end "; Close(ClosesAfterEnd); }
        public override void Start() { Did += "start "; if (AppStarts >= 0) back = time + AppStarts; }
        public bool Goes(bool wanted, string steps) { return ShellRestart.Run(this) == wanted && (wanted ? Did == steps : Did.StartsWith(steps, StringComparison.Ordinal)); }
    }
    // Code 35: "Restart Explorer". Every step is a stand-in: the real Explorer is never touched.
    static int RestartTest(Meter m) {
        if (!new MadeUpShell().Goes(true, "ask ")) return 35;   // the usual way: nothing is forced
        if (!new MadeUpShell { Agrees = false }.Goes(true, "ask end ")) return 35;   // it refuses; Windows starts a new one
        if (!new MadeUpShell { ClosesAfterAsk = -1 }.Goes(true, "ask end ")) return 35;   // it says yes and stays
        if (!new MadeUpShell { WindowsStarts = -1 }.Goes(true, "ask start ")) return 35;   // it closed and nobody starts a new one: the app does
        if (!new MadeUpShell { Agrees = false, ClosesAfterEnd = 12000, WindowsStarts = -1 }.Goes(true, "ask end start ")) return 35;   // it takes its time to end
        if (!new MadeUpShell { WindowsStarts = 12000 }.Goes(true, "ask ")) return 35;   // the new one takes its time: no second one beside it
        MadeUpShell shaky = new MadeUpShell { CrashesAfter = 500 };   // the new one ends at once, and the next one stays
        if (!shaky.Goes(true, "ask ") || shaky.Shell() != 3) return 35;
        if (!new MadeUpShell { WindowsStarts = -1, AppStarts = -1 }.Goes(false, "ask start start ")) return 35;   // tried again, and never called a success
        MadeUpShell stuck = new MadeUpShell { Agrees = false, ClosesAfterEnd = -1 };
        if (!stuck.Goes(false, "ask end ") || stuck.Did != "ask end ") return 35;   // never a second Explorer beside the old one
        // One that Windows doesn't let the app watch: left alone while it has the taskbar, and at most one new one after it.
        MadeUpShell unseen = new MadeUpShell { Holds = false, Agrees = false };
        if (!unseen.Goes(false, "ask ") || unseen.Did != "ask ") return 35;
        unseen = new MadeUpShell { Holds = false, WindowsStarts = -1, AppStarts = -1 };
        if (!unseen.Goes(false, "ask start ") || unseen.Did != "ask start ") return 35;
        // It refuses, and Windows took nearly all the time to say so: ending it still leaves time for the new one. Later than that it is left alone.
        MadeUpShell late = new MadeUpShell { Agrees = false, AskTakes = ShellRestart.Limit - 100 };
        if (!late.Goes(true, "ask end ")) return 35;
        late = new MadeUpShell { Agrees = false, AskTakes = ShellRestart.Limit + 100 };
        if (!late.Goes(false, "ask ") || late.Did != "ask ") return 35;
        // The time Windows takes over the question counts too: nobody waits for it and then the whole limit again.
        MadeUpShell slow = new MadeUpShell { AskTakes = 30000, WindowsStarts = -1, AppStarts = -1 };
        if (!slow.Goes(false, "ask ") || slow.Now() > ShellRestart.Limit + 1000) return 35;
        // The menu: in, out, and the question first.
        if (!m.MenuHas(Meter.RestartMenuText) || m.MenuHas("Copy readings")) return 35;
        foreach (DialogText said in new[] { Say.RestartExplorer(), Say.ExplorerFailed() })
            foreach (bool lightTheme in new[] { false, true }) foreach (float scale in new[] { 1f, 1.5f, 2f })
                using (AppDialog dialog = new AppDialog(said, lightTheme, scale)) if (!dialog.LayoutOk() || !dialog.HandleKey(Keys.Escape, null) || dialog.Result != said.Buttons.Length - 1) return 35;
        Func<bool> real = Meter.RestartShell;
        using (ManualResetEvent hold = new ManualResetEvent(true)) try {
            foreach (bool yes in new[] { false, true }) foreach (bool works in new[] { true, false }) {
                List<string> heard = new List<string>(); bool agree = yes, good = works; int runs = 0;
                Meter.RestartShell = delegate { runs++; hold.WaitOne(10000); return good; };
                AppDialog.Answer = delegate(DialogText text) { heard.Add(text.Heading); return agree ? 0 : 1; };
                ToolStripItem line = m.RightClickMenu.Items.Cast<ToolStripItem>().First(item => item.Text == Meter.RestartMenuText);
                // Exit in the middle of it waits; here something else then takes the place of closing the meter.
                bool after = false;
                hold.Reset(); line.PerformClick();
                if (yes) { line.PerformClick(); m.Close(); if (m.IsDisposed || !m.Later(delegate { after = true; })) return 35; }
                hold.Set();
                for (int i = 0; i < 500 && m.Restarting; i++) { Application.DoEvents(); Thread.Sleep(10); }
                if (m.Restarting || runs != (yes ? 1 : 0) || after != yes || m.Later(delegate { })) return 35;
                if (!heard.SequenceEqual(yes && !works ? new[] { Say.RestartExplorer().Heading, Say.ExplorerFailed().Heading } : new[] { Say.RestartExplorer().Heading })) return 35;
            }
            return 0;
        } finally { hold.Set(); AppDialog.Answer = null; Meter.RestartShell = real; }
    }
    // A made-up Task Manager. Times are in milliseconds.
    sealed class MadeUpTaskManager : TaskManagerSteps {
        public TaskManager.Answer Opens = TaskManager.Answer.Reached;
        public int Ready = 1500, Busy = 700, PageAfter = 400, ClosedAt = int.MaxValue, LeftAt = int.MaxValue;   // Busy: how long the window is there but gives no answer
        public bool Reach = true, HasPages = true;
        public string Did = "";
        public ManualResetEvent Hold;
        public Action OnTab;        // what the person does while it goes to the tab
        public int OtherAt = int.MaxValue;   // OtherAt: closed and opened again, faster than anybody looks
        long time, tabAt = -1;
        public override long Now() { return time; }
        public override void Wait(int milliseconds) { time += milliseconds; }
        public override TaskManager.Answer Open() { Did += "open "; if (Hold != null) Hold.WaitOne(10000); return Opens; }
        public override IntPtr Window() { return time >= Ready && time < ClosedAt ? new IntPtr(time < OtherAt ? 1 : 2) : IntPtr.Zero; }
        public override bool InReach(IntPtr window) { return Reach; }
        public override bool Performance(IntPtr window, bool choose, Func<bool> go) {
            if (time < Ready + Busy) throw new COMException("no answer yet");
            if (!HasPages) return false;
            if (choose && tabAt < 0) { tabAt = time; Did += "tab "; if (OnTab != null) OnTab(); }
            return tabAt >= 0 && time < LeftAt;
        }
        public override bool Press(IntPtr window, string page, Func<bool> go) { if (time < tabAt + PageAfter) return false; Did += page; return true; }
        public bool Goes(TaskManager.Answer wanted, string did, string page = "page") { return TaskManager.Run(this, page, delegate { return true; }) == wanted && Did == did; }
    }
    // Code 39: the Cooler Boost button, with a made-up fan controller. The real one is never touched.
    static int CoolerTest(Meter m, string pictures) {
        const CoolerBoost.State unknown = CoolerBoost.State.Unknown, off = CoolerBoost.State.Off, on = CoolerBoost.State.On;
        if (CoolerBoost.Supported) return 39;   // a self-test never knows the real laptop
        try { CoolerBoost.Ask("Get_Data", 0x98); return 39; } catch (IOException e) { if (!(e.InnerException is InvalidOperationException)) return 39; }   // nor reaches its fans
        if (!CoolerBoost.Barred(true, false) || !CoolerBoost.Barred(false, true) || CoolerBoost.Barred(false, false)) return 39;
        if (!CoolerBoost.Fits("Micro-Star International Co., Ltd.", "MS-15M3") || CoolerBoost.Fits("Micro-Star International Co., Ltd.", "MS-1824") || CoolerBoost.Fits("ASUSTeK COMPUTER INC.", "MS-15M3") || CoolerBoost.Fits(null, null) || CoolerBoost.Fits("Micro-Star", "")) return 39;
        Func<string, byte[], byte[]> send = CoolerBoost.Send; Func<WaitHandle, bool> patience = CoolerBoost.Wait; Func<long> clock = CoolerBoost.Clock; Action<Exception> noted = CoolerBoost.Note; Func<Point> pointer = Meter.Pointer;
        Settings s = m.Choices; HardwareUsage h = m.Readings;
        bool net = s.ShowNetwork, hw = s.ShowCpuGpu, mem = s.ShowMemory, power = s.ShowPower, details = s.HoverDetails, shown = s.ShowCoolerBoost, light = s.Light, auto = s.AutoTheme; List<string> disks = s.Disks; int width = m.Width;
        byte chip = 0x56; int writes = 0; bool stuck = false, broken = false, strange = false;
        Action<byte> put = delegate(byte value) { writes++; if (!stuck) chip = value; };
        Func<byte> get = delegate { return chip; };
        // A made-up laptop: it knows one address, and notes anything else that is sent.
        Func<string, byte[], byte[]> laptop = delegate(string method, byte[] bytes) {
            if (broken) throw new IOException("no answer");
            if (bytes.Length != 32 || bytes[0] != 0x98 || bytes.Skip(method == "Set_Data" ? 2 : 1).Any(one => one != 0) || (method != "Get_Data" && method != "Set_Data")) { strange = true; return new byte[32]; }
            byte[] answer = new byte[32]; answer[0] = 1;
            if (method == "Set_Data") put(bytes[1]); else answer[1] = get();
            return answer;
        };
        Func<Func<bool>, bool> soon = delegate(Func<bool> there) { for (int i = 0; i < 500 && !there(); i++) { Application.DoEvents(); Thread.Sleep(10); } return there(); };
        HoverCard.Quiet = true; h.Hold(true);
        try {
            CoolerBoost.Send = laptop;
            CoolerBoost.Note = delegate(Exception e) { if (!(e is TimeoutException) && e.Message != "no answer") strange = true; };   // only the made-up failures are expected
            // One bit is turned over and the other seven stay; nothing is written when it is right already.
            if (CoolerBoost.Switch(true) != on || chip != 0xD6 || CoolerBoost.Switch(true) != on || writes != 1) return 39;
            if (CoolerBoost.Switch(false) != off || chip != 0x56 || writes != 2) return 39;
            stuck = true; if (CoolerBoost.Switch(true) != off) return 39;   // what counts is what it says afterwards
            stuck = false;

            // An answer that was on its way while somebody clicked must not put the old state back, however late it comes.
            CoolerBoost.Reset();
            using (ManualResetEvent asked = new ManualResetEvent(false), hold = new ManualResetEvent(false), done = new ManualResetEvent(false), over = new ManualResetEvent(false)) {
                CoolerBoost.Looked = delegate(bool used) { if (used) { over.Set(); return; } asked.Set(); hold.WaitOne(10000); };
                CoolerBoost.Look(0);
                if (!asked.WaitOne(10000)) return 39;
                CoolerBoost.Toggle(delegate { done.Set(); }, off, CoolerBoost.Version);
                if (!done.WaitOne(10000) || CoolerBoost.Now != on) return 39;
                hold.Set();
                if (!over.WaitOne(10000) || CoolerBoost.Now != on || chip != 0xD6) return 39;
                CoolerBoost.Looked = null;
            }
            // Nothing known yet: the click turns over what the laptop says, not what the button seemed to show.
            CoolerBoost.Reset(); int turned = 0;
            CoolerBoost.Toggle(delegate { turned++; });
            if (!soon(delegate { return turned == 1; }) || CoolerBoost.Now != off || chip != 0x56) return 39;
            // A call that hangs: the click ends, a later one that is given up as well is never sent, and afterwards all is well again.
            using (ManualResetEvent began = new ManualResetEvent(false), hang = new ManualResetEvent(false), over = new ManualResetEvent(false)) {
                int calls = 0, ended = 0;
                CoolerBoost.Send = delegate(string method, byte[] bytes) { Interlocked.Increment(ref calls); began.Set(); hang.WaitOne(20000); return laptop(method, bytes); };
                CoolerBoost.Wait = delegate(WaitHandle back) { return !began.WaitOne(10000) || back.WaitOne(50); };
                for (int i = 1; i <= 2; i++) { CoolerBoost.Toggle(delegate(bool wish, bool well) { if (!well) ended++; }); if (!soon(delegate { return ended == i && !CoolerBoost.Busy; })) return 39; }
                if (calls != 1 || CoolerBoost.Now != unknown || !CoolerBoost.Silent) return 39;
                CoolerBoost.Wait = patience; CoolerBoost.Looked = delegate(bool used) { if (used) over.Set(); }; hang.Set(); CoolerBoost.Look(0);
                if (!over.WaitOne(10000) || CoolerBoost.Now != off || CoolerBoost.Silent) return 39;
                CoolerBoost.Looked = null; Thread.Sleep(100);
                if (calls != 2) return 39;
            }
            // A write that takes effect after it was given up: the click made meanwhile waits for it, and has the last word.
            CoolerBoost.Send = laptop;
            using (ManualResetEvent began = new ManualResetEvent(false), hang = new ManualResetEvent(false)) {
                int waits = 0, sent = 0, ended = 0; bool first = true, second = false;
                put = delegate(byte value) { if (Interlocked.Increment(ref sent) == 1) { began.Set(); hang.WaitOne(20000); } chip = value; };
                CoolerBoost.Wait = delegate(WaitHandle back) { return Interlocked.Increment(ref waits) == 2 ? !began.WaitOne(10000) || back.WaitOne(50) : back.WaitOne(10000); };
                CoolerBoost.Toggle(delegate(bool wish, bool well) { first = well; ended++; });
                if (!soon(delegate { return ended == 1 && !CoolerBoost.Busy; }) || first || CoolerBoost.Now != unknown) return 39;
                CoolerBoost.Toggle(delegate(bool wish, bool well) { second = well; ended++; });
                hang.Set();
                if (!soon(delegate { return ended == 2; }) || !second || CoolerBoost.Now != off || chip != 0x56 || sent != 2) return 39;
                CoolerBoost.Wait = patience;
            }
            // Three quick clicks while the first is still on its way: the last wish wins and is answered once.
            foreach (int clicks in new[] { 2, 3 }) {
                CoolerBoost.Reset(); chip = 0x56; CoolerBoost.Look(0); if (!soon(delegate { return CoolerBoost.Now == off; })) return 39;
                using (ManualResetEvent began = new ManualResetEvent(false), hold = new ManualResetEvent(false)) {
                    int first = 0, answers = 0; bool wished = false, worked = false;
                    put = delegate(byte value) { if (Interlocked.Increment(ref first) == 1) { began.Set(); hold.WaitOne(10000); } chip = value; };
                    Action<bool, bool> told = delegate(bool wish, bool well) { wished = wish; worked = well; Interlocked.Increment(ref answers); };
                    CoolerBoost.Toggle(told);
                    if (!began.WaitOne(10000)) return 39;
                    for (int i = 1; i < clicks; i++) CoolerBoost.Toggle(told);
                    if (!CoolerBoost.Busy) return 39;
                    hold.Set();
                    if (!soon(delegate { return answers > 0; })) return 39;
                    Thread.Sleep(50);
                    if (answers != 1 || !worked || wished != (clicks == 3) || CoolerBoost.Now != (clicks == 3 ? on : off) || chip != (clicks == 3 ? 0xD6 : 0x56) || CoolerBoost.Busy) return 39;
                }
            }
            put = delegate(byte value) { writes++; if (!stuck) chip = value; };
            // A switch or a look that fails leaves "unknown", never an old answer.
            broken = true; bool failed = false; int heard = 0;
            CoolerBoost.Toggle(delegate(bool wish, bool well) { failed = !well; heard++; });
            if (!soon(delegate { return heard > 0; }) || !failed || CoolerBoost.Now != unknown) return 39;
            broken = false; chip = 0xD6; CoolerBoost.Reset(); CoolerBoost.Look(10);
            if (!soon(delegate { return CoolerBoost.Now == on; })) return 39;
            chip = 0x56; CoolerBoost.Look(10); Thread.Sleep(50); if (CoolerBoost.Now != on) return 39;   // not again so soon
            broken = true; CoolerBoost.Look(0); if (!soon(delegate { return CoolerBoost.Now == unknown; })) return 39;
            broken = false; CoolerBoost.Reset(); chip = 0x56;
            if (strange) return 39;

            // The meter. Another laptop sees no button, no line in the menu and no wider meter.
            s.ShowNetwork = s.ShowCpuGpu = s.ShowMemory = true; s.ShowPower = false; s.Disks = new List<string>(); s.HoverDetails = true; s.ShowCoolerBoost = new Settings().ShowCoolerBoost;
            Func<ToolStripMenuItem> line = delegate { m.FillMenu(); return m.RightClickMenu.Items.OfType<ToolStripMenuItem>().First(item => item.Text == "Display").DropDownItems.OfType<ToolStripMenuItem>().FirstOrDefault(item => item.Text == Meter.CoolerMenuText); };
            int without = m.FreshWidth(1f);
            if (m.CellVisible(8) || line() != null) return 39;
            CoolerBoost.Pretend = true;
            if (!m.CellVisible(8) || m.CellVisible(9) || m.FreshWidth(1f) != without + 40 || line() == null || !line().Checked) return 39;
            line().PerformClick(); if (s.ShowCoolerBoost || m.CellVisible(8) || m.FreshWidth(1f) != without) return 39;
            m.FillMenu(); m.RightClickMenu.Items.OfType<ToolStripMenuItem>().First(item => item.Text == "Display").DropDownItems.OfType<ToolStripMenuItem>().First(item => item.Text == "Restore display defaults").PerformClick();
            if (!s.ShowCoolerBoost) return 39;
            DiskList.Entry[] known = DiskList.Known; bool knownRead = DiskList.Read;
            try {
                DiskList.Known = new[] { Lettered("D:") }; DiskList.Read = true; s.ShowNetwork = s.ShowCpuGpu = s.ShowMemory = false; s.Disks = new List<string> { "D:" };
                if (m.DiskMenu().DropDownItems.OfType<ToolStripMenuItem>().Single(item => item.Checked).Enabled) return 39;
            } finally { DiskList.Known = known; DiskList.Read = knownRead; s.ShowNetwork = s.ShowCpuGpu = s.ShowMemory = true; s.Disks = new List<string>(); }
            m.Width = m.FreshWidth(1f);
            // Both rows of it are the same button, and the number beside it stays a number.
            Func<int, Point> spot = delegate(int row) { return new Point(m.Left + m.CellCenterX(8), m.Top + m.Height * (row * 2 + 1) / 4); };
            if (m.HitCell(spot(0)) != 8 || m.HitCell(spot(1)) != 8 || m.HitCell(new Point(m.Left + m.CellCenterX(5), spot(1).Y)) != 5) return 39;
            Rectangle tile = m.HighlightBounds(8);
            if (tile.Left < m.HighlightBounds(5).Right || tile.Right > m.Width || tile.Top < 0 || tile.Bottom > m.Height || tile.Width != tile.Height) return 39;
            // Changed by another program: the meter notices by itself, and draws it.
            m.FanRights = true; CoolerBoost.Reset(); chip = 0xD6;
            if (!soon(delegate { return CoolerBoost.Now == on && m.DrawnFor.Contains("|On"); })) return 39;
            long later = 0; CoolerBoost.Clock = delegate { return clock() + Interlocked.Read(ref later); };
            chip = 0x56; Interlocked.Exchange(ref later, Stopwatch.Frequency * 11);   // eleven seconds on, with a state that is known
            if (!soon(delegate { return CoolerBoost.Now == off && m.DrawnFor.Contains("|Off|"); })) return 39;
            // Turned on elsewhere, looked at, but not drawn yet: a click on the button that still looks off means on.
            chip = 0xD6; CoolerBoost.Look(0); for (int i = 0; i < 500 && CoolerBoost.Now != on; i++) Thread.Sleep(10);
            if (!m.DrawnFor.Contains("|Off|")) return 39;
            m.Clicked(spot(0)); if (!soon(delegate { return !CoolerBoost.Busy; }) || CoolerBoost.Now != on || chip != 0xD6) return 39;
            m.Clicked(spot(0)); if (!soon(delegate { return !CoolerBoost.Busy; }) || CoolerBoost.Now != off || chip != 0x56) return 39;
            // A click turns it on, the next one off. No menu, no window, no Task Manager.
            m.FanRights = true;
            int managers = 0; Func<TaskManagerSteps> steps = TaskManager.NewSteps; TaskManager.NewSteps = delegate { managers++; return new MadeUpTaskManager(); };
            try {
                Meter.Pointer = delegate { return spot(0); };
                foreach (CoolerBoost.State wantedNow in new[] { on, off, on }) {
                    m.Clicked(spot(wantedNow == off ? 1 : 0));
                    if (!soon(delegate { return CoolerBoost.Now == wantedNow && !CoolerBoost.Busy; }) || chip != (wantedNow == on ? 0xD6 : 0x56)) return 39;
                    for (int i = 0; i < 12; i++) { Thread.Sleep(60); m.HoverTick(); }
                    if (m.Card.Open || m.Noticing || m.RightClickMenu.Visible || m.OpenData != null || managers != 0) return 39;
                }
                // Refused: a note says so.
                stuck = true; m.Clicked(spot(0));
                if (!soon(delegate { return m.Noticing; }) || m.Card.Title != Say.CoolerFailed(false) || CoolerBoost.Now != on) return 39;
                m.EndNotice(); m.HoverTick();
                // Refused, but clicked again before that was told: nothing is said about the older click.
                int told = CoolerBoost.Answered; m.Clicked(spot(0)); for (int i = 0; i < 500 && CoolerBoost.Answered == told; i++) Thread.Sleep(10);
                stuck = false; m.Clicked(spot(0)); Application.DoEvents();
                if (m.Noticing || !soon(delegate { return CoolerBoost.Answered == told + 2; }) || CoolerBoost.Now != off) return 39;
                Application.DoEvents(); if (m.Noticing) return 39;
                // Nor over Task Manager, when a number was clicked meanwhile.
                stuck = true; m.Clicked(spot(0)); for (int i = 0; i < 500 && CoolerBoost.Answered == told + 2; i++) Thread.Sleep(10);
                int opened = managers; m.Clicked(new Point(m.Left + m.CellCenterX(2), m.Top + m.Height / 4)); Application.DoEvents(); stuck = false;
                if (managers != opened + 1 || m.Noticing && m.Card.Title == Say.CoolerFailed(true)) return 39;
                TaskManager.Forget(); m.EndNotice(); Thread.Sleep(100); Application.DoEvents(); m.EndNotice();
                m.Clicked(spot(0)); if (!soon(delegate { return !CoolerBoost.Busy && CoolerBoost.Now == on; })) return 39;
                // Without administrator rights it asks for them and touches nothing.
                int before = writes; List<string> asked = new List<string>();
                m.FanRights = false; AppDialog.Answer = delegate(DialogText text) { asked.Add(text.Heading); return 1; };
                m.Clicked(spot(0));
                if (asked.Count != 1 || asked[0] != Say.CoolerAccess(true, null).Heading || writes != before || CoolerBoost.Busy) return 39;
                if (m.TitleFor(8) != "Cooler Boost") return 39;
            } finally { TaskManager.NewSteps = steps; AppDialog.Answer = null; m.FanRights = true; }
            // Pointed at, it says what it is and what a click does, also with the popups for numbers switched off.
            s.HoverDetails = false;
            Meter.Pointer = delegate { return new Point(m.Left - 50, m.Top - 50); }; m.HoverTick();
            Meter.Pointer = delegate { return spot(1); };
            if (!soon(delegate { m.HoverTick(); return m.Card.Open; }) || m.Card.Shown != Say.CoolerNote(on, true, false) || m.Card.Title != "Cooler Boost" + " · On" || m.TitleFor(8) != "Cooler Boost · On" || m.FooterFor(8, 0) != "") return 39;
            using (Bitmap card = new Bitmap(m.Card.Width, m.Card.Height)) { m.Card.DrawToBitmap(card, new Rectangle(Point.Empty, card.Size)); card.Save(Path.Combine(pictures, "fan-popup.png")); }
            Meter.Pointer = delegate { return new Point(m.Left + m.CellCenterX(2), m.Top + m.Height / 4); };
            for (int i = 0; i < 15; i++) { m.HoverTick(); Thread.Sleep(60); }
            if (m.Card.Open) return 39;
            // What is drawn: each state looks different, and only inside the button.
            if (!Meter.BlackOn(Color.FromArgb(96, 205, 255), true) || Meter.BlackOn(Color.FromArgb(0, 120, 212), false) || !Meter.BlackOn(Color.FromArgb(255, 185, 0), false) || Meter.BlackOn(Color.FromArgb(40, 40, 60), true)) return 39;
            s.AutoTheme = false; Thread.Sleep(300);
            foreach (bool dark in new[] { true, false }) foreach (float scale in new[] { 1f, 1.5f, 2f }) {
                s.Light = !dark; m.Size = new Size(m.FreshWidth(scale), (int)(34 * scale)); tile = m.HighlightBounds(8);
                List<Bitmap> looks = new List<Bitmap>();
                try {
                    foreach (int look in new[] { 0, 1, 2, 3 }) {   // off, pointed at, on, no answer
                        chip = (byte)(look == 2 ? 0xD6 : 0x56); broken = look == 3; CoolerBoost.Reset(); CoolerBoost.Look(0);
                        for (int i = 0; i < 500 && CoolerBoost.Now == unknown && !CoolerBoost.Silent; i++) Thread.Sleep(10);   // no events here: a new network figure would change the picture too
                        if (CoolerBoost.Silent != (look == 3)) return 39;
                        m.PointAt(look == 1 ? 8 : -1); m.Size = new Size(m.FreshWidth(scale), (int)(34 * scale));
                        looks.Add(m.RenderBitmap());
                    }
                    broken = false;
                    for (int one = 0; one < 4; one++) for (int other = one + 1; other < 4; other++) {
                        int inside = 0;
                        for (int y = 0; y < looks[one].Height; y++) for (int x = 0; x < looks[one].Width; x++) {
                            if (looks[one].GetPixel(x, y) == looks[other].GetPixel(x, y)) continue;
                            if (!tile.Contains(x, y)) return 39;
                            inside++;
                        }
                        if (inside < tile.Width * tile.Height / 20) return 39;
                    }
                    if (scale != 1.5f) using (Bitmap sheet = new Bitmap(looks[0].Width + 20, looks[0].Height * 4 + 50)) using (Graphics g = Graphics.FromImage(sheet)) {
                        g.Clear(dark ? Color.FromArgb(28, 28, 28) : Color.FromArgb(230, 233, 238));
                        for (int i = 0; i < 4; i++) g.DrawImageUnscaled(looks[i], 10, 10 + i * (looks[i].Height + 10));
                        sheet.Save(Path.Combine(pictures, "fan-" + (dark ? "dark" : "light") + "-" + (int)scale + "x.png"));
                    }
                } finally { foreach (Bitmap look in looks) look.Dispose(); }
            }
            return strange ? 39 : 0;
        } catch (IOException) { return 39;   // the made-up laptop refused what it was sent
        } finally {
            CoolerBoost.Pretend = null; CoolerBoost.Looked = null; CoolerBoost.Send = send; CoolerBoost.Wait = patience; CoolerBoost.Clock = clock; CoolerBoost.Note = noted; CoolerBoost.Reset(); m.FanRights = null;
            Meter.Pointer = pointer; HoverCard.Quiet = false; m.PointAt(-1);
            s.ShowNetwork = net; s.ShowCpuGpu = hw; s.ShowMemory = mem; s.ShowPower = power; s.Disks = disks; s.HoverDetails = details; s.ShowCoolerBoost = shown; s.Light = light; s.AutoTheme = auto;
            m.FreshWidth(1f); m.Width = width; m.AskFor(); m.HoverTick(); m.FillMenu(); h.Hold(false);
        }
    }
    // Code 38: a click on a number opens its page in Task Manager. The real one is never touched.
    static int PageTest(Meter m) {
        TaskManager.Answer reached = TaskManager.Answer.Reached, dropped = TaskManager.Answer.Dropped;
        if (!new MadeUpTaskManager().Goes(reached, "open tab page")) return 38;   // slow, silent at first, and the page comes after the tab
        if (!new MadeUpTaskManager().Goes(TaskManager.Answer.NotFound, "open tab ", "")) return 38;   // a card or disk nobody can name: the tab alone
        if (!new MadeUpTaskManager { Reach = false }.Goes(TaskManager.Answer.OutOfReach, "open ")) return 38;
        if (!new MadeUpTaskManager { HasPages = false }.Goes(TaskManager.Answer.NotFound, "open ")) return 38;
        if (!new MadeUpTaskManager { Opens = TaskManager.Answer.NotOpened }.Goes(TaskManager.Answer.NotOpened, "open ")) return 38;
        if (!new MadeUpTaskManager { ClosedAt = 1800 }.Goes(dropped, "open ")) return 38;            // closed again before it was ready
        if (!new MadeUpTaskManager { PageAfter = 3000, OtherAt = 3000 }.Goes(dropped, "open tab ")) return 38;   // closed and opened again: that one is not its business
        if (!new MadeUpTaskManager { PageAfter = 3000, LeftAt = 3000 }.Goes(dropped, "open tab ")) return 38;   // the person chose another tab: it is left alone
        MadeUpTaskManager never = new MadeUpTaskManager { Ready = int.MaxValue };
        if (!never.Goes(TaskManager.Answer.NotOpened, "open ") || never.Now() > TaskManager.Patience + 1000) return 38;
        if (TaskManager.Graphics("luid_0x00000000_0x00014222") != "gpu_entry_0_0_82466" || TaskManager.Graphics("luid_0x00000001_0xFFFFFFFF") != "gpu_entry_0_1_4294967295" || TaskManager.Graphics(null) != "" || TaskManager.Graphics("luid") != "") return 38;
        DiskUse[] disks = HardwareUsage.DisksFrom(new[] { "D:", "S:", "Z:" }, Counted("_Total", 1, "0 C:", 58, "12 D: E:", 40, "3 S:", 91, "4 S:", 20), Counted(), Counted());
        if (TaskManager.Disk(disks[0].Number) != "disk_entry_12" || disks[1].Number != 4 || TaskManager.Disk(disks[2].Number) != "") return 38;
        if (Say.TaskManager(reached, "CPU") != "" || Say.TaskManager(dropped, "CPU") != "" || !Say.TaskManager(TaskManager.Answer.OutOfReach, "Disk 1").EndsWith("Performance, then Disk 1", StringComparison.Ordinal)) return 38;
        if (TaskManagerSteps.IsGenuine(m.Handle, Path.Combine(Environment.SystemDirectory, "Taskmgr.exe")) || !TaskManagerSteps.IsGenuine(m.Handle, Application.ExecutablePath)) return 38;   // a window of another program
        // The meter itself: every number asks for its own page, the menu stays shut, and no popup covers what opened.
        Settings s = m.Choices; HardwareUsage h = m.Readings;
        bool net = s.ShowNetwork, hw = s.ShowCpuGpu, mem = s.ShowMemory; List<string> chosen = s.Disks; int width = m.Width;
        Func<TaskManagerSteps> real = TaskManager.NewSteps; Func<Point> pointer = Meter.Pointer;
        GpuAdapter.Info realCard = GpuAdapter.Main, madeUpCard = new GpuAdapter.Info();   // also on a PC without a card
        madeUpCard.Key = "luid_0x00000000_0x00014222"; madeUpCard.Name = "Test card";
        HoverCard.Quiet = true; h.Hold(true);
        try {
            s.ShowNetwork = s.ShowCpuGpu = s.ShowMemory = true; s.Disks = new List<string> { "D:", "S:" };
            h.Disks = disks.Take(2).ToArray(); m.Width = m.FreshWidth(1f);
            GpuAdapter.Use(madeUpCard);
            string[] pages = { null, null, "dashSidebarCpuButton", "gpu_entry_0_0_82466", "dashSidebarMemoryButton", "gpu_entry_0_0_82466", "disk_entry_12", "disk_entry_4" };
            for (int cell = 2; cell < 8; cell++) {
                MadeUpTaskManager made = new MadeUpTaskManager();
                TaskManager.NewSteps = delegate { return made; };
                int at = cell;
                Meter.Pointer = delegate { return new Point(m.Left + m.CellCenterX(at), m.Top + (at % 2 == 0 ? m.Height / 4 : m.Height * 3 / 4)); };   // stays on the number when the meter moves
                m.Clicked(Meter.Pointer());
                for (int i = 0; i < 500 && made.Did != "open tab " + pages[cell]; i++) { Application.DoEvents(); Thread.Sleep(10); }
                if (made.Did != "open tab " + pages[cell] || m.RightClickMenu.Visible || m.OpenData != null) return 38;
                for (int i = 0; i < 12; i++) { Thread.Sleep(60); m.HoverTick(); }
                if (m.Card.Open) return 38;
            }
            string called;
            m.PageOf(6, out called); if (called != "Disk 12 (D:)") return 38;
            m.PageOf(3, out called); if (called != (GpuAdapter.All.Length > 1 ? "Test card" : "GPU")) return 38;   // which of two cards
            // Out of reach: a note says what to choose. After it the popup stays away while the pointer is still on the number.
            MadeUpTaskManager far = new MadeUpTaskManager { Reach = false };
            TaskManager.NewSteps = delegate { return far; };
            int asked = 0;
            TaskManager.NewSteps = delegate { asked++; return far; };
            m.Clicked(new Point(m.Left + m.CellCenterX(2), m.Top - 3));   // let go just above CPU
            if (asked != 0) return 38;
            Meter.Pointer = delegate { return new Point(m.Left + m.CellCenterX(2), m.Top + m.Height / 4); };
            m.Clicked(Meter.Pointer());
            for (int i = 0; i < 500 && !m.Noticing; i++) { Application.DoEvents(); Thread.Sleep(10); }
            if (!m.Noticing) return 38;
            m.EndNotice();
            for (int i = 0; i < 25; i++) { m.HoverTick(); if (m.Card.Open) return 38; Thread.Sleep(60); }
            // A second click while the first one is on its way through Task Manager: the first one stops there.
            MadeUpTaskManager early = new MadeUpTaskManager { PageAfter = 0 }, late = new MadeUpTaskManager();
            using (ManualResetEvent ready = new ManualResetEvent(false)) {
                TaskManager.Answer earlyAnswer = reached, lateAnswer = dropped; int left = 2;
                early.OnTab = delegate {
                    TaskManager.NewSteps = delegate { return late; };
                    TaskManager.Show("late", delegate(TaskManager.Answer answer) { lateAnswer = answer; if (Interlocked.Decrement(ref left) == 0) ready.Set(); });
                };
                TaskManager.NewSteps = delegate { return early; };
                TaskManager.Show("early", delegate(TaskManager.Answer answer) { earlyAnswer = answer; if (Interlocked.Decrement(ref left) == 0) ready.Set(); });
                if (!ready.WaitOne(10000) || earlyAnswer != dropped || lateAnswer != reached || early.Did != "open tab " || late.Did != "open tab late") return 38;
            }
            // A click on upload or download, whose window has nothing to do with Task Manager, ends it as well.
            using (ManualResetEvent hold = new ManualResetEvent(false), ready = new ManualResetEvent(false)) {
                MadeUpTaskManager waiting = new MadeUpTaskManager { Hold = hold }; TaskManager.Answer ended = reached;
                TaskManager.NewSteps = delegate { return waiting; };
                TaskManager.Show("page", delegate(TaskManager.Answer answer) { ended = answer; ready.Set(); });
                m.Clicked(new Point(m.Left + m.CellCenterX(1), m.Top + m.Height * 3 / 4)); m.CloseDataWindow();
                hold.Set();
                if (!ready.WaitOne(10000) || ended != dropped || waiting.Did.Contains("tab")) return 38;
            }
            // Two clicks while Task Manager is still opening: only the second one's page is picked.
            using (ManualResetEvent hold = new ManualResetEvent(false)) {
                MadeUpTaskManager first = new MadeUpTaskManager { Hold = hold }, second = new MadeUpTaskManager { Hold = hold };
                List<string> heard = new List<string>();
                TaskManager.NewSteps = delegate { return first; };
                TaskManager.Show("first", delegate(TaskManager.Answer answer) { lock (heard) heard.Add("first " + answer); });
                TaskManager.NewSteps = delegate { return second; };
                TaskManager.Show("second", delegate(TaskManager.Answer answer) { lock (heard) heard.Add("second " + answer); });
                hold.Set();
                for (int i = 0; i < 500; i++) { lock (heard) if (heard.Count == 2) break; Thread.Sleep(10); }
                lock (heard) if (!heard.OrderBy(line => line).SequenceEqual(new[] { "first Dropped", "second Reached" })) return 38;
                if (first.Did.Contains("tab") || second.Did != "open tab second") return 38;
            }
            return 0;
        } finally {
            GpuAdapter.Use(realCard);
            TaskManager.NewSteps = real; Meter.Pointer = pointer; HoverCard.Quiet = false;
            s.ShowNetwork = net; s.ShowCpuGpu = hw; s.ShowMemory = mem; s.Disks = chosen;
            m.FreshWidth(1f); m.Width = width; m.AskFor(); m.HoverTick(); h.Hold(false);
        }
    }
    static Dictionary<string, double> Counted(params object[] pairs) {
        Dictionary<string, double> all = new Dictionary<string, double>();
        for (int i = 0; i < pairs.Length; i += 2) all[(string)pairs[i]] = Convert.ToDouble(pairs[i + 1], CultureInfo.InvariantCulture);
        return all;
    }
    static DiskList.Entry Lettered(params string[] letters) { DiskList.Entry disk = new DiskList.Entry(); disk.Key = letters[0]; disk.Letters = letters; return disk; }
    // Code 36: disk activity, power use and the processor's temperature, with made-up figures.
    static int SensorTest(Meter m) {
        // Which disks: at most two, known by their first drive letter.
        Func<IEnumerable<string>, string> list = keys => string.Join(" ", keys.ToArray());
        if (list(DiskList.Tidy(new[] { " d:", null, "", "CD", "C:", "c:", "E:" })) != "C: D:" || DiskList.Tidy(null).Count != 0) return 36;
        List<string> two = new List<string> { "C:", "D:" };
        if (list(DiskList.With(two, Lettered("E:"))) != "C: D:" || list(DiskList.With(two, Lettered("C:"))) != "D:" || list(DiskList.With(new List<string> { "D:" }, Lettered("C:"))) != "C: D:" || list(DiskList.With(two, Lettered("B:", "D:"))) != "C:" || list(two) != "C: D:") return 36;
        // One disk with two drives, a disk without a letter, and a drive spread over two disks.
        DiskList.Entry[] found = DiskList.From(new[] { "_Total", "3 S:", "1 D: E:", "0 C:", "2", "4 S:" }, letter => "Drive " + letter);
        if (list(found.Select(disk => disk.Key + "=" + disk.Name + ";")) != "C:=Drive C:; D:=Drive D:, Drive E:; S:=Drive S:;") return 36;
        if (DiskList.Size(2000398934016.0) != "1.8 TB" || DiskList.Size(256355860480.0) != "239 GB") return 36;
        DiskUse[] used = HardwareUsage.DisksFrom(new[] { "C:", "S:", "Z:" }, Counted("_Total", 1, "0 C:", 58.4, "3 S:", 91, "4 S:", 97), Counted("0 C:", 2500000, "3 S:", 1000000, "4 S:", 3000000), Counted("0 C:", 1000000));
        if (list(used.Select(disk => disk.Key + disk.Busy)) != "C:42% S:9% Z:—" || used[0].Read != 2500000 || used[0].Written != 1000000 || used[1].Read != 4000000 || !double.IsNaN(used[1].Written) || ProcessUsage.DiskSpeed(used[1].Written) != "—") return 36;
        if (HardwareUsage.DisksFrom(new[] { "C:" }, Counted("0 C:", 100.7), Counted(), Counted())[0].Busy != "0%") return 36;
        // Watts: the whole processor, never its parts or the total line (which stays 0); no meter is a dash, not 0.
        if (HardwareUsage.ProcessorPower(Counted("RAPL_Package0_DRAM", 2000, "RAPL_Package0_PKG", 55037, "RAPL_Package0_PP0", 40000, "_Total", 0)) != "55 W") return 36;
        if (HardwareUsage.ProcessorPower(Counted("RAPL_Package0_PKG", 30000, "RAPL_Package1_PKG", 31000)) != "61 W" || HardwareUsage.ProcessorPower(Counted("_Total", 0)) != "—" || HardwareUsage.Watts(9000000) != "—") return 36;
        // Heat: the only sensor or the one named after the processor; never a guess, an impossible value or one that doesn't move.
        string zone;
        Func<Dictionary<string, double>, int> heat = zones => { string which; return HeatSensor.Processor(zones, out which); };
        if (heat(Counted(@"\_TZ.THRM", 3382)) != 65 || heat(Counted("A", 3382, "B", 3002)) != -1 || heat(Counted("A", 3502, @"\_TZ.CPUZ", 3382)) != 65) return 36;
        if (heat(Counted("A", 2732)) != -1 || heat(Counted("A", 4100)) != -1 || heat(Counted("A", 3382, "B", 2732)) != -1 || heat(Counted()) != -1) return 36;
        if (HeatSensor.Processor(Counted("A", 3502, "CPU1", 3382), out zone) != 65 || zone != "CPU1") return 36;
        HeatSensor still = new HeatSensor(), moving = new HeatSensor();
        for (int i = 0; i < 50; i++) if (still.Believe("A", 28 + i % 2) != -1) return 36;
        if (moving.Believe("A", 60) != -1 || moving.Believe("A", 61) != -1 || moving.Believe(null, -1) != -1 || moving.Believe("A", 64) != 64 || moving.Believe("A", 60) != 60 || moving.Believe("B", 60) != -1) return 36;
        // The settings file: what is wrong in it is put right, and a meter with only the new columns stays as it is.
        string folder = Path.Combine(Path.GetTempPath(), "TaskbarNet-sensors-" + Process.GetCurrentProcess().Id.ToString(CultureInfo.InvariantCulture)), file = Path.Combine(folder, "settings.xml");
        try {
            Directory.CreateDirectory(folder);
            foreach (bool none in new[] { false, true }) {
                Settings kept = new Settings(); kept.ShowNetwork = kept.ShowCpuGpu = kept.ShowMemory = false; kept.ShowPower = false; kept.Disks = none ? new List<string> { "?" } : new List<string> { "e:", "C:", "D:" };
                Meter.WriteSettings(file, kept);
                bool there; Settings back = Meter.ReadSettings(new[] { file }, file, out there);
                if (!there || back.ShowPower || back.ShowNetwork != none || back.ShowMemory != none || list(back.Disks) != (none ? "" : "C: E:")) return 36;
            }
            Settings watts = new Settings(); watts.ShowNetwork = watts.ShowCpuGpu = watts.ShowMemory = false; watts.ShowPower = true; bool read;
            Meter.WriteSettings(file, watts); watts = Meter.ReadSettings(new[] { file }, file, out read);
            if (!read || !watts.ShowPower || watts.ShowNetwork || watts.ShowCpuGpu || watts.ShowMemory) return 36;
        } finally { try { Directory.Delete(folder, true); } catch (Exception) { } }
        // The real counters of this PC: a disk that Windows lists has a reading within half a minute. Without the counters there is nothing to check.
        string[] listed = new string[0];
        try { listed = new PerformanceCounterCategory("PhysicalDisk").GetInstanceNames(); } catch (Exception) { }
        string[] letters = DiskList.From(listed, letter => letter).Select(disk => disk.Key).ToArray();
        HardwareUsage real = new HardwareUsage(); real.DiskKeys = letters;
        Stopwatch wait = Stopwatch.StartNew();
        while (letters.Length > 0 && !real.Disks.Any(disk => disk.Busy != "—")) { if (wait.ElapsedMilliseconds > 30000) return 36; real.Refresh(); Thread.Sleep(200); }

        Settings s = m.Choices; HardwareUsage h = m.Readings; DiskList.Entry[] known = DiskList.Known; bool knownRead = DiskList.Read;
        bool net = s.ShowNetwork, hw = s.ShowCpuGpu, mem = s.ShowMemory, power = s.ShowPower; List<string> disks = s.Disks; int width = m.Width;
        if (!h.Hold(true)) return 36;
        try {
            // Off until somebody ticks them, and nothing is read for them until then.
            Settings fresh = new Settings();
            if (fresh.ShowPower || fresh.Disks.Count != 0) return 36;
            s.ShowPower = false; s.Disks = new List<string>(); m.AskFor(); if (h.WantPower || h.DiskKeys.Length != 0) return 36;
            s.ShowPower = true; s.Disks = two; m.AskFor(); if (!h.WantPower || list(h.DiskKeys) != "C: D:") return 36;
            // Every mix of columns: each number is under the pointer at its own place, and no column touches the next.
            for (int mix = 1; mix < 48; mix++) {
                s.ShowNetwork = mix % 2 == 1; s.ShowCpuGpu = mix / 2 % 2 == 1; s.ShowMemory = mix / 4 % 2 == 1; s.ShowPower = mix / 8 % 2 == 1;
                s.Disks = mix < 16 ? new List<string>() : mix < 32 ? new List<string> { "D:" } : two;
                h.CpuPower = "148 W"; h.GpuPower = "320 W"; h.Disks = HardwareUsage.DisksFrom(two.ToArray(), Counted("0 C:", 0, "1 D:", 97), Counted(), Counted());
                m.Width = m.FreshWidth(1.5f);
                int edge = -1;
                for (int cell = 0; cell < 8; cell++) {
                    bool there = cell < 2 ? s.ShowNetwork : cell < 4 ? s.ShowCpuGpu || s.ShowPower : cell < 6 ? s.ShowMemory : cell - 6 < s.Disks.Count;
                    if (m.CellVisible(cell) != there) return 36;
                    if (!there) continue;
                    if (m.HitCell(new Point(m.Left + m.CellCenterX(cell), m.Top + (cell % 2 == 0 ? m.Height / 4 : m.Height * 3 / 4))) != cell) return 36;
                    Rectangle spot = m.HighlightBounds(cell);
                    if (spot.Left < (cell % 2 == 0 ? edge : 0) || spot.Right > m.Width || spot.Width < 20) return 36;
                    if (cell % 2 == 1 || (cell == 6 && s.Disks.Count == 1)) edge = spot.Right;
                }
                if (s.Disks.Count == 1 && m.HitCell(new Point(m.Right - 4, m.Bottom - 3)) != 6) return 36;   // the empty row under a single disk
            }
            // What is drawn: a new reading changes the picture in its own place and nowhere else.
            s.ShowNetwork = s.ShowCpuGpu = s.ShowMemory = s.ShowPower = true; s.Disks = two;
            Action<string, string, int> put = delegate(string cpu, string gpu, int idle) { h.CpuPower = cpu; h.GpuPower = gpu; h.Disks = HardwareUsage.DisksFrom(two.ToArray(), Counted("0 C:", 50, "1 D:", idle), Counted(), Counted()); };
            put("35 W", "20 W", 50); m.Width = m.FreshWidth(1.5f);
            using (Bitmap before = m.RenderBitmap())
                for (int part = 0; part < 3; part++) {
                    put(part == 0 ? "71 W" : "35 W", part == 1 ? "84 W" : "20 W", part == 2 ? 23 : 50);
                    Rectangle spot = m.HighlightBounds(new[] { 2, 3, 7 }[part]); int inside = 0;
                    using (Bitmap after = m.RenderBitmap())
                        for (int y = 0; y < before.Height; y++) for (int x = 0; x < before.Width; x++) if (before.GetPixel(x, y) != after.GetPixel(x, y)) { if (!spot.Contains(x, y)) return 36; inside++; }
                    if (inside < 5) return 36;
                }
            // Room for the watts and the disks is made, and given back when they go.
            int wide = m.FreshWidth(1f); s.ShowPower = false; int slim = m.FreshWidth(1f); s.Disks = new List<string>(); int slimmest = m.FreshWidth(1f);
            if (wide - slim < 25 || slim - slimmest < 40) return 36;
            // The popups.
            s.Disks = two; h.Cpu = "42%"; h.CpuTemperature = 65;
            if (m.TitleFor(2) != "CPU · 42%\n65 °C") return 36;
            h.CpuTemperature = -1; if (m.TitleFor(2) != "CPU · 42%") return 36;
            h.Disks = HardwareUsage.DisksFrom(two.ToArray(), Counted("1 D:", 58), Counted("1 D:", 12300000), Counted("1 D:", 400000));
            if (m.TitleFor(7) != "Disk D: · 42% busy\nreading 12.3 MB/s · writing 0.4 MB/s" || m.TitleFor(6) != "Disk C: · —" || m.FooterFor(7, 3).Length == 0 || m.FooterFor(7, 0) != "" || m.FooterFor(2, 3) != "") return 36;
            // The menu: a third disk waits, one that is gone can still be unticked, and the last thing on the meter stays.
            DiskList.Known = DiskList.From(new[] { "0 C:", "1 D:", "2 H:" }, letter => letter + " & co");
            DiskList.Read = true;
            Func<string> lines = delegate { using (ToolStripMenuItem menu = m.DiskMenu()) return string.Join("|", menu.DropDownItems.OfType<ToolStripMenuItem>().Skip(1).Select(item => item.Text + (item.Checked ? "+" : "") + (item.Enabled ? "" : "-")).ToArray()); };
            if (lines() != "C: && co+|D: && co+|H: && co-") return 36;
            s.Disks = new List<string> { "Z:" }; if (lines() != "C: && co|D: && co|H: && co|Z: (not connected)+") return 36;
            using (ToolStripMenuItem menu = m.DiskMenu()) menu.DropDownItems.OfType<ToolStripMenuItem>().First(item => item.Text.StartsWith("D:", StringComparison.Ordinal)).PerformClick();
            if (list(s.Disks) != "D: Z:") return 36;
            // D: became the second drive of the first disk: still the same disk, ticked once, and unticked once.
            DiskList.Known = DiskList.From(new[] { "0 C: D:", "2 H:" }, letter => letter); s.Disks = two;
            if (lines() != "C:, D:+|H:-") return 36;
            using (ToolStripMenuItem menu = m.DiskMenu()) menu.DropDownItems.OfType<ToolStripMenuItem>().First(item => item.Checked).PerformClick();
            if (s.Disks.Count != 0) return 36;
            // What the tray icon says: whole readings, and what is on the meter first.
            s.ShowNetwork = s.ShowCpuGpu = s.ShowMemory = s.ShowPower = false; s.Disks = two; h.Disks = HardwareUsage.DisksFrom(two.ToArray(), Counted("0 C:", 94, "1 D:", 0), Counted(), Counted());
            if (!m.TrayReadings().StartsWith("C: 6%, D: 100%, ↑", StringComparison.Ordinal)) return 36;
            s.ShowNetwork = s.ShowCpuGpu = s.ShowMemory = s.ShowPower = true; h.Cpu = h.Gpu = h.Ram = h.Vram = "100%";
            if (m.TrayReadings().Length > 63 || !m.TrayReadings().EndsWith("%", StringComparison.Ordinal)) return 36;
            Func<string, ToolStripMenuItem> display = text => m.RightClickMenu.Items.OfType<ToolStripMenuItem>().First(item => item.Text == "Display").DropDownItems.OfType<ToolStripMenuItem>().First(item => item.Text == text);
            s.ShowNetwork = s.ShowCpuGpu = s.ShowMemory = s.ShowPower = false; s.Disks = new List<string> { "D:" }; m.FillMenu();
            if (display("Show disk activity").DropDownItems.OfType<ToolStripMenuItem>().Single(item => item.Checked).Enabled || !display("Show disk activity").Checked || !display("Show disk activity").Enabled) return 36;
            display("Show power use").PerformClick(); if (!s.ShowPower) return 36;
            m.FillMenu(); if (!display("Show power use").Enabled || !display("Show disk activity").DropDownItems.OfType<ToolStripMenuItem>().Single(item => item.Checked).Enabled) return 36;
            display("Restore display defaults").PerformClick(); if (s.ShowPower || s.Disks.Count != 0 || !s.ShowNetwork || !s.ShowCpuGpu || !s.ShowMemory) return 36;
            // Opening the list the first time: it says that it is looking, then fills itself with this PC's disks.
            DiskList.Known = new DiskList.Entry[0]; DiskList.Read = false;
            // Really open, but see-through, in the corner of the screen where the clock is.
            using (ContextMenuStrip host = new ContextMenuStrip()) {
                ToolStripMenuItem menu = m.DiskMenu(); host.Items.Add(menu);
                if (menu.DropDownItems.Count != 1 || menu.DropDownItems[0].Text != "Looking for disks…") return 36;
                host.Opacity = 0; host.AutoClose = false; menu.DropDown.Opacity = 0; menu.DropDown.AutoClose = false;
                Rectangle screen = Screen.PrimaryScreen.Bounds;
                host.Show(new Point(screen.Right - 5, screen.Bottom - 5)); menu.ShowDropDown(); wait.Restart();
                while (menu.DropDownItems[0].Text == "Looking for disks…") { if (wait.ElapsedMilliseconds > 30000) return 36; Application.DoEvents(); Thread.Sleep(10); }
                Rectangle at = menu.DropDown.Bounds, over = Rectangle.Intersect(at, host.Bounds);
                if (menu.DropDownItems.Count != letters.Length + 1 || !menu.DropDown.Visible || !screen.Contains(at) || (over.Width > 12 && over.Height > 0)) return 36;
                int row = menu.DropDownItems[0].Height;
                foreach (ToolStripItem item in menu.DropDownItems) if (item.Height != row || row < 28) return 36;
                menu.HideDropDown(); host.Close();
            }
            return 0;
        } finally {
            s.ShowNetwork = net; s.ShowCpuGpu = hw; s.ShowMemory = mem; s.ShowPower = power; s.Disks = disks; DiskList.Known = known; DiskList.Read = knownRead;
            m.FreshWidth(1f); m.Width = width; m.AskFor(); m.FillMenu(); h.Hold(false);
        }
    }
    [STAThread] static int Main(string[] args) {
        try { Native.SetProcessDpiAwarenessContext(new IntPtr(-4)); } catch { }
        TestLog("main: " + string.Join(" ", args));
        // The installer asks whether a meter runs, before it closes it: 1 = yes.
        if (args.Length > 0 && args[0] == "--running") return Native.Meters().Count > 0 ? 1 : 0;
        // Run by --uninstall as the person signed in, with their own rights (see Install.Leave).
        if (args.Length > 0 && args[0] == "--forget") { try { Install.Forget(); } catch (Exception) { } return 0; }
        if (args.Length > 0 && args[0] == "--exit") {
            List<IntPtr> meters = Native.Meters();
            List<Process> owners = new List<Process>();
            foreach (IntPtr window in meters) {
                uint pid;
                Native.GetWindowThreadProcessId(window, out pid);
                try { owners.Add(Process.GetProcessById((int)pid)); } catch (Exception) { }
                Native.PostMessage(window, Native.ExitMessage, IntPtr.Zero, IntPtr.Zero);
            }
            // Wait so a build can replace the executable straight afterwards.
            foreach (Process owner in owners) { try { owner.WaitForExit(5000); } catch (Exception) { } owner.Dispose(); }
            return 0;
        }
        // Writes the app icon (every size) as a .ico file. Build.ps1 uses it; no window.
        if (args.Length >= 2 && args[0] == "--make-icon") { try { File.WriteAllBytes(args[1], AppIcon.Ico()); return 0; } catch (Exception) { return 1; } }
        // Writes the installer's pictures into a folder. Build.ps1 uses it; no window.
        if (args.Length >= 2 && args[0] == "--make-installer-art") { try { InstallerArt.Write(args[1]); return 0; } catch (Exception) { return 1; } }
        // One real update check, written to a file: what GitHub answered, as the app would show it. No window.
        if (args.Length >= 2 && args[0] == "--update-probe") {
            Updates.Check();
            Stopwatch waited = Stopwatch.StartNew();
            while (Updates.Now == Updates.Phase.Checking && waited.ElapsedMilliseconds < 40000) Thread.Sleep(50);
            File.WriteAllLines(args[1], new[] { "asked: " + Program.Repo, "state: " + Updates.Now, "shown: " + Updates.StatusText(), "latest: " + Updates.Latest, "new: " + string.Join(", ", Updates.News.Select(v => v.Version + " (" + v.Items.Count + ")").ToArray()), "took: " + waited.ElapsedMilliseconds + " ms" });
            return 0;
        }
        // Disks, power and processor temperature, read through the meter's own code: --sensor-probe <file.txt>. No window.
        if (args.Length >= 2 && args[0] == "--sensor-probe") {
            List<string> found = new List<string>();
            DiskList.Refresh(delegate { });
            HardwareUsage sensors = new HardwareUsage(); sensors.WantPower = true; sensors.WatchHeat = true;
            for (int i = 0; i < 15; i++) {
                sensors.DiskKeys = DiskList.Known.Select(disk => disk.Key).ToArray();
                sensors.Refresh(); Thread.Sleep(1000);
                found.Add(DateTime.Now.ToString("HH:mm:ss") + " CPU " + sensors.Cpu + " " + sensors.CpuPower + " " + sensors.CpuTemperature + " °C, GPU " + sensors.GpuPower + ", " + string.Join(", ", sensors.Disks.Select(disk => disk.Key + " " + disk.Busy + " r " + ProcessUsage.DiskSpeed(disk.Read) + " w " + ProcessUsage.DiskSpeed(disk.Written)).ToArray()));
            }
            found.AddRange(DiskList.Known.Select(disk => disk.Key + " = " + disk.Name));
            found.AddRange(new ProcessUsage().Disk().Select(row => "app " + row.Name + " " + row.Value));
            File.WriteAllLines(args[1], found.ToArray()); return 0;
        }
        if (args.Length >= 2 && args[0] == "--probe") {
            List<string> lines = new List<string>();
            Sampler s = new Sampler();
            for (int i = 0; i < 12; i++) {
                Rate r = s.Read("auto");
                lines.Add(DateTime.Now.ToString("o") + " " + r.Name + " U=" + r.Up.ToString("F6", CultureInfo.InvariantCulture) + " D=" + r.Down.ToString("F6", CultureInfo.InvariantCulture) + " " + r.Error);
                Thread.Sleep(1000);
            }
            File.WriteAllLines(args[1], lines.ToArray()); return 0;
        }
#if TESTID
        // Test builds only. Really restarts Explorer through the app's own code and writes what happened: --restart-explorer <file.txt>.
        // Folder windows close and a file copy stops, so never run it without the word of the person at the PC.
        if (args.Length >= 2 && args[0] == "--restart-explorer") {
            Func<int> folders = delegate { return Native.TopWindows().Count(delegate(IntPtr window) { System.Text.StringBuilder cls = new System.Text.StringBuilder(64); Native.GetClassName(window, cls, cls.Capacity); return cls.ToString() == "CabinetWClass"; }); };
            List<string> lines = new List<string>();
            Stopwatch clock = Stopwatch.StartNew();
            Action<string> note = delegate(string line) { lines.Add(clock.ElapsedMilliseconds + " ms  " + line); };
            File.WriteAllText(args[1], "started\r\n");   // a place that can't be written ends it here, before anything happens
            ShellSteps.AllowInTest = true;
            ShellSteps steps = new NotedSteps(note);
            note("Explorer " + steps.Shell() + ", folder windows " + folders());
            bool back = ShellRestart.Run(steps);
            note("back: " + back + ", Explorer " + steps.Shell());
            Thread.Sleep(5000);
            note("folder windows " + folders());
            File.WriteAllLines(args[1], lines.ToArray());
            return back ? 0 : 1;
        }
        // Test builds only. Turns the real Cooler Boost over for a few seconds and back, and writes what the laptop answered and how
        // fast the fans ran: --cooler-boost <file.txt>. Needs administrator rights. Never without the word of the person at the PC.
        if (args.Length >= 2 && args[0] == "--cooler-boost") {
            List<string> lines = new List<string>();
            Stopwatch clock = Stopwatch.StartNew();
            Action<string> note = delegate(string line) { lines.Add(clock.ElapsedMilliseconds + " ms  " + line); File.WriteAllLines(args[1], lines.ToArray()); };
            note("administrator: " + Meter.IsAdmin() + ", this laptop: " + CoolerBoost.Supported);
            if (!Meter.IsAdmin() || !CoolerBoost.Supported) return 2;
            CoolerBoost.AllowInTest = true;
            Func<string> fans = delegate {
                try { byte[] got = CoolerBoost.Ask("Get_Fan", 0); return string.Join(" and ", Enumerable.Range(0, 2).Select(i => got[1 + i * 2] * 256 + got[2 + i * 2]).Select(raw => raw == 0 ? "0" : (480000 / raw).ToString(CultureInfo.InvariantCulture)).ToArray()) + " turns a minute"; }
                catch (Exception e) { return "not readable (" + e.Message + ")"; }
            };
            bool right = false; byte before = 0; bool known = false;
            Func<byte> chip = delegate { return CoolerBoost.Ask("Get_Data", 0x98)[1]; };
            try {
                try { note("controller: " + new string(CoolerBoost.Ask("Get_EC").Skip(2).Select(b => (char)b).Where(c => c >= ' ' && c <= '~').ToArray())); } catch (Exception e) { note("controller: " + e.Message); }
                before = chip(); known = true;
                bool wasOn = (before & 0x80) != 0;
                note("before: 0x" + before.ToString("X2") + ", fans " + fans());
                long start = clock.ElapsedMilliseconds;
                for (int i = 0; i < 20; i++) chip();
                note("one look takes " + ((clock.ElapsedMilliseconds - start) / 20.0).ToString("0.0", CultureInfo.InvariantCulture) + " ms");
                CoolerBoost.State turned = CoolerBoost.Switch(!wasOn);
                note("switched: " + turned + ", 0x" + chip().ToString("X2"));
                for (int i = 0; i < 4; i++) { Thread.Sleep(2000); note("fans " + fans() + ", 0x" + chip().ToString("X2")); }
                CoolerBoost.State back = CoolerBoost.Switch(wasOn);
                byte after = chip();
                note("switched back: " + back + ", 0x" + after.ToString("X2"));
                right = turned == (wasOn ? CoolerBoost.State.Off : CoolerBoost.State.On) && back == (wasOn ? CoolerBoost.State.On : CoolerBoost.State.Off) && after == before;
                for (int i = 0; i < 3; i++) { Thread.Sleep(2000); note("fans " + fans() + ", 0x" + chip().ToString("X2")); }
            } catch (Exception e) { right = false; note("failed: " + e.Message); }
            finally {
                CoolerBoost.State was = (before & 0x80) != 0 ? CoolerBoost.State.On : CoolerBoost.State.Off, last = CoolerBoost.State.Unknown;
                for (int i = 0; known && i < 3 && last != was; i++) try { last = CoolerBoost.Switch(was == CoolerBoost.State.On); } catch (Exception e) { note("putting back: " + e.Message); }
                if (known && last != was) { note("NOT PUT BACK"); right = false; }
            }
            note("right: " + right);
            return right ? 0 : 1;
        }
        // Test builds only. Opens the real Task Manager below every other window, goes to the page of every number through the app's
        // own code and writes what it then showed: --task-manager <file.txt>. Closes it again. Not while one is open already: that is somebody's.
        if (args.Length >= 2 && args[0] == "--task-manager") {
            List<string> lines = new List<string> { "administrator: " + Meter.IsAdmin() };
            File.WriteAllText(args[1], "started\r\n");
            TaskManagerSteps.AllowInTest = true;
            DiskList.Refresh(delegate { }); for (int i = 0; i < 100 && !DiskList.Read; i++) Thread.Sleep(100);
            HardwareUsage sensors = new HardwareUsage(); sensors.DiskKeys = DiskList.Known.Select(disk => disk.Key).ToArray();
            for (int i = 0; i < 3; i++) { sensors.Refresh(); Thread.Sleep(1000); }
            List<string> pages = new List<string> { TaskManager.Processor, TaskManager.Graphics(GpuAdapter.Key), TaskManager.Memory };
            pages.AddRange(sensors.Disks.Select(disk => TaskManager.Disk(disk.Number)));
            pages.Add(TaskManager.Processor);
            bool right = sensors.Disks.Length > 0;   // every PC has one
            if (Process.GetProcessesByName("Taskmgr").Length > 0) { File.WriteAllText(args[1], "Task Manager is open already\r\n"); return 2; }
            for (int i = 0; i < pages.Count; i++) using (BehindTaskManager steps = new BehindTaskManager()) {
                if (i == pages.Count - 1) { steps.Minimize(); Thread.Sleep(1000); }   // the last one from the taskbar
                string page = pages[i];
                TaskManager.Answer answer = TaskManager.Run(steps, page, delegate { return true; });
                long took = steps.Now(); Thread.Sleep(1200);
                string wantedTitle = page == TaskManager.Processor ? "CPU" : page == TaskManager.Memory ? "Memory" : page.StartsWith("disk", StringComparison.Ordinal) ? "Disk " + page.Substring(11) + " (" : "GPU · ";
                if (page.StartsWith("gpu", StringComparison.Ordinal) && !GpuAdapter.CleanName(steps.Title()).Contains(GpuAdapter.ShortName ?? "?")) right = false;
                if (answer != TaskManager.Answer.Reached || !steps.Title().StartsWith(wantedTitle, StringComparison.Ordinal)) right = false;
                lines.Add(page + ": " + answer + " after " + took + " ms (window after " + steps.SeenAt + " ms), showing: " + steps.Title());
            }
            using (BehindTaskManager steps = new BehindTaskManager()) steps.Leave();
            File.WriteAllLines(args[1], lines.ToArray()); return right ? 0 : 1;
        }
        // Test builds only. What's new as after an update from this version, opened below every other window.
        if (args.Length >= 2 && args[0] == "--news-window") {
            Application.EnableVisualStyles();   // the scroll bar as the real app shows it
            AppDialog.Behind = true;
            using (AppDialog dialog = new AppDialog(Say.WhatsNew(Program.Version, args[1], Changelog.Mine(args[1])), args.Contains("light"), 0f)) Application.Run(dialog);
            return 0;
        }
        // Pictures of its states, without a window: --news-pictures <folder> <scale>.
        if (args.Length >= 3 && args[0] == "--news-pictures") {
            Application.EnableVisualStyles();   // the scroll bar as the real app shows it
            float size = float.Parse(args[2], CultureInfo.InvariantCulture);
            foreach (string state in new[] { "one 1.4.0", "fixes 1.1.1", "short 1.3.2 1.3.1", "two 1.3.2 1.3.0", "long 1.4.0 1.0.0", "longmiddle 1.4.0 1.0.0", "longend 1.4.0 1.0.0", "low 1.4.0 1.0.0" })
                foreach (bool lightTheme in new[] { false, true }) {
                    string[] part = state.Split(' ');
                    string from = part.Length > 2 ? part[2] : "";
                    using (AppDialog dialog = new AppDialog(Say.WhatsNew(part[1], from, Changelog.Since(Changelog.Text, from, part[1])), lightTheme, size)) {
                        dialog.Snapshot().Dispose();   // makes the window's parts, so the list can scroll
                        if (part[0] == "low") dialog.FitTo((int)(340 * size));
                        if (part[0] == "longmiddle") dialog.HandleKey(Keys.PageDown, null);
                        if (part[0] == "longend") dialog.HandleKey(Keys.End, null);
                        using (Bitmap picture = dialog.Snapshot()) picture.Save(Path.Combine(args[1], part[0] + (lightTheme ? "-light" : "-dark") + ".png"));
                    }
                }
            return 0;
        }
        // Test builds only. The "Data used by apps" window with made-up or real figures, opened below every other window.
        if (args.Length >= 2 && args[0] == "--data-window") {
            DataWindow.Behind = true;
            using (DataWindow window = new DataWindow(args.Contains("light"), 0f)) {
                if (args.Contains("free")) { window.SetFree(true, 23, 7); DataRecord.FreeHours = "23-7"; }
                if (args[1] == "real") window.Source = DataWindow.FromWindows; else window.SetDays(DataWindow.Sample(new DateTime(2026, 12, 20)), new DateTime(2026, 12, 20), true);
                Application.Run(window);
            }
            return 0;
        }
        // Pictures of its states, without a window: --data-pictures <folder> <scale>.
        if (args.Length >= 3 && args[0] == "--data-pictures") {
            float size = float.Parse(args[2], CultureInfo.InvariantCulture);
            DateTime newest = new DateTime(2026, 12, 20);
            foreach (string state in new[] { "full", "past", "long", "small", "empty", "error", "partial", "reading", "focus", "low", "tiny", "free", "freepast", "freelong", "freelow", "freewait", "freemenu", "out", "outlong", "outfree", "outfocus", "outmenu", "outrow" })
                foreach (bool lightTheme in new[] { false, true })
                    using (DataWindow window = new DataWindow(lightTheme, size)) {
                        DayUse[] days = DataWindow.Sample(newest);
                        if (state.StartsWith("free", StringComparison.Ordinal)) window.SetFree(true, 23, 7);
                        if (state == "freemenu") {
                            using (ContextMenuStrip menu = window.HoursMenu()) {
                                int n = 0;
                                foreach (ToolStripDropDown drop in new ToolStripDropDown[] { menu, ((ToolStripMenuItem)menu.Items[2]).DropDown }) {
                                    drop.PerformLayout(); drop.Size = drop.GetPreferredSize(Size.Empty);
                                    using (Bitmap picture = new Bitmap(drop.Width, drop.Height)) { drop.DrawToBitmap(picture, new Rectangle(Point.Empty, drop.Size)); picture.Save(Path.Combine(args[1], state + n++ + (lightTheme ? "-light" : "-dark") + ".png")); }
                                }
                            }
                            continue;
                        }
                        if (state == "out" || state == "outfree" || state == "outmenu" || state == "outfocus") window.SetLeftOut(new[] { "Steam" });
                        if (state == "outlong") window.SetLeftOut(new[] { "Contoso Enterprise Synchronisation Service Host for Desktops" });
                        if (state == "outfree") window.SetFree(true, 23, 7);
                        if (state == "outfocus") window.leave.PictureFocus = true;
                        if (state == "outmenu" || state == "outrow") {
                            days[7].Apps[2].Name = "Contoso Sync & Share Enterprise Service Host for Desktops";
                            window.SetDays(days, newest, true);
                            using (ContextMenuStrip menu = state == "outmenu" ? window.LeaveMenu() : window.AppMenu("Jellyfin Server")) {
                                menu.PerformLayout(); menu.Size = menu.GetPreferredSize(Size.Empty);
                                using (Bitmap picture = new Bitmap(menu.Width, menu.Height)) { menu.DrawToBitmap(picture, new Rectangle(Point.Empty, menu.Size)); picture.Save(Path.Combine(args[1], state + (lightTheme ? "-light" : "-dark") + ".png")); }
                            }
                            continue;
                        }
                        if (state == "freewait") foreach (DayUse day in days) day.FreeHours = "";
                        if (state == "long" || state == "freelong") { days[7].MostDown[0].Name = "Contoso Enterprise Synchronisation Service Host for Desktops"; days[7].Down = 812300000000; days[7].MostDown[0].Down = 640000000000; }
                        if (state == "small") for (int i = 0; i < 8; i++) { days[i].Down = i < 5 ? 0 : 180000000 / (i - 3); days[i].Up = i < 5 ? 0 : 9000000; days[i].MostUp.Clear(); days[i].MostDown.RemoveRange(1, 2); days[i].MostDown[0].Down = 40000000; }
                        if (state == "empty") foreach (DayUse day in days) { day.Down = day.Up = 0; day.MostDown.Clear(); day.MostUp.Clear(); }
                        if (state == "error") days[4] = null;
                        if (state == "partial") { days[4].Partial = true; days[4].Down = 141000000000; days[4].Up = 112000000000; }
                        if (state != "reading") window.SetDays(days, newest, true);
                        if (state == "past" || state == "error" || state == "partial" || state == "freepast" || state == "out" || state == "outfree") window.chart.Choose(4);
                        if (state == "focus") { window.chart.Choose(2); window.chart.PictureFocus = true; }
                        if (state == "low" || state == "freelow") window.FitTo((int)(560 * size));
                        if (state == "tiny") window.FitTo((int)(455 * size));
                        using (Bitmap picture = window.Snapshot()) picture.Save(Path.Combine(args[1], state + (lightTheme ? "-light" : "-dark") + ".png"));
                    }
            return 0;
        }
#endif
        if (args.Length >= 2 && args[0] == "--data-probe") {
            // Today and the seven days before it, read through the app's own code. Saves nothing. No window.
            Stopwatch clock = Stopwatch.StartNew();
            List<DayUse> days = new List<DayUse>();
            if (args.Length > 2) DataRecord.FreeHours = args[2];   // for example 23-7
            days.Add(DataRecord.ReadToday(0));
            long todayTook = clock.ElapsedMilliseconds;
            days.AddRange(DataRecord.Past("", new string[0], DateTime.Now));
            List<string> lines = new List<string>();
            lines.Add("today took " + todayTook + " ms, the other days " + (clock.ElapsedMilliseconds - todayTook) + " ms");
            foreach (DayUse day in days) {
                if (day == null) { lines.Add("a day could not be read"); continue; }
                lines.Add(day.Day + ": " + Meter.DataAmount(day.Down) + " down, " + Meter.DataAmount(day.Up) + " up" + (day.FreeHours.Length > 0 ? "; free " + Meter.DataAmount(day.FreeDown) + " down, " + Meter.DataAmount(day.FreeUp) + " up" : ""));
                lines.Add("   down: " + string.Join(" | ", day.MostDown.Select(a => a.Name + " " + Meter.DataAmount(a.Down)).ToArray()));
                lines.Add("   up:   " + string.Join(" | ", day.MostUp.Select(a => a.Name + " " + Meter.DataAmount(a.Up)).ToArray()));
            }
            File.WriteAllLines(args[1], lines.ToArray()); return 0;
        }
        if (args.Length >= 2 && args[0] == "--vram-probe") {
            // Graphics memory of every adapter, read through the meter's own code. No window.
            List<string> lines = new List<string>();
            foreach (GpuAdapter.Info adapter in GpuAdapter.All) {
                GpuAdapter.Use(adapter);
                lines.Add(adapter.Name + " | vendor 0x" + adapter.Vendor.ToString("X4") + " | " + adapter.Key + " | own " + ProcessUsage.Bytes(adapter.Dedicated) + " | may borrow " + ProcessUsage.Bytes(adapter.Shared) + (adapter.UsesShared ? " | shared mode" : " | dedicated mode"));
                foreach (bool windowsOnly in new[] { false, true }) {
                    HardwareUsage probe = new HardwareUsage();
                    string text = probe.ReadVramNow(windowsOnly);
                    lines.Add("  " + (windowsOnly ? "Windows route: " : "Meter shows:   ") + text + " = " + probe.VramUsed + " of " + probe.VramTotal + " bytes" + (probe.VramShared ? " shared" : "") + (probe.GpuTemperature >= 0 ? " | " + probe.GpuTemperature + " C" : ""));
                    if (windowsOnly) continue;
                    try { foreach (UsageRow row in new ProcessUsage().Vram(probe.VramTotal, probe.VramUsed)) lines.Add("    " + row.Name + " " + row.Value); }
                    catch (Exception e) { lines.Add("    per-app failed: " + e.Message); }
                }
            }
            File.WriteAllLines(args[1], lines.ToArray()); return 0;
        }
        if (args.Length >= 2 && args[0] == "--self-test") {
            int result = SelfTestRun(args);
            // End the test program at once with its result. Closing normally let Windows deliver a message to a window
            // that was half closed, and the test program crashed then and then (0xC000041D, a few runs in a hundred)
            // after every check had passed. Everything the test writes is written by now.
            Native.TerminateProcess(Native.GetCurrentProcess(), unchecked((uint)result));
            return result;
        }
        // Run once by the installer, after it has copied the app: startup entries left by a copy elsewhere now start this one. No window.
        if (args.Length > 0 && args[0] == "--installed") return Install.AfterInstall();
        // Run by the installer to start the app for the person signed in. No window.
        if (args.Length > 0 && args[0] == "--launch") { try { return Install.Launch(); } catch (Exception) { return 1; } }
        // Run by the uninstaller before it deletes the app (see Install.Leave). No window.
        if (args.Length > 0 && args[0] == "--uninstall") { try { return Install.Leave(); } catch (Exception) { return 1; } }
        if (TestQuiet) AppDialog.Quiet = true;
        KeepAdminAsked = KeepAsked(args); StartupOffAsked = OffAsked(args);
        // The meter belongs to the person signed in to Windows. Started with another account's administrator rights
        // (a password typed for someone else), it would run as that account on this person's taskbar. Checked before
        // the single-copy lock, which another account could not open anyway.
        if (!ForSignedInPerson()) {
            Application.EnableVisualStyles(); Application.SetCompatibleTextRenderingDefault(false);
            AppDialog.Show(Say.OtherAccount(Native.Meters().Count > 0), Meter.LightTaskbar());
            return 0;
        }
        // Only now, when this copy is sure to take over, is the one that started it asked to close.
        if (args.Length > 0 && args[0] == "--relaunch") foreach (IntPtr window in Native.Meters()) Native.PostMessage(window, Native.ExitMessage, IntPtr.Zero, IntPtr.Zero);
        bool first;
        Mutex mutex;
        // A copy running as administrator owns a lock that a normal copy may not open: that also means "already running".
        try { mutex = new Mutex(true, @"Local\" + Id + ".AliFarhat.v1", out first); }
        catch (UnauthorizedAccessException) { mutex = null; first = false; }
        using (mutex) {
            if (!first) {
                TestLog("main: another copy is already running");
                // Restarted as administrator: wait for the old copy to finish closing (it saves and stops its tracing first).
                if (args.Length > 0 && args[0] == "--relaunch" && mutex != null) {
                    try { first = mutex.WaitOne(60000); } catch (AbandonedMutexException) { first = true; }
                }
                if (!first) {
                    int started;
                    if (args.Length == 0 && Meter.SayAlreadyRunning(Meter.RunningSince(out started), started, Environment.TickCount)) {
                        Application.EnableVisualStyles(); Application.SetCompatibleTextRenderingDefault(false);
                        AppDialog.Show(Say.AlreadyRunning(), Meter.LightTaskbar());
                    }
                    return 0;
                }
            }
            Application.EnableVisualStyles(); Application.SetCompatibleTextRenderingDefault(false);
            // The safety net: an unexpected error is written to errors.log and the meter carries on. It never ends the
            // app silently, and WinForms' own grey error window never appears on the taskbar.
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += delegate(object sender, ThreadExceptionEventArgs e) { Trouble("window", e.Exception); };
            AppDomain.CurrentDomain.UnhandledException += delegate(object sender, UnhandledExceptionEventArgs e) {
                Trouble("ended", e.ExceptionObject as Exception);
                try { NetworkTrace.StopLeftover(); } catch (Exception) { }   // Windows' trace would otherwise keep running
            };
            Application.Run(new Meter(args.Length >= 2 && args[0] == "--status" ? args[1] : null));
            TestLog("main: the meter closed");
            System.Windows.Threading.Dispatcher.CurrentDispatcher.InvokeShutdown();   // see the end of the self-test
            mutex.ReleaseMutex();
        }
        return 0;
    }
}

