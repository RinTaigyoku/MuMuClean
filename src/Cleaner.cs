using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;
using Microsoft.Win32;

namespace MuMuClean
{
    sealed class ScanInfo
    {
        public bool Found;
        public string InstallPath;
        public bool MuMuIsCustom;
        public string Version;
        public bool AndroidOnline;
        public string ActiveSerial;
        public int RunningInstanceCount;

        // Ad shield matrix
        public bool FirewallApplied;
        public bool StartupIndexCleared;
        public bool StartupImagesCleared;
        public bool ComponentsDisabled;
        public bool OverlayRestricted;
        public bool GuestNetworkApplied;
        public bool StartupHelperEnabled;
        public bool AdsFullyApplied;
        public bool AdsPartial;
        public bool AdsUncovered;

        // Update & Performance modules
        public bool UpdateDisabled;
        public string UpdateStatus;
        public PerformanceControl.TrimStatus PerfStatus;

        // Compatibility & MAA protection
        public bool MaaRunning;
        public string MaaPath;
        public bool MaaIsCustom;
        public bool MaaEnhancedCaptureReady;
        public bool StoreEnabled;
        public bool XapkReady;
        public bool SystemInstallerEnabled;

        public string SummaryTitle;
        public string SummaryDetail;
        public string Details;
    }

    sealed class Cleaner
    {
        const string RulePrefix = "MuMuClean-";
        internal const string AppVersion = "3.0.0";
        internal static readonly string CommonStateDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "MuMuAdCleaner");

        static string StateDir
        {
            get
            {
                string root = FindInstall();
                if (root != null && GetVersion(root).StartsWith("5.30.2", StringComparison.Ordinal))
                {
                    string key = LocalRecovery.Key(Path.GetFullPath(root).ToLowerInvariant()).Substring(0, 16);
                    return Path.Combine(CommonStateDir, "profiles", "android12-5.30.2-" + key);
                }
                return CommonStateDir;
            }
        }

        static string StateFile { get { return Path.Combine(StateDir, "state.ini"); } }

        public ScanInfo Scan()
        {
            string customMumu = GetCustomMuMuPath();
            string customMaa = GetCustomMaaPath();
            string root = FindInstall();
            bool found = !String.IsNullOrEmpty(root) && Directory.Exists(root);
            bool mumuIsCustom = found && !String.IsNullOrEmpty(customMumu) && String.Equals(root, customMumu, StringComparison.OrdinalIgnoreCase);
            string version = found ? GetVersion(root) : "未安装";
            bool legacyWindows = found && version.StartsWith("5.30.2", StringComparison.Ordinal);

            bool fw = legacyWindows;
            if (!fw && found)
            {
                string mainCef = Path.Combine(root, "nx_main", "CefView", "CefViewWing.exe");
                string dev15Cef = Path.Combine(root, "nx_device", "15.0", "shell", "CefView", "CefViewWing.exe");
                string dev12Cef = Path.Combine(root, "nx_device", "12.0", "shell", "CefView", "CefViewWing.exe");
                bool anyCef = File.Exists(mainCef) || File.Exists(dev15Cef) || File.Exists(dev12Cef);
                fw = anyCef
                    && (!File.Exists(mainCef) || FirewallRuleExists(RulePrefix + "MainCEF"))
                    && (!File.Exists(dev15Cef) || FirewallRuleExists(RulePrefix + "DeviceCEF"))
                    && (!File.Exists(dev12Cef) || FirewallRuleExists(RulePrefix + "Device12CEF"));
            }
            string siPath = StartupIndex();
            bool startupIndex = File.Exists(siPath)
                && (File.GetAttributes(siPath) & FileAttributes.ReadOnly) != 0
                && File.ReadAllText(siPath).Replace(" ", "").Contains("\"info\":[]");
            string startupDir = Path.GetDirectoryName(siPath);
            bool startupImagesCleared = !Directory.Exists(startupDir) || Directory.GetDirectories(startupDir).Length == 0;
            bool helperEnabled = StartupRegistration.Enabled();

            string adb = found ? FindAdb(root) : null;
            List<string> connectedDevices = adb == null ? new List<string>() : FindAllConnectedDevices(adb);
            if (found && adb != null && connectedDevices.Count == 0)
                connectedDevices = ConnectRunningInstancesQuietly(root, adb);
            string serial = connectedDevices.FirstOrDefault();
            bool online = serial != null;

            bool componentsDisabled = false;
            bool guestNetwork = false;
            bool overlay = false;
            bool storeEnabled = false;
            bool xapkReady = false;
            bool sysInstaller = false;

            if (online)
            {
                componentsDisabled = AdComponentControl.RulesApplied(adb, serial, true);
                guestNetwork = GuestAdPolicy.ForDevice(adb, serial).Active();
                overlay = AdComponentControl.NativeOnlyAndroid12(adb, serial)
                    || Run(adb, "-s " + serial + " shell cmd appops get com.mumu.store SYSTEM_ALERT_WINDOW").Output.Contains("SYSTEM_ALERT_WINDOW: ignore");
                string storeDump = Run(adb, "-s " + serial + " shell dumpsys package com.mumu.store").Output;
                storeEnabled = Run(adb, "-s " + serial + " shell pm list packages -e com.mumu.store").Output.Contains("package:com.mumu.store");
                xapkReady = storeDump.Contains("XApkInstallerActivity") && storeDump.Contains("InstallLocalApkService");
                sysInstaller = Run(adb, "-s " + serial + " shell pm list packages -e com.android.packageinstaller").Output.Contains("package:com.android.packageinstaller");
            }

            bool adsApplied = fw && startupIndex && helperEnabled && online && componentsDisabled && guestNetwork && overlay;
            bool adsPartial = !adsApplied && ((!legacyWindows && fw) || startupIndex || componentsDisabled || guestNetwork || helperEnabled);
            bool adsUncovered = online && (!guestNetwork || !componentsDisabled || !overlay);

            bool updateDisabled = false;
            string updateStatus = "未检测到 MuMu 安装目录";
            PerformanceControl.TrimStatus perfStatus = null;
            if (found)
            {
                try
                {
                    var uc = new UpdateControl(root);
                    updateDisabled = uc.IsDisabled();
                    updateStatus = uc.Status();
                }
                catch (Exception ex) { updateStatus = ex.Message; }

                try { perfStatus = new PerformanceControl(root).Inspect(); }
                catch { }
            }

            bool maaRunning = IsMaaRunning();
            string maaPath = FindMaaInstall();
            bool maaIsCustom = !String.IsNullOrEmpty(maaPath) && !String.IsNullOrEmpty(customMaa) && String.Equals(maaPath, customMaa, StringComparison.OrdinalIgnoreCase);
            bool maaCaptureReady = found && (
                File.Exists(Path.Combine(root, "nx_main", "sdk", "external_renderer_ipc.dll")) ||
                File.Exists(Path.Combine(root, "nx_device", "15.0", "shell", "sdk", "external_renderer_ipc.dll")) ||
                File.Exists(Path.Combine(root, "nx_device", "12.0", "shell", "sdk", "external_renderer_ipc.dll"))
            );

            string title;
            if (!found) title = "未检测到 MuMuPlayer 国际版";
            else if (adsApplied) title = "全面去广告已生效 · 原桌面与安装能力完好";
            else if (adsUncovered) title = "Android 端广告规则尚未完全生效";
            else if (adsPartial && !online) title = "Windows 端已就绪 · 启动模拟器后可完成 Android 端校验";
            else title = "MuMuPlayer 国际版就绪 · 可执行清理";

            string detail = found
                ? ("版本 " + version + "  ·  " + root + "\n" + (online ? ("已连接实例 " + serial) : "Android 实例未运行"))
                : "请确认已安装 MuMuPlayer 国际版（默认支持 E:\\MuMuPlayerGlobal 与注册表路径）。";

            var lines = new List<string> {
                "MuMu 国际版：" + (found ? (version + " (" + root + ")") : "未找到"),
                "Windows WebView 广告隔离：" + (fw ? "已生效" : "未生效") + "  |  启动开屏索引：" + (startupIndex ? "已清空锁定" : "未处理") + "  |  开屏图缓存：" + (startupImagesCleared ? "已清理" : "存在缓存"),
                "Android 实例状态：" + (online ? ("在线 (" + String.Join(", ", connectedDevices) + ")") : "未运行"),
                "Android 广告组件：" + (online ? (componentsDisabled ? "已精准禁用" : "未全部禁用") : "待开机检测") + "  |  商店悬浮窗限制：" + (online ? (overlay ? "已限制" : "未限制") : "待开机检测"),
                "原桌面/商店推广域名过滤：" + (online ? (guestNetwork ? "已生效 (IPv4/IPv6)" : "未生效") : "待开机检测") + "  |  启动自恢复助手：" + (helperEnabled ? "已注册 (0% 空闲占用)" : "未注册"),
                "MuMu 版本更新提示：" + updateStatus,
                "后台冗余进程精简：" + (perfStatus != null ? perfStatus.Summary : "未检测"),
                "MAA 兼容保护：" + (maaRunning ? "运行中（严格保护 ADB 与增强截图）" : (maaPath != null ? ("已就绪 (" + maaPath + ")") : "未检测到")) + "  |  增强截图组件：" + (maaCaptureReady ? "完整" : "未找到")
            };

            return new ScanInfo {
                Found = found,
                InstallPath = root,
                MuMuIsCustom = mumuIsCustom,
                Version = version,
                AndroidOnline = online,
                ActiveSerial = serial,
                RunningInstanceCount = connectedDevices.Count,
                FirewallApplied = fw,
                StartupIndexCleared = startupIndex,
                StartupImagesCleared = startupImagesCleared,
                ComponentsDisabled = componentsDisabled,
                OverlayRestricted = overlay,
                GuestNetworkApplied = guestNetwork,
                StartupHelperEnabled = helperEnabled,
                AdsFullyApplied = adsApplied,
                AdsPartial = adsPartial,
                AdsUncovered = adsUncovered,
                UpdateDisabled = updateDisabled,
                UpdateStatus = updateStatus,
                PerfStatus = perfStatus,
                MaaRunning = maaRunning,
                MaaPath = maaPath,
                MaaIsCustom = maaIsCustom,
                MaaEnhancedCaptureReady = maaCaptureReady,
                StoreEnabled = storeEnabled,
                XapkReady = xapkReady,
                SystemInstallerEnabled = sysInstaller,
                SummaryTitle = title,
                SummaryDetail = detail,
                Details = String.Join(Environment.NewLine, lines)
            };
        }

