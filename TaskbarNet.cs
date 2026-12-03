using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Threading;
using System.Windows.Forms;
using System.Xml.Serialization;
using Microsoft.Win32;
using Media = System.Windows.Media;
using Wpf = System.Windows;

[assembly: System.Reflection.AssemblyTitle("TaskbarNet")]
[assembly: System.Reflection.AssemblyProduct("TaskbarNet")]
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
        IUIAutomationCondition any = null;
        foreach (int type in ControlTypes) {
            IUIAutomationCondition one = created.CreatePropertyCondition(ControlTypeId, type);
            any = any == null ? one : created.CreateOrCondition(any, one);
        }
        IUIAutomationCacheRequest cache = created.CreateCacheRequest();
        cache.AddProperty(BoundingRectangle); cache.AddProperty(ProcessId); cache.AddProperty(IsOffscreen);
        cache.SetElementMode(ElementModeNone);   // a snapshot only: no live link back to Explorer's elements
        condition = any; request = cache; automation = created;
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
    public string Adapter = "auto";
    public int Offset = 0;
    public bool Light = false;
    public bool Locked = false;
    public bool AutoTheme = false;      // follow the Windows taskbar theme for text colour
    public bool ColorAlerts = true;     // amber/red values at high load
    public bool HoverDetails = true;    // top-3 popup
    public bool ShowNetwork = true, ShowCpuGpu = true, ShowMemory = true;
    public int Interval = 1000;         // milliseconds: 500, 1000 or 2000
    public bool AllTaskbars = true;     // also show on taskbars of other monitors
    public int SecondaryOffset = 0;     // drag offset for other monitors without their own entry (settings from before 1.1.0)
    public List<MonitorOffset> MonitorOffsets = new List<MonitorOffset>();   // drag offset per extra monitor
    public string UsageDate = "";       // the day the data totals below belong to (yyyy-MM-dd, local time)
    public long UsageUp, UsageDown;     // bytes uploaded / downloaded that day on the measured adapter
}
public class MonitorOffset { public string Monitor = ""; public int Offset; }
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
    static bool Physical(NetworkInterface n) {
        string s = (n.Name + " " + n.Description).ToLowerInvariant();
        return (n.NetworkInterfaceType == NetworkInterfaceType.Ethernet || n.NetworkInterfaceType == NetworkInterfaceType.Wireless80211)
            && !new string[] { "virtual", "vethernet", "hyper-v", "vmware", "virtualbox", "tap-", "tunnel", "vpn", "wintun" }.Any(s.Contains);
    }
    public Rate Read(string selected) { lock (gate) return ReadCore(selected); }
    Rate ReadCore(string selected) {
        Rate result = new Rate();
        double now = clock.Elapsed.TotalSeconds, elapsed = now - last;
        last = now;
        HashSet<string> seen = new HashSet<string>();
        try {
            if (chosenCache == null || networkChanged || selected != chosenFor || now - listedAt > 10) {
                networkChanged = false;
                NetworkInterface[] up = Interfaces().Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback).ToArray();
                IEnumerable<NetworkInterface> list;
                if (selected == "auto") {
                    // Prefer a connected physical adapter with a gateway; a single adapter avoids VPN double counting.
                    NetworkInterface[] physical = up.Where(Physical).OrderBy(n => n.NetworkInterfaceType == NetworkInterfaceType.Ethernet ? 0 : 1).ThenBy(n => n.Id).ToArray();
                    NetworkInterface primary = physical.FirstOrDefault(n => n.GetIPProperties().GatewayAddresses.Any(g => !g.Address.Equals(System.Net.IPAddress.Any) && !g.Address.Equals(System.Net.IPAddress.IPv6Any))) ?? physical.FirstOrDefault();
                    list = primary == null ? new NetworkInterface[0] : new[] { primary };
                } else if (selected == "physical") list = up.Where(Physical);
                else list = up.Where(n => n.Id == selected);
                chosenCache = list.ToArray(); chosenFor = selected; listedAt = now;
            }
            IEnumerable<NetworkInterface> chosen = chosenCache;
            List<string> names = new List<string>();
            foreach (NetworkInterface n in chosen) {
                try {
                    IPInterfaceStatistics stats = n.GetIPStatistics();
                    Counter current = new Counter(stats.BytesSent, stats.BytesReceived), old;
                    if (previous.TryGetValue(n.Id, out old)) {
                        result.Up += Speed(old.Sent, current.Sent, elapsed);
                        result.Down += Speed(old.Received, current.Received, elapsed);
                        if (current.Sent >= old.Sent) result.BytesUp += current.Sent - old.Sent;
                        if (current.Received >= old.Received) result.BytesDown += current.Received - old.Received;
                    }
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
    [DllImport("user32.dll")] public static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll")] public static extern bool IsWindow(IntPtr window);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern uint RegisterWindowMessage(string name);
    [DllImport("user32.dll")] public static extern bool ChangeWindowMessageFilterEx(IntPtr window, uint message, uint action, IntPtr info);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern bool SetProp(IntPtr window, string name, IntPtr data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr GetProp(IntPtr window, string name);
    public delegate bool EnumWindowsProc(IntPtr window, IntPtr data);
    [DllImport("user32.dll")] public static extern bool EnumWindows(EnumWindowsProc callback, IntPtr data);
    // A private message (instead of WM_CLOSE) plus a window property identify the meter without relying on its title.
    public static readonly uint ExitMessage = RegisterWindowMessage("TaskbarNet.Exit.v1");
    public const string MeterProperty = "TaskbarNet.Meter.v1";
    [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int w, int h, uint flags);
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetClassName(IntPtr window, System.Text.StringBuilder name, int capacity);
    [DllImport("user32.dll")] public static extern uint GetDpiForWindow(IntPtr window);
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
    static List<Info> all = new List<Info>();
    static Info main;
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
    static bool detected;
    // Performance-counter instance names identify adapters as "luid_0xHIGH_0xLOW".
    public static string Format(int high, uint low) { return "luid_0x" + high.ToString("X8", CultureInfo.InvariantCulture) + "_0x" + low.ToString("X8", CultureInfo.InvariantCulture); }
    public static string Key { get { Info adapter = Main; return adapter != null ? adapter.Key : null; } }
    public static string ShortName { get { Info adapter = Main; return adapter != null && adapter.Name.Length > 0 ? adapter.Name : null; } }
    static void Detect() { lock (gate) { if (detected) return; detected = true; Enumerate(); } }
    // A graphics driver restart or update gives the adapters new ids, so the list can be read again.
    public static void Redetect() { lock (gate) { detected = true; Enumerate(); } }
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
    [DllImport("nvml.dll", CallingConvention=CallingConvention.Cdecl)] static extern int nvmlDeviceGetName(IntPtr device, System.Text.StringBuilder name, uint length);
    [DllImport("nvml.dll", CallingConvention=CallingConvention.Cdecl)] static extern int nvmlDeviceGetTemperature(IntPtr device, int sensor, out uint celsius);
    bool nvmlReady, nvmlMissing, nvmlLoaded;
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
    IntPtr gpuQuery, gpuCounter;
    bool pdhFailed;
    // Reads every instance of a wildcard counter as doubles (PDH_FMT_DOUBLE | PDH_FMT_NOCAP100).
    static Dictionary<string, double> ReadCounterArray(IntPtr counter) {
        Dictionary<string, double> result = new Dictionary<string, double>();
        uint size = 0, count;
        if (PdhGetFormattedCounterArrayW(counter, 0x8200, ref size, out count, IntPtr.Zero) != 0x800007D2 || size == 0) return result;
        IntPtr buffer = Marshal.AllocHGlobal((int)size);
        try {
            if (PdhGetFormattedCounterArrayW(counter, 0x8200, ref size, out count, buffer) != 0) return result;
            for (int i = 0; i < count; i++) {
                // PDH_FMT_COUNTERVALUE_ITEM_W: name pointer, then CStatus at 8 and the double at 16 (24 bytes per item).
                IntPtr item = IntPtr.Add(buffer, i * 24);
                uint status = (uint)Marshal.ReadInt32(item, 8);
                if (status != 0 && status != 1) continue;
                string instance = Marshal.PtrToStringUni(Marshal.ReadIntPtr(item, 0));
                if (instance != null) result[instance] = BitConverter.Int64BitsToDouble(Marshal.ReadInt64(item, 16));
            }
        } finally { Marshal.FreeHGlobal(buffer); }
        return result;
    }
    // GPU engine utilisation through PDH, which reads only the counter needed; null if PDH is unavailable.
    Dictionary<string, double> ReadGpuPdh() {
        if (pdhFailed) return null;
        if (gpuQuery == IntPtr.Zero) {
            IntPtr query, counter;
            if (PdhOpenQueryW(null, IntPtr.Zero, out query) != 0) { pdhFailed = true; return null; }
            if (PdhAddEnglishCounterW(query, @"\GPU Engine(*)\Utilization Percentage", IntPtr.Zero, out counter) != 0) { PdhCloseQuery(query); pdhFailed = true; return null; }
            gpuQuery = query; gpuCounter = counter;
        }
        if (PdhCollectQueryData(gpuQuery) != 0) return new Dictionary<string, double>();
        return ReadCounterArray(gpuCounter);
    }
    string ReadGpu() {
        string adapterKey = GpuAdapter.Key;
        Dictionary<string, double> values = ReadGpuPdh();
        if (values == null) return ReadGpuCategory(adapterKey);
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
        if (engines.Count == 0 && adapterKey != null) AdapterMissed();
        return engines.Count == 0 ? "—" : Percent(engines.Values.Max());
    }
    [DllImport("kernel32.dll")]
    static extern bool GetSystemTimes(out long idle, out long kernel, out long user);
    long lastIdle, lastTotal;
    Dictionary<string, CounterSample> lastGpu = new Dictionary<string, CounterSample>();
    int busy;
    public volatile string Cpu = "—", Gpu = "—", Ram = "—", Vram = "—", MainGpu = "Main GPU";
    public ulong VramUsed, VramTotal, RamUsed, RamTotal;
    public volatile int GpuTemperature = -1;   // degrees Celsius of the main NVIDIA GPU, -1 when unknown

    string ReadRam() {
        var status = new MemoryStatus();
        status.Length = (uint)Marshal.SizeOf(typeof(MemoryStatus));
        if (!GlobalMemoryStatusEx(ref status) || status.TotalPhysical == 0) return "—";
        RamTotal = status.TotalPhysical; RamUsed = status.TotalPhysical - status.AvailablePhysical;
        return Percent(100.0 * RamUsed / RamTotal);
    }
    IntPtr memoryQuery, memoryDedicated, memoryShared;
    long memoryRetryAt, redetectAt;
    int adapterMisses;
    // Five readings in a row found nothing for the main card: its id has probably changed (driver restarted
    // or updated), so find the cards again. At most once a minute.
    void AdapterMissed() {
        if (++adapterMisses < 5 || Stopwatch.GetTimestamp() < redetectAt) return;
        adapterMisses = 0; redetectAt = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 60;
        GpuAdapter.Redetect();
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
        if (memoryQuery == IntPtr.Zero) {
            // The counters can be missing right after sign-in; try again once a minute, not every second.
            if (memoryRetryAt != 0 && Stopwatch.GetTimestamp() < memoryRetryAt) return false;
            memoryRetryAt = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 60;
            IntPtr query, dedicated, shared;
            if (PdhOpenQueryW(null, IntPtr.Zero, out query) != 0) return false;
            if (PdhAddEnglishCounterW(query, @"\GPU Adapter Memory(*)\Dedicated Usage", IntPtr.Zero, out dedicated) != 0 ||
                PdhAddEnglishCounterW(query, @"\GPU Adapter Memory(*)\Shared Usage", IntPtr.Zero, out shared) != 0) { PdhCloseQuery(query); return false; }
            memoryQuery = query; memoryDedicated = dedicated; memoryShared = shared;
        }
        if (PdhCollectQueryData(memoryQuery) != 0) return false;
        bool found, foundShared = false;
        double own = SumFor(ReadCounterArray(memoryDedicated), adapter.Key, out found);
        double borrowed = adapter.UsesShared ? SumFor(ReadCounterArray(memoryShared), adapter.Key, out foundShared) : 0;
        if (!found && !foundShared) { AdapterMissed(); return false; }
        adapterMisses = 0;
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
        GpuTemperature = -1;
        ulong used, total;
        if (!ReadVramWindows(adapter, out used, out total)) return "—";
        VramUsed = used; VramTotal = total; VramShared = adapter.UsesShared;
        return Percent(100.0 * used / total);
    }
    string ReadVramNvidia() {
        if (!nvmlReady) {
            if (!nvmlLoaded) {
                if (!LoadNvml()) { nvmlMissing = true; return "—"; }
                nvmlLoaded = true;
            }
            if (nvmlInit_v2() != 0) return "—";
            nvmlReady = true;
        }
        uint count;
        if (nvmlDeviceGetCount_v2(out count) != 0) return "—";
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
        if (largest.Total == 0) return "—";
        var name = new System.Text.StringBuilder(128);
        if (nvmlDeviceGetName(main, name, 128) == 0) MainGpu = name.ToString();
        uint celsius;   // sensor 0 = NVML_TEMPERATURE_GPU (the GPU core)
        GpuTemperature = nvmlDeviceGetTemperature(main, 0, out celsius) == 0 ? (int)celsius : -1;
        VramUsed = largest.Used; VramTotal = largest.Total;
        return Percent(100.0 * largest.Used / largest.Total);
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
    public void Refresh() {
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
// Per-application network totals from the Windows kernel network event provider.
// Needs administrator rights; runs only while the popup is being used.
public sealed class NetworkTrace {
    const string SessionName = "TaskbarNetNetwork";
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
    public long LastUse;
    public bool Running { get { return running; } }

    static void Zero(IntPtr pointer, int bytes) { for (int i = 0; i < bytes; i++) Marshal.WriteByte(pointer, i, 0); }
    static IntPtr BuildProperties() {
        // EVENT_TRACE_PROPERTIES (64-bit layout) followed by the session name.
        int propertiesSize = 120, total = propertiesSize + (SessionName.Length + 1) * 2;
        IntPtr p = Marshal.AllocHGlobal(total);
        Zero(p, total);
        Marshal.WriteInt32(p, 0, total);            // Wnode.BufferSize
        Marshal.WriteInt32(p, 40, 1);               // Wnode.ClientContext: QueryPerformanceCounter
        Marshal.WriteInt32(p, 44, 0x00020000);      // Wnode.Flags: WNODE_FLAG_TRACED_GUID
        Marshal.WriteInt32(p, 48, 64);              // BufferSize (KB)
        Marshal.WriteInt32(p, 64, 0x100);           // LogFileMode: EVENT_TRACE_REAL_TIME_MODE
        Marshal.WriteInt32(p, 68, 1);               // FlushTimer (seconds)
        Marshal.WriteInt32(p, 116, propertiesSize); // LoggerNameOffset
        byte[] name = System.Text.Encoding.Unicode.GetBytes(SessionName);
        Marshal.Copy(name, 0, IntPtr.Add(p, propertiesSize), name.Length);
        return p;
    }
    static bool IsLoopback(int id, IntPtr data, int length) {
        if ((id == 10 || id == 11 || id == 42 || id == 43) && length >= 12) return Marshal.ReadByte(data, 8) == 127;
        if (length >= 24) {
            for (int i = 8; i < 23; i++) if (Marshal.ReadByte(data, i) != 0) return false;
            return Marshal.ReadByte(data, 23) == 1;
        }
        return false;
    }
    void OnRecord(IntPtr record) {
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
            if (running) return null;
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
            thread = new Thread(delegate() { ProcessTrace(new ulong[] { handle }, 1, IntPtr.Zero, IntPtr.Zero); });
            thread.IsBackground = true;
            thread.Start();
            running = true;
            return null;
        }
    }
    public void Stop() { lock (gate) StopLocked(); }
    // A session left behind by a crash or forced exit keeps running until stopped; clear it at start-up.
    public static void StopLeftover() {
        IntPtr properties = BuildProperties();
        try { ControlTraceW(0, SessionName, properties, 1); } finally { Marshal.FreeHGlobal(properties); }
    }
    void StopLocked() {
        running = false;
        if (session != 0) {
            IntPtr properties = BuildProperties();
            ControlTraceW(session, null, properties, 1);              // EVENT_TRACE_CONTROL_STOP
            Marshal.FreeHGlobal(properties);
            session = 0;
        }
        if (thread != null) { thread.Join(2000); thread = null; }
        if (trace != 0) { CloseTrace(trace); trace = 0; }
        if (logfile != IntPtr.Zero) { Marshal.FreeHGlobal(logfile); logfile = IntPtr.Zero; }
        if (namePtr != IntPtr.Zero) { Marshal.FreeHGlobal(namePtr); namePtr = IntPtr.Zero; }
    }
    Dictionary<int, long[]> Snapshot() {
        Dictionary<int, long[]> copy = new Dictionary<int, long[]>();
        lock (totalsLock) foreach (KeyValuePair<int, long[]> entry in totals) copy[entry.Key] = new long[] { entry.Value[0], entry.Value[1] };
        return copy;
    }
    // Bytes per second for each process id since the previous call (the first call measures for one second).
    public Dictionary<int, double> Rate(bool upload) {
        lock (queryGate) {
            LastUse = Stopwatch.GetTimestamp();
            Dictionary<int, long[]> before = lastSnapshot;
            long beforeAt = lastSnapshotAt;
            if (before == null || Stopwatch.GetTimestamp() - beforeAt > Stale) {
                before = Snapshot(); beforeAt = Stopwatch.GetTimestamp();
                Thread.Sleep(1000);
            }
            Dictionary<int, long[]> now = Snapshot();
            long nowAt = Stopwatch.GetTimestamp();
            lastSnapshot = now; lastSnapshotAt = nowAt;
            double seconds = (nowAt - beforeAt) / (double)Stopwatch.Frequency;
            if (seconds <= 0) seconds = 1;
            int index = upload ? 0 : 1;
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
            Dictionary<int, CounterSample> now = ReadProcess("% Processor Time", names);
            if (lastCpu == null || Stopwatch.GetTimestamp() - lastCpuAt > Stale) {
                lastCpu = now; Thread.Sleep(1000);
                names = new Dictionary<int, string>();
                now = ReadProcess("% Processor Time", names);
            }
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
            Dictionary<string, CounterSample> now = ReadGpuEngines();
            if (lastGpu == null || Stopwatch.GetTimestamp() - lastGpuAt > Stale) { lastGpu = now; Thread.Sleep(1000); now = ReadGpuEngines(); }
            // A process's GPU use is its busiest engine, like Task Manager.
            Dictionary<int, double> perProcess = new Dictionary<int, double>();
            string adapterKey = GpuAdapter.Key;
            foreach (KeyValuePair<string, CounterSample> entry in now) {
                CounterSample before;
                if (adapterKey != null && entry.Key.IndexOf(adapterKey, StringComparison.OrdinalIgnoreCase) < 0) continue;
                int pid = PidOf(entry.Key);
                if (pid < 0 || !lastGpu.TryGetValue(entry.Key, out before) || entry.Value.RawValue < before.RawValue) continue;
                double value = CounterSample.Calculate(before, entry.Value), best;
                perProcess.TryGetValue(pid, out best);
                if (value > best) perProcess[pid] = value;
            }
            lastGpu = now; lastGpuAt = Stopwatch.GetTimestamp();
            Dictionary<int, string> cache = new Dictionary<int, string>();
            Dictionary<string, Group> groups = new Dictionary<string, Group>();
            foreach (KeyValuePair<int, double> entry in perProcess) Add(groups, PidName(entry.Key, cache), entry.Value);
            return Top(groups, Percent1, 100, 0.05);
        }
    }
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
        try {
            using (RegistryKey key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\DWM")) {
                object value = key == null ? null : key.GetValue("AccentColor");
                if (value is int) {
                    int abgr = (int)value;
                    accent = Color.FromArgb(abgr & 0xFF, (abgr >> 8) & 0xFF, (abgr >> 16) & 0xFF);
                    if (dark) accent = Color.FromArgb((accent.R + 255 * 2) / 3, (accent.G + 255 * 2) / 3, (accent.B + 255 * 2) / 3);
                }
            }
        } catch (Exception) { }
        return accent;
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
    protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e) {
        using (SolidBrush brush = new SolidBrush(Fluent.Back(Dark))) e.Graphics.FillRectangle(brush, e.AffectedBounds);
    }
    protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e) { }   // Windows draws the rounded border
    protected override void OnRenderImageMargin(ToolStripRenderEventArgs e) { }
    protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e) {
        if (!e.Item.Selected || !e.Item.Enabled) return;
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        using (GraphicsPath path = Fluent.Rounded(new RectangleF(4, 1, e.Item.Width - 8, e.Item.Height - 2), 4))
        using (SolidBrush brush = new SolidBrush(Fluent.Hover(Dark))) e.Graphics.FillPath(brush, path);
    }
    protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e) {
        TextRenderer.DrawText(e.Graphics, e.Text, e.TextFont, e.TextRectangle, e.Item.Enabled ? Fluent.Ink(Dark) : Fluent.Dim(Dark), e.TextFormat);
    }
    protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e) { e.ArrowColor = Fluent.Dim(Dark); base.OnRenderArrow(e); }
    protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e) {
        int y = e.Item.Height / 2;
        using (Pen pen = new Pen(Fluent.Line(Dark))) e.Graphics.DrawLine(pen, 4, y, e.Item.Width - 4, y);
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
    List<UsageRow> rows = new List<UsageRow>();
    Font font, bold;
    float fontPx;
    bool light;
    int pad = 10, rowHeight = 20, headGap = 4, valueWidth, radius = 8;
    public HoverCard() {
        FormBorderStyle = FormBorderStyle.None; ShowInTaskbar = false; TopMost = true;
        StartPosition = FormStartPosition.Manual; AutoScaleMode = AutoScaleMode.None; DoubleBuffered = true;
    }
    protected override bool ShowWithoutActivation { get { return true; } }
    protected override CreateParams CreateParams { get { CreateParams c = base.CreateParams; c.ExStyle |= 0x08000000 | 0x80; return c; } }
    bool roundedFor, rounded;
    protected override void OnHandleCreated(EventArgs e) { base.OnHandleCreated(e); rounded = false; ApplyCorners(); }
    void ApplyCorners() {
        if (!IsHandleCreated || (rounded && roundedFor == light)) return;
        Fluent.Round(Handle, Fluent.Line(!light)); rounded = true; roundedFor = light;
    }
    protected override void Dispose(bool disposing) {
        if (disposing) { if (font != null) font.Dispose(); if (bold != null) bold.Dispose(); }
        base.Dispose(disposing);
    }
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
        TextFormatFlags flags = TextFormatFlags.NoPadding | TextFormatFlags.SingleLine;
        int valueW = 0, nameW = 0;
        foreach (UsageRow row in rows) {
            valueW = Math.Max(valueW, TextRenderer.MeasureText(row.Value, font, Size.Empty, flags).Width);
            nameW = Math.Max(nameW, TextRenderer.MeasureText(row.Name, font, Size.Empty, flags).Width);
        }
        nameW = Math.Min(nameW, (int)(220 * scale));
        valueWidth = valueW;
        int titleW = TextRenderer.MeasureText(title, bold, Size.Empty, flags).Width + (detail.Length > 0 ? TextRenderer.MeasureText(detail, font, Size.Empty, flags).Width : 0);
        int noteW = rows.Count == 0 ? TextRenderer.MeasureText(note, font, Size.Empty, flags).Width : 0;
        if (footer.Length > 0) noteW = Math.Max(noteW, TextRenderer.MeasureText(footer, font, Size.Empty, flags).Width);
        int content = Math.Max(Math.Max(titleW, nameW + (int)(18 * scale) + valueW), Math.Max(noteW, (int)(170 * scale)));
        int lines = rows.Count > 0 ? rows.Count : 1;
        int width = content + pad * 2, height = pad + rowHeight + headGap + lines * rowHeight + (footer.Length > 0 ? headGap + rowHeight : 0) + pad;
        if (width != Width || height != Height) Size = new Size(width, height);
    }
    // One short line and nothing else, for a confirmation such as "Copied".
    public void SetNotice(string text, float px, bool lightTheme, float scale) {
        SetContent(text, new List<UsageRow>(), "", "", px, lightTheme, scale);
        notice = true;
        Size = new Size(TextRenderer.MeasureText(title, bold, Size.Empty, TextFormatFlags.NoPadding | TextFormatFlags.SingleLine).Width + pad * 2, rowHeight + pad);
    }
    protected override void OnPaint(PaintEventArgs e) {
        if (font == null) return;
        Graphics g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        bool dark = !light;
        Color back = Fluent.Back(dark), ink = Fluent.Ink(dark), dim = Fluent.Dim(dark), accent = Fluent.Accent(dark);
        using (SolidBrush brush = new SolidBrush(back)) g.FillRectangle(brush, ClientRectangle);
        TextFormatFlags left = TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis;
        TextFormatFlags right = TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter | TextFormatFlags.Right;
        int inner = Width - pad * 2;
        if (notice) { TextRenderer.DrawText(g, title, bold, ClientRectangle, ink, TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter | TextFormatFlags.HorizontalCenter); return; }
        TextRenderer.DrawText(g, title, bold, new Rectangle(pad, pad, inner, rowHeight), ink, left);
        if (detail.Length > 0) {
            int lead = TextRenderer.MeasureText(g, title, bold, Size.Empty, TextFormatFlags.NoPadding | TextFormatFlags.SingleLine).Width;
            TextRenderer.DrawText(g, detail, font, new Rectangle(pad + lead, pad, Math.Max(0, inner - lead), rowHeight), dim, left);
        }
        int top = pad + rowHeight + headGap;
        using (Pen line = new Pen(Fluent.Line(dark))) g.DrawLine(line, pad, top - headGap / 2, Width - pad, top - headGap / 2);
        if (rows.Count == 0) TextRenderer.DrawText(g, note, font, new Rectangle(pad, top, inner, rowHeight), dim, left);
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
        if (footer.Length > 0) {
            int y = top + Math.Max(1, rows.Count) * rowHeight + headGap;
            TextRenderer.DrawText(g, footer, font, new Rectangle(pad, y, inner, rowHeight), dim, left);
        }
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
    int hardwareWidth, memoryWidth, valueWidthCache, arrowWidthCache;
    int neededValue, neededHardware, neededMemory, shrinkValue, shrinkHardware, shrinkMemory;
    // innerPx: label to its own number. colGapPx: between the three groups. Labels end on one line (labelHardware / labelMemory wide).
    int innerPx = 4, outerPx = 2, colGapPx = 12, labelHardware, labelMemory;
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
    static bool IsAdmin() {
        try { using (WindowsIdentity identity = WindowsIdentity.GetCurrent()) return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator); }
        catch (Exception) { return false; }
    }
    void RestartElevated() {
        try {
            ProcessStartInfo info = new ProcessStartInfo(Application.ExecutablePath, "--relaunch");
            info.UseShellExecute = true; info.Verb = "runas"; info.WorkingDirectory = AppDomain.CurrentDomain.BaseDirectory;
            Process started = Process.Start(info);
            if (started != null) started.Dispose();
            Close();
        } catch (System.ComponentModel.Win32Exception) { /* the administrator prompt was declined */ }
    }
    readonly HoverCard card = new HoverCard();
    readonly System.Windows.Forms.Timer hoverTimer = new System.Windows.Forms.Timer();
    static readonly string[] CellNames = { "Upload", "Download", "CPU", "GPU", "RAM", "VRAM" };
    int hoverCell = -1, hoverGeneration;
    long hoverSince, lastQuery;
    bool cardShown, querying;
    static readonly int OwnPid = CurrentPid();
    static int CurrentPid() { using (Process p = Process.GetCurrentProcess()) return p.Id; }
    static readonly Media.Typeface MeterTypeface = new Media.Typeface(new Media.FontFamily("Segoe UI Variable Small"), Wpf.FontStyles.Normal, Wpf.FontWeights.Normal, Wpf.FontStretches.Normal);
    readonly string settingsPath = SettingsPath;
    // settings.xml lives beside the executable (portable). When that folder cannot be written - for example the
    // protected install folder while the meter runs without administrator rights - it lives in %APPDATA%\TaskbarNet,
    // starting from a copy of the portable settings.
    static readonly string SettingsPath = ChooseSettingsPath();
    static string ChooseSettingsPath() {
        string folder = AppDomain.CurrentDomain.BaseDirectory, beside = Path.Combine(folder, "settings.xml");
        try {
            string probe = Path.Combine(folder, "settings.write-test");
            using (File.Create(probe, 1, FileOptions.DeleteOnClose)) { }
            return beside;
        } catch (Exception) { }
        string roaming = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "TaskbarNet");
        string fallback = Path.Combine(roaming, "settings.xml");
        try { Directory.CreateDirectory(roaming); if (!File.Exists(fallback) && File.Exists(beside)) File.Copy(beside, fallback); } catch (Exception) { }
        return fallback;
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
    readonly object layoutLock = new object();
    Rectangle[] occupied = null;
    IntPtr layoutOwner;
    Rectangle layoutBounds;
    int scanning;
    volatile bool forceScan;
    long lastScanAt;
    readonly NotifyIcon tray = new NotifyIcon();
    readonly ContextMenuStrip menu = new ContextMenuStrip();
    readonly FluentMenuRenderer fluent = new FluentMenuRenderer();
    Font meterFont;
    bool dragging;
    static bool menuOpen;
    Point dragStart;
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
        Text = "TaskbarNet"; FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false; TopMost = true; StartPosition = FormStartPosition.Manual;
        AutoScaleMode = AutoScaleMode.None;
        DoubleBuffered = true;
        BackColor = Color.Black; ForeColor = Color.White;
        if (owner == null) {
        RefreshTheme(Stopwatch.GetTimestamp()); UpdateTrayIcon();
        tray.Text = "TaskbarNet — MB/s"; tray.Visible = true;
        tray.ContextMenuStrip = menu;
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
            menu.Opening += delegate(object sender, System.ComponentModel.CancelEventArgs e) { menuOpen = true; BuildMenu(); RefreshAdapters(); e.Cancel = false; };
            menu.Opened += delegate { menuWatch.Start(); };
            menu.Closed += delegate { menuOpen = false; menuWatch.Stop(); };
            RefreshAdapters();
            if (isAdmin) ThreadPool.QueueUserWorkItem(delegate { try { NetworkTrace.StopLeftover(); } catch (Exception) { } });
        }
        MouseDown += delegate(object sender, MouseEventArgs e) {
            if (e.Button == MouseButtons.Left && !settings.Locked) { dragging = true; Capture = true; dragStart = Cursor.Position; originalOffset = Left - anchorX; }
        };
        MouseMove += delegate { if (dragging) { MyOffset = originalOffset + Cursor.Position.X - dragStart.X; Place(); } };
        MouseUp += delegate { if (dragging) { MyOffset = Left - anchorX; dragging = false; Capture = false; SaveSettings(); } };
        timer.Interval = settings.Interval;
        timer.Tick += delegate { UpdateMeter(); };
        layoutTimer.Interval = 250;
        layoutTimer.Tick += delegate { Place(); };
        layoutTimer.Start();
        hoverTimer.Interval = 120;
        hoverTimer.Tick += delegate { HoverTick(); };
        // Hover detection only runs while the pointer is over the meter.
        MouseMove += delegate { if (!hoverTimer.Enabled) hoverTimer.Start(); };
        MouseLeave += delegate { HoverTick(); };
        if (owner == null) ThreadPool.QueueUserWorkItem(delegate {
            try {
                string o; startupTask = RunSchtasks("/Query /TN TaskbarNet /XML", out o) == 0;
                // Re-apply the folder protection at every elevated start while the administrator startup task
                // runs this very executable (never a development copy elsewhere).
                int start = o.IndexOf("<Command>", StringComparison.Ordinal), end = o.IndexOf("</Command>", StringComparison.Ordinal);
                string command = start >= 0 && end > start ? System.Net.WebUtility.HtmlDecode(o.Substring(start + 9, end - start - 9)).Trim().Trim('"') : "";
                if (startupTask && isAdmin && !Program.SelfTest && string.Equals(Path.GetFullPath(command), Application.ExecutablePath, StringComparison.OrdinalIgnoreCase)) SecureFolder();
            } catch (Exception) { }
        });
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
            if (meterFont != null) meterFont.Dispose();
            if (primary == null) {
                foreach (Meter other in secondaries.ToArray()) other.Close();
                menuWatch.Stop(); menuWatch.Dispose();
                tray.Visible = false; if (tray.Icon != null) tray.Icon.Dispose(); tray.Dispose();
                network.Stop(); menu.Dispose();
                if (!Program.SelfTest) SaveSettings();   // keeps today's data total
            } else { menuWatch.Dispose(); tray.Dispose(); menu.Dispose(); primary.secondaries.Remove(this); }
        };
    }
    [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr h);
    // Tray icon: an upload and a download arrow on a transparent background, drawn at the taskbar's DPI.
    internal static Icon MakeTrayIcon(int size, bool lightTaskbar) {
        Color ink = lightTaskbar ? Color.FromArgb(28, 28, 30) : Color.White;
        using (Bitmap bitmap = new Bitmap(size, size, System.Drawing.Imaging.PixelFormat.Format32bppArgb)) {
            using (Graphics g = Graphics.FromImage(bitmap)) {
                g.SmoothingMode = SmoothingMode.AntiAlias; g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.Clear(Color.Transparent);
                float stroke = Math.Max(1.5f, size / 9f), top = size * 0.16f, bottom = size * 0.84f, head = size * 0.22f;
                float upX = size * 0.32f, downX = size * 0.68f;
                using (Pen pen = new Pen(ink, stroke)) {
                    pen.StartCap = LineCap.Round; pen.EndCap = LineCap.Round; pen.LineJoin = LineJoin.Round;
                    g.DrawLine(pen, upX, bottom, upX, top);
                    g.DrawLines(pen, new[] { new PointF(upX - head, top + head), new PointF(upX, top), new PointF(upX + head, top + head) });
                    g.DrawLine(pen, downX, top, downX, bottom);
                    g.DrawLines(pen, new[] { new PointF(downX - head, bottom - head), new PointF(downX, bottom), new PointF(downX + head, bottom - head) });
                }
            }
            IntPtr handle = bitmap.GetHicon();
            try { return (Icon)Icon.FromHandle(handle).Clone(); } finally { DestroyIcon(handle); }
        }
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
    protected override void OnHandleCreated(EventArgs e) {
        base.OnHandleCreated(e);
        if (primary != null) return;
        Native.SetProp(Handle, Native.MeterProperty, new IntPtr(1));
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
    protected override CreateParams CreateParams { get { CreateParams c = base.CreateParams; c.ExStyle |= 0x08000000 | 0x80 | 0x00080000; return c; } }
    Settings LoadSettings() {
        Settings loaded;
        try { using (Stream s = File.OpenRead(settingsPath)) loaded = (Settings)SettingsXml.Deserialize(s); }
        catch { loaded = new Settings(); }
        if (loaded.MonitorOffsets == null) loaded.MonitorOffsets = new List<MonitorOffset>();
        if (loaded.Interval != 500 && loaded.Interval != 1000 && loaded.Interval != 2000) loaded.Interval = 1000;
        if (!loaded.ShowNetwork && !loaded.ShowCpuGpu && !loaded.ShowMemory) loaded.ShowNetwork = loaded.ShowCpuGpu = loaded.ShowMemory = true;
        return loaded;
    }
    void SaveSettings() {
        try {
            // Write a complete new file, then swap it in, so a crash mid-save never leaves a damaged settings.xml.
            string temp = settingsPath + ".tmp";
            lock (SettingsXml) {
                using (Stream s = File.Create(temp)) SettingsXml.Serialize(s, settings);
                if (File.Exists(settingsPath)) File.Replace(temp, settingsPath, null); else File.Move(temp, settingsPath);
            }
        } catch (Exception e) {
            // Say so once per run: repeating it after every drag would be worse than losing the position.
            if (!saveWarned) { saveWarned = true; MessageBox.Show("Settings could not be saved, so changes last only until the meter closes.\n\n" + e.Message, "TaskbarNet"); }
        }
    }
    bool StartupEnabled() {
        using (RegistryKey k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run"))
            return k != null && k.GetValue("TaskbarNet") != null;
    }
    volatile bool startupTask;   // an elevated "run at logon" scheduled task exists
    const string RunPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    static int RunSchtasks(string arguments, out string output) {
        ProcessStartInfo info = new ProcessStartInfo("schtasks.exe", arguments);
        info.UseShellExecute = false; info.CreateNoWindow = true; info.RedirectStandardOutput = true; info.RedirectStandardError = true;
        using (Process process = Process.Start(info)) {
            string text = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
            if (!process.WaitForExit(15000)) { try { process.Kill(); } catch (Exception) { } output = text; return -1; }
            output = text;
            return process.ExitCode;
        }
    }
    void SetRunKey(bool on) {
        using (RegistryKey key = Registry.CurrentUser.CreateSubKey(RunPath)) {
            if (on) key.SetValue("TaskbarNet", "\"" + Application.ExecutablePath + "\"");
            else key.DeleteValue("TaskbarNet", false);
        }
    }
    // Returns null on success, otherwise the reason. Needs administrator rights.
    string CreateElevatedTask() {
        string user = WindowsIdentity.GetCurrent().Name, exe = Application.ExecutablePath, folder = AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\');
        string xml = "<?xml version=\"1.0\" encoding=\"UTF-16\"?>\r\n" +
            "<Task version=\"1.2\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\">\r\n" +
            "  <Triggers><LogonTrigger><Enabled>true</Enabled><UserId>" + System.Security.SecurityElement.Escape(user) + "</UserId></LogonTrigger></Triggers>\r\n" +
            "  <Principals><Principal id=\"Author\"><UserId>" + System.Security.SecurityElement.Escape(user) + "</UserId><LogonType>InteractiveToken</LogonType><RunLevel>HighestAvailable</RunLevel></Principal></Principals>\r\n" +
            "  <Settings><MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy><DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries><StopIfGoingOnBatteries>false</StopIfGoingOnBatteries><AllowHardTerminate>true</AllowHardTerminate><StartWhenAvailable>true</StartWhenAvailable><ExecutionTimeLimit>PT0S</ExecutionTimeLimit><Enabled>true</Enabled></Settings>\r\n" +
            "  <Actions Context=\"Author\"><Exec><Command>" + System.Security.SecurityElement.Escape(exe) + "</Command><WorkingDirectory>" + System.Security.SecurityElement.Escape(folder) + "</WorkingDirectory></Exec></Actions>\r\n</Task>";
        string file = Path.Combine(Path.GetTempPath(), "TaskbarNet-task.xml"), output;
        File.WriteAllText(file, xml, System.Text.Encoding.Unicode);
        int code = RunSchtasks("/Create /TN \"TaskbarNet\" /XML \"" + file + "\" /F", out output);
        try { File.Delete(file); } catch (Exception) { }
        return code == 0 ? null : output.Trim();
    }
    // The administrator startup task runs this executable with full rights at every sign-in. If ordinary
    // programs could change files in this folder, they could swap the executable and gain administrator
    // rights silently. So only Administrators and Windows itself may change it; everyone else may read
    // and run it. OWNER RIGHTS limits the folder owner too, who could otherwise rewrite these permissions.
    // Returns null on success, otherwise the reason. Needs administrator rights.
    internal static string SecureFolder() {
        try {
            string folder = AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\');
            var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
            var inherit = System.Security.AccessControl.InheritanceFlags.ContainerInherit | System.Security.AccessControl.InheritanceFlags.ObjectInherit;
            var none = System.Security.AccessControl.PropagationFlags.None;
            var allow = System.Security.AccessControl.AccessControlType.Allow;
            var full = System.Security.AccessControl.FileSystemRights.FullControl;
            var read = System.Security.AccessControl.FileSystemRights.ReadAndExecute;
            var security = new System.Security.AccessControl.DirectorySecurity();
            security.SetOwner(admins);
            security.SetAccessRuleProtection(true, false);
            security.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(admins, full, inherit, none, allow));
            security.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), full, inherit, none, allow));
            security.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null), read, inherit, none, allow));
            security.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(new SecurityIdentifier("S-1-3-4"), read, inherit, none, allow)); // OWNER RIGHTS
            Directory.SetAccessControl(folder, security);
            // Files and subfolders: Administrators as owner, and only the permissions inherited from the folder.
            foreach (string path in Directory.GetFileSystemEntries(folder, "*", SearchOption.AllDirectories)) {
                if (Directory.Exists(path)) {
                    var d = new System.Security.AccessControl.DirectorySecurity(); d.SetOwner(admins); d.SetAccessRuleProtection(false, false);
                    Directory.SetAccessControl(path, d);
                } else {
                    var f = new System.Security.AccessControl.FileSecurity(); f.SetOwner(admins); f.SetAccessRuleProtection(false, false);
                    File.SetAccessControl(path, f);
                }
            }
            return null;
        } catch (Exception e) { return e.Message; }
    }
    // mode: "off", "normal" (current user, no prompt rights) or "admin" (elevated at sign-in, needed for per-app network).
    void SetStartup(string mode) {
        try {
            string output;
            if (mode == "admin") {
                if (!isAdmin) { MessageBox.Show("Restart TaskbarNet as administrator first, then choose this option.", "TaskbarNet"); return; }
                string error = CreateElevatedTask();
                if (error != null) { MessageBox.Show("Could not create the startup task.\n\n" + error, "TaskbarNet"); return; }
                startupTask = true; SetRunKey(false);
                string locked = SecureFolder();
                if (locked != null) MessageBox.Show("The startup task was created, but the app folder could not be protected.\n\n" + locked, "TaskbarNet");
                return;
            }
            if (startupTask) {
                if (RunSchtasks("/Delete /TN \"TaskbarNet\" /F", out output) != 0) { MessageBox.Show("Could not remove the administrator startup task. Restart as administrator and try again.\n\n" + output.Trim(), "TaskbarNet"); return; }
                startupTask = false;
            }
            SetRunKey(mode == "normal");
        } catch (Exception e) { MessageBox.Show(e.Message, "Could not update startup setting"); }
    }
    void RefreshAdapters() {
        if (Interlocked.CompareExchange(ref refreshingAdapters, 1, 0) != 0) return;
        ThreadPool.QueueUserWorkItem(delegate {
            try { adapterCache = Sampler.Interfaces().Where(n => n.NetworkInterfaceType != NetworkInterfaceType.Loopback).ToArray(); }
            catch (Exception) { }
            finally { Interlocked.Exchange(ref refreshingAdapters, 0); }
        });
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
        foreach (Meter m in new[] { this }.Concat(secondaries)) { m.lastRenderKey = null; m.lastMeasureKey = null; m.Place(); }
    }
    // Pick-one lists are marked with a dot, on/off switches with a tick, as Windows does.
    internal const string PickOne = "pick-one";
    ToolStripMenuItem Choice(string text, bool on, Action choose) { ToolStripMenuItem item = Toggle(text, on, choose); item.Tag = PickOne; return item; }
    void AddInterval(ToolStripMenuItem parent, string text, int milliseconds) {
        parent.DropDownItems.Add(Choice(text, settings.Interval == milliseconds, delegate { settings.Interval = milliseconds; timer.Interval = milliseconds; sampler.Reset(); }));
    }
    void CopyStats() {
        string vram = hardware.Vram + (hardware.VramTotal > 0 ? " (" + ProcessUsage.Bytes(hardware.VramUsed) + " of " + ProcessUsage.Bytes(hardware.VramTotal) + (hardware.VramShared ? " shared" : "") + ")" : "");
        string text = "TaskbarNet " + Program.Version + "\r\nConnection: " + rate.Name + "\r\nUpload: " + Format(rate.Up) + " MB/s\r\nDownload: " + Format(rate.Down) + " MB/s\r\nCPU: " + hardware.Cpu + "\r\nGPU: " + hardware.Gpu +
            "\r\nGPU name: " + (GpuAdapter.ShortName ?? hardware.MainGpu) + (GpuTemperatureText().Length > 0 ? "\r\nGPU temperature: " + GpuTemperatureText() : "") + "\r\n" + TodayText() + "\r\nRAM: " + hardware.Ram + " (" + ProcessUsage.Bytes(hardware.RamUsed) + " of " + ProcessUsage.Bytes(hardware.RamTotal) + ")\r\nVRAM: " + vram;
        // Say what happened: the menu has closed by now and nothing else shows that the copy worked.
        bool copied = false;
        try { Clipboard.SetText(text); copied = true; } catch (Exception) { }
        ShowNotice(copied ? "Copied" : "Couldn't copy");
    }
    void OpenFolder() {
        try { Process opened = Process.Start("explorer.exe", "\"" + AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\') + "\""); if (opened != null) opened.Dispose(); }
        catch (Exception) { }
    }
    void BuildMenu() {
        // Dispose removed items so rebuilding the adapter list does not leak handles.
        while (menu.Items.Count > 0) { ToolStripItem item = menu.Items[0]; menu.Items.RemoveAt(0); item.Dispose(); }
        fluent.Dark = !DarkText();
        ToolStripMenuItem title = new ToolStripMenuItem("TaskbarNet " + Program.Version + "   ↑ " + Format(rate.Up) + "  ↓ " + Format(rate.Down) + " MB/s"); title.Enabled = false; menu.Items.Add(title);
        if (HiddenReason(placement).Length > 0) { ToolStripMenuItem why = new ToolStripMenuItem(HiddenReason(placement)); why.Enabled = false; menu.Items.Add(why); }
        ToolStripMenuItem current = new ToolStripMenuItem(rate.Name + (isAdmin ? "  ·  administrator" : "")); current.Enabled = false; menu.Items.Add(current);
        menu.Items.Add(new ToolStripSeparator());

        ToolStripMenuItem adapters = new ToolStripMenuItem("Network connection");
        AddAdapter(adapters, "Automatic (recommended)", "auto");
        AddAdapter(adapters, "All connections added together", "physical");
        adapters.DropDownItems.Add(new ToolStripSeparator());
        foreach (NetworkInterface n in adapterCache.OrderBy(n => n.OperationalStatus == OperationalStatus.Up ? 0 : 1).ThenBy(n => n.Name))
            AddAdapter(adapters, n.Name + (n.OperationalStatus == OperationalStatus.Up ? "" : " (disconnected)"), n.Id);
        menu.Items.Add(adapters);

        ToolStripMenuItem display = new ToolStripMenuItem("Display");
        int visible = ColumnCount();
        ToolStripMenuItem showNet = Toggle("Show upload and download", settings.ShowNetwork, delegate { settings.ShowNetwork = !settings.ShowNetwork; });
        ToolStripMenuItem showHw = Toggle("Show CPU and GPU", settings.ShowCpuGpu, delegate { settings.ShowCpuGpu = !settings.ShowCpuGpu; });
        ToolStripMenuItem showMem = Toggle("Show RAM and VRAM", settings.ShowMemory, delegate { settings.ShowMemory = !settings.ShowMemory; });
        if (visible <= 1) { foreach (ToolStripMenuItem one in new[] { showNet, showHw, showMem }) if (one.Checked) one.Enabled = false; }
        display.DropDownItems.Add(showNet); display.DropDownItems.Add(showHw); display.DropDownItems.Add(showMem);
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
            settings.ShowNetwork = d.ShowNetwork; settings.ShowCpuGpu = d.ShowCpuGpu; settings.ShowMemory = d.ShowMemory; settings.Interval = d.Interval; settings.AllTaskbars = d.AllTaskbars;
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

        menu.Items.Add("Connection details…", null, delegate { Details(); });
        menu.Items.Add("Copy readings", null, delegate { CopyStats(); });
        menu.Items.Add("Open app folder", null, delegate { OpenFolder(); });
        menu.Items.Add(new ToolStripSeparator());

        ToolStripMenuItem startup = new ToolStripMenuItem("Start with Windows");
        bool task = startupTask, run = StartupEnabled();
        ToolStripMenuItem off = Choice("Off", !task && !run, delegate { SetStartup("off"); });
        ToolStripMenuItem normal = Choice("On", !task && run, delegate { SetStartup("normal"); });
        ToolStripMenuItem elevated = Choice(isAdmin ? "As administrator (per-app network)" : "As administrator (restart as administrator first)", task, delegate { SetStartup("admin"); });
        elevated.Enabled = isAdmin;
        if (task && !isAdmin) { off.Enabled = false; normal.Enabled = false; }
        startup.DropDownItems.Add(off); startup.DropDownItems.Add(normal); startup.DropDownItems.Add(elevated);
        menu.Items.Add(startup);
        if (!isAdmin) menu.Items.Add("Restart as administrator…", null, delegate { RestartElevated(); });
        menu.Items.Add(new ToolStripSeparator());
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
            if (entry != null) entry.Padding = new Padding(0, 3, 0, 3);   // Windows 11 menu rows are taller than WinForms' default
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
                entry.DropDown.Padding = new Padding(0, 4, 0, 4);
                ToolStripDropDown drop = entry.DropDown;
                drop.Opened += delegate { Fluent.Round(drop.Handle, Fluent.Line(fluent.Dark)); };
                OpenSubmenusOnHover(entry.DropDownItems);
            }
        }
    }
    void AddAdapter(ToolStripMenuItem parent, string name, string id) {
        ToolStripMenuItem item = new ToolStripMenuItem(name); item.Checked = settings.Adapter == id; item.Tag = PickOne;
        item.Click += delegate { ChooseAdapter(id); }; parent.DropDownItems.Add(item);
    }
    void Details() {
        MessageBox.Show("TaskbarNet " + Program.Version + "\n\nAdapter: " + rate.Name + "\nUpload: " + Format(rate.Up) + " MB/s\nDownload: " + Format(rate.Down) + " MB/s\n" + TodayText() + " (while the meter runs)\n\n1 MB = 1,000,000 bytes. Updates every " + (settings.Interval / 1000.0).ToString("0.#", CultureInfo.InvariantCulture) + " s.\nMeasures adapter traffic, including local network traffic.\n\nDrag horizontally to move. Right-click for settings.\n" + (rate.Error.Length > 0 ? "\n" + rate.Error : ""), "TaskbarNet", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }
    static string Format(double n) { return n.ToString("0.00", CultureInfo.InvariantCulture); }
    string RateText(double mb) { return rate.Error.Length > 0 ? "—" : Format(mb); }
    void UpdateMeter() {
        if (menuOpen) return;
        hardware.Refresh();
        long nowStamp = Stopwatch.GetTimestamp();
        if (network.Running && nowStamp - network.LastUse > Stopwatch.Frequency * 30) { network.LastUse = nowStamp; ThreadPool.QueueUserWorkItem(delegate { network.Stop(); }); }
        SyncSecondaries();
        RefreshTheme(nowStamp); UpdateTrayIcon();
        if (Interlocked.CompareExchange(ref sampling, 1, 0) == 0) {
            // Enumerating network adapters can take tens of milliseconds, so it never runs on the UI thread.
            string selected = settings.Adapter;
            ThreadPool.QueueUserWorkItem(delegate {
                try { Rate fresh = sampler.Read(selected); AddUsage(fresh); rate = fresh; }
                catch (Exception) { }
                finally { Interlocked.Exchange(ref sampling, 0); }
            });
        }
        if (lastUsageSave == 0) lastUsageSave = nowStamp;
        else if (nowStamp - lastUsageSave > Stopwatch.Frequency * 300) { lastUsageSave = nowStamp; SaveSettings(); }
        Place();
        // Windows cuts tooltips at 63 characters. A screen reader reads this, so it carries every reading;
        // when the meter cannot be shown it says why instead, because otherwise the app just looks dead.
        string hidden = HiddenReason(placement);
        string trayText = hidden.Length > 0 ? "TaskbarNet · " + hidden
            : "↑" + RateText(rate.Up) + " ↓" + RateText(rate.Down) + " MB/s, CPU " + hardware.Cpu + ", GPU " + hardware.Gpu + ", RAM " + hardware.Ram + ", VRAM " + hardware.Vram;
        trayText = trayText.Substring(0, Math.Min(63, trayText.Length));
        if (tray.Text != trayText) tray.Text = trayText;
        if (statusPath != null && ++tick % 2 == 0) {
            try { File.WriteAllText(statusPath, "time=" + DateTime.Now.ToString("o") + "\nadapter=" + rate.Name + "\nuploadMBps=" + Format(rate.Up) + "\ndownloadMBps=" + Format(rate.Down) + "\nvisible=" + Visible + "\nbounds=" + Bounds + "\nplacement=" + placement + "\nerror=" + rate.Error); } catch { }
        }
    }
    // Data moved today on the measured adapter, while the meter runs. Kept in settings.xml so a restart
    // does not lose it (saved every 5 minutes and on exit); starts again from zero each local day.
    long lastUsageSave;
    void AddUsage(Rate fresh) {
        string today = DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        lock (SettingsXml) {
            if (settings.UsageDate != today) { settings.UsageDate = today; settings.UsageUp = 0; settings.UsageDown = 0; }
            settings.UsageUp += fresh.BytesUp; settings.UsageDown += fresh.BytesDown;
        }
    }
    // Decimal units, like the speeds: 1 MB = 1,000,000 bytes.
    internal static string DataAmount(double bytes) {
        if (bytes >= 1e9) return (bytes / 1e9).ToString("0.0", CultureInfo.InvariantCulture) + " GB";
        if (bytes >= 1e6) return (bytes / 1e6).ToString("0", CultureInfo.InvariantCulture) + " MB";
        return (bytes / 1e3).ToString("0", CultureInfo.InvariantCulture) + " KB";
    }
    string TodayText() {
        long up, down;
        lock (SettingsXml) {
            bool current = settings.UsageDate == DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            up = current ? settings.UsageUp : 0; down = current ? settings.UsageDown : 0;
        }
        return "Today: " + DataAmount(down) + " down, " + DataAmount(up) + " up";
    }
    string GpuTemperatureText() { int t = hardware.GpuTemperature; return t >= 0 ? t.ToString(CultureInfo.InvariantCulture) + " °C" : ""; }
    // Cells: 0 upload, 1 download, 2 CPU, 3 GPU, 4 RAM, 5 VRAM.
    int ColumnCount() { return (settings.ShowNetwork ? 1 : 0) + (settings.ShowCpuGpu ? 1 : 0) + (settings.ShowMemory ? 1 : 0); }
    string ColumnKey() { return (settings.ShowNetwork ? "N" : "-") + (settings.ShowCpuGpu ? "C" : "-") + (settings.ShowMemory ? "M" : "-"); }
    // Left/right edges (relative to the window) of the network, CPU/GPU and RAM/VRAM columns; hidden columns are -1.
    void ColumnEdges(out int netLeft, out int netRight, out int hwLeft, out int hwRight, out int memLeft, out int memRight) {
        netLeft = netRight = hwLeft = hwRight = memLeft = memRight = -1;
        int right = Width - outerPx;
        if (settings.ShowMemory) { memRight = right; memLeft = right - memoryWidth; right = memLeft - colGapPx; }
        if (settings.ShowCpuGpu) { hwRight = right; hwLeft = right - hardwareWidth; right = hwLeft - colGapPx; }
        if (settings.ShowNetwork) { netRight = right; netLeft = right - valueWidthCache - arrowWidthCache; }
    }
    // Cells: 0 upload, 1 download, 2 CPU, 3 GPU, 4 RAM, 5 VRAM.
    internal bool CellVisible(int cell) { int c = cell / 2; return c == 0 ? settings.ShowNetwork : c == 1 ? settings.ShowCpuGpu : settings.ShowMemory; }
    internal int HitCell(Point screenPoint) {
        int x = screenPoint.X - Left, y = screenPoint.Y - Top;
        int netLeft, netRight, hwLeft, hwRight, memLeft, memRight;
        ColumnEdges(out netLeft, out netRight, out hwLeft, out hwRight, out memLeft, out memRight);
        int half = colGapPx / 2;
        int column = memLeft >= 0 && x >= memLeft - half ? 2 : hwLeft >= 0 && x >= hwLeft - half ? 1 : netLeft >= 0 ? 0 : hwLeft >= 0 ? 1 : 2;
        return column * 2 + (y >= Height / 2 ? 1 : 0);
    }
    internal int CellCenterX(int cell) {
        int netLeft, netRight, hwLeft, hwRight, memLeft, memRight;
        ColumnEdges(out netLeft, out netRight, out hwLeft, out hwRight, out memLeft, out memRight);
        int column = cell / 2;
        if (column == 2) return (memLeft + memRight) / 2;
        if (column == 1) return (hwLeft + hwRight) / 2;
        return (netLeft + netRight) / 2;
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
    void HoverTick() {
        long now = Stopwatch.GetTimestamp();
        if (noticeUntil != 0) {
            if (now < noticeUntil) return;
            noticeUntil = 0; hoverCell = -1;
            if (card.Visible) card.Hide();
        }
        int cell = -1;
        if (Visible && IsHandleCreated && !menuOpen && !dragging && settings.HoverDetails && Bounds.Contains(Cursor.Position)) cell = HitCell(Cursor.Position);
        if (cell != hoverCell) {
            hoverCell = cell; hoverSince = now; hoverGeneration++; cardShown = false; querying = false;
            if (card.Visible) card.Hide();
            if (cell < 0) hoverTimer.Stop();
            return;
        }
        if (cell < 0) { hoverTimer.Stop(); return; }
        if (!cardShown) {
            if (now - hoverSince < Stopwatch.Frequency * 4 / 10) return;
            cardShown = true; lastQuery = 0;
            ShowReport(cell, null, cell < 2 && !isAdmin ? AdminNote : "Measuring…");
        }
        if (!querying && (lastQuery == 0 || now - lastQuery > Stopwatch.Frequency * 3 / 2)) {
            lastQuery = now;
            if (cell < 2 && !isAdmin) ShowReport(cell, null, AdminNote);
            else StartQuery(cell);
        }
    }
    const string AdminNote = "Needs administrator: right-click ▸ restart as administrator";
    // AMD graphics memory is new and has never been run on a real AMD card (Ali, 2026-12-03: label it Experimental).
    public static string VramFootnote(GpuAdapter.Info adapter, string reading) {
        return adapter != null && adapter.IsAmd && reading != "—" ? "Experimental: not yet tested on AMD cards" : "";
    }
    void StartQuery(int cell) {
        querying = true;
        int generation = hoverGeneration;
        double ramTotal = hardware.RamTotal, vramTotal = hardware.VramTotal, vramUsed = hardware.VramUsed;
        ThreadPool.QueueUserWorkItem(delegate {
            List<UsageRow> rows = null; string note = "";
            try {
                if (cell < 2) {
                    string error = network.Start();
                    if (error != null) note = error;
                    else rows = usage.Network(network, cell == 0, cell == 0 ? rate.Up : rate.Down);
                }
                else if (cell == 2) rows = usage.Cpu();
                else if (cell == 3) rows = usage.Gpu();
                else if (cell == 4) rows = usage.Memory(ramTotal);
                else if (hardware.Vram == "—") { rows = new List<UsageRow>(); note = "Windows isn't reporting graphics memory for this card."; }
                else rows = usage.Vram(vramTotal, vramUsed);
                if (rows != null && rows.Count == 0 && note.Length == 0) note = "No significant activity";
            } catch (Exception) { rows = null; note = "Couldn't read this just now."; }
            try {
                BeginInvoke(new Action(delegate {
                    if (generation != hoverGeneration) return;
                    querying = false; lastQuery = Stopwatch.GetTimestamp();
                    ShowReport(cell, rows, note);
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
    // A short confirmation above the meter ("Copied"), in the popup's look, gone after 1.5 s.
    long noticeUntil;
    void ShowNotice(string text) {
        if (!Visible || !IsHandleCreated) return;
        float px = meterFont != null ? meterFont.Size : 12f, scale = px / 12f;
        hoverCell = -1; hoverGeneration++; cardShown = false; querying = false;
        card.SetNotice(text, px + scale, DarkText(), scale);
        Rectangle area = Screen.FromRectangle(Bounds).Bounds;
        int x = Math.Max(area.Left + 4, Math.Min(Left + Width / 2 - card.Width / 2, area.Right - card.Width - 4));
        int gap = (int)(8 * scale);
        card.Location = new Point(x, Top > area.Top + area.Height / 2 ? Top - card.Height - gap : Bottom + gap);
        if (!card.Visible) card.Show();
        card.Invalidate();
        noticeUntil = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 3 / 2;
        hoverTimer.Start();
    }
    void ShowReport(int cell, List<UsageRow> rows, string note) {
        if (!Visible || cell != hoverCell) return;
        string title;
        switch (cell) {
            case 0: title = CardTitle(CellNames[cell], Format(rate.Up) + " MB/s"); break;
            case 1: title = CardTitle(CellNames[cell], Format(rate.Down) + " MB/s"); break;
            case 2: title = CardTitle(CellNames[cell], hardware.Cpu); break;
            case 3: title = CardTitle(CellNames[cell], hardware.Gpu, GpuAdapter.ShortName, GpuTemperatureText()); break;
            case 4: title = CardTitle(CellNames[cell], hardware.Ram, ProcessUsage.Bytes(hardware.RamUsed) + " of " + ProcessUsage.Bytes(hardware.RamTotal)); break;
            default: title = CardTitle(CellNames[cell], hardware.Vram, hardware.Vram != "—" && hardware.VramTotal > 0 ? ProcessUsage.Bytes(hardware.VramUsed) + " of " + ProcessUsage.Bytes(hardware.VramTotal) + (hardware.VramShared ? " shared" : "") : null); break;
        }
        float px = meterFont != null ? meterFont.Size : 12f, scale = px / 12f;
        card.SetContent(title, rows ?? new List<UsageRow>(), note, cell < 2 ? TodayText() : cell == 5 ? VramFootnote(GpuAdapter.Main, hardware.Vram) : "", px + scale, DarkText(), scale);
        Rectangle area = Screen.FromRectangle(Bounds).Bounds;
        int x = Left + CellCenterX(cell) - card.Width / 2;
        x = Math.Max(area.Left + 4, Math.Min(x, area.Right - card.Width - 4));
        int gap = (int)(8 * scale);
        int y = Top > area.Top + area.Height / 2 ? Top - card.Height - gap : Bottom + gap;
        card.Location = new Point(x, y);
        noticeUntil = 0;
        if (!card.Visible) card.Show();
        card.Invalidate();
    }
    // Sizes the three groups and returns the meter's width. Text is measured by the engine that draws it (WPF):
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
        outerPx = Math.Max(2, padding / 2); innerPx = Math.Max(2, (int)Math.Round(4 * scale)); colGapPx = Math.Max(6, (int)Math.Round(12 * scale));
        string cpuText = hardware.Cpu, gpuText = hardware.Gpu, ramText = hardware.Ram, vramText = hardware.Vram;
        string measureKey = meterFont.Size.ToString("R", CultureInfo.InvariantCulture) + "|" + upText + "|" + downText + "|" + cpuText + "|" + gpuText + "|" + ramText + "|" + vramText + "|" + innerPx;
        if (measureKey != lastMeasureKey) {
            // Text measurement is slow; only repeat it when the font or the displayed text changes.
            float size = meterFont.Size;
            Func<string, int> W = t => (int)Math.Ceiling(new Media.FormattedText(t, CultureInfo.InvariantCulture, Wpf.FlowDirection.LeftToRight, MeterTypeface, size, Media.Brushes.White, 1.0).WidthIncludingTrailingWhitespace);
            int percent = W("100%");
            neededValue = new[] { W("0.00"), W(upText), W(downText) }.Max();
            labelHardware = Math.Max(W("CPU"), W("GPU")); labelMemory = Math.Max(W("RAM"), W("VRAM"));
            neededHardware = labelHardware + innerPx + new[] { percent, W(cpuText), W(gpuText) }.Max();
            neededMemory = labelMemory + innerPx + new[] { percent, W(ramText), W(vramText) }.Max();
            arrowWidthCache = Math.Max(W("↑"), W("↓")) + Math.Max(2, (int)Math.Round(3 * scale));
            lastMeasureKey = measureKey;
        }
        valueWidthCache = Settle(neededValue, valueWidthCache, ref shrinkValue);
        hardwareWidth = Settle(neededHardware, hardwareWidth, ref shrinkHardware);
        memoryWidth = Settle(neededMemory, memoryWidth, ref shrinkMemory);
        return outerPx * 2 + Math.Max(0, ColumnCount() - 1) * colGapPx + (settings.ShowNetwork ? arrowWidthCache + valueWidthCache : 0) + (settings.ShowCpuGpu ? hardwareWidth : 0) + (settings.ShowMemory ? memoryWidth : 0);
    }
    void Place() {
        if (menuOpen) return;
        IntPtr taskbar = primary == null ? Native.FindWindow("Shell_TrayWnd", null) : ownTaskbar;
        Native.Rect r;
        if (taskbar == IntPtr.Zero || !Native.GetWindowRect(taskbar, out r) || !Native.IsWindowVisible(taskbar)) { if (Visible) Hide(); placement = "Taskbar unavailable"; return; }
        Rectangle barBounds = Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom);
        ScanTaskbar(taskbar, barBounds);
        Screen screen = Screen.FromHandle(taskbar);
        Rectangle bounds = screen.Bounds;
        if (r.Bottom - r.Top > r.Right - r.Left) { if (Visible) Hide(); placement = "Vertical taskbar unsupported"; return; }
        // Explorer slides auto-hidden taskbars off screen; do not leave the meter floating on the desktop.
        int visibleHeight = Math.Min(r.Bottom, bounds.Bottom) - Math.Max(r.Top, bounds.Top);
        if (visibleHeight < 16) { if (Visible) Hide(); placement = "Taskbar hidden"; return; }
        // Hide for a fullscreen app on this monitor, but keep the meter over ordinary maximized windows.
        IntPtr foreground = Native.GetForegroundWindow(); uint pid;
        Native.GetWindowThreadProcessId(foreground, out pid);
        Native.Rect full;
        System.Text.StringBuilder foregroundClass = new System.Text.StringBuilder(256);
        Native.GetClassName(foreground, foregroundClass, foregroundClass.Capacity);
        string cls = foregroundClass.ToString();
        bool fullscreen = cls != "Progman" && cls != "WorkerW" && cls != "Shell_TrayWnd" && cls != "Shell_SecondaryTrayWnd" && foreground != taskbar && pid != OwnPid && Native.GetWindowRect(foreground, out full)
            && full.Left <= bounds.Left && full.Top <= bounds.Top && full.Right >= bounds.Right && full.Bottom >= bounds.Bottom;
        if (fullscreen && !menuOpen && !dragging && !IsShellFlyout(pid)) { if (Visible) Hide(); placement = "Fullscreen app"; return; }
        float scale = 1f;
        try { scale = Native.GetDpiForWindow(taskbar) / 96f; } catch { using (Graphics g = CreateGraphics()) scale = g.DpiX / 96f; }
        if (scale <= 0) scale = 1f;
        string upText = RateText(rate.Up), downText = RateText(rate.Down);
        int width = MeasureWidth(scale, upText, downText), height = Math.Min(r.Bottom - r.Top, (int)(34 * scale));
        IntPtr notification = Native.FindWindowEx(taskbar, IntPtr.Zero, "TrayNotifyWnd", null);
        Native.Rect nr;
        int edge = notification != IntPtr.Zero && Native.GetWindowRect(notification, out nr) && nr.Left > r.Left ? nr.Left : r.Right - (int)((primary == null ? 235 : 120) * scale);
        int y = r.Top + ((r.Bottom - r.Top) - height) / 2;
        Rectangle[] controls;
        lock (layoutLock) controls = layoutOwner == taskbar && layoutBounds == barBounds ? occupied : null;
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
        if (Native.GetWindow(Handle, 4) != taskbar) Native.SetOwner(Handle, taskbar);
        placement = "Primary taskbar overlay";
        // Redraw only when something visible changed (previously every 250 ms).
        RefreshTheme(Stopwatch.GetTimestamp());
        if (trayDirty && primary == null) UpdateTrayIcon();
        string renderKey = string.Join("|", new[] { nextBounds.ToString(), DarkText().ToString(), ColumnKey(), upText, downText, hardware.Cpu, hardware.Gpu, hardware.Ram, hardware.Vram });
        if (!Visible || renderKey != lastRenderKey) { RenderLayered(); lastRenderKey = renderKey; }
        if (!Visible) Show();
        RaiseMeter();
    }
    static bool IsShellFlyout(uint pid) {
        try {
            using (Process process = Process.GetProcessById((int)pid)) {
                string name = process.ProcessName;
                return name == "StartMenuExperienceHost" || name == "SearchHost" || name == "ShellExperienceHost";
            }
        } catch (ArgumentException) { return false; }
    }
    void OnShellEvent(IntPtr hook, uint eventType, IntPtr window, int objectId, int childId, uint thread, uint time) {
        if (window == IntPtr.Zero || childId != 0 || IsDisposed) return;
        var name = new System.Text.StringBuilder(128);
        Native.GetClassName(window, name, name.Capacity);
        string cls = name.ToString();
        if (eventType != 3 && cls != "ForegroundStaging" && cls != "Shell_TrayWnd" && cls != "Windows.UI.Core.CoreWindow" && cls != "#32768") return;
        forceScan = true;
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
        Native.SetWindowPos(Handle, new IntPtr(-1), 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010 | 0x0400);
    }
    void ScanTaskbar(IntPtr taskbar, Rectangle barBounds) {
        // Explorer answers accessibility queries on its own UI thread, so scan about once a second,
        // or immediately after a shell event.
        long scanNow = Stopwatch.GetTimestamp();
        // Every 2.5 s at most when nothing happens (was 0.7 s; each scan costs Explorer and this app ~18 ms).
        // Shell events (a window opening, closing or taking focus) still trigger an immediate scan.
        if (!forceScan && occupied != null && scanNow - lastScanAt < Stopwatch.Frequency * 5 / 2) return;
        if (Interlocked.CompareExchange(ref scanning, 1, 0) != 0) return;
        forceScan = false; lastScanAt = scanNow;
        ThreadPool.QueueUserWorkItem(delegate {
            try {
                List<Rectangle> rects = TaskbarScan.Controls(taskbar, OwnPid);
                // Explorer can suspend accessibility queries while its menus are open.
                // Keep the previous usable geometry for this same taskbar and monitor.
                if (rects.Count > 0) lock (layoutLock) {
                    occupied = rects.ToArray(); layoutOwner = taskbar; layoutBounds = barBounds;
                }
            } catch (COMException) { }
              catch (InvalidCastException) { }
              catch (InvalidOperationException) { }
            finally { Interlocked.Exchange(ref scanning, 0); }
        });
    }
    public bool VerifyLayout(int offset) {
        MyOffset = offset; Place();
        Rectangle[] controls; lock (layoutLock) controls = occupied;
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
            Native.BitmapInfoHeader info = new Native.BitmapInfoHeader();
            info.Size = Marshal.SizeOf(typeof(Native.BitmapInfoHeader));
            info.Width = Width; info.Height = -Height;   // negative: rows run top to bottom, like the WPF pixels
            info.Planes = 1; info.BitCount = 32;
            surfaceBitmap = Native.CreateDIBSection(screen, ref info, 0, out surfaceBits, IntPtr.Zero, 0);
            if (surfaceBitmap == IntPtr.Zero || surfaceBits == IntPtr.Zero) throw new System.ComponentModel.Win32Exception();
            surfaceOld = Native.SelectObject(surfaceDc, surfaceBitmap);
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
    void RenderLayered() {
        if (!IsHandleCreated || Width <= 0 || Height <= 0) return;
        byte[] pixels = RenderPixels();
        Native.GdiFlush();
        Marshal.Copy(pixels, 0, surfaceBits, pixels.Length);
        IntPtr screen = Native.GetDC(IntPtr.Zero);
        try {
            Native.Position position = new Native.Position(Left, Top), origin = new Native.Position(0,0);
            Native.Dimensions size = new Native.Dimensions(Width,Height);
            Native.Blend blend = new Native.Blend { Operation=0, Flags=0, Alpha=255, Format=1 };
            if (!Native.UpdateLayeredWindow(Handle, screen, ref position, ref size, surfaceDc, ref origin, 0, ref blend, 2))
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        } finally { Native.ReleaseDC(IntPtr.Zero, screen); }
    }
    static Media.SolidColorBrush Solid(byte a, byte r, byte g, byte b) {
        Media.SolidColorBrush brush = new Media.SolidColorBrush(Media.Color.FromArgb(a, r, g, b));
        brush.Freeze();
        return brush;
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
        Font font = meterFont ?? Font;
        int half = Height / 2;
        string up = RateText(rate.Up);
        string down = RateText(rate.Down);
        string cpu = hardware.Cpu, gpu = hardware.Gpu, ram = hardware.Ram, vram = hardware.Vram;
        int netLeft, netRight, hwLeft, hwRight, memLeft, memRight;
        ColumnEdges(out netLeft, out netRight, out hwLeft, out hwRight, out memLeft, out memRight);
        if (settings.ShowNetwork) {
            DrawText(drawing, "↑", netLeft, 0, half, font.Size, dim, false);
            DrawText(drawing, "↓", netLeft, half, half, font.Size, dim, false);
            DrawText(drawing, up, netRight, 0, half, font.Size, brush, true);
            DrawText(drawing, down, netRight, half, half, font.Size, brush, true);
        }
        if (settings.ShowCpuGpu) {
            // Labels end on one shared line; each number starts innerPx after its own label.
            int labelEnd = hwLeft + labelHardware, valueStart = labelEnd + innerPx;
            DrawText(drawing, "CPU", labelEnd, 0, half, font.Size, dim, true);
            DrawText(drawing, "GPU", labelEnd, half, half, font.Size, dim, true);
            DrawText(drawing, cpu, valueStart, 0, half, font.Size, LoadBrush(cpu, brush), false);
            DrawText(drawing, gpu, valueStart, half, half, font.Size, LoadBrush(gpu, brush), false);
        }
        if (settings.ShowMemory) {
            int labelEnd = memLeft + labelMemory, valueStart = labelEnd + innerPx;
            DrawText(drawing, "RAM", labelEnd, 0, half, font.Size, dim, true);
            DrawText(drawing, "VRAM", labelEnd, half, half, font.Size, dim, true);
            DrawText(drawing, ram, valueStart, 0, half, font.Size, LoadBrush(ram, brush), false);
            DrawText(drawing, vram, valueStart, half, half, font.Size, LoadBrush(vram, brush), false);
        }
    }
    static void DrawText(Media.DrawingContext drawing, string value, double x, double y, int rowHeight, float size, Media.Brush brush, bool alignRight) {
        var typeface = MeterTypeface;
        var text = new Media.FormattedText(value, CultureInfo.InvariantCulture, Wpf.FlowDirection.LeftToRight, typeface, size, brush, 1.0);
        text.TextAlignment = alignRight ? Wpf.TextAlignment.Right : Wpf.TextAlignment.Left;
        drawing.DrawText(text, new Wpf.Point(Math.Round(x), Math.Round(y + (rowHeight - text.Height) / 2)));
    }
}
static class Program {
    // Version history is in PROJECT.md. 1.0.0 = first build, 1.0.1 = taskbar-scan memory leak fix.
    public const string Version = "1.1.1";
    public static bool SelfTest;
    [STAThread] static int Main(string[] args) {
        try { Native.SetProcessDpiAwarenessContext(new IntPtr(-4)); } catch { }
        if (args.Length > 0 && args[0] == "--exit") {
            List<IntPtr> meters = new List<IntPtr>();
            Native.EnumWindows(delegate(IntPtr window, IntPtr data) { if (Native.GetProp(window, Native.MeterProperty) != IntPtr.Zero) meters.Add(window); return true; }, IntPtr.Zero);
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
            SelfTest = true;
            if (Sampler.Speed(0, 1000000, 1) != 1 || Sampler.Speed(200,100,1) != 0 || Sampler.Speed(0,100,0) != 0 || Sampler.Speed(0,2000000,2) != 1) return 2;
            Application.EnableVisualStyles();
            Rectangle testBar = new Rectangle(0,0,1000,48);
            Rectangle[] testBlocks = {new Rectangle(300,0,200,48),new Rectangle(800,0,200,48)};
            if (TaskbarSpace.Fit(testBar,7,34,46,350,testBlocks,null) != 251 || TaskbarSpace.Fit(testBar,7,34,46,950,testBlocks,600) != 751 || TaskbarSpace.Fit(testBar,7,34,46,0,new[]{testBar},null) != int.MinValue) return 5;
            int shrink = 0, settled = Meter.Settle(50, 0, ref shrink);
            for (int i = 0; i < 19; i++) settled = Meter.Settle(40, settled, ref shrink);
            if (settled != 50 || Meter.Settle(40, settled, ref shrink) != 40) return 7;
            if (ProcessUsage.PidOf("pid_1234_luid_0x00000000_0x0000E5C1_phys_0") != 1234 || ProcessUsage.PidOf("luid_0x0") != -1) return 7;
            if (GpuAdapter.Format(0, 0xE5C1) != "luid_0x00000000_0x0000E5C1") return 7;
            // Wording helpers: every hidden state has a reason short enough for the 63-character tooltip; popup titles split lead and detail.
            foreach (string state in new[] { "No empty taskbar space", "Fullscreen app", "Waiting for taskbar layout", "Taskbar hidden", "Vertical taskbar unsupported", "Taskbar unavailable" })
                if (Meter.HiddenReason(state).Length == 0 || ("TaskbarNet · " + Meter.HiddenReason(state)).Length > 63) return 14;
            if (Meter.HiddenReason("Primary taskbar overlay") != "" || Meter.CardTitle("GPU", "93%", "RTX 5080", "") != "GPU · 93%\nRTX 5080" || Meter.CardTitle("CPU", "42%") != "CPU · 42%" || Meter.CardTitle("VRAM", "—", (string)null) != "VRAM · —") return 14;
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
            using (Meter m = new Meter(null)) { m.Show(); Stopwatch wait = Stopwatch.StartNew(); while(wait.ElapsedMilliseconds < 900) { Application.DoEvents(); Thread.Sleep(10); }
                foreach(int offset in new[]{-10000,-1150,-1050,-950,0,10000}) if(!m.VerifyLayout(offset)) return 6;
                // Each visible value must be hit by the pointer at its own centre.
                for (int cell = 0; cell < 6; cell++) {
                    if (!m.CellVisible(cell)) continue;
                    Point centre = new Point(m.Left + m.CellCenterX(cell), m.Top + (cell % 2 == 0 ? m.Height / 4 : m.Height * 3 / 4));
                    if (m.HitCell(centre) != cell) return 8;
                }
                if (!m.SurfaceMatches()) return 10;
                using (Bitmap b = m.RenderBitmap()) {
                bool transparent=false, smooth=false;
                for (int y=0;y<b.Height;y++) for(int x=0;x<b.Width;x++) { int alpha=b.GetPixel(x,y).A; if(alpha==0) return 4; if(alpha==1) transparent=true; if(alpha>1 && alpha<255) smooth=true; }
                if (!transparent || !smooth) return 3;
                b.Save(args[1]);
            } m.Close(); }
            return 0;
        }
        bool first;
        using (Mutex mutex = new Mutex(true, @"Local\TaskbarNet.AliFarhat.v1", out first)) {
            if (!first) {
                if (args.Length > 0 && args[0] == "--relaunch") {
                    try { first = mutex.WaitOne(10000); } catch (AbandonedMutexException) { first = true; }
                }
                if (!first) return 0;
            }
            Application.EnableVisualStyles(); Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new Meter(args.Length >= 2 && args[0] == "--status" ? args[1] : null));
            mutex.ReleaseMutex();
        }
        return 0;
    }
}

