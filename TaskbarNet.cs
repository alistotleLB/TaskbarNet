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
    public string LastVersion = "";     // the version that last ran with these settings; a change means the app was just updated (added in 1.2.0)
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
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] public static extern int GetWindowLong(IntPtr window, int index);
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
        FormBorderStyle = FormBorderStyle.None; ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual; AutoScaleMode = AutoScaleMode.None; DoubleBuffered = true;
    }
    protected override bool ShowWithoutActivation { get { return true; } }
    // Always on top comes from the window style (0x8), not from Form.TopMost: with TopMost set, WinForms activates the
    // window when it is created and gives it the keyboard each time it is shown, taking both from whoever is working.
    protected override CreateParams CreateParams { get { CreateParams c = base.CreateParams; c.ExStyle |= 0x08000000 | 0x80 | 0x8; return c; } }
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
// Asks GitHub whether a newer version has been published. This is the only time the app goes online: one small
// request for the latest release of Program.Repo, 20 seconds after start, once a day after that, and whenever
// "Check for updates" is pressed. The answer is shown in About and at the top of the right-click menu.
public static class Updates {
    public enum Phase { Never, Checking, Current, Available, Failed }
    public static volatile Phase Now = Phase.Never;
    public static string Latest = "", Notes = "", Error = "";
    public static DateTime When;
    public static event Action Changed;        // raised on whichever thread finished; listeners move to their own
    public static Func<string> Fetch = FromGitHub;   // tests and pictures put their own answer here, so they never go online
    static int busy;
    public static string Page { get { return "https://github.com/" + Program.Repo; } }
    static void Raise() { Action listeners = Changed; if (listeners != null) listeners(); }
    public static void Check() {
        if (Interlocked.CompareExchange(ref busy, 1, 0) != 0) return;
        Now = Phase.Checking; Raise();
        ThreadPool.QueueUserWorkItem(delegate {
            Phase result;
            try { result = Read(Fetch()); Error = ""; }
            catch (Exception e) { Error = Reason(e); result = Phase.Failed; }
            When = DateTime.Now;
            Interlocked.Exchange(ref busy, 0);
            Now = result; Raise();
        });
    }
    // Reads GitHub's answer for the latest release: its tag is the version, its text is what's new.
    internal static Phase Read(string json) {
        Dictionary<string, string> release = Json.Strings(json);
        string tag, notes;
        if (!release.TryGetValue("tag_name", out tag) || Parts(tag) == null) throw new FormatException("No version number in GitHub's answer.");
        Latest = tag.Trim().TrimStart('v', 'V');
        Notes = release.TryGetValue("body", out notes) ? notes : "";
        return Newer(Latest, Program.Version) ? Phase.Available : Phase.Current;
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
    // A plain sentence for what went wrong; the raw Windows text is of no use to the person reading it.
    static string Reason(Exception e) {
        System.Net.WebException web = e as System.Net.WebException;
        if (web == null) return "Couldn't check for updates. Try again later.";
        System.Net.HttpWebResponse reply = web.Response as System.Net.HttpWebResponse;
        if (reply != null && (int)reply.StatusCode == 404) return "No published version of TaskbarNet was found on GitHub.";
        if (reply != null) return "GitHub didn't answer the update check. Try again later.";
        return "Couldn't reach GitHub. Check your internet connection.";
    }
    public static string StatusText() {
        switch (Now) {
            case Phase.Checking: return "Checking for updates…";
            case Phase.Current: return "You have the latest version. Checked " + (When.Date == DateTime.Now.Date ? "today" : "on " + When.ToString("d MMM", CultureInfo.InvariantCulture)) + " at " + When.ToString("HH:mm", CultureInfo.InvariantCulture) + ".";
            case Phase.Available: return "Version " + Latest + " is available.";
            case Phase.Failed: return Error.Length > 0 ? Error : "Couldn't check for updates. Try again later.";
            default: return "TaskbarNet hasn't checked for updates yet.";
        }
    }
    static string FromGitHub() {
        System.Net.ServicePointManager.SecurityProtocol |= (System.Net.SecurityProtocolType)3072;   // TLS 1.2, which GitHub requires
        System.Net.HttpWebRequest request = (System.Net.HttpWebRequest)System.Net.WebRequest.Create("https://api.github.com/repos/" + Program.Repo + "/releases/latest");
        request.UserAgent = "TaskbarNet/" + Program.Version; request.Accept = "application/vnd.github+json";
        request.Timeout = 15000; request.ReadWriteTimeout = 15000;
        using (System.Net.WebResponse response = request.GetResponse())
        using (StreamReader reader = new StreamReader(response.GetResponseStream(), System.Text.Encoding.UTF8)) {
            char[] part = new char[8192];
            System.Text.StringBuilder all = new System.Text.StringBuilder();
            int read;
            while ((read = reader.Read(part, 0, part.Length)) > 0 && all.Length < 1000000) all.Append(part, 0, read);   // a release is a few KB; never read without end
            return all.ToString();
        }
    }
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
    // The items under one version's "## 1.2.0 (date)" heading.
    public static List<string> Items(string markdown, string version) {
        System.Text.StringBuilder section = new System.Text.StringBuilder();
        bool inside = false;
        foreach (string raw in (markdown ?? "").Replace("\r", "").Split('\n')) {
            string line = raw.Trim();
            if (line.StartsWith("## ", StringComparison.Ordinal)) { string head = line.Substring(3).Trim(); inside = head == version || head.StartsWith(version + " ", StringComparison.Ordinal); continue; }
            if (inside) section.Append(line).Append('\n');
        }
        return Bullets(section.ToString());
    }
}
// What one of the app's dialogs says: a short heading, a plain sentence or two, a quieter note, and the
// raw Windows text kept behind "Show details". The first button is the main one (Enter); the last is
// the way out (Escape).
public sealed class DialogText {
    public string Heading = "", Body = "", Note = "", Details = "";
    public string[] Buttons = { "OK" };
    public bool MainButton = true;   // false: the first button is drawn quiet (Enter still presses it), because a row above holds the main action
    public bool Hero;                // About: the icon large beside the name, in place of the small mark in the corner
    public List<DialogRow> Rows = new List<DialogRow>();   // extra lines, buttons and links between the body and the note
    public DialogText() { }
    public DialogText(string heading, string body, string details) { Heading = heading; Body = body ?? ""; Details = (details ?? "").Trim(); }
}
// One extra line in a dialog: a sentence, a button that does something without closing the dialog, or a link.
public sealed class DialogRow {
    public enum Sort { Text, Button, MainButton, Link }
    public Sort Kind;
    public string Text = "";
    public Action Run;
    public bool Busy;   // a button that cannot be pressed right now
    public static DialogRow Line(string text) { DialogRow row = new DialogRow(); row.Kind = Sort.Text; row.Text = text; return row; }
    public static DialogRow Button(string text, Action run, bool main, bool busy) { DialogRow row = new DialogRow(); row.Kind = main ? Sort.MainButton : Sort.Button; row.Text = text; row.Run = run; row.Busy = busy; return row; }
    public static DialogRow Link(string text, Action run) { DialogRow row = new DialogRow(); row.Kind = Sort.Link; row.Text = text; row.Run = run; return row; }
}
// Every message the app shows, in one place, so the words can be read, tested and photographed together.
public static class Say {
    public static DialogText SaveFailed(string details) { return new DialogText("Couldn't save your settings", "They will work until TaskbarNet closes.", details); }
    public static DialogText AdminFirst() { return new DialogText("Administrator rights needed", "Right-click the meter and choose Restart as administrator, then pick this option again.", null); }
    public static DialogText StartupFailed(bool turningOff, string details) { return new DialogText(turningOff ? "Couldn't turn off Start with Windows" : "Couldn't set TaskbarNet to start with Windows", "Try again, or restart your PC first.", details); }
    public static DialogText FolderUnprotected(string details) { return new DialogText("Start with Windows is on", "But TaskbarNet couldn't protect its own folder.", details); }
    public static DialogText StartupLocked(string details) { return new DialogText("Couldn't change Start with Windows", "It was set up with administrator rights. Restart TaskbarNet as administrator, then try again.", details); }
    // What's new in one version: at most eight short items, or the standard line when a version only has fixes.
    public static DialogText WhatsNew(string version, List<string> items) {
        return new DialogText("What's new in TaskbarNet " + version, items != null && items.Count > 0 ? string.Join("\n\n", items.Take(8).ToArray()) : "General performance and stability improvements.", null);
    }
    // About: which version this is, who made it, and whether a newer one exists. The rows change while the window is open.
    public static DialogText About(bool amdCard, List<DialogRow> rows) {
        DialogText text = new DialogText("TaskbarNet", "Version " + Program.Version + "\nCreated by " + Program.Author, null);
        text.Hero = true; text.MainButton = false; text.Buttons = new[] { "Close" }; text.Rows = rows;
        text.Note = "Speeds are in megabytes per second (1 MB = 1,000,000 bytes). TaskbarNet goes online only to ask GitHub whether a newer version exists." + (amdCard ? " Graphics memory on AMD cards is experimental." : "");
        return text;
    }
    public static List<DialogRow> AboutRows(Action check, Action get, Action news, Action page, Action folder) {
        List<DialogRow> rows = new List<DialogRow>();
        Updates.Phase phase = Updates.Now;
        rows.Add(DialogRow.Line(Updates.StatusText()));
        if (phase == Updates.Phase.Available) {
            rows.Add(DialogRow.Button("Get the update", get, true, false));
            rows.Add(DialogRow.Link(Changelog.Bullets(Updates.Notes).Count > 0 ? "See what's new in " + Updates.Latest : "See what's new on GitHub", news));
        } else {
            rows.Add(DialogRow.Button(phase == Updates.Phase.Failed ? "Try again" : "Check for updates", check, false, phase == Updates.Phase.Checking));
            rows.Add(DialogRow.Link("See what's new in " + Program.Version, news));
        }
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
            foreach (string word in paragraph.Split(' ')) {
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
// The app's own dialog, used for every message in place of a Windows message box: the hover popup's
// colours and typeface, corners rounded by Windows, the main button in the accent colour, Enter and
// Escape, and no system sound. It can be dragged by any empty part.
public sealed class AppDialog : Form {
    readonly DialogText text;
    readonly bool light, followScreen;
    float scale;
    Font bodyFont, headFont, smallFont;
    Bitmap mark;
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
    protected override bool ShowWithoutActivation { get { return Quiet; } }
    protected override CreateParams CreateParams { get { CreateParams c = base.CreateParams; if (Quiet) c.ExStyle |= 0x08000000 | 0x80; return c; } }
    int S(float v) { return (int)Math.Round(v * scale); }
    // Shows the dialog and waits for an answer: the number of the button chosen (0 = the main one).
    public static int Show(DialogText text, bool light) { return Show(text, light, null); }
    // opened: handed the dialog just before it appears, for a caller that changes its rows while it is open (About).
    public static int Show(DialogText text, bool light, Action<AppDialog> opened) {
        if (Program.SelfTest) return text.Buttons.Length - 1;   // tests never put a window on screen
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
        AccessibleRole = AccessibleRole.Dialog; AccessibleName = text.Heading; AccessibleDescription = text.Body;
        heading.Text = heading.AccessibleName = text.Heading; body.Text = body.AccessibleName = text.Body; note.Text = note.AccessibleName = text.Note;
        heading.ForeColor = body.ForeColor = Fluent.Ink(dark); note.ForeColor = Fluent.Dim(dark);
        link.Kind = DialogButton.Look.Link; link.AccessibleRole = AccessibleRole.Link; link.Cursor = Cursors.Hand;
        link.Click += delegate { ToggleDetails(); };
        details.ReadOnly = true; details.Multiline = true; details.BorderStyle = BorderStyle.None; details.WordWrap = true;
        details.Text = text.Details.Replace("\r\n", "\n").Replace("\n", "\r\n");
        details.BackColor = Fluent.Well(dark); details.ForeColor = Fluent.Ink(dark); details.AccessibleName = "Details"; details.Visible = false;
        details.HandleCreated += delegate { Fluent.DarkScrollbars(details.Handle, dark); };
        Controls.Add(heading); Controls.Add(body); Controls.Add(note); Controls.Add(link); Controls.Add(details);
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
    }
    // Replaces the extra rows while the dialog is open (About's update line and buttons) and keeps the keyboard where it was.
    internal void SetRows(List<DialogRow> next) {
        int had = rowControls.IndexOf(ActiveControl);
        foreach (Control old in rowControls) { Controls.Remove(old); old.Dispose(); }
        rowControls.Clear();
        rows = next ?? new List<DialogRow>();
        foreach (DialogRow row in rows) {
            Control control;
            if (row.Kind == DialogRow.Sort.Text) { control = new DialogLabel(); control.ForeColor = Fluent.Ink(!light); }
            else {
                DialogButton button = new DialogButton();
                button.Kind = row.Kind == DialogRow.Sort.Link ? DialogButton.Look.Link : row.Kind == DialogRow.Sort.MainButton ? DialogButton.Look.Main : DialogButton.Look.Plain;
                if (row.Kind == DialogRow.Sort.Link) { button.AccessibleRole = AccessibleRole.Link; button.Cursor = Cursors.Hand; }
                button.Enabled = !row.Busy;
                Action run = row.Run;
                button.Click += delegate { if (run != null) run(); };   // does its job; the dialog stays open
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
        if (had >= 0 && Visible && !Quiet) {
            Control back = had < rowControls.Count && rowControls[had] is DialogButton && rowControls[had].Enabled ? rowControls[had] : buttons[0];
            back.Select();
        }
    }
    void FontRows() {
        for (int i = 0; i < rowControls.Count; i++) {
            rowControls[i].Font = rows[i].Kind == DialogRow.Sort.Link ? smallFont : bodyFont;
            DialogButton button = rowControls[i] as DialogButton;
            if (button != null) button.Zoom = scale;
        }
    }
    protected override void Dispose(bool disposing) {
        if (disposing) { foreach (Font font in new[] { bodyFont, headFont, smallFont }) if (font != null) font.Dispose(); if (mark != null) mark.Dispose(); }
        base.Dispose(disposing);
    }
    // Three text sizes: 16 px heading, 14 px body and buttons, 13 px for the quiet parts (the popup's size).
    void Rebuild() {
        Font[] old = { bodyFont, headFont, smallFont };
        bodyFont = Fluent.Text(14 * scale, FontStyle.Regular); headFont = Fluent.Text(16 * scale, FontStyle.Bold); smallFont = Fluent.Text(13 * scale, FontStyle.Regular);
        heading.Font = headFont; body.Font = bodyFont; note.Font = smallFont; link.Font = smallFont; details.Font = smallFont;
        link.Zoom = scale;
        foreach (DialogButton button in buttons) { button.Font = bodyFont; button.Zoom = scale; }
        foreach (Font font in old) if (font != null) font.Dispose();
        FontRows();
        Arrange();
    }
    void Arrange() {
        int pad = S(24), width = S(400), inner = width - pad * 2, ring = DialogButton.Ring(scale);
        // About (Hero): the icon at 48 px with the name and version beside it. Every other dialog: the small mark and
        // "TaskbarNet" in the corner, then the heading across the full width.
        int left = text.Hero ? pad + S(48) + S(16) : pad, column = width - pad - left, y = text.Hero ? S(24) : S(20) + S(16) + S(16);
        heading.Bounds = new Rectangle(left, y, column, DialogLabel.HeightOf(heading.Text, headFont, column)); y = heading.Bottom;
        body.Visible = body.Text.Length > 0; note.Visible = note.Text.Length > 0;
        if (body.Text.Length > 0) { y += text.Hero ? S(4) : S(8); body.Bounds = new Rectangle(left, y, column, DialogLabel.HeightOf(body.Text, bodyFont, column)); y = body.Bottom; }
        if (text.Hero) y = Math.Max(y, S(24) + S(48));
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
        if (text.Details.Length > 0) { stack.Add(link.Bounds); if (detailsOpen) stack.Add(panel); }
        foreach (Control extra in rowControls) stack.Add(extra.Bounds);
        if (note.Text.Length > 0) stack.Add(note.Bounds);
        stack.Add(row);
        for (int i = 0; i < stack.Count; i++)
            if (!all.Contains(stack[i]) || stack[i].Height <= 0 || (i > 0 && stack[i].Top < stack[i - 1].Bottom)) return false;
        for (int i = 1; i < buttons.Count; i++) if (buttons[i].Left < buttons[i - 1].Right) return false;
        if (detailsOpen && text.Details.Length > 0 && !panel.Contains(details.Bounds)) return false;
        foreach (DialogLabel label in Controls.OfType<DialogLabel>()) {
            if (label.Text.Length == 0) continue;
            if (label.Height < DialogLabel.HeightOf(label.Text, label.Font, label.Width)) return false;
            foreach (string line in DialogLabel.Lines(label.Text, label.Font, label.Width))
                if (TextRenderer.MeasureText(line, label.Font, Size.Empty, TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix).Width > label.Width) return false;
        }
        foreach (DialogButton button in Controls.OfType<DialogButton>())
            if (button.Text.Length > 0 && TextRenderer.MeasureText(button.Text, button.Font, Size.Empty, TextFormatFlags.NoPadding | TextFormatFlags.SingleLine).Width > button.Width - ring * 2 - S(8)) return false;
        if (text.Hero && (heading.Left < S(24) + S(48) || heading.Top != S(24))) return false;
        return ClientSize.Width == S(400) && row.Bottom - ring + S(24) == ClientSize.Height;
    }
    internal void ToggleDetails() { detailsOpen = !detailsOpen; Arrange(); }
    internal void Finish(int index) { Result = index; if (Modal) DialogResult = DialogResult.OK; else if (Visible) Close(); }
    // Enter presses the button that has the keyboard, or the main one. Escape and Alt+F4 take the way out.
    internal bool HandleKey(Keys key, Control focused) {
        if (key == Keys.Tab || key == (Keys.Tab | Keys.Shift) || key == Keys.Left || key == Keys.Right || key == Keys.Up || key == Keys.Down) {
            if (!keyboardUsed) { keyboardUsed = true; Invalidate(true); }
            return false;
        }
        if (key == Keys.Escape || key == (Keys.Alt | Keys.F4)) { Finish(buttons.Count - 1); return true; }
        if ((key & Keys.Alt) == Keys.Alt) return true;   // no menu here: an Alt+letter would only make Windows ding
        if (key == Keys.Enter) {
            DialogButton button = focused as DialogButton;
            if (button != null) button.Press(); else Finish(0);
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
        Location = new Point(area.Left + (area.Width - Width) / 2, area.Top + (area.Height - Height) / 2);
    }
    protected override void OnShown(EventArgs e) { base.OnShown(e); if (!Quiet && buttons.Count > 0) buttons[0].Select(); }
    protected override void OnFormClosing(FormClosingEventArgs e) { if (Result < 0) Result = buttons.Count - 1; base.OnFormClosing(e); }
    protected override void WndProc(ref Message m) {
        if (m.Msg == 0x02E0 && followScreen) {   // WM_DPICHANGED: dragged to a screen with another scaling
            float next = (m.WParam.ToInt64() & 0xFFFF) / 96f;
            if (next > 0 && Math.Abs(next - scale) > 0.01f) { scale = next; Rebuild(); }
            // Windows says where the window should sit on the new screen: take that corner, keep our own rebuilt size.
            if (m.LParam != IntPtr.Zero) { Native.Rect suggested = (Native.Rect)Marshal.PtrToStructure(m.LParam, typeof(Native.Rect)); Location = new Point(suggested.Left, suggested.Top); }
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
        if (owner == null && !Program.SelfTest) {
            // A changed version number means the app was just updated: What's new shows once. A new install is not an update.
            announce = ShouldAnnounce(settings.LastVersion, settingsExisted);
            settings.LastVersion = Program.Version;
            Updates.Changed += delegate { try { if (IsHandleCreated) BeginInvoke(new Action(UpdatesChanged)); } catch (Exception) { } };
            nextUpdateCheck = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 20;   // first check 20 s after start, so signing in is not slowed
        }
        Text = "TaskbarNet"; FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false; StartPosition = FormStartPosition.Manual;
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
            if (announce) { announce = false; SaveSettings(); BeginInvoke(new Action(delegate { AppDialog.Show(Say.WhatsNew(Program.Version, Changelog.Items(Changelog.Text, Program.Version)), DarkText()); })); }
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
    // 0x8 = always on top, set as a window style and not through Form.TopMost (see HoverCard: TopMost takes the keyboard).
    protected override CreateParams CreateParams { get { CreateParams c = base.CreateParams; c.ExStyle |= 0x08000000 | 0x80 | 0x00080000 | 0x8; return c; } }
    bool settingsExisted;
    Settings LoadSettings() {
        Settings loaded;
        settingsExisted = File.Exists(settingsPath);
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
            if (!saveWarned) { saveWarned = true; AppDialog.Show(Say.SaveFailed(e.Message), DarkText()); }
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
                if (!isAdmin) { AppDialog.Show(Say.AdminFirst(), DarkText()); return; }
                string error = CreateElevatedTask();
                if (error != null) { AppDialog.Show(Say.StartupFailed(false, error), DarkText()); return; }
                startupTask = true; SetRunKey(false);
                string locked = SecureFolder();
                if (locked != null) AppDialog.Show(Say.FolderUnprotected(locked), DarkText());
                return;
            }
            if (startupTask) {
                if (RunSchtasks("/Delete /TN \"TaskbarNet\" /F", out output) != 0) { AppDialog.Show(Say.StartupLocked(output), DarkText()); return; }
                startupTask = false;
            }
            SetRunKey(mode == "normal");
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
        if (Updates.Now == Updates.Phase.Available) menu.Items.Add("Version " + Updates.Latest + " is available…", null, delegate { ShowAbout(); });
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

        menu.Items.Add("Copy readings", null, delegate { CopyStats(); });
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
    // About, the update check and What's new.
    AppDialog about;
    bool announce;
    long nextUpdateCheck;
    internal static bool ShouldAnnounce(string lastVersion, bool settingsExisted) { return settingsExisted && lastVersion != Program.Version; }
    void UpdatesChanged() { if (about != null && !about.IsDisposed) about.SetRows(AboutRows()); }
    List<DialogRow> AboutRows() {
        return Say.AboutRows(delegate { Updates.Check(); }, delegate { OpenPage(Updates.Page + "/releases/latest"); }, delegate { ShowNews(); }, delegate { OpenPage(Updates.Page); }, delegate { OpenFolder(); });
    }
    void ShowAbout() {
        if (about != null) return;   // already open: the tray icon's menu still works while a dialog is up
        if (Updates.Now == Updates.Phase.Never) Updates.Check();
        try { AppDialog.Show(Say.About(GpuAdapter.Main != null && GpuAdapter.Main.IsAmd, AboutRows()), DarkText(), delegate(AppDialog opened) { about = opened; }); }
        finally { about = null; }
    }
    // What's new: for a waiting update, the notes GitHub sent (or its page when there are none); otherwise this version's part of CHANGELOG.md.
    void ShowNews() {
        bool waiting = Updates.Now == Updates.Phase.Available;
        List<string> items = waiting ? Changelog.Bullets(Updates.Notes) : Changelog.Items(Changelog.Text, Program.Version);
        if (waiting && items.Count == 0) { OpenPage(Updates.Page + "/releases/latest"); return; }
        AppDialog.Show(Say.WhatsNew(waiting ? Updates.Latest : Program.Version, items), DarkText());
    }
    // Through Explorer, so the browser opens with the user's ordinary rights even when the meter runs as administrator.
    static void OpenPage(string address) {
        try { Process opened = Process.Start("explorer.exe", "\"" + address + "\""); if (opened != null) opened.Dispose(); }
        catch (Exception) { }
    }
    static string Format(double n) { return n.ToString("0.00", CultureInfo.InvariantCulture); }
    string RateText(double mb) { return rate.Error.Length > 0 ? "—" : Format(mb); }
    void UpdateMeter() {
        if (menuOpen) return;
        hardware.Refresh();
        long nowStamp = Stopwatch.GetTimestamp();
        if (nextUpdateCheck != 0 && nowStamp > nextUpdateCheck) { nextUpdateCheck = nowStamp + Stopwatch.Frequency * 86400; Updates.Check(); }   // once a day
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
        card.SetContent(title, rows ?? new List<UsageRow>(), note, cell < 2 ? (rate.Error.Length > 0 ? "" : rate.Name + " · ") + TodayText() : cell == 5 ? VramFootnote(GpuAdapter.Main, hardware.Vram) : "", px + scale, DarkText(), scale);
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
    public const string Author = "Ali Chehade Farhat";
    // The app's page on GitHub (owner/name). The update check and the links in About use it, and nothing else goes online.
    public const string Repo = "alistotleLB/TaskbarNet";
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
        // Writes the app icon (every size) as a .ico file. Build.ps1 uses it; no window.
        if (args.Length >= 2 && args[0] == "--make-icon") { try { File.WriteAllBytes(args[1], AppIcon.Ico()); return 0; } catch (Exception) { return 1; } }
        // One real update check, written to a file: what GitHub answered, as the app would show it. No window.
        if (args.Length >= 2 && args[0] == "--update-probe") {
            Updates.Check();
            Stopwatch waited = Stopwatch.StartNew();
            while (Updates.Now == Updates.Phase.Checking && waited.ElapsedMilliseconds < 40000) Thread.Sleep(50);
            File.WriteAllLines(args[1], new[] { "asked: " + Program.Repo, "state: " + Updates.Now, "shown: " + Updates.StatusText(), "latest: " + Updates.Latest, "items: " + Changelog.Bullets(Updates.Notes).Count, "took: " + waited.ElapsedMilliseconds + " ms" });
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
            foreach (DialogText said in new[] { Say.SaveFailed("x"), Say.AdminFirst(), Say.StartupFailed(false, "x"), Say.StartupFailed(true, "x"), Say.FolderUnprotected("x"), Say.StartupLocked("x"), Say.WhatsNew("1.2.0", new List<string> { "Easier to read: every label now sits right next to its own number, with clear gaps between the groups.", "Plainer menu: simpler words." }), Say.WhatsNew("1.1.1", new List<string>()) }) {
                if (said.Heading.Length == 0 || said.Heading.Length > 48 || said.Heading.EndsWith(".", StringComparison.Ordinal) || said.Body.Length == 0 || said.Buttons.Length != 1) return 16;
                using (AppDialog dialog = new AppDialog(said, false, 1f)) {
                    if (!dialog.LayoutOk()) return 16;
                    dialog.ToggleDetails();
                    Rectangle opened = dialog.panel;
                    if ((said.Details.Length > 0) != (opened.Height > 0) || !dialog.LayoutOk() || !dialog.HandleKey(Keys.Escape, null) || dialog.Result != 0) return 16;
                }
                if (AppDialog.Show(said, false) != 0) return 16;
            }
            // Updates, What's new and About (code 19): version numbers compare as numbers, GitHub's answer is read without
            // tripping over nested parts, CHANGELOG.md is inside this file, a check ends in the right state without going
            // online, and About fits and says the right thing in every state.
            if (!Updates.Newer("1.10.0", "1.9.9") || !Updates.Newer("v2.0", "1.9.9") || Updates.Newer("1.2.0", "1.2.0") || Updates.Newer("1.2", "1.2.0") || Updates.Newer("soon", "1.0.0") || Updates.Newer("1.1.9", "1.2.0")) return 19;
            string answer = "{ \"url\": \"x\", \"author\": { \"login\": \"someone\", \"tag_name\": \"v0.0.1\", \"list\": [1, {\"body\": \"no\"}] }, \"prerelease\": false, \"tag_name\": \"v9.9.9\", \"assets\": [], \"body\": \"## What's new\\r\\n- Faster: opens \\\"at once\\\".\\n- **Tidier:** less clutter.\\n\\nThanks \\u00e9\" }";
            Dictionary<string, string> release = Json.Strings(answer);
            if (release["tag_name"] != "v9.9.9" || !release["body"].Contains("opens \"at once\".") || !release["body"].EndsWith("Thanks \u00e9", StringComparison.Ordinal) || release.ContainsKey("author") || release.ContainsKey("login")) return 19;
            if (Changelog.Bullets(release["body"]).Count != 2 || Changelog.Bullets(release["body"])[1] != "Tidier: less clutter.") return 19;
            if (Changelog.Text.Length == 0 || Changelog.Items(Changelog.Text, "1.1.0").Count != 5 || Changelog.Items(Changelog.Text, Program.Version).Count == 0 || Changelog.Items("## 1.0\n- a\n## 1.0.1 (today)\n- b\n- c\n", "1.0").Count != 1) return 19;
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
                List<DialogRow> shown = Say.AboutRows(tap, tap, tap, tap, tap);
                if (shown[0].Kind != DialogRow.Sort.Text || shown[0].Text != Updates.StatusText() || shown[0].Text.Length == 0) return 19;
                if (shown.Any(r => r.Kind == DialogRow.Sort.MainButton) != (wanted == Updates.Phase.Available) || shown.Count(r => r.Kind == DialogRow.Sort.Link) != 3 || shown[1].Busy) return 19;
                foreach (bool lightTheme in new[] { false, true }) foreach (float scale in new[] { 1f, 1.5f, 2f }) {
                    using (AppDialog box = new AppDialog(Say.About(true, shown), lightTheme, scale)) {
                        if (!box.LayoutOk() || box.rowControls.Count != shown.Count) return 19;
                        // A row's button does its job and leaves the dialog open; the Close button below is quiet but still answers Enter.
                        int before = pressed;
                        ((DialogButton)box.rowControls[1]).Press();
                        if (pressed != before + 1 || box.Result != -1 || box.buttons[0].Kind != DialogButton.Look.Plain) return 19;
                        // While a check runs the button cannot be pressed, and swapping the rows keeps everything in place.
                        Updates.Phase real = Updates.Now; Updates.Now = Updates.Phase.Checking;
                        box.SetRows(Say.AboutRows(tap, tap, tap, tap, tap));
                        Updates.Now = real;
                        if (!box.LayoutOk() || box.rowControls[1].Enabled || box.rowControls[0].Text != "Checking for updates…") return 19;
                        if (scale == 1f) using (Bitmap picture = box.Snapshot()) {
                            if ((picture.GetPixel(48, 26).ToArgb() & 0xFFFFFF) == (Fluent.Back(!lightTheme).ToArgb() & 0xFFFFFF)) return 19;   // the large icon is drawn
                            if (Native.GetForegroundWindow() == box.Handle) return 18;
                        }
                        if (!box.HandleKey(Keys.Enter, null) || box.Result != 0) return 19;
                    }
                }
            }
            Stopwatch settle = Stopwatch.StartNew();
            while (raised < 6 && settle.ElapsedMilliseconds < 1000) Thread.Sleep(5);
            Updates.Changed -= counted;
            if (raised != 6) return 19;
            Updates.Now = Updates.Phase.Never;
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
            using (Meter m = new Meter(null)) { m.Show(); Stopwatch wait = Stopwatch.StartNew();
                // Code 18 again: the test meter stays on top of the taskbar but never comes to the front or takes the keyboard.
                while(wait.ElapsedMilliseconds < 900) { Application.DoEvents(); Thread.Sleep(10); if (Native.GetForegroundWindow() == m.Handle) return 18; }
                if ((Native.GetWindowLong(m.Handle, -20) & 0x8) == 0 || m.TopMost) return 18;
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