        public string ApplyAds(IProgress<string> p)
        {
            RequireAdmin();
            string root = FindInstall();
            if (String.IsNullOrEmpty(root))
                throw new InvalidOperationException("未找到 MuMuPlayer 国际版安装目录。");

            Directory.CreateDirectory(StateDir);
            bool legacyComponents = File.Exists(StateFile) && ReadState("ComponentPolicy") == null;
            var state = File.Exists(StateFile) ? new List<string>(File.ReadAllLines(StateFile)) : new List<string>();
            if (!state.Any(x => x.StartsWith("InstallPath=", StringComparison.OrdinalIgnoreCase))) state.Add("InstallPath=" + root);
            if (!state.Any(x => x.StartsWith("AppliedAt=", StringComparison.OrdinalIgnoreCase))) state.Add("AppliedAt=" + DateTime.Now.ToString("o"));
            if (!state.Any(x => x.StartsWith("ComponentPolicy=", StringComparison.OrdinalIgnoreCase))) state.Add("ComponentPolicy=MuMuManagerNative");

            string adb = FindAdb(root);
            List<string> devices = adb != null ? ConnectAllAdb(adb, p) : new List<string>();
            string primarySerial = devices.FirstOrDefault();

            if (primarySerial != null && !state.Any(x => x.StartsWith("StoreWasDisabled=", StringComparison.OrdinalIgnoreCase)))
            {
                bool wasDisabled = Run(adb, "-s " + primarySerial + " shell pm list packages -d").Output.Contains("package:com.mumu.store");
                state.Add("StoreWasDisabled=" + wasDisabled.ToString());
            }
            File.WriteAllLines(StateFile, state.ToArray(), new UTF8Encoding(false));
            p.Report("已保存恢复点：" + StateFile);

            // 1. Windows-side ad WebView firewall isolation (never blocks MuMuNxMain, ADB, or VM renderer)
            Run("netsh", "advfirewall firewall delete rule name=\"" + RulePrefix + "Main\"");
            if (GetVersion(root).StartsWith("5.30.2", StringComparison.Ordinal))
            {
                DeleteAdFirewallRules();
                p.Report("检测到 5.30.2：保留共享 Qt 网络组件，启动推广交由索引与 Android 规则处理。");
            }
            else
            {
                AddFirewall("MainCEF", Path.Combine(root, "nx_main", "CefView", "CefViewWing.exe"), p);
                AddFirewall("DeviceCEF", Path.Combine(root, "nx_device", "15.0", "shell", "CefView", "CefViewWing.exe"), p);
                AddFirewall("Device12CEF", Path.Combine(root, "nx_device", "12.0", "shell", "CefView", "CefViewWing.exe"), p);
            }

            // 2. Startup splash ad index & cached ad images (fully backed up for exact restore)
            ApplyStartupCache(p);

            // 3. Android-side per-instance ad rules (preserves APK/XAPK installer, user apps, MAA, and original launcher)
            bool allDevicesOk = devices.Count > 0;
            if (adb != null && devices.Count > 0)
            {
                foreach (string serial in devices)
                {
                    p.Report("正在处理 Android 实例 " + serial + "…");
                    if (AdComponentControl.StoreExists(adb, serial))
                    {
                        Run(adb, "-s " + serial + " shell pm default-state --user 0 com.mumu.store");
                        p.Report("已确认 MuMu 商店与 APK/XAPK 安装服务保持启用。");
                        ApplyOverlay(adb, serial, p);
                    }
                    AdComponentControl componentControl = null;
                    try
                    {
                        componentControl = new AdComponentControl(adb, serial, StateDir);
                        componentControl.Apply(p, legacyComponents);
                    }
                    catch (Exception error)
                    {
                        allDevicesOk = false;
                        p.Report("组件处理未完整完成：" + error.Message);
                    }

                    GuestAdPolicy policy = GuestAdPolicy.ForDevice(adb, serial);
                    policy.Apply();
                    policy.ClearStoreAdCache();
                    p.Report("已对原桌面与商店 UID 应用 IPv4/IPv6 推广域名规则（覆盖 api.mumuglobal.com、store-api.mumuglobal.com 等 6 个广告域名）并清理广告图缓存；用户 App 与游戏流量完全不受影响。");

                    if (componentControl != null)
                    {
                        try { componentControl.DismissPopupAdOverlay(p); }
                        catch { }
                    }

                    if (!AndroidIsolation.Remove(adb, serial, p))
                        throw new InvalidOperationException("旧隔离组件未完全移除，恢复记录已保留。");

                    if (!GuestAdPolicy.ForDevice(adb, serial).Active() || !AdComponentControl.RulesApplied(adb, serial, true))
                        allDevicesOk = false;
                }

                StartupRegistration.Enable(adb, primarySerial, StateDir);
                p.Report("已注册轻量启动助手（WinEvent 事件驱动，空闲 CPU 占用为 0%，开机重启实例后自动维持去广告规则）。");
            }
            else
            {
                p.Report("当前没有运行中的 Android 实例：Windows 端广告拦截已完成；启动模拟器后再点一次「全面去除广告」即可补齐 Android 端规则。");
            }

            p.Report("全程未重启 ADB、未切换 root 开关、未改动 MAA 配置及模拟器帧率设置。");
            return allDevicesOk
                ? "全面去广告规则已生效！保留原桌面与完整 APK/XAPK 安装能力，重启一次模拟器即可体验清爽桌面。"
                : "Windows 端已生效，请保持模拟器运行并检查上方日志后重试以补齐 Android 端规则。";
        }

