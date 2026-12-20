using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Win32;

// Adapted from Handoff (github.com/RogerSquare/handoff).
namespace ApolloTray;

static class Native
{
    [DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    [DllImport("dwmapi.dll")]
    static extern int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref Margins m);

    [StructLayout(LayoutKind.Sequential)]
    struct Margins { public int L, R, T, B; }

    const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    const int DWMWA_SYSTEMBACKDROP_TYPE = 38;

    public static bool AppsUseDarkTheme()
    {
        using var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
        return k?.GetValue("AppsUseLightTheme") is int v && v == 0;
    }

    public static bool TaskbarUsesDarkTheme()
    {
        using var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
        return k?.GetValue("SystemUsesLightTheme") is not int v || v == 0;
    }

    /// <summary>
    /// Flyout surface tint laid over the acrylic. Raw DWM acrylic lets bright wallpaper wash the
    /// surface out to mid-grey; Windows' own flyouts sit on a near-opaque tint like this one.
    /// </summary>
    public static SolidColorBrush SurfaceTint() => AppsUseDarkTheme()
        ? new SolidColorBrush(Color.FromArgb(0xF2, 0x2C, 0x2C, 0x2C))
        : new SolidColorBrush(Color.FromArgb(0xF2, 0xF3, 0xF3, 0xF3));

    /// <summary>Recessed footer strip: darker than the surface in dark mode, a touch darker in light.</summary>
    public static SolidColorBrush RecessTint() => AppsUseDarkTheme()
        ? new SolidColorBrush(Color.FromArgb(0x33, 0x00, 0x00, 0x00))
        : new SolidColorBrush(Color.FromArgb(0x0D, 0x00, 0x00, 0x00));

    const int DWMWA_BORDER_COLOR = 34;
    const int DWMWA_CAPTION_COLOR = 35;
    const int DWMWA_TEXT_COLOR = 36;

