# uninstall.ps1 - removes RD DetRender (and optionally BepInEx itself).
#
#   powershell -ExecutionPolicy Bypass -File .\uninstall.ps1
#   powershell -ExecutionPolicy Bypass -File .\uninstall.ps1 -RemoveLoader
#   powershell -ExecutionPolicy Bypass -File .\uninstall.ps1 -GameDir "D:\...\Rhythm Doctor"
#
# Only two folders belong to the mod (BepInEx\patchers|plugins\RDDetRender). The two Unity JSON
# files were edited at install time, so the originals (*.detrender_orig) are restored and
# RDDetRender.dll is removed from Managed\.

[CmdletBinding()]
param(
    [string]$GameDir,
    [switch]$RemoveLoader,
    [switch]$KeepManaged
)

$ErrorActionPreference = 'Stop'

function Ok($t) { Write-Host "    $t" -ForegroundColor Green }
function Warn($t) { Write-Host "    $t" -ForegroundColor Yellow }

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
    foreach ($c in $candidates) {
        if (Test-Path (Join-Path $c 'Rhythm Doctor_Data\Managed\Assembly-CSharp.dll')) { return $c }
    }
    return $null
}

if (-not $GameDir) { $GameDir = Find-Game }
if (-not $GameDir) { Write-Host 'Rhythm Doctor not found. Pass -GameDir.' -ForegroundColor Red; exit 1 }
$GameDir = $GameDir.TrimEnd('\')

foreach ($p in (Get-Process -Name 'Rhythm Doctor' -ErrorAction SilentlyContinue)) {
    try {
        if ($p.Path -and ((Split-Path -Parent $p.Path).TrimEnd('\') -eq $GameDir.TrimEnd('\'))) {
            Write-Host 'Close Rhythm Doctor first.' -ForegroundColor Red
            exit 1
        }
    } catch { }
}

$bep = Join-Path $GameDir 'BepInEx'
$data = Join-Path $GameDir 'Rhythm Doctor_Data'

# Standard install: the patcher owns Assembly-CSharp / TempoStudio.Core / DOTween and the two
# Unity JSON files, and it is the only thing that can put the original assemblies back.
$patcher = Join-Path $GameDir 'DetRender\RDDetRender.Patcher.exe'
if (Test-Path $patcher) {
    Write-Host '==> Reverting the on-disk patch' -ForegroundColor Cyan
    & $patcher --uninstall --game $GameDir
    if ($LASTEXITCODE -ne 0) { Write-Host "    patcher --uninstall returned $LASTEXITCODE" -ForegroundColor Yellow }
}

foreach ($t in @((Join-Path $bep 'patchers\RDDetRender'), (Join-Path $bep 'plugins\RDDetRender'))) {
    if (Test-Path $t) { Remove-Item -LiteralPath $t -Recurse -Force; Ok "removed $t" }
    else { Warn "not installed: $t" }
}

$panelJvm = Join-Path $GameDir 'DetRender\panel-jvm'
if (Test-Path $panelJvm) { Remove-Item -LiteralPath $panelJvm -Recurse -Force; Ok 'removed panel-jvm' }

if (-not $KeepManaged) {
    $managedDll = Join-Path $data 'Managed\RDDetRender.dll'
    if (Test-Path $managedDll) { Remove-Item -LiteralPath $managedDll -Force; Ok 'removed Managed\RDDetRender.dll' }

    # restore the two Unity JSON files that install.ps1 edited
    foreach ($name in @('ScriptingAssemblies.json', 'RuntimeInitializeOnLoads.json')) {
        $p = Join-Path $data $name
        if (Test-Path ($p + '.detrender_orig')) {
            Copy-Item ($p + '.detrender_orig') $p -Force
            Remove-Item ($p + '.detrender_orig') -Force
            Ok "restored $name"
        }
    }
}

if ($RemoveLoader) {
    foreach ($name in @('BepInEx', 'doorstop_config.ini', 'winhttp.dll', '.doorstop_version', 'bepinex.bat')) {
        $p = Join-Path $GameDir $name
        if (Test-Path $p) { Remove-Item -LiteralPath $p -Recurse -Force; Ok "removed $name" }
    }
} elseif (Test-Path $bep) {
    Write-Host ''
    Write-Host 'BepInEx itself is still installed (harmless without plugins).' -ForegroundColor Yellow
    Write-Host 'Re-run with -RemoveLoader to delete it too.'
}

Write-Host 'Render output (Documents\Rhythm Doctor\DetRender) was left untouched.' -ForegroundColor Yellow