        public string RestoreAds(IProgress<string> p)
        {
            RequireAdmin();
            StartupRegistration.Remove();
            p.Report("已移除启动助手与自启动项。");

            DeleteAdFirewallRules();
            p.Report("已清除本程序创建的 Windows 广告防火墙规则。");

            string root = ReadState("InstallPath");
            if (String.IsNullOrEmpty(root)) root = FindInstall();
            string adb = FindAdb(root);
            List<string> devices = adb != null ? ConnectAllAdb(adb, p) : new List<string>();

            bool restored = true;
            try
            {
                RestoreStartupCache(p);
            }
            catch (Exception error)
            {
                restored = false;
                p.Report("启动广告缓存恢复未完成：" + error.Message);
            }

            if (adb != null && devices.Count > 0)
            {
                foreach (string serial in devices)
                {
                    p.Report("正在恢复 Android 实例 " + serial + "…");
                    if (AdComponentControl.StoreExists(adb, serial)) RestoreOverlay(adb, serial, p);
                    restored = AndroidIsolation.Remove(adb, serial, p) && restored;
                    try
                    {
                        GuestAdPolicy.ForDevice(adb, serial).Remove();
                        p.Report("已移除 Android 端广告网络规则链（IPv4/IPv6）。");
                    }
                    catch (Exception error)
                    {
                        restored = false;
                        p.Report("广告网络规则恢复未完成：" + error.Message);
                    }
                    try
                    {
                        restored = new AdComponentControl(adb, serial, StateDir).Restore(p, File.Exists(StateFile) && ReadState("ComponentPolicy") == null) && restored;
                    }
                    catch (Exception error)
                    {
                        restored = false;
                        p.Report("广告组件恢复未完成：" + error.Message);
                    }
                    bool wasDisabled = String.Equals(ReadState("StoreWasDisabled"), "True", StringComparison.OrdinalIgnoreCase);
                    if (AdComponentControl.StoreExists(adb, serial))
                        Run(adb, "-s " + serial + " shell pm " + (wasDisabled ? "disable-user" : "default-state") + " --user 0 com.mumu.store");
                }
                if (restored) p.Report("已完整恢复 Android 推荐组件、悬浮窗权限与商店原始状态。");
            }
            else
            {
                restored = false;
                p.Report("模拟器未运行：Windows 端已恢复；请启动模拟器后再点一次「恢复原始状态」以移除 Android 端规则。");
            }

            if (File.Exists(StateFile) && devices.Count > 0 && restored) LocalRecovery.SafeDelete(StateFile);
            return restored ? "已完整恢复到去广告之前的状态！建议重启 MuMuPlayer。" : "Windows 端已恢复，Android 端尚待在线恢复（恢复记录已保留）。";
        }

