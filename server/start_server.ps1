<#
Start the SpireAdvisor local TCP inference server on Windows.
Auto-discovers *.pt checkpoints in ..\models\ (and auto-switches between character models when multiple are present)
unless -Ckpt or -Model is passed.
Creates ~/.spireadvisor/venv and installs torch + numpy on first run if no healthy venv is present.

Usage:
    powershell -NoProfile -ExecutionPolicy Bypass -File server\start_server.ps1
    powershell -NoProfile -ExecutionPolicy Bypass -File server\start_server.ps1 -Model silent
    powershell -NoProfile -ExecutionPolicy Bypass -File server\start_server.ps1 -Model defect
    powershell -NoProfile -ExecutionPolicy Bypass -File server\start_server.ps1 -Ckpt models\silent-19m-ema.pt -Device auto
#>
param(
    [string]$Ckpt = "",
    [string]$Model = "auto",
    [string]$VocabDir = "",
    [int]$Port = 47800,
    [string]$Device = "auto",
    [ValidateSet("ema", "online")][string]$Weights = "ema",
    [string]$Bind = "127.0.0.1",
    [ValidateSet("free", "mask", "teach")][string]$RulesMode = "free",
    [switch]$NoUxGuard,
    [switch]$NoAutoSwitch,
    [string]$Log = "",
    [string]$Python = ""
)

$ErrorActionPreference = "Stop"

# Ensure Unicode console output & Python UTF-8 mode across CP936/CP437/CP65001 Windows consoles.
$env:PYTHONUTF8 = "1"
try {
    $utf8Out = New-Object System.Text.UTF8Encoding($false)
    [Console]::OutputEncoding = $utf8Out
    $OutputEncoding = $utf8Out
} catch {
    # Non-interactive or redirected host without console handle: safe to ignore.
}

$serverDir = $PSScriptRoot
$repoDir = (Resolve-Path -LiteralPath (Join-Path $serverDir "..")).Path
$serverPy = Join-Path $serverDir "advisor_server.py"
$reqTxt = Join-Path $serverDir "requirements.txt"

$verLabel = "v1.3.0 / STS2 v0.114.0"
foreach ($candManifest in @(
    (Join-Path $repoDir "mod\SpireAdvisor\SpireAdvisor.json"),
    (Join-Path $repoDir "mod\SpireAdvisor.json")
)) {
    if (Test-Path -LiteralPath $candManifest) {
        try {
            $mObj = Get-Content -LiteralPath $candManifest -Raw -Encoding UTF8 | ConvertFrom-Json
            if ($mObj.version -and $mObj.min_game_version) {
                $verLabel = "v$($mObj.version) / STS2 v$($mObj.min_game_version)"
                break
            }
        } catch {}
    }
}

$modeDesc = switch ($Model.ToLowerInvariant()) {
    "auto"     { "自动扫描 models\ 下的 .pt 权重并按角色自动热切换" }
    "silent"   { "仅使用静默猎手 (Silent) 权重" }
    "defect"   { "仅使用故障机器人 (Defect) 权重" }
    "ironclad" { "仅使用铁甲战士 (Ironclad) 权重" }
    "fool"     { "仅使用愚者 (Fool) 权重" }
    default    { "指定模型选择器: $Model" }
}
if ($Ckpt) { $modeDesc = "指定权重文件: $Ckpt" }

try {
    $Host.UI.RawUI.WindowTitle = "SpireAdvisor 推理服务 ($modeDesc)"
} catch {}

Write-Host "============================================================" -ForegroundColor Cyan
Write-Host "  SpireAdvisor 本地 AI 推理服务 ($verLabel)" -ForegroundColor Cyan
Write-Host "  模式：$modeDesc"
Write-Host "  首次运行会自动创建 Python 虚拟环境并安装 torch/numpy，请耐心等待。"
Write-Host "============================================================" -ForegroundColor Cyan
Write-Host ""

if (-not (Test-Path -LiteralPath $serverPy)) {
    Write-Host "[错误] 未找到服务端主程序: $serverPy" -ForegroundColor Red
    Write-Host "       请确认已完整解压压缩包（不要直接在压缩软件内双击运行）。" -ForegroundColor Yellow
    exit 2
}

