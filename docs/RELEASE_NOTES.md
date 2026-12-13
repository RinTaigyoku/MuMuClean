# MuMuClean 2.0.0

这版基本算把整个程序重做了一遍，只给 **MuMuPlayer国际版（Global）** 用，不适配国服版。

## 这次改了什么

- **界面重做**：以前自己随手写的那套界面确实太难看了，2.0换成WebView2重写了全部UI，按莱茵生命风格+偏macOS的质感来，支持浅色、深色和跟随Windows系统自动切换，窗口可以自由缩放。
- **顶部环境定位 + 手动选目录**：直接把MuMuPlayer国际版和MAA的路径、在线状态摆在最上面。如果装在非默认盘符扫不到，点「选择目录」自己指一下就行，选到`nx_main`子目录也会自动往上找根目录。
- **去广告补全 + 完整可逆**：新增`pro-api.mumuplayer.com`、`event.sc.gearupportal.com`域名过滤（依然只对原桌面和商店UID生效，不碰游戏和其他App），加上开屏缓存图片目录的可逆备份清理。顺手修掉了只读备份删不掉、以及旧版把悬浮窗权限误备份成`ignore`导致点恢复没反应的Bug。
- **去掉30FPS降帧，改成后台冗余进程精简**：停掉不开模拟器也在后台挂着的`MuMuPlayerRemoteService`（连带清掉3个远程子进程），并按SHA-256可逆隔离8个统计/崩溃上报组件。不降帧率上限，不动CPU、内存、显存和Vulkan设置。
- **禁更新提示 & MAA保护**：`MuMuNxUpdater.exe`停用加防火墙双保险，随时按原始哈希恢复；全程复用MuMu自带ADB，不重启ADB、不切root、不动`external_renderer_ipc.dll`和MAA配置，保留完整APK/XAPK安装链路。
- **轻量化收尾**：启动助手`MuMuStartup.exe`平时空闲0% CPU、跑完自动回收内存；主程序WebView2缓存放在同级`.webview2-data`不占C盘，关窗口就彻底退出。

## 实机验证范围

在 **MuMuPlayer国际版 6.8.20.0（Android 15）** + **MAA** 同时运行的环境下完整跑通了：
- 全面去广告（6/6）→ 重启模拟器验证启动助手自动恢复规则 → 一键全部还原（6/6归零、防火墙/服务/开屏缓存/更新器/上报组件全部按哈希复原，无残留）。
- 规则生效期间验证商店主包、`XApkInstallerActivity`、`InstallLocalApkService`、系统安装器与`pm install-create`会话正常，ADB不断开，`max_frame_rate`与`renderer_mode`零改动。

## 下载与使用

下载 **`MuMuClean-2.0.0-win-x64.zip`** 解压到任意文件夹，以管理员身份运行里面的 `MuMuClean.exe` 即可（**同目录的三个WebView2 DLL不要删**，启动助手已内嵌在exe里）。

后续官方改广告链路时规则可能仍需要跟着更新，不承诺永久无广告。