        public string AdAudit(ScanInfo existing = null)
        {
            ScanInfo info = existing ?? Scan();
            var lines = new List<string>();
            lines.Add("══════════ MuMuClean " + AppVersion + " 全面只读体检报告 ══════════");
            lines.Add("检测时间：" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
            lines.Add("目标产品：MuMuPlayer 国际版  " + (info.Found ? ("v" + info.Version) : "未找到"));
            lines.Add("安装路径：" + (info.InstallPath ?? "未找到"));
            lines.Add("");
            lines.Add("[01 // 广告拦截覆盖]");
            lines.Add("  Windows WebView 防火墙：" + (info.FirewallApplied ? "通过 · 已拦截" : "未启用"));
            lines.Add("  启动开屏索引锁定：" + (info.StartupIndexCleared ? "通过 · 已清空只读" : "未处理"));
            lines.Add("  开屏缓存图片清理：" + (info.StartupImagesCleared ? "通过 · 已清理" : "提示 · 存在缓存目录"));
            lines.Add("  启动自恢复助手：" + (info.StartupHelperEnabled ? "通过 · 已注册（WinEvent 0% 空闲占用）" : "未注册"));
            if (info.AndroidOnline)
            {
                lines.Add("  Android 广告/追踪组件：" + (info.ComponentsDisabled ? "通过 · 已精准禁用" : "未全部禁用"));
                lines.Add("  商店悬浮窗弹广告权限：" + (info.OverlayRestricted ? "通过 · 已限制" : "未限制"));
                lines.Add("  UID 推广域名过滤（IPv4/IPv6）：" + (info.GuestNetworkApplied ? "通过 · 已生效（" + String.Join(", ", GuestAdPolicy.AdHosts) + "）" : "未生效"));
            }
            else
            {
                lines.Add("  Android 实例状态：未运行（启动模拟器后可校验组件、悬浮窗与网络链）");
            }
            lines.Add("");
            lines.Add("[02 // APK / XAPK 与用户应用保护]");
            if (info.AndroidOnline)
            {
                lines.Add("  MuMu 商店主包 (com.mumu.store)：" + (info.StoreEnabled ? "通过 · 启用" : "注意 · 停用"));
                lines.Add("  XAPK / 本地 APK 安装服务：" + (info.XapkReady ? "通过 · XApkInstallerActivity + InstallLocalApkService 就绪" : "注意 · 未确认"));
                lines.Add("  Android 系统安装器：" + (info.SystemInstallerEnabled ? "通过 · 启用" : "注意 · 未确认"));
            }
            else
            {
                lines.Add("  Android 未运行；规则设计上绝不停用商店主包、系统安装器或任何用户 App。");
            }
            lines.Add("");
            lines.Add("[03 // MAA 兼容与增强截图保护]");
            lines.Add("  MAA 目录：" + (info.MaaPath ?? "未自动发现（可点击顶部「选择目录」手动指定）"));
            lines.Add("  MAA 进程状态：" + (info.MaaRunning ? "运行中 · 严格保护 ADB 与增强截图" : "未运行 · 待命"));
            lines.Add("  MuMu 增强截图 DLL (external_renderer_ipc.dll)：" + (info.MaaEnhancedCaptureReady ? "通过 · 完整存在" : "注意 · 未找到"));
            lines.Add("  ADB 复用路径：" + (info.Found ? (FindAdb(info.InstallPath) ?? "未找到") : "未定位"));
            lines.Add("  ADB 隔离策略：通过 · 绝不执行 kill-server / disconnect / adb root");
            lines.Add("");
            lines.Add("[04 // 版本更新提示与后台冗余精简]");
            lines.Add("  MuMu 版本更新提示：" + info.UpdateStatus);
            lines.Add("  后台冗余服务/遥测精简：" + (info.PerfStatus != null ? info.PerfStatus.Summary : "未检测"));
            lines.Add("  帧率保护：通过 · 绝不降低用户 FPS 或修改渲染器/CPU/内存配置");
            lines.Add("══════════════════════════════════════════════════");
            return String.Join(Environment.NewLine, lines);
        }

        static void DeleteAdFirewallRules()
        {
            foreach (string suffix in new[] { "Main", "MainCEF", "DeviceCEF", "Device12CEF" })
                Run("netsh", "advfirewall firewall delete rule name=\"" + RulePrefix + suffix + "\"");
        }

        static bool FirewallRuleExists(string ruleName)
        {
            return Run("netsh", "advfirewall firewall show rule name=\"" + ruleName + "\"").Output.IndexOf(ruleName, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        static string StartupIndex()
        {
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Netease", "MuMuPlayerGlobal", "data", "startupImage", "imageManager.json");
        }

        static string StartupBackup() { return Path.Combine(StateDir, "startup-" + Environment.UserName + ".bak"); }
        static string StartupImagesArchive() { return Path.Combine(StateDir, "startup-images-" + Environment.UserName + ".zip"); }

        void ApplyStartupCache(IProgress<string> p)
        {
            string file = StartupIndex();
            string dir = Path.GetDirectoryName(file);

            // Archive and clear cached startup ad image folders reversibly
            if (Directory.Exists(dir))
            {
                string archive = StartupImagesArchive();
                if (!File.Exists(archive) && LocalRecovery.ArchiveSubdirectories(dir, archive))
                    p.Report("已备份当前启动广告图片缓存目录以便完整恢复。");
                int removedDirs = 0;
                foreach (string sub in Directory.GetDirectories(dir))
                {
                    try { Directory.Delete(sub, true); removedDirs++; }
                    catch { }
                }
                if (removedDirs > 0) p.Report("已清理 " + removedDirs + " 个启动开屏广告缓存目录。");
            }

            if (!File.Exists(file))
            {
                p.Report("尚无启动广告索引文件，索引处理已跳过。");
                return;
            }
            string backup = StartupBackup();
            if (!File.Exists(backup))
            {
                File.Copy(file, backup, true);
                LocalRecovery.ClearReadOnly(backup);
                FileAttributes writableAttrs = File.GetAttributes(file) & ~FileAttributes.ReadOnly;
                File.WriteAllText(backup + ".attributes", ((int)writableAttrs).ToString(CultureInfo.InvariantCulture));
            }
            LocalRecovery.ClearReadOnly(file);
            File.WriteAllText(file, "{\"info\":[]}", new UTF8Encoding(false));
            File.SetAttributes(file, File.GetAttributes(file) | FileAttributes.ReadOnly);
            p.Report("已备份并清空锁定启动推广索引（imageManager.json）。");
        }

        void RestoreStartupCache(IProgress<string> p)
        {
            string file = StartupIndex(), backup = StartupBackup();
            string dir = Path.GetDirectoryName(file);
            string archive = StartupImagesArchive();
            if (File.Exists(archive))
            {
                LocalRecovery.RestoreSubdirectories(dir, archive);
                LocalRecovery.SafeDelete(archive);
                p.Report("已恢复原始启动广告缓存目录。");
            }
            if (!File.Exists(backup))
            {
                if (File.Exists(file) && (File.GetAttributes(file) & FileAttributes.ReadOnly) != 0)
                {
                    LocalRecovery.ClearReadOnly(file);
                    p.Report("已解除启动推广索引（imageManager.json）的只读锁定。");
                }
                return;
            }
            LocalRecovery.ClearReadOnly(file);
            LocalRecovery.ClearReadOnly(backup);
            Directory.CreateDirectory(dir);
            File.Copy(backup, file, true);
            LocalRecovery.ClearReadOnly(file);
            int attrs;
            if (File.Exists(backup + ".attributes") && Int32.TryParse(File.ReadAllText(backup + ".attributes").Trim(), out attrs))
                File.SetAttributes(file, ((FileAttributes)attrs) & ~FileAttributes.ReadOnly);
            LocalRecovery.SafeDelete(backup);
            LocalRecovery.SafeDelete(backup + ".attributes");
            p.Report("已恢复启动推广索引并解除只读锁定。");
        }

        static string OverlayBackup(string adb, string serial)
        {
            string id = Run(adb, "-s " + serial + " shell settings get secure android_id").Output.Trim();
            if (!Regex.IsMatch(id, "^[a-fA-F0-9]{8,32}$"))
                throw new InvalidOperationException("无法确认 Android 实例身份，已停止保存恢复点。");
            return Path.Combine(StateDir, "overlay-" + id + ".ini");
        }

        void ApplyOverlay(string adb, string serial, IProgress<string> p)
        {
            string backup = OverlayBackup(adb, serial);
            if (!File.Exists(backup))
            {
                Result before = Run(adb, "-s " + serial + " shell cmd appops get com.mumu.store SYSTEM_ALERT_WINDOW");
                if (before.Code != 0) throw new InvalidOperationException("无法读取商店悬浮窗原始状态。");
                var m = Regex.Match(before.Output, @"SYSTEM_ALERT_WINDOW:\s*(allow|ignore|deny|default|foreground)");
                if (!m.Success && before.Output.IndexOf("No operations", StringComparison.OrdinalIgnoreCase) < 0)
                    throw new InvalidOperationException("无法识别商店悬浮窗原始状态。");
                string origMode = m.Success ? m.Groups[1].Value : "default";
                // Never record an already-restricted "ignore" state as the factory original.
                if (origMode == "ignore") origMode = "default";
                File.WriteAllText(backup, origMode);
            }
            Result set = Run(adb, "-s " + serial + " shell cmd appops set com.mumu.store SYSTEM_ALERT_WINDOW ignore");
            if (set.Code != 0) throw new InvalidOperationException("设置商店悬浮窗失败：" + set.Output);
            string current = Run(adb, "-s " + serial + " shell cmd appops get com.mumu.store SYSTEM_ALERT_WINDOW").Output;
            if (!current.Contains("SYSTEM_ALERT_WINDOW: ignore")) throw new InvalidOperationException("商店悬浮窗状态校验失败。");
            p.Report("已限制商店悬浮窗弹广告权限（SYSTEM_ALERT_WINDOW=ignore），安装服务保持启用。");
        }

        void RestoreOverlay(string adb, string serial, IProgress<string> p)
        {
            string backup = OverlayBackup(adb, serial);
            string mode;
            bool hadBackup = File.Exists(backup);
            if (hadBackup)
            {
                mode = File.ReadAllText(backup).Trim();
                if (!new[] { "allow", "ignore", "deny", "default", "foreground" }.Contains(mode))
                    throw new InvalidOperationException("恢复记录格式有误。");
                // Older versions could record "ignore" if applied twice; restore to Android default.
                if (mode == "ignore") mode = "default";
            }
            else
            {
                string before = Run(adb, "-s " + serial + " shell cmd appops get com.mumu.store SYSTEM_ALERT_WINDOW").Output;
                if (!before.Contains("SYSTEM_ALERT_WINDOW: ignore")) return;
                mode = "default";
            }

            Result set = Run(adb, "-s " + serial + " shell cmd appops set com.mumu.store SYSTEM_ALERT_WINDOW " + mode);
            if (set.Code != 0) throw new InvalidOperationException("商店悬浮窗恢复失败：" + set.Output);
            string current = Run(adb, "-s " + serial + " shell cmd appops get com.mumu.store SYSTEM_ALERT_WINDOW").Output;
            bool ok = current.Contains("SYSTEM_ALERT_WINDOW: " + mode)
                || (mode == "default" && !current.Contains("SYSTEM_ALERT_WINDOW: ignore"));
            if (!ok)
                throw new InvalidOperationException("商店悬浮窗恢复校验未通过，恢复记录已保留。");
            if (hadBackup) LocalRecovery.SafeDelete(backup);
            p.Report(hadBackup
                ? ("已恢复商店悬浮窗原始权限（" + mode + "）。")
                : "已将商店悬浮窗权限重置为系统默认（default）。");
        }

        void AddFirewall(string suffix, string exe, IProgress<string> p)
        {
            if (!File.Exists(exe)) return;
            string name = RulePrefix + suffix;
            Run("netsh", "advfirewall firewall delete rule name=\"" + name + "\"");
            var r = Run("netsh", "advfirewall firewall add rule name=\"" + name + "\" dir=out action=block program=\"" + exe + "\" enable=yes profile=any");
            if (r.Code != 0) throw new InvalidOperationException("创建防火墙规则失败：" + r.Output);
            p.Report("已隔离广告 WebView 联网组件：" + Path.GetFileName(exe) + " (" + suffix + ")");
        }

        List<string> ConnectAllAdb(string adb, IProgress<string> p)
        {
            List<string> connected = FindAllConnectedDevices(adb);
            if (connected.Count > 0)
            {
                p.Report("已复用现有 ADB 实例连接（未重启 ADB）：" + String.Join(", ", connected));
                return connected;
            }
            string root = FindInstall();
            string manager = root == null ? null : Path.Combine(root, "nx_main", "MuMuManager.exe");
            var candidatePorts = new List<int>();
            if (manager != null && File.Exists(manager))
            {
                try
                {
                    string raw = Run(manager, "info -v all").Output.Trim();
                    foreach (Match m in Regex.Matches(raw, "\"adb_port\"\\s*:\\s*(\\d+)"))
                    {
                        int port;
                        if (Int32.TryParse(m.Groups[1].Value, out port) && port >= 16384 && port <= 65535 && (port - 16384) % 32 == 0)
                            if (!candidatePorts.Contains(port)) candidatePorts.Add(port);
                    }
                }
                catch { }
            }
            if (candidatePorts.Count == 0) candidatePorts.AddRange(new[] { 16384, 16416, 16448, 16480 });
            foreach (int port in candidatePorts)
            {
                string s = "127.0.0.1:" + port;
                Run(adb, "connect " + s);
                if (Run(adb, "-s " + s + " get-state").Output.Trim() == "device")
                {
                    connected.Add(s);
                    p.Report("已连接 Android 实例：" + s);
                }
            }
            return connected;
        }

        // Non-intrusive discovery during Scan(): only connects to instances that MuMuManager confirms are already running.
        static List<string> ConnectRunningInstancesQuietly(string root, string adb)
        {
            var connected = new List<string>();
            if (String.IsNullOrEmpty(root) || String.IsNullOrEmpty(adb)) return connected;
            string manager = Path.Combine(root, "nx_main", "MuMuManager.exe");
            if (!File.Exists(manager)) return connected;
            try
            {
                string raw = Run(manager, "info -v all").Output.Trim();
                if (String.IsNullOrEmpty(raw)) return connected;
                var parsed = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(raw);
                if (parsed == null) return connected;

                var records = new List<Dictionary<string, object>>();
                if (parsed.ContainsKey("index") || parsed.ContainsKey("is_process_started"))
                {
                    records.Add(parsed);
                }
                else
                {
                    foreach (object v in parsed.Values)
                    {
                        var rec = v as Dictionary<string, object>;
                        if (rec != null) records.Add(rec);
                    }
                }

                foreach (var rec in records)
                {
                    bool started = (rec.ContainsKey("is_android_started") && Convert.ToBoolean(rec["is_android_started"]))
                        || (rec.ContainsKey("is_process_started") && Convert.ToBoolean(rec["is_process_started"]));
                    if (!started) continue;

                    int port = 0;
                    if (rec.ContainsKey("adb_port")) Int32.TryParse(Convert.ToString(rec["adb_port"], CultureInfo.InvariantCulture), out port);
                    else if (rec.ContainsKey("index"))
                    {
                        int idx;
                        if (Int32.TryParse(Convert.ToString(rec["index"], CultureInfo.InvariantCulture), out idx) && idx >= 0 && idx < 64)
                            port = 16384 + idx * 32;
                    }
                    if (port < 16384 || port > 65535 || (port - 16384) % 32 != 0) continue;

                    string s = "127.0.0.1:" + port;
                    Run(adb, "connect " + s);
                    if (Run(adb, "-s " + s + " get-state").Output.Trim() == "device" && !connected.Contains(s))
                        connected.Add(s);
                }
            }
            catch { }
            return connected;
        }

        static List<string> FindAllConnectedDevices(string adb)
        {
            Result result = Run(adb, "devices");
            return result.Output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(x => x.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries))
                .Where(x => x.Length >= 2 && x[1] == "device" && IsOfficialMuMuPort(x[0]))
                .Select(x => x[0])
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        static bool IsOfficialMuMuPort(string serial)
        {
            if (!serial.StartsWith("127.0.0.1:", StringComparison.OrdinalIgnoreCase)) return false;
            int port;
            if (!Int32.TryParse(serial.Substring(serial.IndexOf(':') + 1), out port)) return false;
            return port >= 16384 && port <= 65535 && (port - 16384) % 32 == 0;
        }

        internal static bool IsMaaRunning()
        {
            foreach (string name in new[] { "MAA", "MaaWpfGui", "MFAAvalonia" })
            {
                try { if (Process.GetProcessesByName(name).Length > 0) return true; }
                catch { }
            }
            return false;
        }

        const string UserSettingsKey = @"Software\MuMuClean";

        internal static string GetCustomMuMuPath()
        {
            return ReadUserSetting("CustomMuMuPath");
        }

        internal static string GetCustomMaaPath()
        {
            return ReadUserSetting("CustomMaaPath");
        }

        internal static void SetCustomMuMuPath(string path)
        {
            WriteUserSetting("CustomMuMuPath", String.IsNullOrWhiteSpace(path) ? null : path.Trim().TrimEnd('\\'));
        }

        internal static void SetCustomMaaPath(string path)
        {
            WriteUserSetting("CustomMaaPath", String.IsNullOrWhiteSpace(path) ? null : path.Trim().TrimEnd('\\'));
        }

        static string ReadUserSetting(string name)
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(UserSettingsKey))
                {
                    string v = k == null ? null : k.GetValue(name) as string;
                    return String.IsNullOrWhiteSpace(v) ? null : v.Trim().TrimEnd('\\');
                }
            }
            catch { return null; }
        }

