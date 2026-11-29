# build\build-mod.ps1 - compiles the renderer (RDDetRender.dll) and the on-disk patcher.
#
#   powershell -ExecutionPolicy Bypass -File .\build\build-mod.ps1 -CompileOnly
#   powershell -ExecutionPolicy Bypass -File .\build\build-mod.ps1            # compile + install
#
# Output: build\out\RDDetRender.dll, build\out\RDDetRender.Patcher.exe, build\out\Mono.Cecil.dll
#
# The "on-disk" install rewrites Rhythm Doctor_Data\Managed\Assembly-CSharp.dll and is the
# pre-BepInEx fallback. The normal install path is build\build-bepinex.ps1 (in-memory IL patch).

[CmdletBinding()]
param(
    [string]$Compiler,
    [string]$GameDir,
    [switch]$CompileOnly
)

. (Join-Path $PSScriptRoot 'common.ps1')

$root = Get-RepoRoot
$outDir = Join-Path $root 'build\out'
New-Item -ItemType Directory -Force -Path $outDir | Out-Null

$csc = Resolve-Csc $Compiler
Write-Ok "compiler: $csc"
$fw = Get-NetFrameworkDir

if (-not $CompileOnly) {
    $GameDir = Resolve-GameDir $GameDir
    if (Get-Process -Name 'Rhythm Doctor' -ErrorAction SilentlyContinue) {
        Fail 'Rhythm Doctor is running. Close the game first (the assembly is locked).'
    }
    if (Test-Path (Join-Path $GameDir 'BepInEx\patchers\RDDetRender\RDDetRender.CecilPatcher.dll')) {
        Fail ('The BepInEx build is installed. Use build\build-bepinex.ps1 instead - patching ' +
              'Assembly-CSharp on disk as well would install every hook twice.')
    }
    $managed = Join-Path $GameDir 'Rhythm Doctor_Data\Managed'
} else {
    $GameDir = Resolve-GameDir $GameDir
    $managed = Join-Path $GameDir 'Rhythm Doctor_Data\Managed'
}

# ---------------------------------------------------------------------------------------------
# 1. RDDetRender.dll
# ---------------------------------------------------------------------------------------------
Write-Step 'Compiling RDDetRender.dll'
$modDll = Join-Path $outDir 'RDDetRender.dll'

$refs = @()
Get-ChildItem $managed -Filter *.dll | Where-Object { $_.Name -ne 'RDDetRender.dll' } | ForEach-Object {
    $refs += ('/r:"' + $_.FullName + '"')
}

$modArgs = @(
    '/nologo', '/nostdlib+', '/target:library', '/platform:anycpu', '/langversion:7.3', '/optimize+',
    ('/out:"' + $modDll + '"')
) + $refs + @(
    ('"' + (Join-Path $root 'src\RDDetRender.cs') + '"'),
    ('"' + (Join-Path $root 'src\FramePipeline.cs') + '"'),
    ('"' + (Join-Path $root 'src\StudioGui.cs') + '"'),
    ('"' + (Join-Path $root 'src\StudioLink.cs') + '"'),
    ('"' + (Join-Path $root 'src\SfxBaker.cs') + '"')
)

# ~180 references do not fit on a Windows command line, so feed them through a response file.
$rsp = Join-Path $outDir 'mod.rsp'
[IO.File]::WriteAllLines($rsp, [string[]]$modArgs, (New-Object Text.ASCIIEncoding))
# /noconfig has to sit on the command line - csc ignores it inside a response file.
Invoke-Csc $csc ('/noconfig @"' + $rsp + '"')
if (-not (Test-Path $modDll)) { Fail 'csc reported success but RDDetRender.dll is missing.' }
Write-Ok "built $modDll"

# ---------------------------------------------------------------------------------------------
# 2. Mono.Cecil (needed by the patcher)
# ---------------------------------------------------------------------------------------------
$cecil = Join-Path $outDir 'Mono.Cecil.dll'
if (-not (Test-Path $cecil)) {
    $source = Join-Path $root 'tools\cecil\Mono.Cecil.dll'
    if (Test-Path $source) {
        Copy-Item $source $cecil -Force
    } else {
        Write-Step 'Downloading Mono.Cecil (once)'
        New-Item -ItemType Directory -Force -Path (Join-Path $root 'tools\cecil') | Out-Null
        $nupkg = Join-Path $root 'tools\cecil.zip'
        if (-not (Test-Path $nupkg)) {
            $urls = @(
                'https://api.nuget.org/v3-flatcontainer/mono.cecil/0.11.6/mono.cecil.0.11.6.nupkg',
                'https://nuget.azure.cn/v3-flatcontainer/mono.cecil/0.11.6/mono.cecil.0.11.6.nupkg'
            )
            if (-not (Save-Url $urls $nupkg)) { Fail 'Could not download Mono.Cecil.' }
        }
        if (-not (Expand-Nupkg $nupkg 'lib\net40\Mono.Cecil.dll' $cecil)) { Fail 'Mono.Cecil.dll was not in the package.' }
        Copy-Item $cecil (Join-Path $root 'tools\cecil\Mono.Cecil.dll') -Force
    }
}

# ---------------------------------------------------------------------------------------------
# 3. RDDetRender.Patcher.exe
# ---------------------------------------------------------------------------------------------
Write-Step 'Compiling RDDetRender.Patcher.exe'
$patcherExe = Join-Path $outDir 'RDDetRender.Patcher.exe'
$patchArgs = @(
    '/nologo', '/noconfig', '/nostdlib+', '/target:exe', '/platform:anycpu', '/langversion:7.3', '/optimize+',
    ('/out:"' + $patcherExe + '"'),
    ('/r:"' + (Join-Path $fw 'mscorlib.dll') + '"'),
    ('/r:"' + (Join-Path $fw 'System.dll') + '"'),
    ('/r:"' + (Join-Path $fw 'System.Core.dll') + '"'),
    ('/r:"' + $cecil + '"'),
    ('"' + (Join-Path $root 'src\Patcher.cs') + '"')
)
Invoke-Csc $csc $patchArgs
if (-not (Test-Path $patcherExe)) { Fail 'csc reported success but RDDetRender.Patcher.exe is missing.' }
Write-Ok "built $patcherExe"

if ($CompileOnly) {
    Write-Ok 'compile-only: nothing was installed'
    exit 0
}

# ---------------------------------------------------------------------------------------------
# 4. install
# ---------------------------------------------------------------------------------------------
Write-Step 'Installing into the game'
& $patcherExe --game $GameDir
if ($LASTEXITCODE -ne 0) { Fail "Patcher failed (exit $LASTEXITCODE)." }

if (-not (Test-Path (Join-Path $managed 'RDDetRender.dll'))) { Fail "The patcher did not copy RDDetRender.dll into $managed." }
Write-Ok 'RDDetRender.dll is in Managed\'

$dataDir = Join-Path $GameDir 'Rhythm Doctor_Data'
$sa = Get-Content (Join-Path $dataDir 'ScriptingAssemblies.json') -Raw | ConvertFrom-Json
if ($sa.names -notcontains 'RDDetRender.dll') { Fail 'ScriptingAssemblies.json does not list RDDetRender.dll.' }
Write-Ok 'ScriptingAssemblies.json valid'

Write-Host ''
Write-Host 'Installed (legacy on-disk variant).' -ForegroundColor Green
Write-Host '  1. start Rhythm Doctor and open the level editor'
Write-Host '  2. menu (top-left) -> Deterministic Render'
Write-Host '  Uninstall: powershell -ExecutionPolicy Bypass -File .\uninstall.ps1'
