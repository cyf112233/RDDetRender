# optional\bepinex\build.ps1 - builds RD DetRender for the BepInEx install mode.
#
#   powershell -ExecutionPolicy Bypass -File .\optional\bepinex\build.ps1
#   powershell -ExecutionPolicy Bypass -File .\optional\bepinex\build.ps1 -CompileOnly
#
# The standard installer patches Rhythm Doctor_Data on disk and does not use BepInEx at all.
# This mode exists for two cases:
#   * the machine already runs other BepInEx mods (RDEditorPlus, ...), so the patch should live
#     in the preloader instead of rewriting files,
#   * macOS / Linux, where running the .NET patcher needs mono but BepInEx's preloader is the
#     natural way in.
#
# Output
#   build\out\bepinex-patcher\RDDetRender.CecilPatcher.dll   in-memory IL patch
#   build\out\bepinex-plugin\RDDetRender.dll                 plugin entry point (Bootstrap.Init)
#   <game>\BepInEx\patchers\RDDetRender\                     installed copies
#   <game>\Rhythm Doctor_Data\Managed\RDDetRender.dll        the assembly the patched IL calls

[CmdletBinding()]
param(
    [string]$Compiler,
    [string]$GameDir,
    [switch]$CompileOnly
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '..\..\build\common.ps1')

$root = Get-RepoRoot
$here = $PSScriptRoot
$GameDir = Resolve-GameDir $GameDir
$managed = Join-Path $GameDir 'Rhythm Doctor_Data\Managed'
$bep = Join-Path $GameDir 'BepInEx'
$core = Join-Path $bep 'core'
$outDir = Join-Path $root 'build\out'

if (-not (Test-Path (Join-Path $core 'BepInEx.dll'))) {
    Fail "BepInEx is not installed in '$GameDir' (no BepInEx\core\BepInEx.dll). Install BepInEx 5.4.x first."
}
if (-not $CompileOnly -and (Get-Process -Name 'Rhythm Doctor' -ErrorAction SilentlyContinue)) { Fail 'Close the game first.' }

$csc = Resolve-Csc $Compiler
$fw = Get-NetFrameworkDir

# ---------------------------------------------------------------------------------------------
# 0. renderer assembly (shared with the standard build)
# ---------------------------------------------------------------------------------------------
if (-not (Test-Path (Join-Path $outDir 'RDDetRender.dll'))) {
    Write-Step 'Building the renderer first'
    & (Join-Path $root 'build\build-mod.ps1') -Compiler $csc -GameDir $GameDir -CompileOnly
    if ($LASTEXITCODE -ne 0) { Fail 'build-mod.ps1 failed' }
}

# ---------------------------------------------------------------------------------------------
# 1. preloader patcher
# ---------------------------------------------------------------------------------------------
Write-Step 'Compiling the BepInEx preloader patcher'
# Single source of truth for the artefact: build\out\bepinex-patcher. The install step copies it
# into the game, so a packaging run (-CompileOnly) never has to touch the game folder.
$patcherDir = Join-Path $outDir 'bepinex-patcher'
New-Item -ItemType Directory -Force -Path $patcherDir | Out-Null

$cecil = Join-Path $core 'Mono.Cecil.dll'
if (-not (Test-Path $cecil)) { $cecil = Join-Path $outDir 'Mono.Cecil.dll' }

$patcherArgs = @(
    '/nologo', '/noconfig', '/nostdlib+', '/target:library', '/platform:anycpu', '/langversion:7.3', '/optimize+',
    ('/out:"' + (Join-Path $patcherDir 'RDDetRender.CecilPatcher.dll') + '"'),
    ('/r:"' + (Join-Path $fw 'mscorlib.dll') + '"'),
    ('/r:"' + (Join-Path $fw 'System.dll') + '"'),
    ('/r:"' + (Join-Path $fw 'System.Core.dll') + '"'),
    ('/r:"' + $cecil + '"'),
    ('"' + (Join-Path $here 'BepInExPatcher.cs') + '"')
)
Invoke-Csc $csc $patcherArgs
Copy-Item $cecil (Join-Path $patcherDir 'Mono.Cecil.dll') -Force
Write-Ok 'patcher -> build\out\bepinex-patcher\'