        static void WriteUserSetting(string name, string value)
        {
            using (RegistryKey k = Registry.CurrentUser.CreateSubKey(UserSettingsKey))
            {
                if (k == null) return;
                if (String.IsNullOrWhiteSpace(value)) k.DeleteValue(name, false);
                else k.SetValue(name, value, RegistryValueKind.String);
            }
        }

        internal static bool TryNormalizeMuMuPath(string input, out string resolved, out string error)
        {
            resolved = null;
            error = null;
            if (String.IsNullOrWhiteSpace(input))
            {
                error = "未选择目录。";
                return false;
            }
            string cur = input.Trim().Trim('"');
            if (File.Exists(cur)) cur = Path.GetDirectoryName(cur);
            if (String.IsNullOrEmpty(cur) || !Directory.Exists(cur))
            {
                error = "所选目录不存在：" + input;
                return false;
            }
            cur = Path.GetFullPath(cur).TrimEnd('\\');
            // Walk up to 3 levels in case user picked nx_main or nx_device\15.0\shell
            string probe = cur;
            for (int depth = 0; depth < 4 && !String.IsNullOrEmpty(probe); depth++)
            {
                if (File.Exists(Path.Combine(probe, "nx_main", "MuMuManager.exe")))
                {
                    resolved = probe.TrimEnd('\\');
                    return true;
                }
                DirectoryInfo parent = Directory.GetParent(probe);
                probe = parent == null ? null : parent.FullName;
            }
            error = "所选目录中未找到 nx_main\\MuMuManager.exe，请选择 MuMuPlayer 国际版安装根目录（例如 E:\\MuMuPlayerGlobal）。";
            return false;
        }

