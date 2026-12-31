using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using Microsoft.Win32;

namespace MuMuClean
{
    // Reversible background bloat & telemetry process trimming for MuMuPlayer Global.
    // NEVER alters FPS, CPU, RAM, VRAM, GPU renderer, ADB, MAA capture DLLs, or anti-cheat.
    sealed class PerformanceControl
    {
        const string RemoteServiceName = "MuMuPlayerRemoteService";
        const string FirewallPrefix = "MuMuClean-Telemetry-";

        // Strictly non-core telemetry, crash-upload, and MD5-upload helpers.
        // Core VM/renderer/ADB/installer/MAA/NeacProtect binaries are NEVER touched.
        static readonly string[] TelemetryRelativePaths = {
            @"nx_main\MuMuStatisticsReporter.exe",
            @"nx_main\crashpad_handler.exe",
            @"nx_device\15.0\shell\MuMuNxCrashReporter.exe",
            @"nx_device\15.0\shell\crashpad_handler.exe",
            @"nx_device\15.0\hypervisor\tools\my_upload_md5.exe",
            @"nx_device\12.0\shell\MuMuNxCrashReporter.exe",
            @"nx_device\12.0\shell\crashpad_handler.exe",
            @"nx_device\12.0\hypervisor\tools\my_upload_md5.exe"
        };

        readonly string root, version, key, record;

        internal sealed class TrimStatus
        {
            public bool Applied;
            public bool Partial;
            public bool RemoteServiceDisabled;
            public bool RemoteServiceRunning;
            public int RemoteDaemonsRunning;
            public int TelemetryDisabledCount;
            public int TelemetryTotalFound;
            public bool HasLegacyFpsBackup;
            public string Summary;
        }

        internal PerformanceControl(string installRoot)
        {
            if (String.IsNullOrEmpty(installRoot)) throw new InvalidOperationException("未找到 MuMu 国际版安装目录。");
            root = Path.GetFullPath(installRoot).TrimEnd('\\');
            version = Cleaner.GetVersion(root);
            key = LocalRecovery.Key(root.ToLowerInvariant() + "|" + version);
            record = Path.Combine(Cleaner.CommonStateDir, "perf", key + ".json");
        }

        internal TrimStatus Inspect()
        {
            int? startVal = ReadServiceStartMode();
            bool svcExists = startVal.HasValue;
            bool svcDisabled = startVal.HasValue && startVal.Value == 4;
            int runningRemote = CountProcesses("MuMuPlayerRemoteService") + CountProcesses("MuMuPlayerRemoteBackend") + CountProcesses("MuMuPlayerRemoteHealthd");
            bool svcRunning = CountProcesses("MuMuPlayerRemoteService") > 0;

            int found = 0, disabled = 0;
            foreach (string rel in TelemetryRelativePaths)
            {
                string full = Path.Combine(root, rel);
                string bak = BackupPath(full);
                if (File.Exists(full) || File.Exists(bak)) found++;
                if (!File.Exists(full) && File.Exists(bak)) disabled++;
            }

            bool hasRecord = File.Exists(record);
            bool applied = hasRecord && (!svcExists || (svcDisabled && runningRemote == 0)) && (found == 0 || disabled == found);
            bool partial = !applied && (hasRecord || svcDisabled || disabled > 0);
            bool legacyFps = File.Exists(Path.Combine(Cleaner.CommonStateDir, "fps-main.ini"));

            string summary;
            if (applied)
                summary = "已精简后台冗余项（远程控制服务已停用，" + disabled + "/" + found + " 个遥测/崩溃上报组件已隔离；帧率设置未动）";
            else if (partial)
                summary = "后台精简仅部分生效（远程进程运行中：" + runningRemote + "，遥测已隔离：" + disabled + "/" + found + "）";
            else
                summary = "未精简（检测到远程控制后台进程 " + runningRemote + " 个，可隔离上报组件 " + found + " 个）";

            return new TrimStatus {
                Applied = applied,
                Partial = partial,
                RemoteServiceDisabled = svcDisabled,
                RemoteServiceRunning = svcRunning,
                RemoteDaemonsRunning = runningRemote,
                TelemetryDisabledCount = disabled,
                TelemetryTotalFound = found,
                HasLegacyFpsBackup = legacyFps,
                Summary = summary
            };
        }

        internal string Apply(IProgress<string> progress)
        {
            return Locked(() => ApplyCore(progress));
        }

