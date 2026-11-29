# install.ps1 - one-command installer for RD DetRender on Windows.
#
#   irm https://github.com/cyf112233/RDDetRender/raw/main/install.ps1 | iex
#
#   powershell -ExecutionPolicy Bypass -File .\install.ps1                     # auto-detect the game
#   powershell -ExecutionPolicy Bypass -File .\install.ps1 -GameDir "D:\...\Rhythm Doctor"
#   powershell -ExecutionPolicy Bypass -File .\install.ps1 -Jvm                # ship the jpackage panel
#   powershell -ExecutionPolicy Bypass -File .\install.ps1 -BepInEx            # BepInEx mode (other mods)
#   powershell -ExecutionPolicy Bypass -File .\install.ps1 -FromZip .\release\RDDetRender-1.2.0-win64-native.zip
#
# What it does
#   1. finds Rhythm Doctor (Steam registry + libraryfolders.vdf)
#   2. downloads the release zip (renderer + ffmpeg + panel; the BepInEx variant adds the loader)
#   3. merges it into the game folder
#   4. standard mode: runs DetRender\RDDetRender.Patcher.exe, which patches Assembly-CSharp,
#      TempoStudio.Core and DOTween on disk and registers the renderer in the two Unity JSON files
#      BepInEx mode:  runs wire-managed.ps1 instead; the preloader patches in memory
#
# Uninstall with uninstall.ps1.

[CmdletBinding()]
param(
    [string]$GameDir,
    [string]$Version = 'latest',
    [switch]$Jvm,
    [switch]$BepInEx,
    [string]$FromZip,
    [string]$Repo = 'cyf112233/RDDetRender'
)

$ErrorActionPreference = 'Stop'
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

$AppVersion = '1.2.0'

function Step($t) { Write-Host "==> $t" -ForegroundColor Cyan }
function Ok($t)   { Write-Host "    $t" -ForegroundColor Green }
function Warn($t) { Write-Host "    $t" -ForegroundColor Yellow }
function Die($t)  { Write-Host "ERROR: $t" -ForegroundColor Red; exit 1 }

Write-Host ''
Write-Host '  RD DetRender installer' -ForegroundColor Cyan
Write-Host '  deterministic offline renderer for the Rhythm Doctor level editor'
Write-Host ''

