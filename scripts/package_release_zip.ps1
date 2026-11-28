<#
Package a clean, self-contained QQ-group player release ZIP of SpireAdvisor (non-broadcast edition)
at dist\SpireAdvisor-v<Version>-STS2-v0.114.0.zip.

By default, produces a slim weight-free archive (no *.pt files bundled; leaves a clear placeholder
in models\ instructing players to drop downloaded .pt weights there). Pass -IncludeModels to bundle
local .pt weights explicitly.

NEVER modifies any Slay the Spire 2 installation or running processes.

Usage:
    # Default slim release ZIP (without .pt weights)
    powershell -ExecutionPolicy Bypass -File scripts\package_release_zip.ps1

    # Optional: include .pt weights explicitly
    powershell -ExecutionPolicy Bypass -File scripts\package_release_zip.ps1 -IncludeModels -ModelsSourceDir <dir>
#>
param(
    [switch]$NoBuild,
    [switch]$IncludeModels,
    [string]$ModelsSourceDir = "",
    [string[]]$ModelFiles = @(
        "silent-19m-ema.pt",
        "defect-19m-ema.pt",
        "ironclad-4m-ema.pt",
        "fool-19m-ema.pt"
    )
)

$ErrorActionPreference = 'Stop'
$repoDir = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$buildScript = Join-Path $PSScriptRoot 'build_mod.ps1'
$manifest = Get-Content -LiteralPath (Join-Path $repoDir 'mod\SpireAdvisor.json') -Raw -Encoding UTF8 | ConvertFrom-Json
$ver = $manifest.version
$gameVer = "v$($manifest.min_game_version)"
$pkgName = "SpireAdvisor-v$ver-STS2-$gameVer"

$distRoot = Join-Path $repoDir 'dist'
$modDist = Join-Path $distRoot 'SpireAdvisor'
$stageRoot = Join-Path $distRoot "_stage_$pkgName"
$pkgDir = Join-Path $stageRoot $pkgName
$zipPath = Join-Path $distRoot "$pkgName.zip"

if (-not $NoBuild) {
    & $buildScript
    if ($LASTEXITCODE -ne 0) { throw "build_mod.ps1 failed" }
}

foreach ($req in @(
    (Join-Path $modDist 'SpireAdvisor.dll'),
    (Join-Path $modDist 'SpireAdvisor.json'),
    (Join-Path $modDist 'vocab\vocab.json'),
    (Join-Path $modDist 'vocab\catalog.json')
)) {
    if (-not (Test-Path -LiteralPath $req)) {
        throw "Missing built mod output: $req"
    }
}

if (Test-Path -LiteralPath $stageRoot) { Remove-Item -LiteralPath $stageRoot -Recurse -Force }
if (Test-Path -LiteralPath $zipPath) { Remove-Item -LiteralPath $zipPath -Force }

