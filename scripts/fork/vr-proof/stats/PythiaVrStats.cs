// Pythia VR numbers: how the game is doing in SteamVR, for the panel the headset shows.
//
// Apple's VR streaming tells an app on the headset nothing about the stream, so what the wearer
// can be shown comes from the PC. The game's own frame rate is known to one place only, SteamVR's
// compositor, and it tells any program that asks through OpenVR. This is that program: it joins
// SteamVR as a background application (which never starts SteamVR and is not a game), asks every
// two seconds, and prints what it hears as one JSON object a line. Pythia Host's tray app runs it
// for the length of a VR session and passes the numbers on.
//
// A program of its own, not part of the tray, on purpose: it calls into SteamVR's library by the
// positions of its functions, and if a later SteamVR moved them the worst that can happen is that
// this stops, not the thing that has to put SteamVR back after a session.
//
// The positions and sizes below are those of OpenVR's public interfaces IVRSystem_026 and
// IVRCompositor_029 (openvr.h), which SteamVR goes on answering to by name whatever its version.
//
// Licensed under the MIT license.

using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

internal static class PythiaVrStats
{
    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadLibraryW(string path);

    [DllImport("openvr_api", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr VR_InitInternal2(ref int error, int applicationType, [MarshalAs(UnmanagedType.LPStr)] string startupInfo);

    [DllImport("openvr_api", CallingConvention = CallingConvention.Cdecl)]
    private static extern void VR_ShutdownInternal();

    [DllImport("openvr_api", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr VR_GetGenericInterface([MarshalAs(UnmanagedType.LPStr)] string version, ref int error);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    [return: MarshalAs(UnmanagedType.I1)]
    private delegate bool PollNextEvent(IntPtr anEvent, uint size);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void AcknowledgeQuit();

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    [return: MarshalAs(UnmanagedType.I1)]
    private delegate bool GetFrameTiming(IntPtr timing, uint framesAgo);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void GetCumulativeStats(IntPtr stats, uint size);

    // openvr.h
    private const int BackgroundApplication = 3;        // VRApplication_Background: never starts SteamVR
    private const int QuitEvent = 700;                  // VREvent_Quit
    private const int EventSize = 64;                   // sizeof(VREvent_t)
    private const int PollNextEventAt = 30, AcknowledgeQuitAt = 47;         // IVRSystem_026
    private const int GetFrameTimingAt = 10, GetCumulativeStatsAt = 13;     // IVRCompositor_029
    private const int TimingSize = 192, TimingGpuMs = 40, TimingInterval = 56;     // Compositor_FrameTiming
    private const int StatsSize = 112, StatsPid = 0, StatsPresents = 4, StatsDropped = 8, StatsReprojected = 12;   // Compositor_CumulativeStats

    private static PollNextEvent _poll;
    private static AcknowledgeQuit _acknowledge;
    private static GetFrameTiming _timing;
    private static GetCumulativeStats _stats;
    private static bool _connected;

    private static readonly object OutputLock = new object();

    private static void Tell(string json)
    {
        lock (OutputLock)
        {
            Console.Out.WriteLine(json);
            Console.Out.Flush();
        }
    }

    private static string Number(double value) => value.ToString("0.##", CultureInfo.InvariantCulture);

    private static int Main(string[] args)
    {
        string library = null;
        double every = 2;
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--openvr" && i + 1 < args.Length) library = args[++i];
            else if (args[i] == "--every" && i + 1 < args.Length) double.TryParse(args[++i], NumberStyles.Float, CultureInfo.InvariantCulture, out every);
        }
        if (library == null || !File.Exists(library))
        {
            Tell("{\"event\":\"error\",\"message\":\"--openvr <path to SteamVR's openvr_api.dll> is needed\"}");
            return 2;
        }
        every = Math.Max(0.5, Math.Min(every, 30));

        var stop = new ManualResetEventSlim(false);
        new Thread(() =>
        {
            try
            {
                string line;
                while ((line = Console.In.ReadLine()) != null)
                {
                    if (line.Trim().Equals("stop", StringComparison.OrdinalIgnoreCase)) break;
                }
            }
            catch { }
            stop.Set();
        })
        { IsBackground = true, Name = "input" }.Start();

        // Loaded by its full path, so that the right one is used whatever else is on the PC.
        if (LoadLibraryW(library) == IntPtr.Zero)
        {
            Tell("{\"event\":\"error\",\"message\":\"SteamVR's library could not be loaded\"}");
            return 3;
        }

        IntPtr timing = Marshal.AllocHGlobal(TimingSize), stats = Marshal.AllocHGlobal(StatsSize), anEvent = Marshal.AllocHGlobal(EventSize);
        uint lastPid = 0, lastPresents = 0, lastDropped = 0, lastReprojected = 0;
        var clock = Stopwatch.StartNew();
        double lastAt = 0;
        bool saidWaiting = false;

        while (!stop.IsSet)
        {
            if (!_connected)
            {
                if (Process.GetProcessesByName("vrserver").Length > 0 && Connect())
                {
                    Tell("{\"event\":\"connected\"}");
                    saidWaiting = false;
                    lastPid = 0;
                }
                else
                {
                    if (!saidWaiting) Tell("{\"event\":\"waiting\"}");
                    saidWaiting = true;
                    stop.Wait(TimeSpan.FromSeconds(3));
                    continue;
                }
            }

            // SteamVR says when it is closing, and waits for its programs to let go.
            bool quitting = Process.GetProcessesByName("vrserver").Length == 0;
            for (int i = 0; i < 64 && !quitting && _poll(anEvent, EventSize); i++)
            {
                if (Marshal.ReadInt32(anEvent, 0) == QuitEvent)
                {
                    _acknowledge();
                    quitting = true;
                }
            }
            if (quitting)
            {
                Disconnect();
                Tell("{\"event\":\"steamvr-closed\"}");
                continue;
            }

            for (int i = 0; i < StatsSize; i++) Marshal.WriteByte(stats, i, 0);
            _stats(stats, StatsSize);
            uint pid = (uint)Marshal.ReadInt32(stats, StatsPid);
            uint presents = (uint)Marshal.ReadInt32(stats, StatsPresents);
            uint dropped = (uint)Marshal.ReadInt32(stats, StatsDropped);
            uint reprojected = (uint)Marshal.ReadInt32(stats, StatsReprojected);
            double now = clock.Elapsed.TotalSeconds;

            string line = "{\"event\":\"numbers\"";
            if (pid != 0 && pid == lastPid && now > lastAt && presents >= lastPresents)
            {
                // Every picture the headset was sent, less the ones that were an old picture again
                // (moved to fit, or as it was): what is left is what the game itself drew.
                double shown = presents - lastPresents;
                double again = (dropped - lastDropped) + (double)(reprojected - lastReprojected);
                double fps = Math.Max(0, shown - again) / (now - lastAt);
                if (fps <= 400) line += ",\"fps\":" + Number(fps) + ",\"shown\":" + Number(shown / (now - lastAt)) + ",\"again\":" + Number(again / (now - lastAt));
            }
            for (int i = 0; i < TimingSize; i++) Marshal.WriteByte(timing, i, 0);
            Marshal.WriteInt32(timing, 0, TimingSize);
            if (pid != 0 && _timing(timing, 0))
            {
                float gpu = BitConverter.ToSingle(BitConverter.GetBytes(Marshal.ReadInt32(timing, TimingGpuMs)), 0);
                float interval = BitConverter.ToSingle(BitConverter.GetBytes(Marshal.ReadInt32(timing, TimingInterval)), 0);
                if (gpu >= 0 && gpu < 1000) line += ",\"frame_ms\":" + Number(gpu);
                if (interval > 0 && interval < 1000) line += ",\"interval_ms\":" + Number(interval);
            }
            line += ",\"app\":" + pid + "}";
            Tell(line);

            lastPid = pid;
            lastPresents = presents;
            lastDropped = dropped;
            lastReprojected = reprojected;
            lastAt = now;
            stop.Wait(TimeSpan.FromSeconds(every));
        }

        Disconnect();
        Tell("{\"event\":\"stopped\"}");
        return 0;
    }

    private static T At<T>(IntPtr table, int index) where T : class
    {
        IntPtr function = Marshal.ReadIntPtr(table, index * IntPtr.Size);
        return function == IntPtr.Zero ? null : (T)(object)Marshal.GetDelegateForFunctionPointer(function, typeof(T));
    }

    private static bool Connect()
    {
        int error = 0;
        VR_InitInternal2(ref error, BackgroundApplication, "");
        if (error != 0) return false;
        IntPtr system = VR_GetGenericInterface("FnTable:IVRSystem_026", ref error);
        IntPtr compositor = error == 0 ? VR_GetGenericInterface("FnTable:IVRCompositor_029", ref error) : IntPtr.Zero;
        if (error != 0 || system == IntPtr.Zero || compositor == IntPtr.Zero)
        {
            VR_ShutdownInternal();
            return false;
        }
        _poll = At<PollNextEvent>(system, PollNextEventAt);
        _acknowledge = At<AcknowledgeQuit>(system, AcknowledgeQuitAt);
        _timing = At<GetFrameTiming>(compositor, GetFrameTimingAt);
        _stats = At<GetCumulativeStats>(compositor, GetCumulativeStatsAt);
        if (_poll == null || _acknowledge == null || _timing == null || _stats == null)
        {
            VR_ShutdownInternal();
            return false;
        }
        _connected = true;
        return true;
    }

    private static void Disconnect()
    {
        if (!_connected) return;
        _connected = false;
        try { VR_ShutdownInternal(); } catch { }
    }
}