# ---------------------------------------------------------------------------------------------
# 1. game folder
# ---------------------------------------------------------------------------------------------
function Find-Game {
    $candidates = New-Object System.Collections.Generic.List[string]
    foreach ($key in @('HKCU:\Software\Valve\Steam', 'HKLM:\SOFTWARE\WOW6432Node\Valve\Steam', 'HKLM:\SOFTWARE\Valve\Steam')) {
        foreach ($name in @('SteamPath', 'InstallPath')) {
            try {
                $v = (Get-ItemProperty -Path $key -Name $name -ErrorAction Stop).$name
                if ($v) {
                    $r = $v -replace '/', '\'
                    $vdf = Join-Path $r 'steamapps\libraryfolders.vdf'
                    if (Test-Path $vdf) {
                        foreach ($m in [regex]::Matches((Get-Content -LiteralPath $vdf -Raw), '"path"\s+"([^"]+)"')) {
                            $candidates.Add((Join-Path ($m.Groups[1].Value -replace '\\\\', '\') 'steamapps\common\Rhythm Doctor'))
                        }
                    }
                    $candidates.Add((Join-Path $r 'steamapps\common\Rhythm Doctor'))
                }
            } catch { }
        }
    }
    foreach ($drive in @('C:', 'D:', 'E:', 'F:', 'G:')) {
        foreach ($base in @('Steam', 'SteamLibrary', 'Games\Steam', 'Program Files (x86)\Steam', 'Program Files\Steam')) {
            $candidates.Add((Join-Path ($drive + '\') (Join-Path $base 'steamapps\common\Rhythm Doctor')))
        }
    }
    foreach ($c in $candidates) {
        if (Test-Path (Join-Path $c 'Rhythm Doctor_Data\Managed\Assembly-CSharp.dll')) { return $c }
    }
    return $null
}

if ($GameDir) {
    $GameDir = $GameDir.TrimEnd('\')
} else {
    Step 'Looking for Rhythm Doctor'
    $GameDir = Find-Game
    if (-not $GameDir) { Die 'Rhythm Doctor was not found. Pass -GameDir "D:\path\to\Rhythm Doctor".' }
}
if (-not (Test-Path (Join-Path $GameDir 'Rhythm Doctor_Data\Managed\Assembly-CSharp.dll'))) {
    Die "'$GameDir' does not look like Rhythm Doctor (no Rhythm Doctor_Data\Managed\Assembly-CSharp.dll)."
}
Ok $GameDir

function Check-NotRunning([string]$Dir) {
    # Compare the process path with the target folder: another copy of the game elsewhere must
    # not block the install, and the running copy would lock the assembly we need to replace.
    foreach ($p in (Get-Process -Name 'Rhythm Doctor' -ErrorAction SilentlyContinue)) {
        try {
            $exe = $p.Path
            if ($exe -and ((Split-Path -Parent $exe).TrimEnd('\') -eq $Dir.TrimEnd('\'))) {
                Die 'Rhythm Doctor is running from that folder. Close it first.'
            }
        } catch { }
    }
}

Check-NotRunning $GameDir

$data = Join-Path $GameDir 'Rhythm Doctor_Data'
$bep = Join-Path $GameDir 'BepInEx'

# ---------------------------------------------------------------------------------------------
# 2. fetch the release zip
# ---------------------------------------------------------------------------------------------
$variant = if ($BepInEx) { 'win64-bepinex' } elseif ($Jvm) { 'win64-jvm' } else { 'win64-native' }
$asset = "RDDetRender-$AppVersion-$variant.zip"

$tmpRoot = Join-Path $env:TEMP ('rddetrender_' + [Guid]::NewGuid().ToString('N').Substring(0, 8))
New-Item -ItemType Directory -Force -Path $tmpRoot | Out-Null
$zip = Join-Path $tmpRoot $asset

if ($FromZip) {
    Step 'Using the local package'
    if (-not (Test-Path $FromZip)) { Die "not found: $FromZip" }
    Copy-Item $FromZip $zip -Force
} else {
    $urls = @()
    if ($Version -eq 'latest') {
        $urls += "https://github.com/$Repo/releases/latest/download/$asset"
        $urls += "https://gh-proxy.com/https://github.com/$Repo/releases/latest/download/$asset"
    } else {
        $urls += "https://github.com/$Repo/releases/download/v$Version/$asset"
        $urls += "https://gh-proxy.com/https://github.com/$Repo/releases/download/v$Version/$asset"
    }
    Step "Downloading $asset"
    $ok = $false
    foreach ($u in $urls) {
        try {
            Write-Host "    GET $u"
            Invoke-WebRequest -Uri $u -OutFile $zip -UseBasicParsing -TimeoutSec 900
            if ((Get-Item $zip).Length -gt 1000) { $ok = $true; break }
        } catch {
            Warn "failed: $($_.Exception.Message)"
        }
    }
    if (-not $ok) { Die "Could not download $asset from $Repo. Check the release exists, or use -FromZip." }
    Ok ("downloaded " + [math]::Round((Get-Item $zip).Length / 1MB, 1) + ' MB')
}

# ---------------------------------------------------------------------------------------------
# 3. merge into the game folder
# ---------------------------------------------------------------------------------------------
Step 'Extracting into the game folder'
$stage = Join-Path $tmpRoot 'stage'
New-Item -ItemType Directory -Force -Path $stage | Out-Null
Expand-Archive -LiteralPath $zip -DestinationPath $stage -Force

function Merge-Tree([string]$From, [string]$To) {
    New-Item -ItemType Directory -Force -Path $To | Out-Null
    Get-ChildItem -LiteralPath $From -Force | ForEach-Object {
        $target = Join-Path $To $_.Name
        if ($_.PSIsContainer) {
            Merge-Tree $_.FullName $target
        } else {
            Copy-Item -LiteralPath $_.FullName -Destination $target -Force
        }
    }
}
Merge-Tree $stage $GameDir
Ok 'merged (DetRender assets, panel)'

# ---------------------------------------------------------------------------------------------
# 4. apply the patch
#
# Standard: the .NET patcher rewrites Rhythm Doctor_Data on disk. No loader, no BepInEx - this is
# the same code path the mod has always used, and it works with no other mod installed.
# -BepInEx: BepInEx preloader does the same rewriting in memory, for machines that already run
# other BepInEx mods (the on-disk patch would fight with them).
# ---------------------------------------------------------------------------------------------
if ($BepInEx) {
    Step 'Registering the renderer with the Unity player'
    $wire = Join-Path $GameDir 'wire-managed.ps1'
    if (-not (Test-Path $wire)) { Die 'wire-managed.ps1 was not in the package.' }
    & powershell -NoProfile -ExecutionPolicy Bypass -File $wire -GameDir $GameDir
    if ($LASTEXITCODE -ne 0) { Die 'wire-managed.ps1 failed.' }
} else {
    Step 'Patching Rhythm Doctor_Data'
    $patcher = Join-Path $GameDir 'DetRender\RDDetRender.Patcher.exe'
    if (-not (Test-Path $patcher)) { Die "the package did not contain $patcher" }
    & $patcher --game $GameDir
    if ($LASTEXITCODE -ne 0) { Die "RDDetRender.Patcher.exe failed (exit $LASTEXITCODE)." }
}

# ---------------------------------------------------------------------------------------------
# 5. verify
# ---------------------------------------------------------------------------------------------
Step 'Checking the installation'
$checks = @(
    @{ Path = (Join-Path $data 'Managed\RDDetRender.dll');               What = 'renderer assembly' },
    @{ Path = (Join-Path $data 'Managed\Assembly-CSharp.dll.detrender_orig'); What = 'Assembly-CSharp backup' },
    @{ Path = (Join-Path $GameDir 'DetRender\tools\ffmpeg\ffmpeg.exe');  What = 'ffmpeg' }
)
if ($BepInEx) {
    $checks += @{ Path = (Join-Path $bep 'core\BepInEx.dll'); What = 'BepInEx core' }
    $checks += @{ Path = (Join-Path $bep 'patchers\RDDetRender\RDDetRender.CecilPatcher.dll'); What = 'IL patcher' }
    $checks += @{ Path = (Join-Path $GameDir 'winhttp.dll'); What = 'Doorstop proxy' }
} else {
    $checks += @{ Path = (Join-Path $GameDir 'DetRender\RDDetRender.Patcher.exe'); What = 'disk patcher' }
}
$missing = 0
foreach ($c in $checks) {
    if (Test-Path $c.Path) { Ok $c.What } else { Warn ("missing: " + $c.What); $missing++ }
}

$panelDirs = @('DetRender\panel-native', 'DetRender\panel')
$panelOk = $false
foreach ($d in $panelDirs) {
    if (Test-Path (Join-Path $GameDir (Join-Path $d 'RDDetRenderStudio.exe'))) { Ok ('panel: ' + $d); $panelOk = $true; break }
}
if (-not $panelOk) { Warn 'no panel found (the editor menu will report "studio is missing")'; $missing++ }

Remove-Item $tmpRoot -Recurse -Force -ErrorAction SilentlyContinue

Write-Host ''
if ($missing -gt 0) {
    Write-Host "Installed with $missing warning(s)." -ForegroundColor Yellow
} else {
    Write-Host 'Installed.' -ForegroundColor Green
}
Write-Host '  1. start Rhythm Doctor and open the level editor'
Write-Host '  2. top-left menu -> Deterministic Render'
Write-Host '  3. pick fps / scale / bitrate, press Start'
Write-Host ''
Write-Host '  Output : Documents\Rhythm Doctor\DetRender\<level>_<timestamp>\out.mp4'
Write-Host '  Log    : <game>\DetRender\log.txt'
Write-Host '  Remove : powershell -ExecutionPolicy Bypass -File .\uninstall.ps1'