    /// <summary>
    /// The title bar in the product's own colours (Windows 11; Windows 10 keeps its own and
    /// only goes dark).
    /// </summary>
    public static void BrandTitleBar(Window w, Color back, Color text, Color border)
    {
        var hwnd = new WindowInteropHelper(w).Handle;
        if (hwnd == IntPtr.Zero) return;
        static int Ref(Color c) => c.R | (c.G << 8) | (c.B << 16);
        int dark = 1, caption = Ref(back), ink = Ref(text), edge = Ref(border);
        DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));
        DwmSetWindowAttribute(hwnd, DWMWA_CAPTION_COLOR, ref caption, sizeof(int));
        DwmSetWindowAttribute(hwnd, DWMWA_TEXT_COLOR, ref ink, sizeof(int));
        DwmSetWindowAttribute(hwnd, DWMWA_BORDER_COLOR, ref edge, sizeof(int));
    }

    /// <summary>Acrylic (transient) backdrop + rounded corners, like Windows 11 flyouts.</summary>
    public static void ApplyAcrylic(Window w)
    {
        var hwnd = new WindowInteropHelper(w).Handle;
        if (hwnd == IntPtr.Zero) return;
        var src = HwndSource.FromHwnd(hwnd);
        if (src?.CompositionTarget != null) src.CompositionTarget.BackgroundColor = Colors.Transparent;

        int dark = AppsUseDarkTheme() ? 1 : 0;
        DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));
        int round = 2;
        DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref round, sizeof(int));
        var m = new Margins { L = -1, R = -1, T = -1, B = -1 };
        DwmExtendFrameIntoClientArea(hwnd, ref m);
        int backdrop = 3; // DWMSBT_TRANSIENTWINDOW (acrylic)
        DwmSetWindowAttribute(hwnd, DWMWA_SYSTEMBACKDROP_TYPE, ref backdrop, sizeof(int));
    }

    /// <summary>Dark/light title bar to match the app theme (Fluent supplies the Mica backdrop).</summary>
    public static void ApplyMica(Window w)
    {
        var hwnd = new WindowInteropHelper(w).Handle;
        if (hwnd == IntPtr.Zero) return;
        int dark = AppsUseDarkTheme() ? 1 : 0;
        DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));
    }

    [DllImport("user32.dll")]
    public static extern bool RegisterHotKey(IntPtr hWnd, int id, uint mods, uint vk);

    [DllImport("user32.dll")]
    public static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    [DllImport("user32.dll")]
    public static extern bool SetForegroundWindow(IntPtr hWnd);

    // ---- which programs have a window up -----------------------------------------------------

    delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr data);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumWindowsProc proc, IntPtr data);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr hwnd);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);
    [DllImport("kernel32.dll")] static extern IntPtr OpenProcess(uint access, bool inherit, uint processId);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr handle);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool QueryFullProcessImageName(IntPtr process, uint flags, System.Text.StringBuilder name, ref uint size);

    /// <summary>
    /// Full path of the program that owns the window in front, or null when there is none or it
    /// cannot be read (a protected process).
    /// </summary>
    public static string? ForegroundExe()
    {
        var hwnd = GetForegroundWindow();
        if (hwnd == IntPtr.Zero) return null;
        GetWindowThreadProcessId(hwnd, out var pid);
        return pid == 0 ? null : ExeOf(pid);
    }

    /// <summary>
    /// Whether a program installed under <paramref name="folder"/> has a window on screen: visible,
    /// not minimised and at least 320 x 200, in front or not. Small helper windows do not count.
    /// </summary>
    public static bool HasWindowFrom(string folder)
    {
        var prefix = folder.TrimEnd('\\') + "\\";
        var exeOfPid = new System.Collections.Generic.Dictionary<uint, string?>();
        bool found = false;
        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd) || IsIconic(hwnd)) return true;
            if (!GetWindowRect(hwnd, out var r) || r.Right - r.Left < 320 || r.Bottom - r.Top < 200) return true;
            GetWindowThreadProcessId(hwnd, out var pid);
            if (pid == 0) return true;
            if (!exeOfPid.TryGetValue(pid, out var exe)) exeOfPid[pid] = exe = ExeOf(pid);
            if (exe == null || !exe.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return true;
            found = true;
            return false; // stop
        }, IntPtr.Zero);
        return found;
    }

    /// <summary>The same test for a known set of processes: does any of them have a window on screen.</summary>
    public static bool HasWindowOf(System.Collections.Generic.IReadOnlyCollection<uint> pids)
    {
        if (pids.Count == 0) return false;
        var wanted = new System.Collections.Generic.HashSet<uint>(pids);
        bool found = false;
        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd) || IsIconic(hwnd)) return true;
            if (!GetWindowRect(hwnd, out var r) || r.Right - r.Left < 320 || r.Bottom - r.Top < 200) return true;
            GetWindowThreadProcessId(hwnd, out var pid);
            if (!wanted.Contains(pid)) return true;
            found = true;
            return false; // stop
        }, IntPtr.Zero);
        return found;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct ProcessEntry32
    {
        public uint Size, Usage, ProcessId;
        public IntPtr DefaultHeapId;
        public uint ModuleId, Threads, ParentProcessId;
        public int PriorityBase;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string ExeFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint processId);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool Process32FirstW(IntPtr snapshot, ref ProcessEntry32 entry);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool Process32NextW(IntPtr snapshot, ref ProcessEntry32 entry);
    [DllImport("kernel32.dll")] static extern bool GetProcessTimes(IntPtr process, out long created, out long exited, out long kernel, out long user);

    // What was learned about each process at the last look, so that only new ones are opened.
    static System.Collections.Generic.Dictionary<uint, (string ExeFile, string? Path, DateTime Started)> _described = new();

    /// <summary>
    /// Every process running now, with its parent, its program's path and when it started. The
    /// path is null and the start time is the earliest possible for a process this user may not
    /// look at. Call from one thread.
    /// </summary>
    public static System.Collections.Generic.List<ProcessInfo> Processes()
    {
        var list = new System.Collections.Generic.List<ProcessInfo>();
        var described = new System.Collections.Generic.Dictionary<uint, (string ExeFile, string? Path, DateTime Started)>();
        const uint SnapProcess = 0x2;
        var snapshot = CreateToolhelp32Snapshot(SnapProcess, 0);
        if (snapshot == IntPtr.Zero || snapshot == new IntPtr(-1)) return list;
        try
        {
            var entry = new ProcessEntry32 { Size = (uint)Marshal.SizeOf<ProcessEntry32>() };
            if (!Process32FirstW(snapshot, ref entry)) return list;
            do
            {
                // The same id with the same program name as a moment ago is the same process.
                if (!_described.TryGetValue(entry.ProcessId, out var known) || known.ExeFile != entry.ExeFile)
                {
                    var (path, started) = Describe(entry.ProcessId);
                    known = (entry.ExeFile, path, started);
                }
                described[entry.ProcessId] = known;
                list.Add(new ProcessInfo(entry.ProcessId, entry.ParentProcessId, known.Path, known.Started));
            } while (Process32NextW(snapshot, ref entry));
        }
        finally { CloseHandle(snapshot); }
        _described = described;
        return list;
    }

    static (string? Path, DateTime Started) Describe(uint pid)
    {
        const uint QueryLimitedInformation = 0x1000;
        var process = pid == 0 ? IntPtr.Zero : OpenProcess(QueryLimitedInformation, false, pid);
        if (process == IntPtr.Zero) return (null, DateTime.MinValue);
        try
        {
            var name = new System.Text.StringBuilder(1024);
            uint size = (uint)name.Capacity;
            var path = QueryFullProcessImageName(process, 0, name, ref size) ? name.ToString(0, (int)size) : null;
            var started = GetProcessTimes(process, out var created, out _, out _, out _) && created > 0
                ? DateTime.FromFileTimeUtc(created) : DateTime.MinValue;
            return (path, started);
        }
        finally { CloseHandle(process); }
    }

    /// <summary>
    /// Closes the given processes: asks each window to close, waits up to <paramref name="grace"/>,
    /// then ends whatever is left. A process is only touched if it still is the one that was
    /// seen, by its start time. Returns how many had to be ended by force.
    /// </summary>
    public static int CloseProcesses(System.Collections.Generic.IReadOnlyDictionary<uint, DateTime> members, TimeSpan grace)
    {
        var open = new System.Collections.Generic.List<System.Diagnostics.Process>();
        foreach (var (pid, started) in members)
        {
            if (Describe(pid).Started != started) continue; // gone, or the id belongs to something else now
            try
            {
                var process = System.Diagnostics.Process.GetProcessById((int)pid);
                process.CloseMainWindow();
                open.Add(process);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { }
        }
        var deadline = DateTime.UtcNow + grace;
        while (DateTime.UtcNow < deadline && open.Exists(p => !Exited(p))) System.Threading.Thread.Sleep(250);
        var forced = 0;
        foreach (var process in open)
        {
            try
            {
                if (!Exited(process)) { process.Kill(); forced++; }
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            process.Dispose();
        }
        return forced;

        static bool Exited(System.Diagnostics.Process p)
        {
            try { p.Refresh(); return p.HasExited; }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { return true; }
        }
    }

    static string? ExeOf(uint pid)
    {
        const uint QueryLimitedInformation = 0x1000;
        var process = OpenProcess(QueryLimitedInformation, false, pid);
        if (process == IntPtr.Zero) return null;
        try
        {
            var name = new System.Text.StringBuilder(1024);
            uint size = (uint)name.Capacity;
            return QueryFullProcessImageName(process, 0, name, ref size) ? name.ToString(0, (int)size) : null;
        }
        finally { CloseHandle(process); }
    }

    // ---- per-monitor placement (pixels), for showing the flyout on the streamed display ------

    [StructLayout(LayoutKind.Sequential)]
    public struct Rect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct MonitorInfoEx
    {
        public int Size;
        public Rect Monitor, Work;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Device;
    }

    delegate bool MonitorEnumProc(IntPtr monitor, IntPtr hdc, IntPtr rect, IntPtr data);
    [DllImport("user32.dll")] static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonitorEnumProc proc, IntPtr data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfoEx info);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr hwnd, out Rect rect);
    [DllImport("user32.dll")] static extern uint GetDpiForWindow(IntPtr hwnd);
    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);

    const uint MONITORINFOF_PRIMARY = 1;

    /// <summary>
    /// Work area of the display with this GDI name (e.g. \\.\DISPLAY10), else the primary display's.
    /// Queried live: WPF's SystemParameters.WorkArea is cached and primary-only.
    /// </summary>
    public static Rect WorkArea(string? device)
    {
        Rect? match = null, primary = null;
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (mon, _, _, _) =>
        {
            var mi = new MonitorInfoEx { Size = Marshal.SizeOf<MonitorInfoEx>() };
            if (!GetMonitorInfo(mon, ref mi)) return true;
            if ((mi.Flags & MONITORINFOF_PRIMARY) != 0) primary = mi.Work;
            if (device != null && string.Equals(mi.Device, device, StringComparison.OrdinalIgnoreCase)) match = mi.Work;
            return true;
        }, IntPtr.Zero);
        return match ?? primary ?? new Rect { Right = 1920, Bottom = 1080 };
    }

    /// <summary>
    /// Put the window in the bottom-right corner of a work area, in pixels. Moving onto a monitor with
    /// another DPI rescales the window (per-monitor v2), so move there first, then read the real size.
    /// </summary>
    public static void PlaceBottomRight(Window w, Rect work, double marginDip)
    {
        var hwnd = new WindowInteropHelper(w).Handle;
        if (hwnd == IntPtr.Zero) return;
        const uint NOSIZE = 0x1, NOZORDER = 0x4, NOACTIVATE = 0x10;
        SetWindowPos(hwnd, IntPtr.Zero, work.Left, work.Top, 0, 0, NOSIZE | NOZORDER | NOACTIVATE);
        w.UpdateLayout();
        var marginPx = (int)Math.Round(marginDip * GetDpiForWindow(hwnd) / 96.0);
        GetWindowRect(hwnd, out var r);
        int width = r.Right - r.Left, height = r.Bottom - r.Top;
        SetWindowPos(hwnd, IntPtr.Zero, work.Right - width - marginPx, work.Bottom - height - marginPx, 0, 0, NOSIZE | NOZORDER | NOACTIVATE);
    }
}