if (-not $VocabDir) {
    if ($env:SPIREADVISOR_VOCAB_DIR) { $VocabDir = $env:SPIREADVISOR_VOCAB_DIR }
    else { $VocabDir = Join-Path $repoDir "vocab" }
}

if (-not $Ckpt -and $env:SPIREADVISOR_CKPT) {
    $Ckpt = $env:SPIREADVISOR_CKPT
}

if ($Ckpt) {
    if (-not (Test-Path -LiteralPath $Ckpt)) {
        Write-Host "[错误] 指定的权重文件不存在: $Ckpt" -ForegroundColor Red
        exit 2
    }
} else {
    $modelsDir = Join-Path $repoDir "models"
    $pts = @(Get-ChildItem -LiteralPath $modelsDir -Filter "*.pt" -File -ErrorAction SilentlyContinue | Sort-Object Name)
    if ($pts.Count -eq 0) {
        Write-Host "[提示] 未在 models\ 目录中找到任何 .pt 模型权重文件！" -ForegroundColor Yellow
        Write-Host "  目录位置: $modelsDir"
        Write-Host "  请从 GitHub Release 下载 .pt 权重： https://github.com/YuuLuo/spirenet/releases/tag/v2.0"
        Write-Host "  （silent-19m-ema.pt / defect-19m-ema.pt / ironclad-4m-ema.pt / fool-19m-ema.pt，按需下载，同一角色只放一个文件），"
        Write-Host "  直接放入上面的 models\ 文件夹中（支持同时放多个角色权重，会自动识别切换），"
        Write-Host "  然后重新双击【启动推理服务.bat】即可。"
        Write-Host ""
        [Console]::Error.WriteLine("No .pt model checkpoint found in $modelsDir. Download weights from https://github.com/YuuLuo/spirenet/releases/tag/v2.0 and place the .pt file(s) in models\, or pass -Ckpt <path>.")
        exit 2
    }
    if ($Model -and $Model.ToLowerInvariant() -ne "auto") {
        $sel = $Model.ToLowerInvariant()
        $matched = @($pts | Where-Object {
            $n = $_.Name.ToLowerInvariant()
            if ($sel -eq "silent") { $n -match "silent|s25|s34|s35" }
            elseif ($sel -eq "defect") { $n -match "defect|robot" }
            elseif ($sel -eq "ironclad") { $n -match "ironclad" }
            elseif ($sel -eq "fool") { $n -match "fool" }
            else { $n.Contains($sel) }
        })
        if ($matched.Count -eq 0) {
            Write-Host "[提示] 未在 models\ 目录中找到匹配 '$Model' 的 .pt 模型权重文件！" -ForegroundColor Yellow
            Write-Host "  目录位置: $modelsDir"
            Write-Host ("  当前目录中的权重: " + (($pts | ForEach-Object { $_.Name }) -join ", "))
            Write-Host "  请放入对应的 .pt 权重，或直接双击【启动推理服务.bat】自动识别。"
            Write-Host ""
            exit 2
        }
    }
}

function Invoke-Native {
    param(
        [string]$Exe,
        [string[]]$Arguments
    )
    $prev = $ErrorActionPreference
    $ErrorActionPreference = "Continue"
    try {
        & $Exe @Arguments
        return $LASTEXITCODE
    } finally {
        $ErrorActionPreference = $prev
    }
}

function Invoke-NativeQuiet {
    param(
        [string]$Exe,
        [string[]]$Arguments
    )
    $prev = $ErrorActionPreference
    $ErrorActionPreference = "Continue"
    try {
        $null = & $Exe @Arguments 2>&1
        return $LASTEXITCODE
    } catch {
        return 1
    } finally {
        $ErrorActionPreference = $prev
    }
}

function Test-IsWindowsStoreStub {
    param([string]$PathStr)
    if (-not $PathStr) { return $true }
    return ($PathStr -match "(?i)\\Microsoft\\WindowsApps\\")
}

function Test-PythonSupportsVenv {
    param([string[]]$CmdParts)
    if (-not $CmdParts -or $CmdParts.Count -eq 0) { return $false }
    $exe = $CmdParts[0]
    if ((Test-IsWindowsStoreStub $exe) -or (-not (Test-Path -LiteralPath $exe))) { return $false }
    $argsList = @()
    if ($CmdParts.Count -gt 1) { $argsList += $CmdParts[1..($CmdParts.Count - 1)] }
    $argsList += @("-c", "import sys, venv; raise SystemExit(0 if sys.version_info >= (3, 10) else 1)")
    return ((Invoke-NativeQuiet -Exe $exe -Arguments $argsList) -eq 0)
}

