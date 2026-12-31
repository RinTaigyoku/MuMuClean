using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Win32;

namespace MuMuClean
{
    // Standalone asInvoker executable. Uses window creation events, never a process polling loop.
    static class StartupListener
    {
        internal const string StopEvent = "Local\\MuMuClean.StartupListener.Stop";
        delegate void WindowEvent(IntPtr hook, uint evt, IntPtr window, int objectId, int child, uint thread, uint time);
        [DllImport("user32.dll")] static extern IntPtr SetWinEventHook(uint min, uint max, IntPtr module, WindowEvent callback, uint pid, uint thread, uint flags);
        [DllImport("user32.dll")] static extern bool UnhookWinEvent(IntPtr hook);
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr window, out uint pid);
        [DllImport("kernel32.dll")] static extern bool SetProcessWorkingSetSize(IntPtr process, IntPtr minSize, IntPtr maxSize);
        static readonly ConcurrentDictionary<int, int> activeWorkers = new ConcurrentDictionary<int, int>();
        static readonly ConcurrentDictionary<int, string> lastBootId = new ConcurrentDictionary<int, string>();
        static readonly CancellationTokenSource stopping = new CancellationTokenSource();
        static WindowEvent callback;
        static string adb, manager, instance, created, stateDirectory;

        [STAThread]
        static void Main()
        {
            bool first;
            using (var mutex = new Mutex(true, "Local\\MuMuClean.StartupListener", out first))
            {
                if (!first) return;
                using (RegistryKey settings = Registry.CurrentUser.OpenSubKey("Software\\MuMuClean"))
                {
                    adb = settings == null ? null : settings.GetValue("StartupAdb") as string;
                    instance = settings == null ? null : settings.GetValue("StartupInstance") as string;
                    created = settings == null ? null : settings.GetValue("StartupCreated") as string;
                    stateDirectory = settings == null ? null : settings.GetValue("StartupStateDirectory") as string;
                }
                string common = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "MuMuAdCleaner");
                if (stateDirectory == null) stateDirectory = common;
                stateDirectory = Path.GetFullPath(stateDirectory).TrimEnd('\\');
                if (!String.Equals(stateDirectory, common, StringComparison.OrdinalIgnoreCase) && !stateDirectory.StartsWith(common + "\\", StringComparison.OrdinalIgnoreCase)) return;
                if (String.IsNullOrEmpty(adb) || !File.Exists(adb) || String.IsNullOrEmpty(instance) || String.IsNullOrEmpty(created)) return;
                manager = Path.Combine(Path.GetDirectoryName(adb), "MuMuManager.exe");
                if (!File.Exists(manager)) return;
                using (var stop = new EventWaitHandle(false, EventResetMode.ManualReset, StopEvent))
                using (var context = new ApplicationContext())
                using (var dispatcher = new Control())
                {
                    IntPtr dispatcherHandle = dispatcher.Handle;
                    RegisteredWaitHandle wait = ThreadPool.RegisterWaitForSingleObject(stop, (s, expired) => {
                        stopping.Cancel();
                        try { dispatcher.BeginInvoke(new Action(context.ExitThread)); }
                        catch (InvalidOperationException) { }
                    }, null, Timeout.Infinite, true);
                    callback = OnWindowCreated;
                    IntPtr hook = SetWinEventHook(0x8000, 0x8000, IntPtr.Zero, callback, 0, 0, 2);
                    if (hook == IntPtr.Zero) { wait.Unregister(null); return; }
                    foreach (Process process in Process.GetProcessesByName("MuMuNxDevice"))
                        using (process) Check(process.Id);
                    TrimIdleMemory();
                    try { Application.Run(context); }
                    finally { stopping.Cancel(); UnhookWinEvent(hook); wait.Unregister(null); }
                }
            }
        }

        static void OnWindowCreated(IntPtr hook, uint evt, IntPtr window, int objectId, int child, uint thread, uint time)
        {
            if (window == IntPtr.Zero || objectId != 0 || child != 0 || stopping.IsCancellationRequested) return;
            uint pid;
            GetWindowThreadProcessId(window, out pid);
            Check((int)pid);
        }

        static void Check(int pid)
        {
            PruneExitedPids();
            try { using (Process process = Process.GetProcessById(pid)) if (process.ProcessName != "MuMuNxDevice") return; }
            catch { return; }
            if (!activeWorkers.TryAdd(pid, 1)) return;
            Task.Run(() => {
                try { ResumeAtStartup(pid); }
                finally
                {
                    int ignored;
                    activeWorkers.TryRemove(pid, out ignored);
                    TrimIdleMemory();
                }
            });
        }

        static void PruneExitedPids()
        {
            if (lastBootId.Count == 0) return;
            foreach (int tracked in lastBootId.Keys)
            {
                bool alive = false;
                try { using (Process p = Process.GetProcessById(tracked)) alive = !p.HasExited && p.ProcessName == "MuMuNxDevice"; }
                catch { alive = false; }
                string ignored;
                if (!alive) lastBootId.TryRemove(tracked, out ignored);
            }
        }

        static void TrimIdleMemory()
        {
            try
            {
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Optimized, false);
                using (Process self = Process.GetCurrentProcess())
                    SetProcessWorkingSetSize(self.Handle, (IntPtr)(-1), (IntPtr)(-1));
            }
            catch { }
        }

        static void ResumeAtStartup(int pid)
        {
            var deadline = Stopwatch.StartNew();
            bool matched = false;
            bool policyPreApplied = false;
            long lastConnect = -3000;
            int target;
            if (!Int32.TryParse(instance, out target)) return;
            string serial = "127.0.0.1:" + (16384 + target * 32);
            var policy = new GuestAdPolicy(manager, target);
            // If this same PID already applied rules for the current Android boot_id and they are active, exit immediately (0 idle cost).
            string prevBoot;
            if (lastBootId.TryGetValue(pid, out prevBoot))
            {
                string curBoot = Execute(manager, "sh -v " + instance + " --cmd \"cat /proc/sys/kernel/random/boot_id\"").Trim();
                if (!String.IsNullOrEmpty(curBoot) && curBoot == prevBoot && policy.Active()) return;
            }
            while (!stopping.IsCancellationRequested && deadline.ElapsedMilliseconds < 120000)
            {
                try
                {
                    using (Process process = Process.GetProcessById(pid)) if (process.HasExited) return;
                    if (!matched)
                    {
                        int match = MatchesInstance(pid);
                        if (match < 0) return;
                        matched = match > 0;
                    }
                    // Apply iptables via native MuMuManager channel as early as possible (before adbd/BootReceiver race).
                    if (matched && !policyPreApplied)
                    {
                        try
                        {
                            policy.Apply();
                            policyPreApplied = true;
                        }
                        catch { }
                    }
                    bool online = matched && Execute(adb, "-s " + serial + " get-state").Trim() == "device";
                    if (matched && !online && deadline.ElapsedMilliseconds - lastConnect >= 2000)
                    {
                        Execute(adb, "connect " + serial);
                        lastConnect = deadline.ElapsedMilliseconds;
                    }
                    if (online)
                    {
                        if (!policyPreApplied || !policy.Active()) policy.Apply();
                        // netd may still initialize its rules during boot. Recheck after Android is ready.
                        CompleteStartup(policy, serial, pid, deadline);
                        string bootId = Execute(manager, "sh -v " + instance + " --cmd \"cat /proc/sys/kernel/random/boot_id\"").Trim();
                        if (!String.IsNullOrEmpty(bootId)) lastBootId[pid] = bootId;
                        return;
                    }
                }
                catch { /* The management channel may precede mounted Android data. Retry only during startup. */ }
                stopping.Token.WaitHandle.WaitOne(policyPreApplied ? 600 : 300);
            }
        }

        static void CompleteStartup(GuestAdPolicy policy, string serial, int pid, Stopwatch deadline)
        {
            while (!stopping.IsCancellationRequested && deadline.ElapsedMilliseconds < 120000)
            {
                try { using (Process process = Process.GetProcessById(pid)) if (process.HasExited) return; }
                catch { return; }
                if (Execute(adb, "-s " + serial + " shell getprop sys.boot_completed").Trim() == "1") break;
                stopping.Token.WaitHandle.WaitOne(500);
            }
            if (stopping.IsCancellationRequested || deadline.ElapsedMilliseconds >= 120000) return;
            if (!policy.Active()) policy.Apply();
            // A legacy ROM or update can re-enable store receivers during startup.
            // Run in read-only backup mode (asInvoker may not have write access to ProgramData)
            // and isolate exceptions so popup dismissal always runs.
            AdComponentControl control = null;
            try
            {
                control = new AdComponentControl(adb, serial, stateDirectory);
                control.Apply(new QuietProgress(), false, false);
            }
            catch { }
            if (control != null)
            {
                try { control.DismissPopupAdOverlay(null); }
                catch { }
            }
        }

        sealed class QuietProgress : IProgress<string> { public void Report(string message) { } }

        static int MatchesInstance(int pid)
        {
            try
            {
                var record = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(Execute(manager, "info -v " + instance));
                if (record != null)
                {
                    object process, timestamp;
                    if (record.TryGetValue("created_timestamp", out timestamp) && Convert.ToString(timestamp, System.Globalization.CultureInfo.InvariantCulture) != created) return -1;
                    if (record.TryGetValue("pid", out process))
                    {
                        int running = Convert.ToInt32(process);
                        if (running == pid) return 1;
                        if (running > 0)
                        {
                            try { using (Process other = Process.GetProcessById(running)) if (!other.HasExited) return -1; }
                            catch (ArgumentException) { }
                        }
                    }
                }
            }
            catch { }
            return 0;
        }

        static string Execute(string file, string arguments)
        {
            NativeCommand.Result result = NativeCommand.Run(file, arguments);
            return result.Code == 0 ? result.Output : "";
        }
    }
}
