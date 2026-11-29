# build\build-bepinex.ps1 - builds RD DetRender as a standard BepInEx 5 mod.
#
#   powershell -ExecutionPolicy Bypass -File .\build\build-bepinex.ps1
#   powershell -ExecutionPolicy Bypass -File .\build\build-bepinex.ps1 -GameDir "D:\Steam\...\Rhythm Doctor"
#
# Produces, in the game folder:
#   BepInEx\patchers\RDDetRender\RDDetRender.CecilPatcher.dll  (in-memory IL patcher)
#   Rhythm Doctor_Data\Managed\RDDetRender.dll                 (the assembly the patched IL calls)
#
# Produces, in build\out\:
#   bepinex-patcher\RDDetRender.CecilPatcher.dll
#   bepinex-plugin\RDDetRender.dll      <- plugin-flavoured build for macOS/Linux packages
#
# Assembly-CSharp.dll and the Unity JSON files are NOT touched.

[CmdletBinding()]
param(
    [string]$Compiler,
    [string]$GameDir,
    [switch]$CompileOnly      # produce build\out only; do not touch the game folder
)

. (Join-Path $PSScriptRoot 'common.ps1')

$root = Get-RepoRoot
$GameDir = Resolve-GameDir $GameDir
$managed = Join-Path $GameDir 'Rhythm Doctor_Data\Managed'
$bep = Join-Path $GameDir 'BepInEx'
$core = Join-Path $bep 'core'
$outDir = Join-Path $root 'build\out'

if (-not (Test-Path (Join-Path $core 'BepInEx.dll'))) { Fail "BepInEx is not installed in '$GameDir' (no BepInEx\core\BepInEx.dll)." }
if (-not $CompileOnly -and (Get-Process -Name 'Rhythm Doctor' -ErrorAction SilentlyContinue)) { Fail 'Close the game first.' }

$csc = Resolve-Csc $Compiler
$fw = Get-NetFrameworkDir

# ---------------------------------------------------------------------------------------------
# 0. the renderer itself (build-mod.ps1 also downloads Mono.Cecil on first run)
# ---------------------------------------------------------------------------------------------
if (-not (Test-Path (Join-Path $outDir 'RDDetRender.dll'))) {
    Write-Step 'Building the renderer first'
    & (Join-Path $PSScriptRoot 'build-mod.ps1') -Compiler $csc -GameDir $GameDir -CompileOnly
    if ($LASTEXITCODE -ne 0) { Fail 'build-mod.ps1 failed' }
}

# ---------------------------------------------------------------------------------------------
# 1. preloader patcher
# ---------------------------------------------------------------------------------------------
Write-Step 'Compiling BepInEx preloader patcher'
# -CompileOnly keeps everything inside build\out so packaging does not need the game closed.
$patcherDir = if ($CompileOnly) { Join-Path $outDir 'bepinex-patcher' } else { Join-Path $bep 'patchers\RDDetRender' }
New-Item -ItemType Directory -Force -Path $patcherDir | Out-Null
New-Item -ItemType Directory -Force -Path (Join-Path $outDir 'bepinex-patcher') | Out-Null

$cecil = Join-Path $core 'Mono.Cecil.dll'
if (-not (Test-Path $cecil)) { $cecil = Join-Path $outDir 'Mono.Cecil.dll' }

$patcherArgs = @(
    '/nologo', '/noconfig', '/nostdlib+', '/target:library', '/platform:anycpu', '/langversion:7.3', '/optimize+',
    ('/out:"' + (Join-Path $patcherDir 'RDDetRender.CecilPatcher.dll') + '"'),
    ('/r:"' + (Join-Path $fw 'mscorlib.dll') + '"'),
    ('/r:"' + (Join-Path $fw 'System.dll') + '"'),
    ('/r:"' + (Join-Path $fw 'System.Core.dll') + '"'),
    ('/r:"' + $cecil + '"'),
    ('"' + (Join-Path $root 'src\BepInExPatcher.cs') + '"')
)
Invoke-Csc $csc $patcherArgs
if (-not $CompileOnly) {
    Copy-Item $cecil (Join-Path $patcherDir 'Mono.Cecil.dll') -Force
    Copy-Item (Join-Path $patcherDir 'RDDetRender.CecilPatcher.dll') (Join-Path $outDir 'bepinex-patcher') -Force
    Write-Ok 'patcher -> BepInEx\patchers\RDDetRender\'
} else {
    Write-Ok 'patcher -> build\out\bepinex-patcher\'
}

# ---------------------------------------------------------------------------------------------
# 2. plugin-flavoured renderer (used by the macOS / Linux packages)
#
# Those platforms cannot edit the Unity JSON files as easily, so the renderer is loaded by
# BepInEx as a plugin instead (BepInExPlugin.cs -> Bootstrap.Init). It is the same sources plus
# one file, and the resulting assembly is pure IL, so it runs on Mono unchanged.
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
    ('"' + (Join-Path $root 'src\BepInExPlugin.cs') + '"')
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
# 3. install: mirror the renderer next to the patched assemblies
#
# The IL patches name RDDetRender.* directly, and Mono resolves that from the folder the patched
# assembly sits in, so this copy is load-bearing - a stale copy silently wins.
# ---------------------------------------------------------------------------------------------
Write-Step 'Syncing the mod assembly'
$modSrc = Join-Path $outDir 'RDDetRender.dll'
if (-not (Test-Path $modSrc)) { Fail 'RDDetRender.dll not built - run build\build-mod.ps1 -CompileOnly' }
Copy-Item $modSrc (Join-Path $managed 'RDDetRender.dll') -Force
Write-Ok 'mirror  -> Rhythm Doctor_Data\Managed\RDDetRender.dll'

# A leftover plugin copy brings a second renderer (two bridge servers on port 51789).
$stalePlugin = Join-Path $bep 'plugins\RDDetRender'
if (Test-Path $stalePlugin) {
    Remove-Item $stalePlugin -Recurse -Force
    Write-Warn2 'removed stale BepInEx\plugins\RDDetRender (it would start a second renderer)'
}

'{ "name": "RD Det Render Cecil Patcher", "version": "1.2.0", "author": "DetRender", "description": "In-memory IL patcher for RD DetRender" }' |
    Set-Content -Path (Join-Path $patcherDir 'manifest.json') -Encoding ASCII

Write-Host ''
Write-Host 'DONE.' -ForegroundColor Green
Write-Host '  - BepInEx\patchers\RDDetRender             : in-memory clock/audio/hold patch'
Write-Host '  - Rhythm Doctor_Data\Managed\RDDetRender.dll: the copy the patched IL calls into'
Write-Host '  - the renderer is started by BepInEx, not by a plugin entry point'
