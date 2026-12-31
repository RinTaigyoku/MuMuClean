using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using Microsoft.Win32;

namespace MuMuClean
{
    // Native Windows 11 rounded-corner WebView2 host for Rhine Lab Analysis OS UI.
    // Exits cleanly with zero background footprint when closed.
    sealed class MainForm : Form
    {
        [DllImport("user32.dll")] static extern bool ReleaseCapture();
        [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr hWnd, int msg, int wParam, int lParam);
        [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

        [StructLayout(LayoutKind.Sequential)] struct POINT { public int x, y; }
        [StructLayout(LayoutKind.Sequential)]
        struct MINMAXINFO
        {
            public POINT ptReserved, ptMaxSize, ptMaxPosition, ptMinTrackSize, ptMaxTrackSize;
        }

        const string RepoUrl = "https://github.com/RinTaigyoku/MuMuClean";
        readonly Cleaner cleaner = new Cleaner();
        readonly JavaScriptSerializer json = new JavaScriptSerializer();
        readonly WebView2 webView = new WebView2();
        readonly bool previewMode;
        readonly string selfTestOutputDir;
        readonly bool selfTestStress;
        bool busy;
        bool webReady;

        readonly Action themeHandler;
        readonly UserPreferenceChangedEventHandler sysThemeHandler;

        public MainForm(bool preview = false, string uiSelfTestDir = null, bool stress = false)
        {
            previewMode = preview;
            selfTestOutputDir = uiSelfTestDir;
            selfTestStress = stress;
            Text = "MuMuClean · Rhine Lab";
            FormBorderStyle = FormBorderStyle.None;
            MinimumSize = new Size(920, 620);
            ClientSize = new Size(1120, 740);
            StartPosition = preview ? FormStartPosition.Manual : FormStartPosition.CenterScreen;
            if (preview) Location = new Point(-32000, -32000);
            BackColor = RhineTheme.IsDark ? Color.FromArgb(15, 17, 21) : Color.FromArgb(231, 229, 225);
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); }
            catch { Icon = SystemIcons.Application; }

            // 1px outer frame margin so borderless resize grips work smoothly around WebView2
            Padding = new Padding(4);
            webView.Dock = DockStyle.Fill;
            webView.DefaultBackgroundColor = BackColor;
            Controls.Add(webView);

            themeHandler = PushThemeToWeb;
            RhineTheme.ThemeChanged += themeHandler;
            sysThemeHandler = (s, e) => {
                if (e.Category == UserPreferenceCategory.General && IsHandleCreated)
                    BeginInvoke(new Action(RhineTheme.RefreshSystemTheme));
            };
            SystemEvents.UserPreferenceChanged += sysThemeHandler;

            Shown += async (s, e) => await InitializeWebViewAsync();
            Resize += (s, e) => {
                Padding = WindowState == FormWindowState.Maximized ? Padding.Empty : new Padding(4);
            };
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            ApplyDwmChrome();
        }