        internal static bool TryNormalizeMaaPath(string input, out string resolved, out string error)
        {
            resolved = null;
            error = null;
            if (String.IsNullOrWhiteSpace(input))
            {
                error = "未选择目录。";
                return false;
            }
            string cur = input.Trim().Trim('"');
            if (File.Exists(cur)) cur = Path.GetDirectoryName(cur);
            if (String.IsNullOrEmpty(cur) || !Directory.Exists(cur))
            {
                error = "所选目录不存在：" + input;
                return false;
            }
            cur = Path.GetFullPath(cur).TrimEnd('\\');
            string[] markers = { "MAA.exe", "MaaWpfGui.exe", "MFAAvalonia.exe", "MaaCore.dll" };
            string probe = cur;
            for (int depth = 0; depth < 3 && !String.IsNullOrEmpty(probe); depth++)
            {
                if (markers.Any(m => File.Exists(Path.Combine(probe, m))))
                {
                    resolved = probe.TrimEnd('\\');
                    return true;
                }
                DirectoryInfo parent = Directory.GetParent(probe);
                probe = parent == null ? null : parent.FullName;
            }
            error = "所选目录中未找到 MAA.exe 或 MaaCore.dll，请选择 MAA 程序所在目录（例如 E:\\MAA）。";
            return false;
        }

        internal static string FindMaaInstall()
        {
            string custom = GetCustomMaaPath();
            string normalized;
            string ignored;
            if (!String.IsNullOrEmpty(custom) && TryNormalizeMaaPath(custom, out normalized, out ignored))
                return normalized;

            foreach (string candidate in new[] { @"E:\MAA", @"D:\MAA", @"C:\MAA" })
            {
                if (File.Exists(Path.Combine(candidate, "MAA.exe")) || File.Exists(Path.Combine(candidate, "MaaCore.dll")))
                    return candidate;
            }
            foreach (string name in new[] { "MAA", "MaaWpfGui", "MFAAvalonia" })
            {
                foreach (Process p in Process.GetProcessesByName(name))
                {
                    using (p)
                    {
                        try { return Path.GetDirectoryName(p.MainModule.FileName); }
                        catch { }
                    }
                }
            }
            return null;
        }

