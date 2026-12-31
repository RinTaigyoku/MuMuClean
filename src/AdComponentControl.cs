using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace MuMuClean
{
    // Verified on supported MuMu builds: the native management channel remains
    // available with guest root switched off. No root switch or ADB restart.
    sealed class AdComponentControl
    {
        internal static readonly string[] Components = {
            "com.mumu.store/.BootReceiver",
            "com.mumu.store/com.mumu.login_handler.LoginServerReceiver",
            "com.mumu.store/fake.com.android.providers.downloads.DownloadReceiver",
            "com.mumu.store/.install.ThrowableReceiver",
            "com.mumu.store/.widget.receiver.WidgetOperateReceiver",
            "com.mumu.store/.widget.appWidgetProvider.AdBannerWidgetProvider",
            "com.mumu.store/.widget.appWidgetProvider.DailyDiscoveryWidgetProvider",
            "com.mumu.store/.track.AdTrackingReceiver",
            "com.mumu.store/.track.TrackingReceiver"
        };
        readonly string manager, index, adb, serial, backup;
        readonly bool legacy12;
        HashSet<string> available = new HashSet<string>();

        internal static string CanonicalClassName(string component)
        {
            string cls = component.Substring(component.IndexOf('/') + 1);
            return cls.StartsWith(".", StringComparison.Ordinal) ? "com.mumu.store" + cls : cls;
        }

        static HashSet<string> Declared(string dump)
        {
            var names = new HashSet<string>();
            foreach (Match match in Regex.Matches(dump, @"(?m)^\s+[0-9a-f]+ com\.mumu\.store/([A-Za-z0-9_.$]+)\s"))
            {
                string name = match.Groups[1].Value;
                if (name.StartsWith(".", StringComparison.Ordinal)) name = "com.mumu.store" + name;
                foreach (string component in Components)
                    if (CanonicalClassName(component) == name) names.Add(component);
            }
            return names;
        }

        internal static bool RulesApplied(string adb, string serial, bool requireAll)
        {
            if (NativeOnlyAndroid12(adb, serial)) return true;
            string dump = NativeCommand.Run(adb, "-s " + serial + " shell dumpsys package com.mumu.store").Output;
            if (!dump.Contains("User 0:")) return false;
            HashSet<string> declared = Declared(dump);
            if (declared.Count == 0) return false;
            Dictionary<string, int> states = ParseStates(dump);
            return requireAll ? declared.All(component => states[component] == 2) : declared.Any(component => states[component] == 2);
        }

        internal static bool StoreExists(string adb, string serial)
        {
            return NativeCommand.Run(adb, "-s " + serial + " shell pm path com.mumu.store").Output.TrimStart().StartsWith("package:", StringComparison.Ordinal);
        }
        internal static bool NativeOnlyAndroid12(string adb, string serial)
        {
            if (StoreExists(adb, serial)) return false;
            string sdk = NativeCommand.Run(adb, "-s " + serial + " shell getprop ro.build.version.sdk").Output.Trim();
            return sdk == "31" || sdk == "32";
        }

        internal AdComponentControl(string adbPath, string device, string stateDirectory)
        {
            adb = adbPath; serial = device;
            string sdk = NativeCommand.Run(adb, "-s " + serial + " shell getprop ro.build.version.sdk").Output.Trim();
            legacy12 = sdk == "31" || sdk == "32";
            manager = Path.Combine(Path.GetDirectoryName(adb), "MuMuManager.exe");
            if (!File.Exists(manager)) throw new InvalidOperationException("缺少 MuMu 官方管理工具，组件规则未修改。");
            Match port = Regex.Match(serial, @"^127\.0\.0\.1:(\d+)$");
            int number;
            if (!port.Success || !Int32.TryParse(port.Groups[1].Value, out number) || number < 16384 || (number - 16384) % 32 != 0)
                throw new InvalidOperationException("尚未确认官方实例端口，组件规则未修改。");
            index = ((number - 16384) / 32).ToString(CultureInfo.InvariantCulture);
            NativeCommand.Result info = NativeCommand.Run(manager, "info -v " + index);
            var fields = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(info.Output);
            if (info.Code != 0 || fields == null || !fields.ContainsKey("adb_port") || Convert.ToInt32(fields["adb_port"]) != number)
                throw new InvalidOperationException("管理工具与 ADB 实例不一致，组件规则未修改。");
            NativeCommand.Result identity = Shell("id");
            bool knownContext = identity.Output.Contains("nemuinit") || (legacy12 && identity.Output.Contains("context=u:r:init:s0"));
            if (identity.Code != 0 || !identity.Output.Contains("uid=0(root)") || !knownContext)
                throw new InvalidOperationException("当前 MuMu 管理通道不支持组件维护，已跳过。");
            string id = NativeCommand.Run(adb, "-s " + serial + " shell settings get secure android_id").Output.Trim();
            if (!Regex.IsMatch(id, "^[a-fA-F0-9]{8,32}$")) throw new InvalidOperationException("无法确认实例身份，未建立组件恢复点。");
            backup = Path.Combine(stateDirectory, "components-" + id + ".ini");
        }

        internal void Apply(IProgress<string> progress, bool migrateLegacy, bool allowWriteBackup = true)
        {
            if (NativeOnlyAndroid12(adb, serial))
            {
                progress.Report("当前 Android 12 由原桌面承载推广，不存在独立商店广告组件。");
                return;
            }
            Dictionary<string, int> current = ReadStates();
            if (available.Count == 0) throw new InvalidOperationException("当前商店未发现已知广告组件，未将未知版本显示为已完成。");
            if (!File.Exists(backup))
            {
                if (!allowWriteBackup) return;
                Directory.CreateDirectory(Path.GetDirectoryName(backup));
                using (var file = new FileStream(backup, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                using (var writer = new StreamWriter(file, new UTF8Encoding(false)))
                    foreach (string component in Components)
                        writer.WriteLine(component + "=" + ((migrateLegacy && index == "0" && current[component] == 2) ? 0 : current[component]));
            }
            else if (allowWriteBackup)
            {
                Dictionary<string, int> existing = ReadBackup(false);
                bool missingNew = Components.Any(c => !existing.ContainsKey(c));
                if (missingNew)
                {
                    foreach (string component in Components)
                        if (!existing.ContainsKey(component))
                            existing[component] = (migrateLegacy && index == "0" && current[component] == 2) ? 0 : current[component];
                    try { File.SetAttributes(backup, File.GetAttributes(backup) & ~FileAttributes.ReadOnly); }
                    catch { }
                    using (var file = new FileStream(backup, FileMode.Create, FileAccess.Write, FileShare.None))
                    using (var writer = new StreamWriter(file, new UTF8Encoding(false)))
                        foreach (string component in Components)
                            writer.WriteLine(component + "=" + existing[component]);
                }
            }
            ReadBackup(allowWriteBackup); // Never continue with an incomplete recovery record.
            bool changed = false;
            foreach (string component in available)
            {
                if (current[component] == 2) continue;
                SetState(component, 2);
                changed = true;
            }
            Dictionary<string, int> final = ReadStates();
            if (available.Any(component => final[component] != 2)) throw new InvalidOperationException("广告组件未全部关闭，恢复点已保留。");
            if (changed) WaitForRestrictionsFlush(available, null, progress);
            progress.Report("已通过 MuMu 官方管理通道关闭当前版本的 " + available.Count + " 个广告与开机自启弹窗组件；没有切换 root 开关或重启 ADB。");
        }

        internal bool Restore(IProgress<string> progress, bool legacy)
        {
            if (!File.Exists(backup) && !legacy && !RulesApplied(adb, serial, false)) return true;
            Dictionary<string, int> original = File.Exists(backup) ? ReadBackup(false) : Components.ToDictionary(component => component, component => 0);
            foreach (string component in Components)
                if (!original.ContainsKey(component)) original[component] = 0;
            // If an earlier run saved an already-disabled snapshot (all == 2), restore to factory default (0).
            if (original.Values.All(v => v == 2))
                original = Components.ToDictionary(component => component, component => 0);
            Dictionary<string, int> current = ReadStates();
            if (Components.Any(component => !available.Contains(component) && original[component] != 0))
                throw new InvalidOperationException("部分原始组件已被厂商移除，恢复记录已保留。");
            bool changed = false;
            var clearedFromDisabled = new HashSet<string>();
            foreach (string component in Components)
                if (available.Contains(component) && current[component] != original[component])
                {
                    SetState(component, original[component]);
                    if (original[component] != 2) clearedFromDisabled.Add(component);
                    changed = true;
                }
            current = ReadStates();
            if (Components.Any(component => available.Contains(component) && current[component] != original[component])) return false;
            if (changed) WaitForRestrictionsFlush(null, clearedFromDisabled, progress);
            if (File.Exists(backup))
            {
                try { File.SetAttributes(backup, File.GetAttributes(backup) & ~FileAttributes.ReadOnly); }
                catch { }
                File.Delete(backup);
            }
            progress.Report("已恢复广告组件原始状态，ADB 连接保持不变。");
            return true;
        }

        internal bool DismissPopupAdOverlay(IProgress<string> progress)
        {
            if (NativeOnlyAndroid12(adb, serial)) return false;
            string winDump = NativeCommand.Run(adb, "-s " + serial + " shell dumpsys window windows").Output;
            bool hasStoreOverlay = false;
            foreach (string block in Regex.Split(winDump, @"(?m)^  Window #\d+ "))
            {
                if (block.Contains("package=com.mumu.store")
                    && block.Contains("ty=APPLICATION_OVERLAY")
                    && block.Contains("mViewVisibility=0x0"))
                {
                    hasStoreOverlay = true;
                    break;
                }
            }
            if (!hasStoreOverlay) return false;
            // Never interrupt an active APK/XAPK installation service.
            string svcDump = NativeCommand.Run(adb, "-s " + serial + " shell dumpsys activity services com.mumu.store").Output;
            if (svcDump.Contains("InstallLocalApkService")) return false;
            Shell("rm -rf /data/user/0/com.mumu.store/cache/image_manager_disk_cache/* 2>/dev/null; am force-stop com.mumu.store");
            if (progress != null) progress.Report("检测到商店开屏广告悬浮窗，已清理广告缓存并关闭当前弹窗。");
            return true;
        }

        Dictionary<string, int> ReadBackup(bool requireComplete)
        {
            var states = new Dictionary<string, int>();
            foreach (string line in File.ReadAllLines(backup))
            {
                if (String.IsNullOrWhiteSpace(line)) continue;
                int equal = line.LastIndexOf('='), state;
                if (equal < 1 || !Int32.TryParse(line.Substring(equal + 1), out state) || state < 0 || state > 2) throw new InvalidOperationException("组件恢复记录不完整，已停止修改。");
                string name = line.Substring(0, equal);
                if (!Components.Contains(name) || states.ContainsKey(name)) throw new InvalidOperationException("组件恢复记录不匹配，已停止修改。");
                states.Add(name, state);
            }
            if (states.Count == 0 || (requireComplete && states.Count != Components.Length)) throw new InvalidOperationException("组件恢复记录缺少项目，已停止修改。");
            return states;
        }

        Dictionary<string, int> ReadStates()
        {
            string dump = NativeCommand.Run(adb, "-s " + serial + " shell dumpsys package com.mumu.store").Output;
            if (!dump.Contains("User 0:")) throw new InvalidOperationException("没有读到用户 0 的商店组件状态。");
            available = Declared(dump);
            return ParseStates(dump);
        }

        static Dictionary<string, int> ParseStates(string dump)
        {
            var states = Components.ToDictionary(component => component, component => 0);
            bool user = false; int section = 0;
            foreach (string line in dump.Replace("\r", "").Split('\n'))
            {
                string value = line.Trim();
                if (Regex.IsMatch(value, @"^User \d+:")) { user = value.StartsWith("User 0:", StringComparison.Ordinal); section = 0; }
                if (!user) continue;
                if (value == "disabledComponents:") { section = 2; continue; }
                if (value == "enabledComponents:") { section = 1; continue; }
                if (value.EndsWith(":", StringComparison.Ordinal)) { section = 0; continue; }
                if (section == 0) continue;
                foreach (string component in Components)
                {
                    string name = CanonicalClassName(component);
                    if (value == name || value == component) states[component] = section;
                }
            }
            return states;
        }

        // Android 15 PackageManagerService writes package-restrictions.xml with ~10s debounce.
        // Wait for persistence + sync so an immediate emulator restart never loses component state.
        void WaitForRestrictionsFlush(HashSet<string> mustContainDisabled, HashSet<string> mustNotContainDisabled, IProgress<string> progress)
        {
            if (legacy12) { Shell("sync"); return; }
            if (progress != null) progress.Report("正在同步组件状态到系统磁盘，确保立即重启模拟器也不失效…");
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < 12000)
            {
                string xml = null;
                if (mustContainDisabled != null && mustContainDisabled.Count > 0)
                {
                    xml = Shell("cat /data/system/users/0/package-restrictions.xml 2>/dev/null").Output;
                    if (mustContainDisabled.All(c => xml.Contains(CanonicalClassName(c))))
                    {
                        Shell("sync");
                        return;
                    }
                }
                else if (mustNotContainDisabled != null && mustNotContainDisabled.Count > 0)
                {
                    xml = Shell("cat /data/system/users/0/package-restrictions.xml 2>/dev/null").Output;
                    if (!String.IsNullOrEmpty(xml) && mustNotContainDisabled.All(c => !xml.Contains(CanonicalClassName(c))))
                    {
                        Shell("sync");
                        return;
                    }
                }
                System.Threading.Thread.Sleep(1000);
            }
            Shell("sync");
        }

        void SetState(string component, int state)
        {
            string verb = state == 0 ? "default-state" : (state == 1 ? "enable" : "disable");
            NativeCommand.Result result = Shell("pm " + verb + " --user 0 " + component);
            if (ReadStates()[component] == state) return;
            string reason = result.Output.Trim();
            if (reason.Length > 300) reason = reason.Substring(0, 300);
            throw new InvalidOperationException("组件未达到目标状态，恢复记录已保留：" + component + "；" + reason);
        }

        NativeCommand.Result Shell(string command)
        {
            const string marker = "MUMUCLEAN_COMPONENT_END";
            if (legacy12) command += "; echo " + marker;
            NativeCommand.Result result = NativeCommand.Run(manager, "sh -v " + index + " --cmd \"" + command + "\"");
            if (legacy12)
            {
                int end = result.Output.LastIndexOf(marker, StringComparison.Ordinal);
                if (end < 0) return new NativeCommand.Result { Code = -1, Output = "Android 12 管理通道没有返回完成标记。" };
                result.Output = result.Output.Substring(0, end).TrimEnd();
            }
            return result;
        }
    }
}
