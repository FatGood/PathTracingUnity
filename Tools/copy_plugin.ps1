# ============================================================
#  URPPT — 把新编译的 native 插件拷进 Unity
#
#  为什么需要：Unity 加载 VulkanPathTracePlugin.dll 之后会一直锁住这个文件，
#  编辑器开着时 cmake 的 POST_BUILD 拷贝必然失败（"正由另一进程使用"）。
#  所以换插件的标准流程是：
#      1. 完全退出 Unity 编辑器（不是退出 Play，是关掉编辑器进程）
#      2. 跑本脚本
#      3. 重新打开工程 → 进 Play
#
#  用法（在项目根）：
#      powershell -NoProfile -ExecutionPolicy Bypass -File Tools\copy_plugin.ps1
#
#  脚本会打印两边的 SHA256 与「本 DLL 内嵌的 SPV 大小」，用于确认 Unity 里跑的是
#  哪一版着色器（Editor.log 里的 "[VPT] PathTrace RT pipeline initialized ... shader
#  SPV = N bytes" 必须与这里一致；不一致 = 还在跑旧 DLL）。
# ============================================================

$ErrorActionPreference = "Stop"

$root = Split-Path -Parent $PSScriptRoot
$src  = Join-Path $root "NativePlugin\build\bin\Release\VulkanPathTracePlugin.dll"
$dst  = Join-Path $root "Assets\Plugins\x86_64\VulkanPathTracePlugin.dll"
$spv  = Join-Path $root "NativePlugin\shaders\pt.spv"

if (-not (Test-Path $src)) { throw "找不到编译产物: $src（先 cmake --build build --config Release）" }
if (-not (Test-Path $dst)) { throw "找不到目标: $dst" }

# ── 1. 先确认没有 Unity 进程锁着目标文件（锁着就没法覆盖）──
$unity = Get-Process -Name Unity -ErrorAction SilentlyContinue
if ($unity) {
    throw ("Unity 还在运行（PID " + ($unity.Id -join ',') + "），DLL 被锁住无法覆盖。" +
           "请先完全退出 Unity 编辑器再运行本脚本。")
}

# ── 2. 拷贝并校验 ──
Copy-Item $src $dst -Force
$h1 = (Get-FileHash $src -Algorithm SHA256).Hash
$h2 = (Get-FileHash $dst -Algorithm SHA256).Hash
if ($h1 -ne $h2) { throw "哈希不一致！拷贝失败（$h1 != $h2）" }

$dllSize = (Get-Item $dst).Length
$spvSize = if (Test-Path $spv) { (Get-Item $spv).Length } else { 0 }

Write-Host ""
Write-Host "[copy_plugin] OK" -ForegroundColor Green
Write-Host ("  src      : " + $src)
Write-Host ("  dst      : " + $dst)
Write-Host ("  dll size : " + $dllSize + " bytes")
Write-Host ("  sha256   : " + $h2)
Write-Host ("  pt.spv   : " + $spvSize + " bytes  <-- Editor.log 里的 'shader SPV = N bytes' 应与它一致")
Write-Host ""
Write-Host "下一步：重新打开 Unity 工程 → 进 Play → 在 Editor.log 里确认 shader SPV 是上面这个数。"
