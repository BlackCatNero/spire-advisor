<#
Build SpireAdvisor C# mod into dist\SpireAdvisor\.
NEVER modifies any Slay the Spire 2 installation unless the explicit -Install or -Uninstall switch is passed.

Usage:
    # Build & package only -> dist\SpireAdvisor\
    powershell -ExecutionPolicy Bypass -File scripts\build_mod.ps1

    # Explicitly install into Steam Slay the Spire 2 (or pass -GameDir "<path>")
    powershell -ExecutionPolicy Bypass -File scripts\build_mod.ps1 -Install

    # Explicitly uninstall (<game>\mods\SpireAdvisor only)
    powershell -ExecutionPolicy Bypass -File scripts\build_mod.ps1 -Uninstall
#>
param(
    [switch]$Install,
    [switch]$Uninstall,
    [string]$GameDir = "",
    [switch]$NoBuild,
    [string]$RefsDir = ""
)

$ErrorActionPreference = 'Stop'
$repoDir = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$proj = Join-Path $repoDir 'mod\SpireAdvisor.csproj'
$dist = Join-Path $repoDir 'dist\SpireAdvisor'
$vocabDir = Join-Path $repoDir 'vocab'
$manifest = Join-Path $repoDir 'mod\SpireAdvisor.json'
$GameVersion = 'v0.114.0'

function Find-SteamGame {
    $candidates = @()
    foreach ($key in @('HKCU:\Software\Valve\Steam', 'HKLM:\SOFTWARE\WOW6432Node\Valve\Steam')) {
        $p = (Get-ItemProperty -Path $key -ErrorAction SilentlyContinue)
        if ($p) {
            $root = if ($p.SteamPath) { $p.SteamPath } else { $p.InstallPath }
            if ($root) {
                $candidates += (Join-Path $root 'steamapps\common\Slay the Spire 2')
                $vdf = Join-Path $root 'steamapps\libraryfolders.vdf'
                if (Test-Path -LiteralPath $vdf) {
                    foreach ($m in [regex]::Matches((Get-Content -LiteralPath $vdf -Raw), '"path"\s+"([^"]+)"')) {
                        $candidates += (Join-Path ($m.Groups[1].Value -replace '\\\\', '\') 'steamapps\common\Slay the Spire 2')
                    }
                }
            }
        }
    }
    foreach ($c in $candidates) {
        if (Test-Path -LiteralPath (Join-Path $c 'SlayTheSpire2.exe')) {
            return (Resolve-Path $c).Path
        }
    }
    throw "Steam install of Slay the Spire 2 not found; pass -GameDir '<folder with SlayTheSpire2.exe>'."
}

if (-not $NoBuild -and -not $Uninstall) {
    $buildArgs = @('build', $proj, '-c', 'Release', '-nodeReuse:false', '-p:UseSharedCompilation=false')
    if ($RefsDir) {
        $buildArgs += "-p:Sts2RefsDir=$RefsDir"
    }
    & dotnet @buildArgs | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "dotnet build failed (exit $LASTEXITCODE)" }

    if (Test-Path -LiteralPath $dist) { Remove-Item -LiteralPath $dist -Recurse -Force }
    New-Item -ItemType Directory -Force -Path (Join-Path $dist 'vocab') | Out-Null
    Copy-Item -LiteralPath (Join-Path $repoDir 'mod\bin\Release\net9.0\SpireAdvisor.dll') -Destination $dist
    Copy-Item -LiteralPath $manifest -Destination $dist
    Copy-Item -LiteralPath (Join-Path $vocabDir 'vocab.json') -Destination (Join-Path $dist 'vocab\vocab.json')
    Copy-Item -LiteralPath (Join-Path $vocabDir 'catalog.json') -Destination (Join-Path $dist 'vocab\catalog.json')

    Write-Host "Packaged mod output -> $dist"
    Get-ChildItem -LiteralPath $dist -Recurse -File | ForEach-Object {
        $sha = (Get-FileHash -Algorithm SHA256 -LiteralPath $_.FullName).Hash.ToLower().Substring(0, 16)
        $rel = $_.FullName.Substring($dist.Length + 1)
        Write-Host ("  {0}  {1,10:N0} B  {2}" -f $sha, $_.Length, $rel)
    }
}

if (-not $Install -and -not $Uninstall) {
    return
}

if (-not $GameDir) { $GameDir = Find-SteamGame }
if (-not (Test-Path -LiteralPath (Join-Path $GameDir 'SlayTheSpire2.exe'))) {
    throw "Not a Slay the Spire 2 directory (SlayTheSpire2.exe missing): $GameDir"
}
$modDir = Join-Path $GameDir 'mods\SpireAdvisor'

if ($Uninstall) {
    if (Test-Path -LiteralPath $modDir) {
        Remove-Item -LiteralPath $modDir -Recurse -Force
        Write-Host "Removed $modDir"
    } else {
        Write-Host "Not installed: $modDir"
    }
    return
}

$ri = Get-Content -LiteralPath (Join-Path $GameDir 'release_info.json') -Raw | ConvertFrom-Json
if ($ri.version -ne $GameVersion) {
    throw "Game version mismatch: installed is $($ri.version), this build targets $GameVersion."
}

$keep = $null
$cfgPath = Join-Path $modDir 'SpireAdvisor.config.json'
if (Test-Path -LiteralPath $cfgPath) { $keep = Get-Content -LiteralPath $cfgPath -Raw -Encoding UTF8 }
if (Test-Path -LiteralPath $modDir) { Remove-Item -LiteralPath $modDir -Recurse -Force }
New-Item -ItemType Directory -Force -Path $modDir | Out-Null
Copy-Item -Path (Join-Path $dist '*') -Destination $modDir -Recurse -Force
if ($keep) { [IO.File]::WriteAllText($cfgPath, $keep, (New-Object System.Text.UTF8Encoding($false))) }
Write-Host "Installed SpireAdvisor ($GameVersion) into $modDir"