# ---------------------------------------------------------------------------------------------
# 2. plugin-flavoured renderer
# ---------------------------------------------------------------------------------------------
Write-Step 'Compiling the plugin-flavoured renderer'
$pluginOut = Join-Path $outDir 'bepinex-plugin'
New-Item -ItemType Directory -Force -Path $pluginOut | Out-Null

$refs = @()
Get-ChildItem $managed -Filter *.dll | Where-Object { $_.Name -ne 'RDDetRender.dll' } | ForEach-Object {
    $refs += ('/r:"' + $_.FullName + '"')
}
$refs += ('/r:"' + (Join-Path $core 'BepInEx.dll') + '"')

$pluginArgs = @(
    '/nologo', '/nostdlib+', '/target:library', '/platform:anycpu', '/langversion:7.3', '/optimize+',
    ('/out:"' + (Join-Path $pluginOut 'RDDetRender.dll') + '"')
) + $refs + @(
    ('"' + (Join-Path $root 'src\RDDetRender.cs') + '"'),
    ('"' + (Join-Path $root 'src\FramePipeline.cs') + '"'),
    ('"' + (Join-Path $root 'src\StudioGui.cs') + '"'),
    ('"' + (Join-Path $root 'src\StudioLink.cs') + '"'),
    ('"' + (Join-Path $root 'src\SfxBaker.cs') + '"'),
    ('"' + (Join-Path $here 'BepInExPlugin.cs') + '"')
)
$rsp = Join-Path $outDir 'plugin.rsp'
[IO.File]::WriteAllLines($rsp, [string[]]$pluginArgs, (New-Object Text.ASCIIEncoding))
Invoke-Csc $csc ('/noconfig @"' + $rsp + '"')
Write-Ok 'plugin dll -> build\out\bepinex-plugin\RDDetRender.dll'

if ($CompileOnly) {
    Write-Host ''
    Write-Host 'compile-only: nothing was written into the game folder.' -ForegroundColor Green
    exit 0
}

# ---------------------------------------------------------------------------------------------
# 3. install
#
# The IL patches name RDDetRender.* directly, and Mono resolves that from the folder the patched
# assembly sits in, so Managed\RDDetRender.dll is load-bearing for the Windows path (the plugin
# dll is what macOS/Linux load). A stale copy silently wins, hence the overwrite.
# ---------------------------------------------------------------------------------------------
Write-Step 'Installing'
Copy-Item (Join-Path $outDir 'RDDetRender.dll') (Join-Path $managed 'RDDetRender.dll') -Force
Write-Ok 'mirror  -> Rhythm Doctor_Data\Managed\RDDetRender.dll'

$patcherDst = Join-Path $bep 'patchers\RDDetRender'
New-Item -ItemType Directory -Force -Path $patcherDst | Out-Null
Copy-Item (Join-Path $patcherDir 'RDDetRender.CecilPatcher.dll') $patcherDst -Force
Copy-Item (Join-Path $patcherDir 'Mono.Cecil.dll') $patcherDst -Force

# Windows keeps the plugin folder empty: the renderer is started through the Unity JSON entry, and
# a second entry point would build a second bridge on port 51789.
$stalePlugin = Join-Path $bep 'plugins\RDDetRender'
if (Test-Path $stalePlugin) {
    Remove-Item $stalePlugin -Recurse -Force
    Write-Warn2 'removed BepInEx\plugins\RDDetRender (it would start a second renderer)'
}

'{ "name": "RD Det Render Cecil Patcher", "version": "1.2.0", "author": "DetRender", "description": "In-memory IL patcher for RD DetRender" }' |
    Set-Content -Path (Join-Path $patcherDst 'manifest.json') -Encoding ASCII

Write-Host ''
Write-Host 'DONE (BepInEx mode).' -ForegroundColor Green
Write-Host '  - BepInEx\patchers\RDDetRender              : in-memory clock/audio/hold patch'
Write-Host '  - Rhythm Doctor_Data\Managed\RDDetRender.dll: the copy the patched IL calls into'