        string ApplyCore(IProgress<string> progress)
        {
            Dictionary<string, string> state = File.Exists(record)
                ? LocalRecovery.Read(record)
                : new Dictionary<string, string> {
                    {"Root", root},
                    {"Version", version},
                    {"AppliedAt", DateTime.Now.ToString("o")}
                };

            // 1. Stop & disable MuMuPlayerRemoteService (stops RemoteService + RemoteBackend + RemoteHealthd)
            int? startMode = ReadServiceStartMode();
            if (startMode.HasValue)
            {
                if (!state.ContainsKey("RemoteServiceStart"))
                    state["RemoteServiceStart"] = startMode.Value.ToString(CultureInfo.InvariantCulture);
                LocalRecovery.Save(record, state);

                if (startMode.Value != 4)
                {
                    NativeCommand.Result cfg = NativeCommand.Run("sc", "config " + RemoteServiceName + " start= disabled");
                    if (cfg.Code != 0) throw new InvalidOperationException("停用远程控制服务失败：" + cfg.Output.Trim());
                }
                NativeCommand.Run("sc", "stop " + RemoteServiceName);
                WaitProcessesExit(new[] { "MuMuPlayerRemoteService", "MuMuPlayerRemoteBackend", "MuMuPlayerRemoteHealthd" }, 5000);
                // Clean up orphaned remote helpers if the service left them behind
                TerminateIfUnderRoot("MuMuPlayerRemoteBackend");
                TerminateIfUnderRoot("MuMuPlayerRemoteHealthd");
                progress.Report("已停止并禁用 MuMu 远程控制后台服务（RemoteService / RemoteBackend / RemoteHealthd），不影响模拟器和 MAA。");
            }
            else
            {
                progress.Report("未发现 MuMuPlayerRemoteService 服务，已跳过。");
            }

            // 2. Disable telemetry & crash uploaders reversibly (with SHA-256 backup + firewall block)
            int disabledCount = 0;
            int busyFirewallOnly = 0;
            for (int i = 0; i < TelemetryRelativePaths.Length; i++)
            {
                string rel = TelemetryRelativePaths[i];
                string full = Path.Combine(root, rel);
                string bak = BackupPath(full);
                string hashKey = "Hash_" + i;
                string attrKey = "Attr_" + i;
                string relKey = "Rel_" + i;

                if (!File.Exists(full) && !File.Exists(bak)) continue;

                AddFirewallBlock(i, full);

                if (!File.Exists(full) && File.Exists(bak))
                {
                    disabledCount++;
                    continue;
                }

                string hash = LocalRecovery.FileHash(full);
                if (!state.ContainsKey(hashKey) || !File.Exists(bak))
                {
                    state[relKey] = rel;
                    state[hashKey] = hash;
                    state[attrKey] = ((int)File.GetAttributes(full)).ToString(CultureInfo.InvariantCulture);
                    LocalRecovery.Save(record, state);
                }

                TerminateIfExactPath(full);
                try
                {
                    if (File.Exists(bak))
                    {
                        if (LocalRecovery.FileHash(bak) == state[hashKey]) LocalRecovery.SafeDelete(full);
                    }
                    else
                    {
                        File.Move(full, bak);
                    }
                    if (!File.Exists(full) && File.Exists(bak))
                    {
                        disabledCount++;
                        progress.Report("已隔离后台上报组件：" + rel);
                    }
                }
                catch (IOException)
                {
                    busyFirewallOnly++;
                    progress.Report("组件正在被占用，已通过防火墙阻断联网（关闭模拟器后再点一次可彻底禁用）：" + rel);
                }
                catch (UnauthorizedAccessException)
                {
                    busyFirewallOnly++;
                    progress.Report("组件暂被锁定，已通过防火墙阻断联网：" + rel);
                }
            }

            state["Phase"] = "Applied";
            LocalRecovery.Save(record, state);
            progress.Report("未修改任何 FPS 帧率上限、CPU、内存、显存或渲染器配置。");

            return busyFirewallOnly == 0
                ? "后台冗余服务与遥测上报已精简完成（共隔离 " + disabledCount + " 个组件，零降帧）。"
                : "后台精简已生效（" + disabledCount + " 个已禁用，" + busyFirewallOnly + " 个因正在占用已先阻断联网）。";
        }

        internal string Restore(IProgress<string> progress)
        {
            return Locked(() => RestoreCore(progress));
        }

