# MuMuClean

给 **MuMuPlayer国际版（Global）** 用的去广告、禁更新提示、清后台冗余进程工具。只适配国际版，国服版我自己没装也不打算适配。

之前1.x的界面是我自己随便写的，实在太丑了。2.0开始整体换成WebView2重写，风格按我主页那套莱茵生命+偏macOS的质感来，支持浅色、深色和跟随Windows系统自动切换。顶部可以直接看模拟器和MAA的路径状态，检测不到也能手动选目录。3.0针对Android 15开机全屏弹窗广告彻底补齐了开机自启组件拦截、6域名过滤和启动抢跑修复，顺带做了全量代码审计与性能收尾。

所有开关都是独立可逆的，点还原就能撤回，不改帧率也不碰模拟器里的用户应用。

![浅色主界面](docs/screenshots/light-01-ads.png)

![深色主界面](docs/screenshots/dark-01-ads.png)

<details>
<summary>其他页面截图（更新与精简 / MAA体检 / 运行日志）</summary>

![浅色 · 更新与精简](docs/screenshots/light-02-sys.png)

![深色 · 更新与精简](docs/screenshots/dark-02-sys.png)

![MAA体检](docs/screenshots/light-03-audit.png)

![运行日志与关于](docs/screenshots/light-04-about.png)

</details>

## 主要功能

1. **去广告 & 恢复原状**
   - Windows端拦掉`CefViewWing.exe`广告WebView出站联网（同步校验主进程与设备端CEF），备份并清空锁定开屏索引`imageManager.json`，把已下载的开屏广告缓存目录打包备份后清掉。
   - Android端走MuMu自带的管理通道，精准禁用`com.mumu.store`里9个广告与开机自启弹窗广播（保留商店主包与APK/XAPK安装服务），等待Android 15写入`package-restrictions.xml`并落盘防止立即重启失效；同步清理商店广告图缓存，仅针对原桌面（`app.lawnchair`）和商店（`com.mumu.store`）的UID在IPv4/IPv6上拦6个推广域名（`api.mumuglobal.com`、`store-api.mumuglobal.com`、`pro-api.mumuplayer.com`、`mumu-global.fp.ps.easebar.com`、`fcount-api.webapp.163.com`、`event.sc.gearupportal.com`）。
   - 带一个事件触发的启动助手`MuMuStartup.exe`，在`adbd`就绪前就会走官方管理通道抢先挂好规则，重启模拟器（包括同PID原地重启）自动维持无广告状态，平时不占CPU。不想用了点「恢复去广告前状态」全部撤回。
2. **禁MuMu版本更新提示 & 恢复**
   - 独立开关，按SHA-256备份并停用`MuMuNxUpdater.exe`，顺手加一条出站拦截规则。不影响模拟器里正常App和游戏更新，以后想升级模拟器点恢复就行。
3. **清后台冗余进程 & 恢复（不降帧）**
   - 把旧版那个30FPS降帧功能删了。现在改成停用常驻后台的`MuMuPlayerRemoteService`（连带清掉不开模拟器都在后台挂着的`RemoteService`、`RemoteBackend`、`RemoteHealthd`），外加可逆隔离统计上报和崩溃上报那几个exe。
   - 不降FPS上限，不动CPU、内存、显存和Vulkan渲染器，所有文件改动都留了SHA-256校验，随时恢复。
4. **APK/XAPK安装与MAA兼容**
   - 保留`com.mumu.store`主包、`XApkInstallerActivity`、`InstallLocalApkService`和系统安装器，正常装APK和XAPK不受影响。
   - 不执行`adb kill-server`、`adb disconnect`和`adb root/unroot`，直接复用`nx_main\adb.exe`，不动`external_renderer_ipc.dll`和MAA配置。

## 怎么用

1. 去Release下载`MuMuClean-3.0.0-win-x64.zip`，解压到任意目录，**同目录那三个WebView2的DLL留着别删**。
2. 先启动MuMuPlayer国际版进到桌面，再右键或直接管理员运行`MuMuClean.exe`。
3. 如果没自动扫到模拟器或MAA路径，顶部卡片点「选择目录」手动指一下就行。
4. 在「01 广告防护」点「全面去除广告」，禁更新和清后台在「02 更新与精简」按需开，随时都能切到「03 MAA体检」跑只读检查。

WebView2缓存目录固定在程序同级的`.webview2-data`，不会往C盘乱塞东西。恢复点存在`%ProgramData%\MuMuAdCleaner`，还原要靠它，别手动删。程序本身没有遥测上报，关掉主窗口就彻底退出。

## 自己编译

Windows自带.NET Framework 4.x的`csc.exe`，拉下来直接跑：

```powershell
.\build.ps1
```

产物在`dist\MuMuClean.exe`（启动助手已内嵌，三个WebView2 DLL会自动同步到`dist\`）和`dist\SHA256.txt`。

本项目与MuMuPlayer、网易和MAA官方无关，只在MuMuPlayer国际版6.8.20.0（Android 15）与MAA环境下做过实机完整验证，后续官方改广告链路时规则可能要跟着更，不保证永久有效。
