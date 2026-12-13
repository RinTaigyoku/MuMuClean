$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$src = @(Get-ChildItem -LiteralPath (Join-Path $root 'src') -Filter '*.cs' | Where-Object { $_.Name -ne 'StartupListener.cs' } | ForEach-Object { $_.FullName })
$manifest = Join-Path $root 'src\app.manifest'
$icon = Join-Path $root 'assets\app.ico'
$uiHtml = Join-Path $root 'src\ui.html'
$wvDir = Join-Path $root 'lib\webview2'
$wvCore = Join-Path $wvDir 'Microsoft.Web.WebView2.Core.dll'
$wvWinForms = Join-Path $wvDir 'Microsoft.Web.WebView2.WinForms.dll'
$wvLoader = Join-Path $wvDir 'WebView2Loader.dll'
$out = Join-Path $root 'dist\MuMuClean.exe'
$csc = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe'

if (-not (Test-Path -LiteralPath $csc)) { throw '未找到 .NET Framework C# 编译器。' }
if (-not (Test-Path -LiteralPath $wvCore) -or -not (Test-Path -LiteralPath $wvWinForms) -or -not (Test-Path -LiteralPath $wvLoader)) {
    throw '缺少 lib\webview2 依赖组件。'
}
New-Item -ItemType Directory -Force -Path (Split-Path -Parent $out) | Out-Null

# Remove legacy Chinese filename from dist if present
$legacyOut = Join-Path $root 'dist\MuMu清爽助手.exe'
if (Test-Path -LiteralPath $legacyOut) { Remove-Item -LiteralPath $legacyOut -Force }

$listener = Join-Path $root 'dist\MuMuStartup.exe'
$listenerManifest = Join-Path $root 'src\startup.manifest'
$listenerSource = Join-Path $root 'src\StartupListener.cs'
$policySource = Join-Path $root 'src\GuestAdPolicy.cs'
$uidSource = Join-Path $root 'src\GuestUidFilter.cs'
$uidBinary = Join-Path $root 'assets\UidFilter.x86_64'
$componentSource = Join-Path $root 'src\AdComponentControl.cs'
$commandSource = Join-Path $root 'src\NativeCommand.cs'
if (!(Test-Path -LiteralPath $uidBinary)) { throw '缺少 Android 12 身份过滤组件，请先构建 native\UidFilter.c。' }

& $csc /nologo /main:MuMuClean.StartupListener /target:winexe /optimize+ /platform:anycpu /win32manifest:$listenerManifest /out:$listener "/resource:$uidBinary,MuMuClean.UidFilter" /reference:System.dll /reference:System.Core.dll /reference:System.Web.Extensions.dll /reference:System.Windows.Forms.dll $listenerSource $policySource $uidSource $componentSource $commandSource
if ($LASTEXITCODE -ne 0) { throw '启动助手编译失败。' }

& $csc /nologo /main:MuMuClean.Program /target:winexe /optimize+ /platform:x64 /win32manifest:$manifest /win32icon:$icon /out:$out "/resource:$uidBinary,MuMuClean.UidFilter" "/resource:$listener,MuMuClean.Startup.exe" "/resource:$uiHtml,MuMuClean.ui.html" /reference:System.dll /reference:System.Core.dll /reference:System.Drawing.dll /reference:System.Windows.Forms.dll /reference:System.Web.Extensions.dll /reference:System.IO.Compression.dll /reference:System.IO.Compression.FileSystem.dll "/reference:$wvCore" "/reference:$wvWinForms" $src
if ($LASTEXITCODE -ne 0) { throw "编译失败，退出码 $LASTEXITCODE" }

# Stage WebView2 runtime bindings beside dist\MuMuClean.exe
$distDir = Split-Path -Parent $out
foreach ($dll in @($wvCore, $wvWinForms, $wvLoader)) {
    $dest = Join-Path $distDir ([IO.Path]::GetFileName($dll))
    if (!(Test-Path -LiteralPath $dest) -or (Get-FileHash -Algorithm SHA256 -LiteralPath $dll).Hash -ne (Get-FileHash -Algorithm SHA256 -LiteralPath $dest).Hash) {
        Copy-Item -LiteralPath $dll -Destination $dest -Force
    }
}

Write-Host "已生成: $out"
$hashes = @(Get-FileHash -Algorithm SHA256 -LiteralPath $out, $listener)
$sums = @($hashes | ForEach-Object { $_.Hash.ToLowerInvariant() + '  ' + [IO.Path]::GetFileName($_.Path) })
[IO.File]::WriteAllLines((Join-Path $root 'dist\SHA256.txt'), [string[]]$sums)
$hashes