        string RestoreCore(IProgress<string> progress)
        {
            for (int i = 0; i < TelemetryRelativePaths.Length; i++)
                NativeCommand.Run("netsh", "advfirewall firewall delete rule name=\"" + FirewallPrefix + i + "\"");

            if (!File.Exists(record))
            {
                return "没有找到后台精简恢复点；已清理可能残留的遥测防火墙规则。";
            }

            Dictionary<string, string> state = LocalRecovery.Read(record);
            bool allOk = true;

            // 1. Restore MuMuPlayerRemoteService start mode
            string savedStart;
            int origStart;
            if (state.TryGetValue("RemoteServiceStart", out savedStart) && Int32.TryParse(savedStart, out origStart))
            {
                string scStart = origStart == 2 ? "auto" : (origStart == 4 ? "disabled" : "demand");
                NativeCommand.Result cfg = NativeCommand.Run("sc", "config " + RemoteServiceName + " start= " + scStart);
                if (cfg.Code == 0)
                    progress.Report("已恢复 MuMuPlayerRemoteService 服务原始启动类型（" + scStart + "）。");
                else
                {
                    allOk = false;
                    progress.Report("恢复远程控制服务启动类型失败：" + cfg.Output.Trim());
                }
            }

            // 2. Restore telemetry & crash uploader binaries with exact SHA-256 verification
            int restoredCount = 0;
            for (int i = 0; i < TelemetryRelativePaths.Length; i++)
            {
                string relKey = "Rel_" + i, hashKey = "Hash_" + i, attrKey = "Attr_" + i;
                if (!state.ContainsKey(relKey) || !state.ContainsKey(hashKey)) continue;

                string rel = state[relKey];
                string full = Path.Combine(root, rel);
                string bak = BackupPath(full);
                string expectedHash = state[hashKey];

                if (File.Exists(full) && LocalRecovery.FileHash(full) != expectedHash)
                {
                    progress.Report("检测到厂商已更新该文件，保留新版不覆盖：" + rel);
                    continue;
                }
                if (File.Exists(bak))
                {
                    if (LocalRecovery.FileHash(bak) != expectedHash)
                    {
                        allOk = false;
                        progress.Report("备份校验不匹配，跳过恢复：" + rel);
                        continue;
                    }
                    if (File.Exists(full)) LocalRecovery.SafeDelete(bak);
                    else File.Move(bak, full);
                }
                if (File.Exists(full) && LocalRecovery.FileHash(full) == expectedHash)
                {
                    int attrs;
                    if (state.ContainsKey(attrKey) && Int32.TryParse(state[attrKey], out attrs))
                        File.SetAttributes(full, (FileAttributes)attrs);
                    restoredCount++;
                }
                else
                {
                    allOk = false;
                    progress.Report("未能完整恢复文件：" + rel);
                }
            }

            if (allOk)
            {
                LocalRecovery.SafeDelete(record);
                progress.Report("已完整恢复 " + restoredCount + " 个后台组件与远程服务原始状态。");
                return "后台服务与组件已完整恢复到精简前状态。";
            }
            return "部分文件恢复未完成，恢复点已保留，请关闭模拟器后重试。";
        }

        internal string RestoreLegacyFpsIfPresent()
        {
            string backup = Path.Combine(Cleaner.CommonStateDir, "fps-main.ini");
            if (!File.Exists(backup)) return "没有旧版帧率限制记录，当前帧率保持原样。";
            string manager = Path.Combine(root, "nx_main", "MuMuManager.exe");
            if (!File.Exists(manager)) throw new InvalidOperationException("找不到 MuMuManager.exe。");
            int target;
            if (!Int32.TryParse(File.ReadAllText(backup).Trim(), out target) || target < 1 || target > 480)
                throw new InvalidOperationException("旧帧率备份格式无效。");
            NativeCommand.Result set = NativeCommand.Run(manager, "setting -v 0 --key max_frame_rate --value " + target);
            if (set.Code != 0) throw new InvalidOperationException("恢复帧率失败：" + set.Output);
            LocalRecovery.SafeDelete(backup);
            return "已将旧版记录的帧率恢复为 " + target + " FPS。";
        }

        string BackupPath(string fullPath)
        {
            return fullPath + ".MuMuClean-" + key + ".disabled";
        }

        static void AddFirewallBlock(int index, string exePath)
        {
            string name = FirewallPrefix + index;
            NativeCommand.Run("netsh", "advfirewall firewall delete rule name=\"" + name + "\"");
            NativeCommand.Run("netsh", "advfirewall firewall add rule name=\"" + name + "\" dir=out action=block program=\"" + exePath + "\" enable=yes profile=any");
        }

        static int? ReadServiceStartMode()
        {
            try
            {
                object val = Registry.GetValue(@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Services\" + RemoteServiceName, "Start", null);
                if (val == null) return null;
                return Convert.ToInt32(val, CultureInfo.InvariantCulture);
            }
            catch { return null; }
        }

        static int CountProcesses(string name)
        {
            try { return Process.GetProcessesByName(name).Length; }
            catch { return 0; }
        }

        static void WaitProcessesExit(string[] names, int timeoutMs)
        {
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < timeoutMs)
            {
                if (names.All(n => CountProcesses(n) == 0)) return;
                Thread.Sleep(200);
            }
        }

        void TerminateIfUnderRoot(string processName)
        {
            foreach (Process p in Process.GetProcessesByName(processName))
            {
                using (p)
                {
                    try
                    {
                        if (!p.HasExited && p.MainModule.FileName.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase))
                        {
                            p.Kill();
                            p.WaitForExit(2000);
                        }
                    }
                    catch { }
                }
            }
        }

        static void TerminateIfExactPath(string fullPath)
        {
            string procName = Path.GetFileNameWithoutExtension(fullPath);
            foreach (Process p in Process.GetProcessesByName(procName))
            {
                using (p)
                {
                    try
                    {
                        if (!p.HasExited && String.Equals(p.MainModule.FileName, fullPath, StringComparison.OrdinalIgnoreCase))
                        {
                            p.Kill();
                            p.WaitForExit(2000);
                        }
                    }
                    catch { }
                }
            }
        }

        string Locked(Func<string> operation)
        {
            using (var mutex = new Mutex(false, "Local\\MuMuClean.Perf." + key))
            {
                bool held;
                try { held = mutex.WaitOne(0); }
                catch (AbandonedMutexException) { held = true; }
                if (!held) throw new InvalidOperationException("另一个后台精简操作正在执行。");
                try { return operation(); }
                finally { mutex.ReleaseMutex(); }
            }
        }
    }
}