function Test-PythonHasDeps {
    param([string]$PyExe)
    if (-not (Test-Path -LiteralPath $PyExe)) { return $false }
    return ((Invoke-NativeQuiet -Exe $PyExe -Arguments @("-c", "import sys, torch, numpy; raise SystemExit(0 if sys.version_info >= (3, 10) else 1)")) -eq 0)
}

function Find-BasePython {
    $pyLauncher = Join-Path $env:SystemRoot "py.exe"
    if (Test-Path -LiteralPath $pyLauncher) {
        # Prefer Python 3.11 / 3.12 / 3.10 / 3.13 (best PyTorch wheel coverage), then generic -3.
        foreach ($tag in @("-3.11", "-3.12", "-3.10", "-3.13", "-3")) {
            if (Test-PythonSupportsVenv @($pyLauncher, $tag)) {
                return ,@($pyLauncher, $tag)
            }
        }
    }

    foreach ($cmdName in @("python", "python3")) {
        $cmds = @(Get-Command $cmdName -All -CommandType Application -ErrorAction SilentlyContinue)
        foreach ($c in $cmds) {
            if ($c.Source -and (Test-PythonSupportsVenv @($c.Source))) {
                return ,@($c.Source)
            }
        }
    }

    # Also probe standard Windows Python installation directories (for users who did not check "Add to PATH").
    $probeGlobs = @(
        (Join-Path $env:LOCALAPPDATA "Programs\Python\Python3*\python.exe"),
        "C:\Python3*\python.exe",
        (Join-Path $env:ProgramFiles "Python3*\python.exe")
    )
    $foundPaths = @()
    foreach ($glob in $probeGlobs) {
        $foundPaths += @(Get-Item -Path $glob -ErrorAction SilentlyContinue | Sort-Object FullName -Descending | ForEach-Object { $_.FullName })
    }
    foreach ($p in $foundPaths) {
        if (Test-PythonSupportsVenv @($p)) {
            return ,@($p)
        }
    }
    return $null
}

function Install-VenvRequirements {
    param([string]$PyExe, [string]$ReqFile)
    Write-Host "[安装] 正在安装依赖 (torch / numpy)，首次下载可能需要数分钟，请耐心等待..." -ForegroundColor Cyan
    $null = Invoke-Native -Exe $PyExe -Arguments @("-m", "pip", "install", "--upgrade", "pip")
    $rc = Invoke-Native -Exe $PyExe -Arguments @("-m", "pip", "install", "-r", $ReqFile)
    if ($rc -ne 0) {
        Write-Host ""
        Write-Host "[提示] 默认 PyPI 源下载失败，正在自动切换清华镜像源重试..." -ForegroundColor Yellow
        $rc = Invoke-Native -Exe $PyExe -Arguments @(
            "-m", "pip", "install", "-r", $ReqFile,
            "-i", "https://pypi.tuna.tsinghua.edu.cn/simple",
            "--trusted-host", "pypi.tuna.tsinghua.edu.cn"
        )
    }
    if ($rc -ne 0 -or (-not (Test-PythonHasDeps $PyExe))) {
        Write-Host ""
        Write-Host "[错误] 依赖 torch / numpy 安装失败！" -ForegroundColor Red
        Write-Host "  可能原因：网络连接中断、代理异常，或本机 Python 版本过新（建议使用 Python 3.11 或 3.12）。" -ForegroundColor Yellow
        Write-Host "  也可以在命令行手动执行: `"$PyExe`" -m pip install -r `"$ReqFile`""
        exit 1
    }
}