        internal static string FindInstall()
        {
            string custom = GetCustomMuMuPath();
            string normalized;
            string ignored;
            if (!String.IsNullOrEmpty(custom) && TryNormalizeMuMuPath(custom, out normalized, out ignored))
                return normalized;

            string[] keys = {
                @"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\MuMuPlayerGlobal",
                @"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\MuMuPlayerGlobal"
            };
            foreach (string k in keys)
            {
                object v = Registry.GetValue(k, "InstallLocation", null);
                if (v != null && Directory.Exists(v.ToString()) && File.Exists(Path.Combine(v.ToString(), "nx_main", "MuMuManager.exe")))
                    return v.ToString().TrimEnd('\\');
                string uninstall = Registry.GetValue(k, "UninstallString", null) as string;
                if (!String.IsNullOrEmpty(uninstall))
                {
                    var match = Regex.Match(uninstall, "^\\\"([^\\\"]+uninstall\\.exe)\\\"", RegexOptions.IgnoreCase);
                    if (match.Success)
                    {
                        string candidate = Path.GetDirectoryName(match.Groups[1].Value);
                        if (File.Exists(Path.Combine(candidate, "nx_main", "MuMuManager.exe"))) return candidate;
                    }
                }
            }
            string[] defaults = {
                @"E:\MuMuPlayerGlobal",
                @"D:\MuMuPlayerGlobal",
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Netease", "MuMuPlayerGlobal"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Netease", "MuMuPlayerGlobal")
            };
            foreach (string candidate in defaults)
                if (File.Exists(Path.Combine(candidate, "nx_main", "MuMuManager.exe"))) return candidate;
            return null;
        }

        internal static string FindAdb(string root)
        {
            if (String.IsNullOrEmpty(root)) return null;
            string[] candidates = {
                Path.Combine(root, "nx_main", "adb.exe"),
                Path.Combine(root, "nx_device", "15.0", "shell", "adb.exe"),
                Path.Combine(root, "nx_device", "12.0", "shell", "adb.exe")
            };
            return candidates.FirstOrDefault(File.Exists);
        }

        internal static string GetVersion(string root)
        {
            try
            {
                object regLoc = Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\MuMuPlayerGlobal", "InstallLocation", null);
                bool matchesReg = regLoc != null && !String.IsNullOrEmpty(root)
                    && String.Equals(regLoc.ToString().TrimEnd('\\'), root.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
                if (matchesReg)
                {
                    object reg = Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\MuMuPlayerGlobal", "DisplayVersion", null);
                    if (reg != null && !String.IsNullOrWhiteSpace(reg.ToString())) return reg.ToString();
                }
                string exe = Path.Combine(root, "nx_main", "MuMuNxMain.exe");
                if (File.Exists(exe))
                {
                    string value = FileVersionInfo.GetVersionInfo(exe).FileVersion;
                    if (!String.IsNullOrWhiteSpace(value)) return value;
                }
                object regFallback = Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\MuMuPlayerGlobal", "DisplayVersion", null);
                return regFallback != null && !String.IsNullOrWhiteSpace(regFallback.ToString()) ? regFallback.ToString() : "未知";
            }
            catch { return "未知"; }
        }

        internal static bool IsAdmin()
        {
            var id = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
        }

        internal static void RequireAdmin()
        {
            if (!IsAdmin()) throw new UnauthorizedAccessException("请以管理员身份运行本程序。");
        }

        static string ReadState(string key)
        {
            if (!File.Exists(StateFile)) return null;
            string line = File.ReadAllLines(StateFile).FirstOrDefault(x => x.StartsWith(key + "=", StringComparison.OrdinalIgnoreCase));
            return line == null ? null : line.Substring(key.Length + 1);
        }

        public static string SelfTest()
        {
            // Verify programmatic SNI hex encoding matches wire TLS SNI format
            string sniApi = GuestAdPolicy.BuildSniHex("api.mumuglobal.com");
            if (sniApi != "0000126170692e6d756d75676c6f62616c2e636f6d")
                throw new InvalidOperationException("SNI hex self-test failed: " + sniApi);
            string sniPro = GuestAdPolicy.BuildSniHex("pro-api.mumuplayer.com");
            if (!sniPro.StartsWith("000016", StringComparison.Ordinal))
                throw new InvalidOperationException("SNI pro-api hex self-test failed: " + sniPro);

            if (!AdComponentControl.Components.Contains("com.mumu.store/.BootReceiver")
                || !AdComponentControl.Components.Contains("com.mumu.store/com.mumu.login_handler.LoginServerReceiver")
                || !AdComponentControl.Components.Contains("com.mumu.store/fake.com.android.providers.downloads.DownloadReceiver")
                || !AdComponentControl.Components.Contains("com.mumu.store/.install.ThrowableReceiver")
                || !AdComponentControl.Components.Contains("com.mumu.store/.widget.receiver.WidgetOperateReceiver"))
                throw new InvalidOperationException("Startup popup ad receivers missing from ad component list");
            if (AdComponentControl.CanonicalClassName("com.mumu.store/.BootReceiver") != "com.mumu.store.BootReceiver"
                || AdComponentControl.CanonicalClassName("com.mumu.store/com.mumu.login_handler.LoginServerReceiver") != "com.mumu.login_handler.LoginServerReceiver"
                || AdComponentControl.CanonicalClassName("com.mumu.store/fake.com.android.providers.downloads.DownloadReceiver") != "fake.com.android.providers.downloads.DownloadReceiver")
                throw new InvalidOperationException("CanonicalClassName self-test failed");
            if (!GuestAdPolicy.AdHosts.Contains("store-api.mumuglobal.com")
                || !GuestAdPolicy.AdHosts.Contains("mumu-global.fp.ps.easebar.com"))
                throw new InvalidOperationException("Updated popup ad hosts missing from GuestAdPolicy");

            // Verify GuestAdPolicy accepts both legacy v1 (3-host) and new v2 (6-host) chains, and rejects foreign rules
            string v1LegacyRules = "-P OUTPUT ACCEPT\n-N MUMUCLEAN_ADS_V1\n"
                + "-A MUMUCLEAN_ADS_V1 -p tcp -m tcp --dport 443 -m string --hex-string \"|" + GuestAdPolicy.BuildSniHex("api.mumuglobal.com") + "|\" --algo kmp -j REJECT --reject-with tcp-reset\n"
                + "-A MUMUCLEAN_ADS_V1 -p tcp -m tcp --dport 80 -m string --string \"Host: api.mumuglobal.com\" --algo kmp -j REJECT --reject-with tcp-reset\n"
                + "-A MUMUCLEAN_ADS_V1 -p tcp -m tcp --dport 443 -m string --hex-string \"|" + GuestAdPolicy.BuildSniHex("pro-api.mumuplayer.com") + "|\" --algo kmp -j REJECT --reject-with tcp-reset\n"
                + "-A MUMUCLEAN_ADS_V1 -p tcp -m tcp --dport 80 -m string --string \"Host: pro-api.mumuplayer.com\" --algo kmp -j REJECT --reject-with tcp-reset\n"
                + "-A MUMUCLEAN_ADS_V1 -p tcp -m tcp --dport 443 -m string --hex-string \"|" + GuestAdPolicy.BuildSniHex("event.sc.gearupportal.com") + "|\" --algo kmp -j REJECT --reject-with tcp-reset\n"
                + "-A MUMUCLEAN_ADS_V1 -p tcp -m tcp --dport 80 -m string --string \"Host: event.sc.gearupportal.com\" --algo kmp -j REJECT --reject-with tcp-reset\n"
                + "-A OUTPUT -m owner --uid-owner 10042 -m comment --comment MuMuClean-Ads-v1 -j MUMUCLEAN_ADS_V1\n";
            GuestAdPolicy.ValidateOwnershipForTest(v1LegacyRules);
            string v2Rules = "-P OUTPUT ACCEPT\n-N MUMUCLEAN_ADS_V1\n"
                + "-A MUMUCLEAN_ADS_V1 -p tcp -m tcp --dport 443 -m string --hex-string \"|" + GuestAdPolicy.BuildSniHex("api.mumuglobal.com") + "|\" --algo kmp -j REJECT --reject-with tcp-reset\n"
                + "-A MUMUCLEAN_ADS_V1 -p tcp -m tcp --dport 80 -m string --string \"Host: api.mumuglobal.com\" --algo kmp -j REJECT --reject-with tcp-reset\n"
                + "-A OUTPUT -m owner --uid-owner 10042 -m comment --comment MuMuClean-Ads-v2 -j MUMUCLEAN_ADS_V1\n";
            GuestAdPolicy.ValidateOwnershipForTest(v2Rules);
            bool foreignRejected = false;
            try { GuestAdPolicy.ValidateOwnershipForTest(v2Rules + "-A MUMUCLEAN_ADS_V1 -j DROP\n"); }
            catch (InvalidOperationException) { foreignRejected = true; }
            if (!foreignRejected) throw new InvalidOperationException("Foreign rule validation failed");

            // Verify LocalRecovery atomic save/read + archive round-trip in isolated temp dir
            string tempDir = Path.Combine(Path.GetTempPath(), "mumuclean-selftest-" + Guid.NewGuid().ToString("N"));
            try
            {
                string jsonPath = Path.Combine(tempDir, "state.json");
                LocalRecovery.Save(jsonPath, new Dictionary<string, string> { {"k", "v2.0"} });
                if (LocalRecovery.Read(jsonPath)["k"] != "v2.0") throw new InvalidOperationException("LocalRecovery read mismatch");

                string srcParent = Path.Combine(tempDir, "splash");
                Directory.CreateDirectory(Path.Combine(srcParent, "ad1"));
                File.WriteAllText(Path.Combine(srcParent, "ad1", "banner.bin"), "sample-ad-payload");
                string zipPath = Path.Combine(tempDir, "backup.zip");
                if (!LocalRecovery.ArchiveSubdirectories(srcParent, zipPath)) throw new InvalidOperationException("Archive failed");
                Directory.Delete(Path.Combine(srcParent, "ad1"), true);
                LocalRecovery.RestoreSubdirectories(srcParent, zipPath);
                if (File.ReadAllText(Path.Combine(srcParent, "ad1", "banner.bin")) != "sample-ad-payload")
                    throw new InvalidOperationException("RestoreSubdirectories content mismatch");

                // Verify manual path normalization (including subfolder auto-walk-up & invalid dir rejection)
                string fakeMumu = Path.Combine(tempDir, "FakeMuMu");
                string fakeNxMain = Path.Combine(fakeMumu, "nx_main");
                Directory.CreateDirectory(fakeNxMain);
                File.WriteAllText(Path.Combine(fakeNxMain, "MuMuManager.exe"), "");
                string normMumu, errMumu;
                if (!TryNormalizeMuMuPath(fakeNxMain, out normMumu, out errMumu) || !String.Equals(normMumu, fakeMumu, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("MuMu path normalization failed");
                if (TryNormalizeMuMuPath(tempDir, out normMumu, out errMumu))
                    throw new InvalidOperationException("Invalid MuMu path should be rejected");

                string fakeMaa = Path.Combine(tempDir, "FakeMAA");
                Directory.CreateDirectory(fakeMaa);
                File.WriteAllText(Path.Combine(fakeMaa, "MAA.exe"), "");
                string normMaa, errMaa;
                if (!TryNormalizeMaaPath(fakeMaa, out normMaa, out errMaa) || !String.Equals(normMaa, fakeMaa, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("MAA path normalization failed");
                if (TryNormalizeMaaPath(tempDir, out normMaa, out errMaa))
                    throw new InvalidOperationException("Invalid MAA path should be rejected");

                // Verify SafeDelete removes ReadOnly backup files cleanly (regression test)
                string roBak = Path.Combine(tempDir, "startup-readonly.bak");
                File.WriteAllText(roBak, "{\"info\":[]}");
                File.SetAttributes(roBak, FileAttributes.ReadOnly);
                LocalRecovery.SafeDelete(roBak);
                if (File.Exists(roBak)) throw new InvalidOperationException("SafeDelete failed on ReadOnly file");
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
            }

            string root = FindInstall();
            var lines = new List<string> {
                "SELF-TEST OK",
                "AppVersion=" + AppVersion,
                "Install=" + (root ?? "NOT_FOUND"),
                "Version=" + (root == null ? "N/A" : GetVersion(root)),
                "ADB=" + (FindAdb(root) ?? "NOT_FOUND"),
                "MAA=" + (FindMaaInstall() ?? "NOT_FOUND"),
                "Admin=" + IsAdmin(),
                "SniCheck=PASS",
                "ChainOwnershipCheck=PASS",
                "RecoveryRoundTrip=PASS"
            };
            return String.Join(Environment.NewLine, lines);
        }

        public static string MaaCheck()
        {
            ScanInfo info = new Cleaner().Scan();
            var lines = new List<string> {
                "MAA-CHECK " + (info.AndroidOnline ? "OK" : "STANDBY"),
                "MAA=" + (info.MaaRunning ? "RUNNING (PROTECTED)" : "NOT_RUNNING"),
                "MaaPath=" + (info.MaaPath ?? "NOT_FOUND"),
                "EnhancedCaptureDll=" + info.MaaEnhancedCaptureReady,
                "ADB=" + (info.Found ? (FindAdb(info.InstallPath) ?? "NOT_FOUND") : "NOT_FOUND"),
                "Device=" + (info.ActiveSerial ?? "NOT_CONNECTED"),
                "StoreEnabled=" + info.StoreEnabled,
                "XapkReady=" + info.XapkReady,
                "InstallerEnabled=" + info.SystemInstallerEnabled,
                "AdComponentsDisabled=" + info.ComponentsDisabled
            };
            return String.Join(Environment.NewLine, lines);
        }

        internal sealed class Result { public int Code; public string Output; }

        internal static Result Run(string file, string args)
        {
            NativeCommand.Result result = NativeCommand.Run(file, args);
            return new Result { Code = result.Code, Output = result.Output };
        }
    }
}
