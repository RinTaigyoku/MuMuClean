using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading;

namespace MuMuClean
{
    // Independent opt-in switch for disabling/restoring MuMu Global's version update prompt.
    // Preserves original bytes, attributes, and SHA-256 for exact rollback; never affects user apps/games.
    sealed class UpdateControl
    {
        const string FirewallRuleName = "MuMuClean-Updater";
        readonly string root, version, executable, backup, record, operationKey;

        internal UpdateControl(string installRoot)
        {
            if (String.IsNullOrEmpty(installRoot)) throw new InvalidOperationException("未找到 MuMu 国际版安装目录。");
            root = Path.GetFullPath(installRoot).TrimEnd('\\');
            version = Cleaner.GetVersion(root);
            executable = Path.Combine(root, "nx_main", "MuMuNxUpdater.exe");
            string key = LocalRecovery.Key(root.ToLowerInvariant() + "|" + version);
            operationKey = key;
            backup = executable + ".MuMuClean-" + key + ".disabled";
            record = Path.Combine(Cleaner.CommonStateDir, "updates", key + ".json");
        }

        internal bool IsDisabled()
        {
            try
            {
                if (!File.Exists(record)) return false;
                var state = Read();
                return !File.Exists(executable) && File.Exists(backup) && LocalRecovery.FileHash(backup) == state["Hash"];
            }
            catch { return false; }
        }

        Dictionary<string, string> Read()
        {
            var state = LocalRecovery.Read(record);
            if (!state.ContainsKey("Root") || !String.Equals(state["Root"], root, StringComparison.OrdinalIgnoreCase) || state["Version"] != version)
                throw new InvalidOperationException("更新控制恢复点与当前安装版本不一致。");
            return state;
        }

        internal string Status()
        {
            if (!File.Exists(record)) return "未禁用（官方默认状态，会检测并提示 MuMu 新版本）";
            try
            {
                var state = Read();
                if (!File.Exists(executable) && File.Exists(backup) && LocalRecovery.FileHash(backup) == state["Hash"])
                    return "已禁用更新提示（原文件已校验备份，可随时恢复）";
                return "状态发生变化，已保留恢复点";
            }
            catch (Exception ex) { return ex.Message; }
        }

        internal string Disable(IProgress<string> progress)
        {
            return Locked(() => DisableCore(progress));
        }

        string DisableCore(IProgress<string> progress)
        {
            if (File.Exists(record) && !File.Exists(executable))
            {
                EnsureFirewallRule(true);
                return "MuMu 更新提示已处于禁用状态。";
            }
            if (!File.Exists(executable)) throw new InvalidOperationException("当前版本没有找到独立更新器（MuMuNxUpdater.exe），未修改其他程序。");
            EnsureIdle();
            Dictionary<string, string> state;
            if (File.Exists(record))
            {
                state = Read();
                if (LocalRecovery.FileHash(executable) != state["Hash"])
                    throw new InvalidOperationException("厂商已替换更新器，未覆盖旧版本恢复点。请先恢复或重装对应版本。");
            }
            else
            {
                if (File.Exists(backup)) throw new InvalidOperationException("备份名称已被占用，未覆盖未知文件。");
                state = new Dictionary<string, string> {
                    {"Root", root},
                    {"Version", version},
                    {"Hash", LocalRecovery.FileHash(executable)},
                    {"Attributes", ((int)File.GetAttributes(executable)).ToString(CultureInfo.InvariantCulture)},
                    {"Phase", "Prepared"}
                };
                LocalRecovery.Save(record, state);
            }
            if (File.Exists(backup))
            {
                if (LocalRecovery.FileHash(backup) != state["Hash"]) throw new InvalidOperationException("更新器备份校验失败。");
                LocalRecovery.SafeDelete(executable);
            }
            else File.Move(executable, backup);

            if (File.Exists(executable) || LocalRecovery.FileHash(backup) != state["Hash"])
                throw new InvalidOperationException("更新控制尚未完整生效，备份已保留。");

            EnsureFirewallRule(true);
            state["Phase"] = "Disabled";
            LocalRecovery.Save(record, state);
            progress.Report("已停用独立更新器 MuMuNxUpdater.exe 并添加出站拦截规则，原文件按字节保留。");
            progress.Report("用户 App 和游戏更新不受此开关影响。");
            return "MuMu 版本更新提示已禁用。若当前打开的管理器已有旧提示缓存，重开一次管理器即可消除。";
        }

        internal string Restore(IProgress<string> progress)
        {
            return Locked(() => RestoreCore(progress));
        }

        string RestoreCore(IProgress<string> progress)
        {
            EnsureFirewallRule(false);
            if (!File.Exists(record)) return "未检测到本工具的更新禁用记录，已清理关联防火墙规则。";
            var state = Read();
            EnsureIdle();
            if (File.Exists(executable) && LocalRecovery.FileHash(executable) != state["Hash"])
                throw new InvalidOperationException("检测到不同版本的更新器，未覆盖厂商新文件；旧备份仍保留。");
            if (File.Exists(backup))
            {
                if (LocalRecovery.FileHash(backup) != state["Hash"]) throw new InvalidOperationException("更新器备份校验失败，未恢复未知内容。");
                if (File.Exists(executable)) LocalRecovery.SafeDelete(backup);
                else File.Move(backup, executable);
            }
            if (!File.Exists(executable) || LocalRecovery.FileHash(executable) != state["Hash"])
                throw new InvalidOperationException("更新器未完整恢复。");
            int attributes;
            if (!Int32.TryParse(state["Attributes"], out attributes)) throw new InvalidOperationException("原始文件属性无效，恢复点已保留。");
            File.SetAttributes(executable, (FileAttributes)attributes);
            LocalRecovery.SafeDelete(record);
            progress.Report("已按原始哈希和文件属性恢复 MuMuNxUpdater.exe，并移除出站拦截规则。");
            return "MuMu 版本更新功能已完整恢复。";
        }

        void EnsureFirewallRule(bool block)
        {
            NativeCommand.Run("netsh", "advfirewall firewall delete rule name=\"" + FirewallRuleName + "\"");
            if (block)
            {
                NativeCommand.Run("netsh", "advfirewall firewall add rule name=\"" + FirewallRuleName + "\" dir=out action=block program=\"" + executable + "\" enable=yes profile=any");
            }
        }

        string Locked(Func<string> operation)
        {
            using (var mutex = new Mutex(false, "Local\\MuMuClean.Update." + operationKey))
            {
                bool held;
                try { held = mutex.WaitOne(0); }
                catch (AbandonedMutexException) { held = true; }
                if (!held) throw new InvalidOperationException("另一个更新控制操作正在执行。");
                try { return operation(); }
                finally { mutex.ReleaseMutex(); }
            }
        }

        void EnsureIdle()
        {
            foreach (Process process in Process.GetProcessesByName("MuMuNxUpdater"))
                using (process)
                {
                    try
                    {
                        if (!process.HasExited && String.Equals(process.MainModule.FileName, executable, StringComparison.OrdinalIgnoreCase))
                        {
                            process.Kill();
                            process.WaitForExit(3000);
                        }
                    }
                    catch (System.ComponentModel.Win32Exception)
                    {
                        throw new InvalidOperationException("无法停止正在运行的更新器进程，请手动退出更新窗口后重试。");
                    }
                }
        }
    }
}
