<#
Start the SpireAdvisor local TCP inference server on Windows.
Auto-discovers *.pt checkpoints in ..\models\ (and auto-switches between SILENT / DEFECT models when multiple are present)
unless -Ckpt or -Model is passed.
Creates ~/.spireadvisor/venv and installs torch + numpy on first run if no venv is present.

Usage:
    powershell -ExecutionPolicy Bypass -File server\start_server.ps1
    powershell -ExecutionPolicy Bypass -File server\start_server.ps1 -Model silent
    powershell -ExecutionPolicy Bypass -File server\start_server.ps1 -Model defect
    powershell -ExecutionPolicy Bypass -File server\start_server.ps1 -Ckpt models\S35v3-silent-19m-v126177-ema.pt -Device auto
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

$serverDir = $PSScriptRoot
$repoDir = (Resolve-Path (Join-Path $serverDir "..")).Path
$serverPy = Join-Path $serverDir "advisor_server.py"
$reqTxt = Join-Path $serverDir "requirements.txt"

if (-not $VocabDir) {
    if ($env:SPIREADVISOR_VOCAB_DIR) { $VocabDir = $env:SPIREADVISOR_VOCAB_DIR }
    else { $VocabDir = Join-Path $repoDir "vocab" }
}

if (-not $Ckpt -and $env:SPIREADVISOR_CKPT) {
    $Ckpt = $env:SPIREADVISOR_CKPT
}

if (-not $Ckpt) {
    $modelsDir = Join-Path $repoDir "models"
    $pts = @(Get-ChildItem -LiteralPath $modelsDir -Filter "*.pt" -File -ErrorAction SilentlyContinue | Sort-Object Name)
    if ($pts.Count -eq 0) {
        Write-Host ""
        Write-Host "[提示] 未在 models\ 目录中找到任何 .pt 模型权重文件！" -ForegroundColor Yellow
        Write-Host "  目录位置: $modelsDir"
        Write-Host "  请从 QQ 群文件 或 GitHub Release (https://github.com/YuuLuo/spirenet) 下载 .pt 权重，"
        Write-Host "  直接放入上面的 models\ 文件夹中（支持同时放 Silent 猎手与 Defect 故障机器人，会自动识别切换），"
        Write-Host "  然后重新双击【启动推理服务.bat】即可。"
        Write-Host ""
        [Console]::Error.WriteLine("No .pt model checkpoint found in $modelsDir. Download weights from QQ group files or https://github.com/YuuLuo/spirenet and place the .pt file(s) in models\, or pass -Ckpt <path>.")
        exit 2
    }
}

function Resolve-ServerPython {
    param([string]$Explicit)
    if ($Explicit) {
        if (-not (Test-Path -LiteralPath $Explicit)) { throw "Python not found: $Explicit" }
        return $Explicit
    }
    if ($env:SPIREADVISOR_PYTHON) {
        if (-not (Test-Path -LiteralPath $env:SPIREADVISOR_PYTHON)) { throw "SPIREADVISOR_PYTHON not found: $env:SPIREADVISOR_PYTHON" }
        return $env:SPIREADVISOR_PYTHON
    }
    foreach ($localCand in @(
        (Join-Path $repoDir ".venv\Scripts\python.exe"),
        (Join-Path $repoDir "venv\Scripts\python.exe")
    )) {
        if (Test-Path -LiteralPath $localCand) { return $localCand }
    }

    $userVenvDir = if ($env:SPIREADVISOR_VENV) { $env:SPIREADVISOR_VENV } else { Join-Path $env:USERPROFILE ".spireadvisor\venv" }
    $userPy = Join-Path $userVenvDir "Scripts\python.exe"
    if (Test-Path -LiteralPath $userPy) { return $userPy }

    $basePy = $null
    $pyLauncher = Join-Path $env:SystemRoot "py.exe"
    if (Test-Path -LiteralPath $pyLauncher) {
        $basePy = @($pyLauncher, "-3")
    } elseif (Get-Command python -ErrorAction SilentlyContinue) {
        $basePy = @((Get-Command python).Source)
    }
    if (-not $basePy) {
        throw "Python >= 3.10 not found. Install Python 3.10+ or pass -Python <path\to\python.exe>."
    }

    Write-Host "Creating Python virtual environment at $userVenvDir ..."
    if ($basePy.Count -eq 2) {
        & $basePy[0] $basePy[1] -m venv $userVenvDir
    } else {
        & $basePy[0] -m venv $userVenvDir
    }
    if ($LASTEXITCODE -ne 0) { throw "Failed to create venv at $userVenvDir" }
    & $userPy -m pip install --upgrade pip
    & $userPy -m pip install -r $reqTxt
    if ($LASTEXITCODE -ne 0) { throw "Failed to install requirements into $userVenvDir" }
    return $userPy
}

$pythonExe = Resolve-ServerPython -Explicit $Python
if ($Ckpt -and -not (Test-Path -LiteralPath $Ckpt)) { throw "Checkpoint file not found: $Ckpt" }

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

& $pythonExe @argList
exit $LASTEXITCODE