function Resolve-ServerPython {
    param([string]$Explicit)
    if ($Explicit) {
        if (-not (Test-Path -LiteralPath $Explicit)) {
            Write-Host "[错误] 指定的 Python 路径不存在: $Explicit" -ForegroundColor Red
            exit 2
        }
        return $Explicit
    }
    if ($env:SPIREADVISOR_PYTHON) {
        if (-not (Test-Path -LiteralPath $env:SPIREADVISOR_PYTHON)) {
            Write-Host "[错误] 环境变量 SPIREADVISOR_PYTHON 指向的路径不存在: $($env:SPIREADVISOR_PYTHON)" -ForegroundColor Red
            exit 2
        }
        return $env:SPIREADVISOR_PYTHON
    }
    foreach ($localCand in @(
        (Join-Path $repoDir ".venv\Scripts\python.exe"),
        (Join-Path $repoDir "venv\Scripts\python.exe")
    )) {
        if (Test-PythonHasDeps $localCand) { return $localCand }
    }

    $userVenvDir = if ($env:SPIREADVISOR_VENV) { $env:SPIREADVISOR_VENV } else { Join-Path $env:USERPROFILE ".spireadvisor\venv" }
    $userPy = Join-Path $userVenvDir "Scripts\python.exe"
    if (Test-Path -LiteralPath $userPy) {
        if (Test-PythonHasDeps $userPy) {
            return $userPy
        }
        # Existing venv is either incomplete (interrupted pip) or broken (base Python uninstalled/moved).
        $venvAlive = ((Invoke-NativeQuiet -Exe $userPy -Arguments @("-c", "import sys; raise SystemExit(0 if sys.version_info >= (3, 10) else 1)")) -eq 0)
        if ($venvAlive) {
            Write-Host "[提示] 检测到已有虚拟环境缺少 torch/numpy，正在自动补装..." -ForegroundColor Yellow
            Install-VenvRequirements -PyExe $userPy -ReqFile $reqTxt
            return $userPy
        }
        Write-Host "[提示] 检测到已有虚拟环境已失效，正在重建: $userVenvDir" -ForegroundColor Yellow
        Remove-Item -LiteralPath $userVenvDir -Recurse -Force -ErrorAction SilentlyContinue
    }

    $basePy = Find-BasePython
    if (-not $basePy) {
        Write-Host "[错误] 未检测到可用的 Python 3.10+ 环境！" -ForegroundColor Red
        Write-Host "  1) 请前往 https://www.python.org/downloads/ 下载并安装 Python 3.11 或 3.12；" -ForegroundColor Yellow
        Write-Host "  2) 安装界面底部务必勾选【Add python.exe to PATH】；" -ForegroundColor Yellow
        Write-Host "  3) 安装完成后，重新双击【启动推理服务.bat】即可（也可传 -Python <python.exe路径>）。" -ForegroundColor Yellow
        Write-Host ""
        [Console]::Error.WriteLine("Python >= 3.10 not found. Install Python 3.11/3.12 from https://www.python.org/downloads/ (check 'Add python.exe to PATH') or pass -Python <path\to\python.exe>.")
        exit 2
    }

    Write-Host "[安装] 正在创建独立 Python 虚拟环境: $userVenvDir" -ForegroundColor Cyan
    $venvArgs = @()
    if ($basePy.Count -gt 1) { $venvArgs += $basePy[1..($basePy.Count - 1)] }
    $venvArgs += @("-m", "venv", $userVenvDir)
    $rc = Invoke-Native -Exe $basePy[0] -Arguments $venvArgs
    if ($rc -ne 0 -or (-not (Test-Path -LiteralPath $userPy))) {
        Write-Host "[错误] 创建虚拟环境失败 (exit $rc): $userVenvDir" -ForegroundColor Red
        exit 1
    }
    Install-VenvRequirements -PyExe $userPy -ReqFile $reqTxt
    return $userPy
}

$pythonExe = Resolve-ServerPython -Explicit $Python

$argList = @(
    "-B", $serverPy,
    "--vocab-dir", $VocabDir,
    "--weights", $Weights,
    "--host", $Bind,
    "--port", "$Port",
    "--device", $Device,
    "--rules-mode", $RulesMode
)
if ($Ckpt) {
    $argList += @("--ckpt", $Ckpt)
} elseif ($Model -and $Model -ne "auto") {
    $argList += @("--model", $Model)
}
if ($NoUxGuard) { $argList += "--no-ux-guard" }
if ($NoAutoSwitch) { $argList += "--no-auto-switch" }
if ($Log) { $argList += @("--log", $Log) }

$exitCode = Invoke-Native -Exe $pythonExe -Arguments $argList
exit $exitCode
