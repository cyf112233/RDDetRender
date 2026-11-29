# install\wire-managed.ps1 - registers the renderer with the Unity player (Windows).
#
#   powershell -ExecutionPolicy Bypass -File .\wire-managed.ps1 -GameDir "C:\...\Rhythm Doctor"
#
# Copying RDDetRender.dll into Rhythm Doctor_Data\Managed is only half the job: Unity loads the
# assembly only if ScriptingAssemblies.json lists it, and calls Bootstrap.Init only if
# RuntimeInitializeOnLoads.json names it. Both edits are idempotent.
#
# macOS/Linux use the BepInEx plugin entry point instead (see install.sh), because those players
# read the same JSON files but BepInEx already gives us a load order we can rely on.

[CmdletBinding()]
param(
    [string]$GameDir
)

$ErrorActionPreference = 'Stop'

$here = $PSScriptRoot
if (-not $GameDir) {
    # shipped at the game root by the release zip
    if (Test-Path (Join-Path $here 'Rhythm Doctor_Data\Managed')) { $GameDir = $here }
}
if (-not $GameDir) { throw 'Pass -GameDir "<path to Rhythm Doctor>"' }
$GameDir = $GameDir.TrimEnd('\')

$managed = Join-Path $GameDir 'Rhythm Doctor_Data\Managed'
$data = Join-Path $GameDir 'Rhythm Doctor_Data'
if (-not (Test-Path (Join-Path $managed 'Assembly-CSharp.dll'))) {
    throw "Rhythm Doctor not found at '$GameDir'"
}

function Ok($t) { Write-Host "    $t" -ForegroundColor Green }
function Step($t) { Write-Host "==> $t" -ForegroundColor Cyan }

# ---------------------------------------------------------------------------------------------
# 1. the assembly itself
# ---------------------------------------------------------------------------------------------
$src = Join-Path $managed 'RDDetRender.dll'
if (-not (Test-Path $src)) { $src = Join-Path $GameDir 'DetRender\RDDetRender.dll' }
if (-not (Test-Path $src)) { throw 'RDDetRender.dll is missing (expected in DetRender\ or Managed\)' }

$dst = Join-Path $managed 'RDDetRender.dll'
if ((Resolve-Path $src).Path -ne $dst) {
    Copy-Item $src $dst -Force
    Ok 'copied RDDetRender.dll into Managed\'
} else {
    Ok 'RDDetRender.dll already in Managed\'
}

# ---------------------------------------------------------------------------------------------
# 2. ScriptingAssemblies.json  (names[k] -> types[k] == 16 for user assemblies)
# ---------------------------------------------------------------------------------------------
Step 'ScriptingAssemblies.json'
$saPath = Join-Path $data 'ScriptingAssemblies.json'
if (-not (Test-Path ($saPath + '.detrender_orig'))) { Copy-Item $saPath ($saPath + '.detrender_orig') -Force }
$sa = Get-Content -LiteralPath $saPath -Raw -Encoding UTF8 | ConvertFrom-Json
$names = New-Object System.Collections.ArrayList
$types = New-Object System.Collections.ArrayList
for ($i = 0; $i -lt $sa.names.Count; $i++) { [void]$names.Add($sa.names[$i]); [void]$types.Add($sa.types[$i]) }

$idx = $names.IndexOf('RDDetRender.dll')
if ($idx -lt 0) {
    [void]$names.Add('RDDetRender.dll')
    [void]$types.Add(16)
} elseif ($types[$idx] -ne 16) {
    $types[$idx] = 16
}
if ($names.Count -ne $types.Count) { throw 'ScriptingAssemblies.json: names/types length mismatch' }
# UTF-8 *without* BOM: Unity 6 parses these two files before the managed runtime is up, and a BOM
# there kills the process in "Begin MonoManager ReloadAssembly" with a mono-internals stack trace.
$saJson = @{ names = @($names); types = @($types) } | ConvertTo-Json -Depth 5
[IO.File]::WriteAllText($saPath, $saJson, (New-Object System.Text.UTF8Encoding($false)))
Ok ("registered (assembly count: " + $names.Count + ")")

# ---------------------------------------------------------------------------------------------
# 3. RuntimeInitializeOnLoads.json  (calls RDDetRender.Bootstrap.Init on startup)
# ---------------------------------------------------------------------------------------------
Step 'RuntimeInitializeOnLoads.json'
$riPath = Join-Path $data 'RuntimeInitializeOnLoads.json'
if (-not (Test-Path ($riPath + '.detrender_orig'))) { Copy-Item $riPath ($riPath + '.detrender_orig') -Force }
$ri = Get-Content -LiteralPath $riPath -Raw -Encoding UTF8 | ConvertFrom-Json
$list = New-Object System.Collections.ArrayList
foreach ($e in $ri.root) { [void]$list.Add($e) }

$has = $false
foreach ($e in $list) {
    if ($e.assemblyName -eq 'RDDetRender' -and $e.className -eq 'Bootstrap' -and $e.methodName -eq 'Init') { $has = $true }
}
if (-not $has) {
    [void]$list.Add([pscustomobject]@{
        assemblyName = 'RDDetRender'
        nameSpace    = 'RDDetRender'
        className    = 'Bootstrap'
        methodName   = 'Init'
        loadTypes    = 1
        isUnityClass = $false
    })
}
$riJson = @{ root = @($list) } | ConvertTo-Json -Depth 6
[IO.File]::WriteAllText($riPath, $riJson, (New-Object System.Text.UTF8Encoding($false)))
Ok ("Bootstrap.Init registered (entry count: " + $list.Count + ")")