New-Item -ItemType Directory -Force -Path `
    (Join-Path $pkgDir 'mod\SpireAdvisor\vocab'), `
    (Join-Path $pkgDir 'server\spire'), `
    (Join-Path $pkgDir 'vocab'), `
    (Join-Path $pkgDir 'vocab\v01131'), `
    (Join-Path $pkgDir 'models') | Out-Null

# 1. Mod payload (ready to copy directly into <GameDir>\mods\SpireAdvisor\)
Copy-Item -LiteralPath (Join-Path $modDist 'SpireAdvisor.dll') -Destination (Join-Path $pkgDir 'mod\SpireAdvisor\SpireAdvisor.dll')
Copy-Item -LiteralPath (Join-Path $modDist 'SpireAdvisor.json') -Destination (Join-Path $pkgDir 'mod\SpireAdvisor\SpireAdvisor.json')
Copy-Item -LiteralPath (Join-Path $modDist 'vocab\vocab.json') -Destination (Join-Path $pkgDir 'mod\SpireAdvisor\vocab\vocab.json')
Copy-Item -LiteralPath (Join-Path $modDist 'vocab\catalog.json') -Destination (Join-Path $pkgDir 'mod\SpireAdvisor\vocab\catalog.json')

# 2. Lean non-broadcast Python inference server (strictly clean source files, zero __pycache__/logs)
$serverSrc = Join-Path $repoDir 'server'
foreach ($f in @('advisor_server.py', 'infer.py', 'protocol.py', 'ux_guard.py', 'requirements.txt', 'start_server.ps1', 'start_server.sh')) {
    Copy-Item -LiteralPath (Join-Path $serverSrc $f) -Destination (Join-Path $pkgDir "server\$f")
}
Get-ChildItem -LiteralPath (Join-Path $serverSrc 'spire') -Filter '*.py' -File | ForEach-Object {
    Copy-Item -LiteralPath $_.FullName -Destination (Join-Path $pkgDir "server\spire\$($_.Name)")
}

# 3. Full v0.114.0 vocab + catalog + removal-ratings + fair-localization-eng,
#    PLUS v0.113.1 compatibility vocab/catalog/removal-ratings (required for GitHub spirenet v1.0/v1.1 weights!)
$vocabSrc = Join-Path $repoDir 'vocab'
foreach ($f in @('vocab.json', 'catalog.json', 'removal-ratings.json', 'fair-localization-eng.json')) {
    $srcFile = Join-Path $vocabSrc $f
    if (-not (Test-Path -LiteralPath $srcFile)) { throw "Missing vocab file: $srcFile" }
    Copy-Item -LiteralPath $srcFile -Destination (Join-Path $pkgDir "vocab\$f")
}
$vocab1131Src = Join-Path $vocabSrc 'v01131'
foreach ($f in @('vocab.json', 'catalog.json', 'removal-ratings.json')) {
    $srcFile = Join-Path $vocab1131Src $f
    if (-not (Test-Path -LiteralPath $srcFile)) { throw "Missing v0.113.1 compat vocab file: $srcFile" }
    Copy-Item -LiteralPath $srcFile -Destination (Join-Path $pkgDir "vocab\v01131\$f")
}

# 4. Models directory: weight-free placeholder by default (pass -IncludeModels to bundle .pt weights)
$utf8NoBom = New-Object System.Text.UTF8Encoding($false)
$crlf = "`r`n"

$modelsPlaceholder = @(
    '请将下载好的模型权重文件（.pt）直接放入本目录（models\）即可自动识别：',
    '',
    '  - 与本版本配套：GitHub SpireNet v2.0 权重（游戏 v0.114.0），下载地址：',
    '      https://github.com/YuuLuo/spirenet/releases/tag/v2.0',
    '      silent-19m-ema.pt（静默猎手） / defect-19m-ema.pt（故障机器人）',
    '      ironclad-4m-ema.pt（铁甲战士） / fool-19m-ema.pt（愚者）',
    '  - 旧的 GitHub v1.1 权重仍可使用（已内置 v0.113.1 兼容表）。v1.1 与 v2.0 有同名文件，',
    '    同一个角色请只放一个 .pt 文件，建议使用 v2.0。',
    '',
    '提示：本目录支持同时放入多个角色的 .pt 权重，双击【启动推理服务.bat】后',
    '会根据你在游戏中选择的角色自动热切换对应模型，无需手动改配置或重启服务！'
) -join $crlf
[IO.File]::WriteAllText((Join-Path $pkgDir 'models\请把权重放这里.txt'), $modelsPlaceholder + $crlf, $utf8NoBom)

$bundledModels = @()
if ($IncludeModels) {
    foreach ($mf in $ModelFiles) {
        $cand = $null
        $repoModel = Join-Path $repoDir "models\$mf"
        if (Test-Path -LiteralPath $repoModel) {
            $cand = $repoModel
        } elseif ($ModelsSourceDir -and (Test-Path -LiteralPath (Join-Path $ModelsSourceDir $mf))) {
            $cand = Join-Path $ModelsSourceDir $mf
        }
        if ($cand) {
            Copy-Item -LiteralPath $cand -Destination (Join-Path $pkgDir "models\$mf")
            $bundledModels += $mf
        } else {
            Write-Warning "Model checkpoint not found (skipped): $mf"
        }
    }
}

# 5. Top-level docs & convenient double-click Windows launchers
# IMPORTANT: Keep ALL .bat files strictly 100% pure ASCII (zero non-ASCII bytes and no chcp 65001)
# to avoid the notorious Windows cmd.exe UTF-8 multibyte seek bug (where cmd.exe skips into the middle
# of a Chinese echo line and tries to execute Chinese text as a command on CP936/CP437 Windows).
# All Chinese banners, window titles, and guidance are rendered cleanly by server\start_server.ps1.
Copy-Item -LiteralPath (Join-Path $repoDir 'README.md') -Destination (Join-Path $pkgDir 'README.md')
Copy-Item -LiteralPath (Join-Path $repoDir 'LICENSE') -Destination (Join-Path $pkgDir 'LICENSE')

$asciiEnc = [System.Text.Encoding]::ASCII
function Write-PureAsciiBat {
    param([string]$Path, [string[]]$Lines)
    $text = ($Lines -join $crlf) + $crlf
    foreach ($ch in $text.ToCharArray()) {
        if ([int]$ch -ge 128) {
            throw "Non-ASCII character U+$(([int]$ch).ToString('X4')) detected in batch launcher: $Path"
        }
    }
    [IO.File]::WriteAllText($Path, $text, $asciiEnc)
}

$batAuto = @(
    '@echo off',
    'setlocal',
    'pushd "%~dp0"',
    'set "PS_EXE=%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe"',
    'if not exist "%PS_EXE%" set "PS_EXE=powershell.exe"',
    '"%PS_EXE%" -NoProfile -ExecutionPolicy Bypass -File "%~dp0server\start_server.ps1" %*',
    'set "EXIT_CODE=%ERRORLEVEL%"',
    'popd',
    'if not "%EXIT_CODE%"=="0" (',
    '    echo.',
    '    echo [SpireAdvisor] Server exited with code %EXIT_CODE%. Please review the messages above.',
    '    pause',
    ')',
    'endlocal & exit /b %EXIT_CODE%'
)
Write-PureAsciiBat -Path (Join-Path $pkgDir '启动推理服务.bat') -Lines $batAuto

$batSilent = @(
    '@echo off',
    'setlocal',
    'pushd "%~dp0"',
    'set "PS_EXE=%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe"',
    'if not exist "%PS_EXE%" set "PS_EXE=powershell.exe"',
    '"%PS_EXE%" -NoProfile -ExecutionPolicy Bypass -File "%~dp0server\start_server.ps1" -Model silent %*',
    'set "EXIT_CODE=%ERRORLEVEL%"',
    'popd',
    'if not "%EXIT_CODE%"=="0" (',
    '    echo.',
    '    echo [SpireAdvisor] Server exited with code %EXIT_CODE%. Please review the messages above.',
    '    pause',
    ')',
    'endlocal & exit /b %EXIT_CODE%'
)
Write-PureAsciiBat -Path (Join-Path $pkgDir '启动推理服务_仅猎手Silent.bat') -Lines $batSilent

$batDefect = @(
    '@echo off',
    'setlocal',
    'pushd "%~dp0"',
    'set "PS_EXE=%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe"',
    'if not exist "%PS_EXE%" set "PS_EXE=powershell.exe"',
    '"%PS_EXE%" -NoProfile -ExecutionPolicy Bypass -File "%~dp0server\start_server.ps1" -Model defect %*',
    'set "EXIT_CODE=%ERRORLEVEL%"',
    'popd',
    'if not "%EXIT_CODE%"=="0" (',
    '    echo.',
    '    echo [SpireAdvisor] Server exited with code %EXIT_CODE%. Please review the messages above.',
    '    pause',
    ')',
    'endlocal & exit /b %EXIT_CODE%'
)
Write-PureAsciiBat -Path (Join-Path $pkgDir '启动推理服务_仅机器人Defect.bat') -Lines $batDefect

$modelsSection = if ($bundledModels.Count -gt 0) {
    $lines = ($bundledModels | ForEach-Object { "  - $_" }) -join "`n"