        void ApplyDwmChrome()
        {
            try
            {
                int corner = 2; // DWMWCP_ROUND
                DwmSetWindowAttribute(Handle, 33, ref corner, sizeof(int));
                int dark = RhineTheme.IsDark ? 1 : 0;
                DwmSetWindowAttribute(Handle, 20, ref dark, sizeof(int));
            }
            catch { }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                RhineTheme.ThemeChanged -= themeHandler;
                SystemEvents.UserPreferenceChanged -= sysThemeHandler;
                try { webView.Dispose(); }
                catch { }
            }
            base.Dispose(disposing);
        }

        protected override void WndProc(ref Message m)
        {
            const int WM_GETMINMAXINFO = 0x24;
            const int WM_NCHITTEST = 0x84;
            if (m.Msg == WM_GETMINMAXINFO && IsHandleCreated)
            {
                base.WndProc(ref m);
                try
                {
                    Screen scr = Screen.FromHandle(Handle);
                    Rectangle work = scr.WorkingArea;
                    Rectangle bounds = scr.Bounds;
                    var mmi = (MINMAXINFO)Marshal.PtrToStructure(m.LParam, typeof(MINMAXINFO));
                    mmi.ptMaxPosition.x = work.Left - bounds.Left;
                    mmi.ptMaxPosition.y = work.Top - bounds.Top;
                    mmi.ptMaxSize.x = work.Width;
                    mmi.ptMaxSize.y = work.Height;
                    Marshal.StructureToPtr(mmi, m.LParam, true);
                }
                catch { }
                return;
            }
            if (m.Msg == WM_NCHITTEST && WindowState == FormWindowState.Normal)
            {
                long lp = m.LParam.ToInt64();
                Point pt = PointToClient(new Point((short)(lp & 0xFFFF), (short)((lp >> 16) & 0xFFFF)));
                const int grip = 6;
                bool left = pt.X <= grip, right = pt.X >= Width - grip;
                bool top = pt.Y <= grip, bottom = pt.Y >= Height - grip;
                if (top && left) { m.Result = (IntPtr)13; return; }
                if (top && right) { m.Result = (IntPtr)14; return; }
                if (bottom && left) { m.Result = (IntPtr)16; return; }
                if (bottom && right) { m.Result = (IntPtr)17; return; }
                if (left) { m.Result = (IntPtr)10; return; }
                if (right) { m.Result = (IntPtr)11; return; }
                if (top) { m.Result = (IntPtr)12; return; }
                if (bottom) { m.Result = (IntPtr)15; return; }
            }
            base.WndProc(ref m);
        }

        async Task InitializeWebViewAsync()
        {
            try
            {
                // Keep WebView2 user-data strictly beside the executable (never pollutes C drive).
                string userData = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, ".webview2-data");
                Directory.CreateDirectory(userData);
                var env = await CoreWebView2Environment.CreateAsync(null, userData);
                await webView.EnsureCoreWebView2Async(env);

                var s = webView.CoreWebView2.Settings;
                s.AreDefaultContextMenusEnabled = false;
                s.AreDevToolsEnabled = false;
                s.IsZoomControlEnabled = false;
                s.IsStatusBarEnabled = false;

                webView.CoreWebView2.WebMessageReceived += OnWebMessage;
                webView.CoreWebView2.NavigateToString(LoadEmbeddedHtml());
            }
            catch (Exception ex)
            {
                MessageBox.Show("无法初始化 WebView2 界面引擎，请确认系统已安装 Microsoft Edge WebView2 Runtime。\n\n" + ex.Message,
                    "MuMuClean", MessageBoxButtons.OK, MessageBoxIcon.Error);
                Close();
            }
        }

        static string LoadEmbeddedHtml()
        {
            using (Stream stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("MuMuClean.ui.html"))
            {
                if (stream == null) throw new InvalidOperationException("缺少内嵌界面资源 MuMuClean.ui.html。");
                using (var reader = new StreamReader(stream, Encoding.UTF8))
                    return reader.ReadToEnd();
            }
        }

        void Post(object payload)
        {
            if (!webReady || webView.CoreWebView2 == null) return;
            if (InvokeRequired) { BeginInvoke(new Action<object>(Post), payload); return; }
            webView.CoreWebView2.PostWebMessageAsJson(json.Serialize(payload));
        }

        void PushThemeToWeb()
        {
            BackColor = RhineTheme.IsDark ? Color.FromArgb(15, 17, 21) : Color.FromArgb(231, 229, 225);
            webView.DefaultBackgroundColor = BackColor;
            ApplyDwmChrome();
            Post(new {
                type = "theme",
                pref = RhineTheme.Preference.ToString().ToLowerInvariant(),
                isDark = RhineTheme.IsDark
            });
        }

        void PushLog(string text)
        {
            Post(new { type = "log", time = DateTime.Now.ToString("HH:mm:ss"), text = text });
        }

        void SetBusy(bool value)
        {
            busy = value;
            Post(new { type = "busy", value = value });
        }

        async void OnWebMessage(object sender, CoreWebView2WebMessageReceivedEventArgs e)
        {
            Dictionary<string, object> msg;
            try { msg = json.Deserialize<Dictionary<string, object>>(e.WebMessageAsJson); }
            catch { return; }
            if (msg == null || !msg.ContainsKey("action")) return;
            string action = Convert.ToString(msg["action"]);

            if (action == "ready")
            {
                webReady = true;
                PushThemeToWeb();
                if (previewMode)
                {
                    PushPreviewState();
                    if (!String.IsNullOrEmpty(selfTestOutputDir))
                        await CaptureSelfTestAsync(selfTestOutputDir);
                }
                else
                {
                    await RefreshAsync(true);
                }
                return;
            }
            if (action == "winDrag") { ReleaseCapture(); SendMessage(Handle, 0xA1, 0x2, 0); return; }
            if (action == "winMin") { WindowState = FormWindowState.Minimized; return; }
            if (action == "winMax") { WindowState = WindowState == FormWindowState.Maximized ? FormWindowState.Normal : FormWindowState.Maximized; return; }
            if (action == "winClose") { Close(); return; }
            if (action == "setTheme")
            {
                string val = msg.ContainsKey("value") ? Convert.ToString(msg["value"]) : "auto";
                ThemePreference p = val == "light" ? ThemePreference.Light : (val == "dark" ? ThemePreference.Dark : ThemePreference.Auto);
                RhineTheme.SetPreference(p, !previewMode);
                return;
            }
            if (action == "copyText")
            {
                string txt = msg.ContainsKey("value") ? Convert.ToString(msg["value"]) : "";
                if (!String.IsNullOrEmpty(txt))
                {
                    try { Clipboard.SetText(txt); PushLog("已复制到剪贴板。"); }
                    catch (Exception ex) { PushLog("警告：复制失败（剪贴板可能被占用）：" + ex.Message); }
                }
                return;
            }
            if (action == "openStateDir")
            {
                try
                {
                    Directory.CreateDirectory(Cleaner.CommonStateDir);
                    Process.Start("explorer.exe", Cleaner.CommonStateDir);
                }
                catch (Exception ex) { PushLog("警告：无法打开恢复点目录：" + ex.Message); }
                return;
            }
            if (action == "openRepo")
            {
                try { Process.Start(RepoUrl); }
                catch (Exception ex) { PushLog("警告：无法打开浏览器：" + ex.Message); }
                return;
            }

            if (busy || previewMode) return;
            if (action == "pickMumuPath") { await PickMuMuPathAsync(); return; }
            if (action == "resetMumuPath")
            {
                Cleaner.SetCustomMuMuPath(null);
                PushLog("已恢复自动检测 MuMuPlayer 国际版目录。");
                await RefreshAsync(false);
                return;
            }
            if (action == "pickMaaPath") { await PickMaaPathAsync(); return; }
            if (action == "resetMaaPath")
            {
                Cleaner.SetCustomMaaPath(null);
                PushLog("已恢复自动检测 MAA 目录。");
                await RefreshAsync(false);
                return;
            }
            if (action == "scan") await RefreshAsync(false);
            else if (action == "applyAds") await RunTaskAsync("全面去除广告", cleaner.ApplyAds);
            else if (action == "restoreAds") await RunTaskAsync("恢复去广告前状态", cleaner.RestoreAds);
            else if (action == "disableUpdate") await RunInstallTaskAsync("禁用 MuMu 版本更新提示", (root, prog) => new UpdateControl(root).Disable(prog));
            else if (action == "restoreUpdate") await RunInstallTaskAsync("恢复 MuMu 版本更新提示", (root, prog) => new UpdateControl(root).Restore(prog));
            else if (action == "trimPerf") await RunInstallTaskAsync("精简后台冗余进程", (root, prog) => new PerformanceControl(root).Apply(prog));
            else if (action == "restorePerf") await RunInstallTaskAsync("恢复后台服务与组件", (root, prog) => new PerformanceControl(root).Restore(prog));
            else if (action == "restoreLegacyFps") await RunInstallTaskAsync("恢复旧版帧率备份", (root, prog) => new PerformanceControl(root).RestoreLegacyFpsIfPresent());
            else if (action == "audit") await RunAuditAsync();
        }

        async Task PickMuMuPathAsync()
        {
            using (var dlg = new FolderBrowserDialog())
            {
                dlg.Description = "请选择 MuMuPlayer 国际版安装目录（包含 nx_main 文件夹，例如 E:\\MuMuPlayerGlobal）";
                dlg.ShowNewFolderButton = false;
                string cur = Cleaner.FindInstall();
                if (!String.IsNullOrEmpty(cur) && Directory.Exists(cur)) dlg.SelectedPath = cur;
                if (dlg.ShowDialog(this) != DialogResult.OK) return;

                string resolved, err;
                if (!Cleaner.TryNormalizeMuMuPath(dlg.SelectedPath, out resolved, out err))
                {
                    PushLog("警告：" + err);
                    MessageBox.Show(this, err, "MuMuPlayer 国际版目录无效", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
                Cleaner.SetCustomMuMuPath(resolved);
                PushLog("已手动指定 MuMuPlayer 国际版目录：" + resolved);
                await RefreshAsync(false);
            }
        }

        async Task PickMaaPathAsync()
        {
            using (var dlg = new FolderBrowserDialog())
            {
                dlg.Description = "请选择 MAA 程序所在目录（包含 MAA.exe 或 MaaCore.dll，例如 E:\\MAA）";
                dlg.ShowNewFolderButton = false;
                string cur = Cleaner.FindMaaInstall();
                if (!String.IsNullOrEmpty(cur) && Directory.Exists(cur)) dlg.SelectedPath = cur;
                if (dlg.ShowDialog(this) != DialogResult.OK) return;

                string resolved, err;
                if (!Cleaner.TryNormalizeMaaPath(dlg.SelectedPath, out resolved, out err))
                {
                    PushLog("警告：" + err);
                    MessageBox.Show(this, err, "MAA 目录无效", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
                Cleaner.SetCustomMaaPath(resolved);
                PushLog("已手动指定 MAA 目录：" + resolved);
                await RefreshAsync(false);
            }
        }

        Task RunInstallTaskAsync(string title, Func<string, IProgress<string>, string> work)
        {
            return RunTaskAsync(title, prog => {
                string root = Cleaner.FindInstall();
                if (String.IsNullOrEmpty(root))
                    throw new InvalidOperationException("未检测到 MuMuPlayer 国际版目录，请先在顶部卡片点击「选择目录」手动指定。");
                return work(root, prog);
            });
        }

        async Task RunTaskAsync(string title, Func<IProgress<string>, string> work)
        {
            SetBusy(true);
            PushLog("── 开始：" + title + " ──");
            try
            {
                var prog = new Progress<string>(PushLog);
                string result = await Task.Run(() => work(prog));
                PushLog("结果：" + result);
            }
            catch (Exception ex) { PushLog("未完成：" + ex.Message); }
            finally { SetBusy(false); }
            await RefreshAsync(false);
        }

        async Task RunAuditAsync()
        {
            SetBusy(true);
            try
            {
                string report = await Task.Run(() => cleaner.AdAudit());
                Post(new { type = "audit", text = report });
                PushLog("已完成全面只读体检。");
            }
            catch (Exception ex) { Post(new { type = "audit", text = "体检失败：" + ex.Message }); }
            finally { SetBusy(false); }
        }

        async Task RefreshAsync(bool initial)
        {
            SetBusy(true);
            try
            {
                ScanInfo info = await Task.Run(() => cleaner.Scan());
                PushScanInfo(info);
                if (initial)
                {
                    PushLog("环境检测完成：" + info.SummaryTitle);
                    string report = await Task.Run(() => cleaner.AdAudit(info));
                    Post(new { type = "audit", text = report });
                }
            }
            catch (Exception ex) { PushLog("环境检测失败：" + ex.Message); }
            finally { SetBusy(false); }
        }

        void PushScanInfo(ScanInfo info)
        {
            Post(new {
                type = "state",
                data = new {
                    found = info.Found,
                    installPath = info.InstallPath,
                    mumuIsCustom = info.MuMuIsCustom,
                    version = info.Version,
                    androidOnline = info.AndroidOnline,
                    activeSerial = info.ActiveSerial,
                    firewallApplied = info.FirewallApplied,
                    startupIndexCleared = info.StartupIndexCleared,
                    startupImagesCleared = info.StartupImagesCleared,
                    componentsDisabled = info.ComponentsDisabled,
                    overlayRestricted = info.OverlayRestricted,
                    guestNetworkApplied = info.GuestNetworkApplied,
                    startupHelperEnabled = info.StartupHelperEnabled,
                    updateDisabled = info.UpdateDisabled,
                    updateStatus = info.UpdateStatus,
                    perfApplied = info.PerfStatus != null && info.PerfStatus.Applied,
                    perfPartial = info.PerfStatus != null && info.PerfStatus.Partial,
                    perfSummary = info.PerfStatus != null ? info.PerfStatus.Summary : "未检测到 MuMu 国际版目录",
                    hasLegacyFpsBackup = info.PerfStatus != null && info.PerfStatus.HasLegacyFpsBackup,
                    maaRunning = info.MaaRunning,
                    maaPath = info.MaaPath,
                    maaIsCustom = info.MaaIsCustom,
                    maaEnhancedCaptureReady = info.MaaEnhancedCaptureReady,
                    storeEnabled = info.StoreEnabled,
                    xapkReady = info.XapkReady,
                    systemInstallerEnabled = info.SystemInstallerEnabled,
                    summaryTitle = info.SummaryTitle,
                    stateDir = Cleaner.CommonStateDir
                }
            });
        }

        void PushPreviewState()
        {
            var sample = new ScanInfo {
                Found = true, InstallPath = @"E:\MuMuPlayerGlobal", Version = "6.8.20.0",
                AndroidOnline = true, ActiveSerial = "127.0.0.1:16384",
                FirewallApplied = true, StartupIndexCleared = true, StartupImagesCleared = true,
                ComponentsDisabled = true, OverlayRestricted = true, GuestNetworkApplied = true,
                StartupHelperEnabled = true, AdsFullyApplied = true,
                UpdateDisabled = true, UpdateStatus = "已禁用更新提示（原文件已按 SHA-256 校验备份，可随时恢复）",
                PerfStatus = new PerformanceControl.TrimStatus {
                    Applied = true, RemoteServiceDisabled = true, RemoteDaemonsRunning = 0,
                    TelemetryDisabledCount = 8, TelemetryTotalFound = 8,
                    Summary = "已精简后台冗余项（远程控制服务已停用，8/8 个遥测/崩溃上报组件已隔离；帧率设置未动）"
                },
                MaaRunning = false, MaaPath = @"E:\MAA", MaaEnhancedCaptureReady = true,
                StoreEnabled = true, XapkReady = true, SystemInstallerEnabled = true,
                SummaryTitle = "全面去广告已生效 · 原桌面与安装能力完好"
            };
            PushScanInfo(sample);
            PushLog("── MuMuClean " + Cleaner.AppVersion + " · Rhine Lab Analysis OS 界面自检 ──");
            PushLog("环境检测完成：已定位 MuMuPlayer 国际版（E:\\MuMuPlayerGlobal）与 MAA（E:\\MAA）。");
            PushLog("全部 6 层广告防护、版本更新控制与后台冗余精简均已就绪，帧率与用户应用零改动。");
            Post(new {
                type = "audit",
                text = "══════════ MuMuClean " + Cleaner.AppVersion + " 全面只读体检报告 ══════════\n"
                     + "目标产品：MuMuPlayer 国际版  v6.8.20.0（E:\\MuMuPlayerGlobal）\n"
                     + "[01 // 广告拦截覆盖]  通过 · 6/6 层已生效（WebView / 开屏缓存 / 组件 / 悬浮窗 / UID 域名 / 启动助手）\n"
                     + "[02 // APK/XAPK 保护]  通过 · MuMu 商店主包、XAPK 安装器与 Android 系统安装器完整启用\n"
                     + "[03 // MAA 兼容保护]   通过 · 已定位 E:\\MAA，增强截图接口完好，ADB 零重启\n"
                     + "[04 // 更新与后台精简] 通过 · 更新器已停用，远程服务与 8 个上报组件已隔离，FPS 零修改"
            });
        }

        async Task CaptureSelfTestAsync(string outputDir)
        {
            Directory.CreateDirectory(outputDir);
            var checks = new List<string>();
            try
            {
                string[] tabNames = { "01-ads", "02-sys", "03-audit", "04-about" };

                // Light Porcelain captures
                RhineTheme.SetPreference(ThemePreference.Light, false);
                await Task.Delay(250);
                for (int i = 0; i < tabNames.Length; i++)
                {
                    await webView.CoreWebView2.ExecuteScriptAsync("window.__switchTab(" + i + ");");
                    await Task.Delay(220);
                    string file = "light-" + tabNames[i] + ".png";
                    using (var fs = File.Create(Path.Combine(outputDir, file)))
                        await webView.CoreWebView2.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, fs);
                    checks.Add(file);
                }

                // Dark Obsidian captures
                RhineTheme.SetPreference(ThemePreference.Dark, false);
                await Task.Delay(250);
                for (int i = 0; i < 3; i++)
                {
                    await webView.CoreWebView2.ExecuteScriptAsync("window.__switchTab(" + i + ");");
                    await Task.Delay(220);
                    string file = "dark-" + tabNames[i] + ".png";
                    using (var fs = File.Create(Path.Combine(outputDir, file)))
                        await webView.CoreWebView2.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, fs);
                    checks.Add(file);
                }

                if (selfTestStress)
                {
                    // Edge state 1: Not-found MuMu + Not-found MAA (verifies prominent warning + highlighted pick buttons)
                    PushScanInfo(new ScanInfo {
                        Found = false, Version = "未安装",
                        UpdateDisabled = false, UpdateStatus = "未检测到 MuMu 安装目录",
                        MaaRunning = false, MaaPath = null, MaaEnhancedCaptureReady = false,
                        SummaryTitle = "未检测到 MuMuPlayer 国际版"
                    });
                    await webView.CoreWebView2.ExecuteScriptAsync("window.__switchTab(0);");
                    await Task.Delay(250);
                    using (var fs = File.Create(Path.Combine(outputDir, "edge-missing.png")))
                        await webView.CoreWebView2.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, fs);
                    checks.Add("edge-missing.png");

                    // Edge state 2: Both custom paths active (verifies 手动 tag + 恢复自动 button) + Light mode
                    RhineTheme.SetPreference(ThemePreference.Light, false);
                    PushScanInfo(new ScanInfo {
                        Found = true, InstallPath = @"F:\Games\MuMuPlayerGlobal", MuMuIsCustom = true, Version = "6.8.20.0",
                        AndroidOnline = true, ActiveSerial = "127.0.0.1:16384",
                        FirewallApplied = true, StartupIndexCleared = true, StartupImagesCleared = true,
                        ComponentsDisabled = true, OverlayRestricted = true, GuestNetworkApplied = true, StartupHelperEnabled = true,
                        UpdateDisabled = false, UpdateStatus = "未禁用（官方默认状态，会检测并提示 MuMu 新版本）",
                        PerfStatus = new PerformanceControl.TrimStatus { Summary = "未精简（检测到远程控制后台进程 3 个，可隔离上报组件 8 个）" },
                        MaaRunning = true, MaaPath = @"F:\Tools\MAA", MaaIsCustom = true, MaaEnhancedCaptureReady = true,
                        StoreEnabled = true, XapkReady = true, SystemInstallerEnabled = true,
                        SummaryTitle = "全面去广告已生效 · 原桌面与安装能力完好"
                    });
                    await Task.Delay(250);
                    using (var fs = File.Create(Path.Combine(outputDir, "edge-custom.png")))
                        await webView.CoreWebView2.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, fs);
                    checks.Add("edge-custom.png");

                    // Edge state 3: Minimum window size 920x620 responsive titlebar & cards check
                    ClientSize = new Size(920, 620);
                    await Task.Delay(300);
                    using (var fs = File.Create(Path.Combine(outputDir, "edge-narrow-920.png")))
                        await webView.CoreWebView2.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, fs);
                    checks.Add("edge-narrow-920.png");
                }

                var result = new Dictionary<string, object> {
                    {"pass", true},
                    {"engine", "WebView2-Chromium"},
                    {"version", Cleaner.AppVersion},
                    {"checks", checks},
                    {"count", checks.Count}
                };
                File.WriteAllText(Path.Combine(outputDir, "result.json"), json.Serialize(result), new UTF8Encoding(false));
            }
            finally
            {
                Close();
            }
        }

        internal static void RunUiSelfTest(string outputDir, bool stress = false)
        {
            Application.Run(new MainForm(true, outputDir, stress));
        }
    }
}
