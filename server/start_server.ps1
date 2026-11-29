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
    [string]$ModelsDir = "",
    [string]$VocabDir = "",
    [int]$Port = 47800,
    [string]$Device = "auto",
    [ValidateSet("ema", "online")][string]$Weights = "ema",
    [string]$Bind = "127.0.0.1",
    [ValidateSet("free", "mask", "teach")][string]$RulesMode = "free",
    [switch]$NoUxGuard,
    [switch]$NoAutoSwitch,
    [int]$ParentPid = 0,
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

$verLabel = "v1.4.0 / STS2 v0.114.0"
foreach ($candManifest in @(
    (Join-Path $repoDir "SpireAdvisor.json"),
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

if (-not $ModelsDir) {
    if ($env:SPIREADVISOR_MODELS_DIR) { $ModelsDir = $env:SPIREADVISOR_MODELS_DIR }
    else { $ModelsDir = Join-Path $repoDir "models" }
}

if (-not $Ckpt -and $env:SPIREADVISOR_CKPT) {
    $Ckpt = $env:SPIREADVISOR_CKPT
}

if ($Ckpt) {
    if (-not (Test-Path -LiteralPath $Ckpt)) {
        Write-Host "[SA_STAGE] NO_MODELS"
        Write-Host "[错误] 指定的权重文件不存在: $Ckpt" -ForegroundColor Red
        exit 2
    }
} else {
    $pts = @(Get-ChildItem -LiteralPath $ModelsDir -Filter "*.pt" -File -ErrorAction SilentlyContinue | Sort-Object Name)
    if ($pts.Count -eq 0) {
        Write-Host "[SA_STAGE] NO_MODELS"
        Write-Host "[提示] 未在 models\ 目录中找到任何 .pt 模型权重文件！" -ForegroundColor Yellow
        Write-Host "  目录位置: $ModelsDir"
        Write-Host "  请从 GitHub Release 下载 .pt 权重： https://github.com/YuuLuo/spirenet/releases/tag/v2.0"
        Write-Host "  （silent-19m-ema.pt / defect-19m-ema.pt / ironclad-4m-ema.pt / fool-19m-ema.pt，按需下载，同一角色只放一个文件），"
        Write-Host "  直接放入上面的 models\ 文件夹中（支持同时放多个角色权重，会自动识别切换），"
        Write-Host "  然后重新双击【启动推理服务.bat】即可。"
        Write-Host ""
        [Console]::Error.WriteLine("No .pt model checkpoint found in $ModelsDir. Download weights from https://github.com/YuuLuo/spirenet/releases/tag/v2.0 and place the .pt file(s) in models\, or pass -Ckpt <path>.")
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
            Write-Host "[SA_STAGE] NO_MODELS"
            Write-Host "[提示] 未在 models\ 目录中找到匹配 '$Model' 的 .pt 模型权重文件！" -ForegroundColor Yellow
            Write-Host "  目录位置: $ModelsDir"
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
        & $Exe @Arguments | Out-Host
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

function Install-PortablePython {
    param([string]$BaseDir)
    $pyDir = Join-Path $BaseDir "py311"
    $pyExe = Join-Path $pyDir "python.exe"
    if ((Test-Path -LiteralPath $pyExe) -and ((Invoke-NativeQuiet -Exe $pyExe -Arguments @("-c", "import sys, ssl, pip; raise SystemExit(0 if sys.version_info >= (3, 10) else 1)")) -eq 0)) {
        return $pyExe
    }

    Write-Host "[SA_STAGE] INSTALLING_PYTHON"
    Write-Host "[安装] 未检测到本机 Python 3.10+，正在自动下载绿色便携版 Python 3.11（仅 10.7 MB，免安装不改系统）..." -ForegroundColor Cyan

    New-Item -ItemType Directory -Force -Path $BaseDir | Out-Null
    $urls = @(
        "https://mirrors.huaweicloud.com/python/3.11.9/python-3.11.9-embed-amd64.zip",
        "https://mirrors.aliyun.com/python-release/windows/python-3.11.9-embed-amd64.zip",
        "https://www.python.org/ftp/python/3.11.9/python-3.11.9-embed-amd64.zip"
    )

    $tmpArchive = Join-Path $BaseDir "_portable_python.zip"
    $tmpExtract = Join-Path $BaseDir "_portable_extract"
    Remove-Item -LiteralPath $tmpArchive -Force -ErrorAction SilentlyContinue
    Remove-Item -LiteralPath $tmpExtract -Recurse -Force -ErrorAction SilentlyContinue

    $curlExe = Join-Path $env:SystemRoot "System32\curl.exe"
    $downloaded = $false
    foreach ($u in $urls) {
        Write-Host "  [下载] $u" -ForegroundColor DarkGray
        try {
            if (Test-Path -LiteralPath $curlExe) {
                $rc = Invoke-Native -Exe $curlExe -Arguments @("-fsSL", "--retry", "1", "--connect-timeout", "10", "--speed-limit", "65536", "--speed-time", "10", "--max-time", "120", "-o", $tmpArchive, $u)
                if ($rc -eq 0 -and (Test-Path -LiteralPath $tmpArchive) -and ((Get-Item -LiteralPath $tmpArchive).Length -gt 8000000)) {
                    $downloaded = $true
                    break
                }
            } else {
                $prevProg = $ProgressPreference
                $ProgressPreference = 'SilentlyContinue'
                try {
                    [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
                    Invoke-WebRequest -Uri $u -OutFile $tmpArchive -UseBasicParsing -TimeoutSec 90
                } finally {
                    $ProgressPreference = $prevProg
                }
                if ((Test-Path -LiteralPath $tmpArchive) -and ((Get-Item -LiteralPath $tmpArchive).Length -gt 8000000)) {
                    $downloaded = $true
                    break
                }
            }
        } catch {
            Write-Host "  [提示] 下载源失败，尝试下一个镜像: $($_.Exception.Message)" -ForegroundColor Yellow
        }
        Remove-Item -LiteralPath $tmpArchive -Force -ErrorAction SilentlyContinue
    }

    if (-not $downloaded) {
        Write-Host "[警告] 自动下载便携版 Python 失败（可能网络受限）。" -ForegroundColor Yellow
        return $null
    }

    New-Item -ItemType Directory -Force -Path $tmpExtract | Out-Null
    Write-Host "[安装] 正在解压绿色便携版 Python 3.11..." -ForegroundColor Cyan
    try {
        Add-Type -AssemblyName System.IO.Compression.FileSystem
        [System.IO.Compression.ZipFile]::ExtractToDirectory($tmpArchive, $tmpExtract)
    } catch {
        Remove-Item -LiteralPath $tmpArchive -Force -ErrorAction SilentlyContinue
        Remove-Item -LiteralPath $tmpExtract -Recurse -Force -ErrorAction SilentlyContinue
        Write-Host "[警告] 解压便携版 Python 失败: $($_.Exception.Message)" -ForegroundColor Yellow
        return $null
    }
    Remove-Item -LiteralPath $tmpArchive -Force -ErrorAction SilentlyContinue

    # Enable Lib\site-packages & site.main() explicitly in embeddable Python (python311._pth)
    $pthFile = Join-Path $tmpExtract "python311._pth"
    $pthContent = @("python311.zip", ".", "Lib\site-packages", "import site")
    [IO.File]::WriteAllLines($pthFile, $pthContent, [System.Text.Encoding]::ASCII)
    New-Item -ItemType Directory -Force -Path (Join-Path $tmpExtract "Lib\site-packages") | Out-Null

    $stagedPyExe = Join-Path $tmpExtract "python.exe"
    if (-not (Test-Path -LiteralPath $stagedPyExe)) {
        Remove-Item -LiteralPath $tmpExtract -Recurse -Force -ErrorAction SilentlyContinue
        return $null
    }

    # Bootstrap pip cleanly directly from PyPI wheel mirrors (zero dependency on bootstrap.pypa.io;
    # extracts pure-Python py3-none-any.whl directly into Lib\site-packages so python311._pth never blocks PYTHONPATH)
    Write-Host "[安装] 正在初始化独立 pip..." -ForegroundColor Cyan
    $bootScript = Join-Path $tmpExtract "_bootstrap_pip.py"
    @'
import re, sys, urllib.parse, urllib.request, zipfile
from pathlib import Path

mirrors = [
    "https://mirrors.aliyun.com/pypi/simple/pip/",
    "https://mirrors.cloud.tencent.com/pypi/simple/pip/",
    "https://pypi.org/simple/pip/",
]
whl_path = Path(sys.argv[1])
site_pkgs = Path(sys.argv[2])
site_pkgs.mkdir(parents=True, exist_ok=True)

def ver_key(u: str):
    m = re.search(r"pip-(\d+(?:\.\d+)*)-py3-none-any\.whl", u)
    return tuple(int(x) for x in m.group(1).split(".")) if m else ()

for base in mirrors:
    try:
        req = urllib.request.Request(base, headers={"User-Agent": "Mozilla/5.0"})
        with urllib.request.urlopen(req, timeout=15) as r:
            html = r.read().decode("utf-8", errors="replace")
        hrefs = re.findall(r'href="([^"]*pip-\d+(?:\.\d+)*-py3-none-any\.whl[^"]*)"', html)
        if not hrefs:
            continue
        raw_url = max(hrefs, key=ver_key).split("#", 1)[0]
        full_url = urllib.parse.urljoin(base, raw_url)
        with urllib.request.urlopen(urllib.request.Request(full_url, headers={"User-Agent": "Mozilla/5.0"}), timeout=60) as wr:
            whl_path.write_bytes(wr.read())
        if whl_path.stat().st_size > 500_000:
            with zipfile.ZipFile(whl_path, "r") as zf:
                zf.extractall(site_pkgs)
            sys.exit(0)
    except Exception as e:
        print(f"pip mirror {base} failed: {e}", flush=True)
sys.exit(1)
'@ | Set-Content -LiteralPath $bootScript -Encoding UTF8

    $pipWhl = Join-Path $tmpExtract "_pip.whl"
    $sitePkgs = Join-Path $tmpExtract "Lib\site-packages"
    $rcPip = Invoke-Native -Exe $stagedPyExe -Arguments @($bootScript, $pipWhl, $sitePkgs)
    Remove-Item -LiteralPath $bootScript -Force -ErrorAction SilentlyContinue
    Remove-Item -LiteralPath $pipWhl -Force -ErrorAction SilentlyContinue

    if ($rcPip -ne 0 -or ((Invoke-NativeQuiet -Exe $stagedPyExe -Arguments @("-c", "import sys, ssl, pip; raise SystemExit(0 if sys.version_info >= (3, 10) else 1)")) -ne 0)) {
        Remove-Item -LiteralPath $tmpExtract -Recurse -Force -ErrorAction SilentlyContinue
        Write-Host "[警告] 便携版 Python 初始化 pip 失败 (exit $rcPip)。" -ForegroundColor Yellow
        return $null
    }

    Remove-Item -LiteralPath $pyDir -Recurse -Force -ErrorAction SilentlyContinue
    Move-Item -LiteralPath $tmpExtract -Destination $pyDir -Force
    Write-Host "[安装] 绿色便携版 Python 3.11 已就绪: $pyExe" -ForegroundColor Green
    return $pyExe
}

function Install-VenvRequirements {
    param([string]$PyExe, [string]$ReqFile)
    Write-Host "[SA_STAGE] INSTALLING_DEPS"
    Write-Host "[安装] 正在安装依赖 (torch / numpy)，首次下载可能需要 1~3 分钟，请耐心等待..." -ForegroundColor Cyan
    $rc = Invoke-Native -Exe $PyExe -Arguments @("-m", "pip", "install", "--no-warn-script-location", "--timeout", "20", "--retries", "2", "-r", $ReqFile)
    if ($rc -ne 0 -or (-not (Test-PythonHasDeps $PyExe))) {
        $mirrors = @(
            @{ Name = "阿里云镜像"; Url = "https://mirrors.aliyun.com/pypi/simple/"; Host = "mirrors.aliyun.com" },
            @{ Name = "腾讯云镜像"; Url = "https://mirrors.cloud.tencent.com/pypi/simple/"; Host = "mirrors.cloud.tencent.com" },
            @{ Name = "清华镜像";   Url = "https://pypi.tuna.tsinghua.edu.cn/simple"; Host = "pypi.tuna.tsinghua.edu.cn" }
        )
        foreach ($m in $mirrors) {
            Write-Host ""
            Write-Host "[提示] 正在切换至$($m.Name)重试安装 torch / numpy..." -ForegroundColor Yellow
            $rc = Invoke-Native -Exe $PyExe -Arguments @(
                "-m", "pip", "install", "--no-warn-script-location", "--timeout", "25", "--retries", "2", "-r", $ReqFile,
                "-i", $m.Url,
                "--trusted-host", $m.Host
            )
            if ($rc -eq 0 -and (Test-PythonHasDeps $PyExe)) { break }
        }
    }
    if ($rc -ne 0 -or (-not (Test-PythonHasDeps $PyExe))) {
        Write-Host "[SA_STAGE] INSTALL_FAILED"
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
            Write-Host "[SA_STAGE] NO_PYTHON"
            Write-Host "[错误] 指定的 Python 路径不存在: $Explicit" -ForegroundColor Red
            exit 2
        }
        return $Explicit
    }
    if ($env:SPIREADVISOR_PYTHON) {
        if (-not (Test-Path -LiteralPath $env:SPIREADVISOR_PYTHON)) {
            Write-Host "[SA_STAGE] NO_PYTHON"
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

    $userBaseDir = if ($env:SPIREADVISOR_HOME) { $env:SPIREADVISOR_HOME } else { Join-Path $env:USERPROFILE ".spireadvisor" }

    # 1. Check already-ready isolated portable Python 3.11 (~/.spireadvisor/py311/python.exe)
    $portablePy = Join-Path $userBaseDir "py311\python.exe"
    if ((Test-Path -LiteralPath $portablePy) -and (Test-PythonHasDeps $portablePy)) {
        return $portablePy
    }

    # 2. Check already-ready user venv (~/.spireadvisor/venv/Scripts/python.exe)
    $userVenvDir = if ($env:SPIREADVISOR_VENV) { $env:SPIREADVISOR_VENV } else { Join-Path $userBaseDir "venv" }
    $userPy = Join-Path $userVenvDir "Scripts\python.exe"
    if ($env:SPIREADVISOR_FORCE_PORTABLE_PYTHON -ne "1" -and (Test-Path -LiteralPath $userPy)) {
        if (Test-PythonHasDeps $userPy) {
            return $userPy
        }
        $venvAlive = ((Invoke-NativeQuiet -Exe $userPy -Arguments @("-c", "import sys; raise SystemExit(0 if sys.version_info >= (3, 10) else 1)")) -eq 0)
        if ($venvAlive) {
            Write-Host "[提示] 检测到已有虚拟环境缺少 torch/numpy，正在自动补装..." -ForegroundColor Yellow
            Install-VenvRequirements -PyExe $userPy -ReqFile $reqTxt
            return $userPy
        }
        Write-Host "[提示] 检测到已有虚拟环境已失效，正在重建: $userVenvDir" -ForegroundColor Yellow
        Remove-Item -LiteralPath $userVenvDir -Recurse -Force -ErrorAction SilentlyContinue
    }

    # 3. Try system Python 3.10+ (unless forcing portable Python)
    $basePy = if ($env:SPIREADVISOR_FORCE_PORTABLE_PYTHON -eq "1") { $null } else { Find-BasePython }
    if ($basePy) {
        Write-Host "[SA_STAGE] CREATING_VENV"
        Write-Host "[安装] 正在创建独立 Python 虚拟环境: $userVenvDir" -ForegroundColor Cyan
        $venvArgs = @()
        if ($basePy.Count -gt 1) { $venvArgs += $basePy[1..($basePy.Count - 1)] }
        $venvArgs += @("-m", "venv", $userVenvDir)
        $rc = Invoke-Native -Exe $basePy[0] -Arguments $venvArgs
        if ($rc -ne 0 -or (-not (Test-Path -LiteralPath $userPy))) {
            Write-Host "[SA_STAGE] INSTALL_FAILED"
            Write-Host "[错误] 创建虚拟环境失败 (exit $rc): $userVenvDir" -ForegroundColor Red
            exit 1
        }
        Install-VenvRequirements -PyExe $userPy -ReqFile $reqTxt
        return $userPy
    }

    # 4. Zero-Python fallback: auto-download isolated 10.7 MB portable Python 3.11 + pip, install deps directly into it
    $pPy = Install-PortablePython -BaseDir $userBaseDir
    if (-not $pPy) {
        Write-Host "[SA_STAGE] NO_PYTHON"
        Write-Host "[错误] 未检测到可用的 Python 3.10+，且自动下载绿色版 Python 失败！" -ForegroundColor Red
        Write-Host "  1) 请检查网络连接后重试，或手动前往 https://www.python.org/downloads/ 安装 Python 3.11 / 3.12；" -ForegroundColor Yellow
        Write-Host "  2) 安装界面底部务必勾选【Add python.exe to PATH】；" -ForegroundColor Yellow
        Write-Host "  3) 安装完成后点击 HUD【重试】或重新启动游戏即可。" -ForegroundColor Yellow
        Write-Host ""
        [Console]::Error.WriteLine("Python >= 3.10 not found and portable Python download failed. Install Python 3.11/3.12 from https://www.python.org/downloads/ (check 'Add python.exe to PATH') or pass -Python <path\to\python.exe>.")
        exit 2
    }
    Install-VenvRequirements -PyExe $pPy -ReqFile $reqTxt
    return $pPy
}

$pythonExe = Resolve-ServerPython -Explicit $Python

Write-Host "[SA_STAGE] STARTING_SERVER"
$argList = @(
    "-B", $serverPy,
    "--models-dir", $ModelsDir,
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
if ($ParentPid -gt 0) { $argList += @("--parent-pid", "$ParentPid") }
if ($Log) { $argList += @("--log", $Log) }

$exitCode = Invoke-Native -Exe $pythonExe -Arguments $argList
exit $exitCode