@"
本包已内置以下模型权重（models/ 目录）：
$lines
"@
} else {
@"
本压缩包【不含 .pt 模型权重文件】，权重统一从 GitHub Release 下载。
与本版本配套的是 SpireNet v2.0 权重（游戏 v0.114.0）：
    https://github.com/YuuLuo/spirenet/releases/tag/v2.0
按需下载对应角色的文件，直接放入本包的 models\ 目录即可自动识别：
    silent-19m-ema.pt      静默猎手（Silent）     进阶 10 胜率 89.9%
    defect-19m-ema.pt      故障机器人（Defect）   进阶 10 胜率 87.2%
    ironclad-4m-ema.pt     铁甲战士（Ironclad）   进阶 10 胜率 79.5%
    fool-19m-ema.pt        愚者（Fool）           进阶 10 胜率 66.2%
（胜率来自 GitHub 仓库的评测：纯网络贪心、不搜索，每个角色 3,000 局。）
储君（Regent）和亡灵契约师（Necrobinder）目前没有公开权重，玩这两个角色时面板的建议不可靠。

旧的 GitHub v1.1 权重（游戏 v0.113.1 时期训练）仍可使用，本包已内置兼容词表。
v1.1 与 v2.0 有同名文件，同一个角色请只放一个 .pt 文件，建议使用 v2.0。

支持在 models\ 目录同时放入多个角色的 .pt 权重：默认启动后会自动扫描，
开局选对应角色时会自动热切换模型，无需手动改配置或重启服务！
"@
}

