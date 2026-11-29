<#
Package SpireAdvisor into a ready-to-upload Steam Workshop workspace at workshop\upload\
compatible with Mega Crit's official sts2-mod-uploader (ModUploader.exe).

Output layout:
    workshop\upload\
        workshop.json          # Steam Workshop metadata (rendered from workshop.template.json + description)
        image.png              # Steam Workshop preview image (< 1 MB, copied from workshop\images\workshop_cover.png)
        mod_id.txt             # Preserved automatically if already present from a previous upload
        content\               # Exact mod payload uploaded to Steam Workshop
            SpireAdvisor.dll
            SpireAdvisor.json
            vocab\
                vocab.json
                catalog.json

Usage:
    powershell -ExecutionPolicy Bypass -File scripts\package_workshop.ps1
    powershell -ExecutionPolicy Bypass -File scripts\package_workshop.ps1 -DescriptionLang zh -Visibility public
#>
param(
    [switch]$NoBuild,
    [ValidateSet("zh", "en", "both")][string]$DescriptionLang = "zh",
    [ValidateSet("unchanged", "private", "friends_only", "public", "unlisted")][string]$Visibility = "unchanged",
    [string]$ChangeNote = "v1.4.0: Zero-install Workshop experience! Bundled local Python inference server auto-starts on game launch and auto-stops cleanly on game exit (with parent-PID watchdog); automatically downloads an isolated ~24 MB portable Python 3.11 runtime if Python is not installed; adds HUD/F11 Open Models Folder & Download buttons and hot-detects newly dropped .pt weights without restarting the game."
)

$ErrorActionPreference = 'Stop'
$repoDir = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$buildScript = Join-Path $PSScriptRoot 'build_mod.ps1'
$distDir = Join-Path $repoDir 'dist\SpireAdvisor'
$workshopDir = Join-Path $repoDir 'workshop'
$uploadDir = Join-Path $workshopDir 'upload'
$contentDir = Join-Path $uploadDir 'content'
$previewsDir = Join-Path $uploadDir 'previews'
$coverSrc = Join-Path $workshopDir 'images\workshop_cover.png'
$bannerSrc = Join-Path $workshopDir 'images\workshop_banner_16x9.png'
$templatePath = Join-Path $workshopDir 'workshop.template.json'
$descZhPath = Join-Path $workshopDir 'description_zh.txt'
$descEnPath = Join-Path $workshopDir 'description_en.txt'
$descPaths = switch ($DescriptionLang) {
    'both' { @($descZhPath, $descEnPath) }
    'zh'   { @($descZhPath) }
    'en'   { @($descEnPath) }
}

if (-not $NoBuild) {
    & $buildScript
    if ($LASTEXITCODE -ne 0) { throw "build_mod.ps1 failed" }
}

foreach ($req in (@(
    (Join-Path $distDir 'SpireAdvisor.dll'),
    (Join-Path $distDir 'SpireAdvisor.json'),
    (Join-Path $distDir 'vocab\vocab.json'),
    (Join-Path $distDir 'vocab\catalog.json'),
    (Join-Path $distDir 'vocab\removal-ratings.json'),
    (Join-Path $distDir 'vocab\fair-localization-eng.json'),
    (Join-Path $distDir 'vocab\v01131\vocab.json'),
    (Join-Path $distDir 'server\advisor_server.py'),
    (Join-Path $distDir 'server\start_server.ps1'),
    (Join-Path $distDir 'server\start_server.sh'),
    $templatePath
) + $descPaths)) {
    if (-not (Test-Path -LiteralPath $req)) {
        throw "Required Workshop packaging input missing: $req"
    }
}

# Validate ModManifest schema against STS2 v0.114.0 rules
$manifestObj = Get-Content -LiteralPath (Join-Path $distDir 'SpireAdvisor.json') -Raw | ConvertFrom-Json
if ([string]::IsNullOrWhiteSpace($manifestObj.id)) { throw "SpireAdvisor.json missing required 'id'" }
if ($manifestObj.has_dll -ne $true) { throw "SpireAdvisor.json must set has_dll=true" }
$expectedDll = Join-Path $distDir ($manifestObj.id + ".dll")
if (-not (Test-Path -LiteralPath $expectedDll)) { throw "Expected DLL matching manifest id not found: $expectedDll" }