$guide = @"
====================================================================
  SpireAdvisor v$ver — 《杀戮尖塔2》($gameVer) 玩家版 AI 顾问与自动爬塔
====================================================================

本压缩包为【非直播纯净玩家精简版】，不含任何 OBS / 直播导播台组件。
严格遵循公平原则：仅读取玩家屏幕公开信息，不读牌序/随机种子，不改存档与游戏规则。

--------------------------------------------------------------------
一、放入模型权重（models/ 目录）
--------------------------------------------------------------------
$modelsSection

--------------------------------------------------------------------
二、快速安装与使用（仅 3 步）
--------------------------------------------------------------------
第 1 步：放入模型权重并安装 Mod 到游戏目录
  1) 将从 GitHub Release 下载的 .pt 权重文件放入本包的 models\ 目录。
  2) 将本包内的整个文件夹：
         mod\SpireAdvisor
     复制到《杀戮尖塔2》游戏目录下的 mods\ 文件夹中，最终路径形如：
         <你的Steam库>\steamapps\common\Slay the Spire 2\mods\SpireAdvisor\SpireAdvisor.dll
  3) 启动游戏，在【设置 → Mods】中勾选启用 SpireAdvisor（首次启用需按游戏提示重启一次）。

第 2 步：启动本地 AI 推理服务
  - Windows：直接双击【启动推理服务.bat】
    （也可按需双击【启动推理服务_仅猎手Silent.bat】或【启动推理服务_仅机器人Defect.bat】）
  - macOS / Linux：终端运行 sh server/start_server.sh

  * 需要本机已安装 Python 3.10 或更高版本（https://www.python.org/downloads/）。
  * 首次运行会自动创建 ~/.spireadvisor/venv 并安装 torch 与 numpy。
  * 看到提示：
        listening on tcp://127.0.0.1:47800
    即代表启动成功！保持该黑框窗口在后台运行即可。

第 3 步：进游戏体验
  进入单人对局后，屏幕右上角会自动显示 SpireAdvisor 推荐面板与高亮框。
  按住面板拖动即可自由调整位置（自动记忆）。

--------------------------------------------------------------------
三、快捷键一览
--------------------------------------------------------------------
  F6          开 / 关 画面 Top-K 高亮框（默认开）
  F7          展开 / 收起 详情信息（Δlogit、策略熵、耗时等）
  F8          显示 / 隐藏 HUD 面板
  F9          单步辅助点击（默认关闭，可在 F11 设置菜单中开启）
  F10         开 / 关 自动爬塔（默认关闭；开启后 AI 按设定节奏自动操作）
  F11         打开 / 关闭【游戏内设置菜单】（也可直接点击 HUD 右上角 ⚙ 设置 按钮；Esc 关闭）

--------------------------------------------------------------------
四、游戏内设置菜单（F11）与全部时长调节
--------------------------------------------------------------------
在游戏内按 F11 或点击 HUD 顶部【⚙ 设置(F11)】按钮即可打开设置窗口，
支持 4 档一键节奏预设（极速 / 标准 / 舒适观赏 / 慢速解说）、核心开关、
滑块 + [-]/[+] 微调，所有修改【实时生效并自动保存】，支持一键【恢复默认】：

  【功能开关】
   - 自动爬塔 (F10)
   - 画面高亮 (F6)
   - 单步辅助点击 (F9)
   - 结算后自动开新局（默认跟随上局角色与进阶，可在设置菜单指定固定角色/A0~A10；有未完成存档时会优先继续而非放弃）
   - 自动运行时后台保活（切出窗口不降帧、不静音）

  【全部 12 项时长 / 延迟设置】
   1. 战斗出牌 / 用药间隔         默认  650 ms（范围 50 ~ 15000 ms）
   2. 战斗结束回合延迟             默认  800 ms（范围 50 ~ 15000 ms）
   3. 选牌界面每步延迟             默认  900 ms（范围 50 ~ 15000 ms）
   4. 选地图路线延迟               默认 1500 ms（范围 50 ~ 30000 ms）
   5. 商店/事件/火堆/奖励延迟      默认 1500 ms（范围 50 ~ 30000 ms）
   6. 打开商店货架等待             默认  800 ms（范围 100 ~ 15000 ms）
   7. 自动推进 / 拾金币延迟        默认  500 ms（范围 50 ~ 15000 ms）
   8. 结算界面停留时长             默认 4000 ms（范围 500 ~ 30000 ms）
   9. 主菜单自动开局等待           默认 2500 ms（范围 500 ~ 30000 ms）
  10. 决策画面扫描间隔             默认  100 ms（范围 30 ~ 2000 ms）
  11. 防悬浮窗遮挡延迟 (0=关)      默认 1000 ms（范围 0 ~ 10000 ms）
  12. 防连点冷却时长               默认 3500 ms（范围 500 ~ 15000 ms）

--------------------------------------------------------------------
五、v$ver 的变化（含 v1.2.0 之后的修复）
--------------------------------------------------------------------
  - 配套权重改为 GitHub SpireNet v2.0（猎人 / 机器人 / 战士 / 愚者，游戏 v0.114.0）；
    权重不随包分发，统一从 GitHub Release 下载。
  - 推理代码与 GitHub v2.0 的公开代码对齐：对这四个权重，本包推理服务与公开代码
    在同一批对局画面上的输出完全一致。
  - 兼容 BaseLib 等其他 Mod：启动时不再因词表之外的内容报错，未知内容按未知处理。
  - 启动脚本更稳：自动寻找可用的 Python、自动修复损坏的虚拟环境、
    PyPI 下载失败时自动改用清华镜像、端口被占用时给出明确提示。
  - 结算后自动开新局默认跟随上一局的角色与进阶，也可在 F11 设置菜单中指定。

--------------------------------------------------------------------
六、v1.2.0 的主要优化与修复
--------------------------------------------------------------------
  - 升级 UXGuard v5：新增商店/事件/战斗无意义弃药拦截（满药水且买得起时才允许换药、
    保护本次商店刚买的药水、通关后建筑师事件/索祖遗物下禁止弃药、战斗中禁止弃药），
    保留毒杀稳斩直接结束回合与奖励页防重复打开已跳过选牌。
  - 修复点击后残留悬浮说明框遮挡画面的问题（自动清理滞留 tooltip，绝不抢占系统鼠标）。
  - 修复瓶中精灵 / 蜥蜴尾巴复活瞬间误判对局结束的问题。
  - 推理服务端完整支持最新 v0.114.0 HL-Gauss / 遗物与职业机制编码模型。

--------------------------------------------------------------------
七、常见问题
--------------------------------------------------------------------
  Q1: HUD 提示“未连接推理服务”？
  A1: 请确认【启动推理服务.bat】已成功运行且显示 listening on tcp://127.0.0.1:47800。
      连接后会自动重连并刷新当前决策，无需重启游戏。

  Q2: 配置文件和日志在哪里？
  A2: 本地安装时配置保存在 <游戏目录>\mods\SpireAdvisor\SpireAdvisor.config.json，
      日志保存在 %LOCALAPPDATA%\SpireAdvisor\advisor.log。

  Q3: 没有独立显卡（仅 CPU）能运行吗？
  A3: 可以！推理服务默认 -Device auto（有 CUDA 优先用 GPU，否则自动用 CPU）；
      单帧推理在 CPU 上通常仅需几十毫秒。也可手动传 -Device cpu 启动。

更多模型权重与开源代码：https://github.com/YuuLuo/spirenet
"@
[IO.File]::WriteAllText((Join-Path $pkgDir '使用说明.txt'), ($guide -replace "`r?`n", $crlf) + $crlf, $utf8NoBom)

# 6. Create clean ZIP archive
Add-Type -AssemblyName System.IO.Compression.FileSystem
[System.IO.Compression.ZipFile]::CreateFromDirectory(
    $stageRoot,
    $zipPath,
    [System.IO.Compression.CompressionLevel]::Optimal,
    $false
)

# Clean staging folder
Remove-Item -LiteralPath $stageRoot -Recurse -Force

$zipInfo = Get-Item -LiteralPath $zipPath
$zipSha = (Get-FileHash -Algorithm SHA256 -LiteralPath $zipPath).Hash.ToLower()
Write-Host ""
Write-Host "============================================================"
Write-Host "Release ZIP ready -> $zipPath"
Write-Host ("  Size   : {0:N0} bytes ({1:N2} MiB)" -f $zipInfo.Length, ($zipInfo.Length / 1MB))
Write-Host "  SHA256 : $zipSha"
$modelsSummary = if ($bundledModels.Count -gt 0) { $bundledModels -join ', ' } else { 'none (weight-free slim release; placeholder added in models\)' }
Write-Host "  Models : $modelsSummary"
Write-Host "============================================================"