# Preserve existing mod_id.txt if this workspace was already uploaded once
$modIdPath = Join-Path $uploadDir 'mod_id.txt'
$savedModId = if (Test-Path -LiteralPath $modIdPath) { Get-Content -LiteralPath $modIdPath -Raw } else { $null }

if (Test-Path -LiteralPath $contentDir) { Remove-Item -LiteralPath $contentDir -Recurse -Force }
New-Item -ItemType Directory -Force -Path $contentDir | Out-Null
Copy-Item -Path (Join-Path $distDir '*') -Destination $contentDir -Recurse -Force

# Render workshop.json from template + selected BBCode description
$utf8NoBom = New-Object System.Text.UTF8Encoding($false)
$wsObj = Get-Content -LiteralPath $templatePath -Raw -Encoding UTF8 | ConvertFrom-Json
$descParts = foreach ($dp in $descPaths) { [IO.File]::ReadAllText($dp, $utf8NoBom).Trim() }
$descText = $descParts -join "`n`n[hr][/hr]`n`n"
$descBytes = $utf8NoBom.GetByteCount($descText)
if ($descBytes -gt 8000) {
    throw "Workshop description exceeds Steam's 8000 UTF-8 byte limit ($descBytes bytes, $($descText.Length) chars)"
}
$wsObj.description = $descText
if ($Visibility -eq 'unchanged') {
    if ($null -ne $savedModId) {
        $wsObj.visibility = $null
    } else {
        $wsObj.visibility = "private"
    }
} else {
    $wsObj.visibility = $Visibility
}
$wsObj.changeNote = $ChangeNote
$wsJson = $wsObj | ConvertTo-Json -Depth 6
[IO.File]::WriteAllText((Join-Path $uploadDir 'workshop.json'), $wsJson + "`n", $utf8NoBom)

# Copy preview cover image and enforce Steam's strict < 1 MB limit
if (Test-Path -LiteralPath $coverSrc) {
    $coverItem = Get-Item -LiteralPath $coverSrc
    if ($coverItem.Length -ge 1048576) {
        throw "Workshop preview image exceeds Steam's 1 MB limit ($($coverItem.Length) bytes): $coverSrc"
    }
    Copy-Item -LiteralPath $coverSrc -Destination (Join-Path $uploadDir 'image.png') -Force
} else {
    Write-Warning "Cover image not found at $coverSrc; add workshop\images\workshop_cover.png (< 1 MB) before uploading."
}

# Copy optional additional preview gallery images into previews/ (natively uploaded by ModUploader v0.2.0)
if (Test-Path -LiteralPath $bannerSrc) {
    $bannerItem = Get-Item -LiteralPath $bannerSrc
    if ($bannerItem.Length -ge 1048576) {
        throw "Workshop gallery banner exceeds Steam's 1 MB limit ($($bannerItem.Length) bytes): $bannerSrc"
    }
    if (Test-Path -LiteralPath $previewsDir) { Remove-Item -LiteralPath $previewsDir -Recurse -Force }
    New-Item -ItemType Directory -Force -Path $previewsDir | Out-Null
    Copy-Item -LiteralPath $bannerSrc -Destination (Join-Path $previewsDir '01_showcase.png') -Force
}

if ($null -ne $savedModId) {
    [IO.File]::WriteAllText($modIdPath, $savedModId, $utf8NoBom)
}

# Report packaged summary
$contentFiles = Get-ChildItem -LiteralPath $contentDir -Recurse -File
$contentBytes = ($contentFiles | Measure-Object -Property Length -Sum).Sum
Write-Host ""
Write-Host "Steam Workshop workspace ready -> $uploadDir"
Write-Host ("  content/ : {0} files ({1:N2} MiB)" -f $contentFiles.Count, ($contentBytes / 1MB))
foreach ($f in $contentFiles) {
    $rel = $f.FullName.Substring($uploadDir.Length + 1)
    Write-Host ("    {0,10:N0} B  {1}" -f $f.Length, $rel)
}
foreach ($top in @('workshop.json', 'image.png', 'mod_id.txt')) {
    $p = Join-Path $uploadDir $top
    if (Test-Path -LiteralPath $p) {
        $item = Get-Item -LiteralPath $p
        Write-Host ("  {0,-14} {1,10:N0} B" -f $top, $item.Length)
    }
}
Write-Host ""
Write-Host "Next step: run Mega Crit's sts2-mod-uploader:"
Write-Host "  ModUploader.exe upload -w `"$uploadDir`""
