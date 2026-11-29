# build_native.ps1 - compiles the Compose console with GraalVM native-image (Liberica NIK, "full" bundle).
#
#   powershell -ExecutionPolicy Bypass -File .\build_native.ps1
#   powershell -ExecutionPolicy Bypass -File .\build_native.ps1 -SkipAgent      # reuse cfg\ metadata
#
# Output: .\panel-native\RDDetRenderStudio.exe + the JDK native DLLs (253 MB, no JRE required)
# The mod prefers this build over the jpackage one in .\panel\.
#
# Why the extra machinery is needed (see README 3.4):
#   * native-image must be told which java.desktop / java.base members the AWT native code reaches
#     through JNI (GetFieldID / GetMethodID). Without that the app dies at Toolkit.<clinit>.
#   * AWT resolves jawt.dll as "<java.home>\bin\jawt.dll"; a native image has no java.home, so the
#     exe sets it at startup to its own folder and we ship bin\jawt.dll next to it.
#   * The reachability metadata (reflection / resources) comes from running the app once under
#     -agentlib:native-image-agent.

[CmdletBinding()]
param(
    [string]$Gradle,
    [string]$NikHome,               # JDK with native-image.cmd; defaults to tools\nik\...
    [int]$HeapMb = 5120,            # 4 GB is not enough for the JNI metadata, 6 GB can hit malloc limits
    [switch]$SkipAgent
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'common.ps1')
$root = Get-RepoRoot
$studio = Join-Path $root 'studio'
$work = Join-Path $root 'tools\nikbuild'
$outDir = Join-Path $root 'panel-native'

function Write-Step($t) { Write-Host "==> $t" -ForegroundColor Cyan }
function Write-Ok($t) { Write-Host "    $t" -ForegroundColor Green }
function Fail($t) { Write-Host "ERROR: $t" -ForegroundColor Red; exit 1 }

# native-image links a console subsystem by default (PE Subsystem=3): double-clicking the exe
# opens a black CMD window and closing it kills the app. The Miuix native-image guide (§6) uses
# these two linker options to produce a GUI-subsystem exe (Subsystem=2). mainCRTStartup is the
# CRT entry that forwards to GraalVM's generated main; see the guide for the LNK2019 fallback.
function Get-PeSubsystem([string]$path) {
    $fs = [System.IO.File]::OpenRead($path)
    try {
        $br = New-Object System.IO.BinaryReader($fs)
        $fs.Position = 0x3c
        $peOff = $br.ReadUInt32()
        $fs.Position = $peOff + 24
        $magic = $br.ReadUInt16()               # 0x20b = PE32+, 0x10b = PE32
        $rel = if ($magic -eq 0x20b) { 68 } else { 60 }
        $fs.Position = $peOff + 24 + $rel
        return $br.ReadUInt16()
    } finally { $fs.Dispose() }
}

# Belt-and-braces fallback: if the linker options did not take effect, patch the two bytes in the
# PE optional header in place. GUI (2) keeps the same CRT entry, so this is safe and deterministic.
function Set-PeSubsystemGui([string]$path) {
    $fs = [System.IO.File]::Open($path, 'Open', 'ReadWrite')
    try {
        $br = New-Object System.IO.BinaryReader($fs)
        $fs.Position = 0x3c
        $peOff = $br.ReadUInt32()
        $fs.Position = $peOff + 24
        $magic = $br.ReadUInt16()
        $rel = if ($magic -eq 0x20b) { 68 } else { 60 }
        $subAbs = $peOff + 24 + $rel
        $fs.Position = $subAbs
        $cur = $br.ReadUInt16()
        if ($cur -ne 2) {
            $bw = New-Object System.IO.BinaryWriter($fs)
            $fs.Position = $subAbs
            $bw.Write([uint16]2)
            $bw.Flush()
        }
        return $cur
    } finally { $fs.Dispose() }
}

# ---------------------------------------------------------------------------------------------
# 1. locate gradle, stage the runtime jars
# ---------------------------------------------------------------------------------------------
if (-not $Gradle) {
    $candidates = @(
        (Join-Path $root 'studio\gradlew.bat'),
        (Join-Path $root 'tools\gradle-8.13\bin\gradle.bat'),
        (Join-Path $env:USERPROFILE '.gradle\wrapper\dists\gradle-9.1.0-bin\*\gradle-9.1.0\bin\gradle.bat')
    )
    foreach ($c in $candidates) {
        $hit = Get-ChildItem -Path $c -ErrorAction SilentlyContinue | Select-Object -First 1
        if ($hit) { $Gradle = $hit.FullName; break }
    }
    if (-not $Gradle) {
        $cmd = Get-Command gradle.bat -ErrorAction SilentlyContinue
        if ($cmd) { $Gradle = $cmd.Source }
    }
}
if (-not $Gradle) { Fail 'Gradle not found. Pass -Gradle C:\path\to\gradle.bat' }

Write-Step 'gradle appLibs'
& $Gradle -p $studio --no-daemon appLibs
if ($LASTEXITCODE -ne 0) { Fail 'gradle appLibs failed' }
$libs = Join-Path $studio 'build\jpackage\libs'
if (-not (Test-Path $libs)) { Fail "runtime jars missing at $libs" }

# ---------------------------------------------------------------------------------------------
# 2. locate Liberica NIK
# ---------------------------------------------------------------------------------------------
if (-not $NikHome) {
    $hit = Get-ChildItem (Join-Path $root 'tools\nik') -Directory -ErrorAction SilentlyContinue |
        Where-Object { Test-Path (Join-Path $_.FullName 'bin\native-image.cmd') } |
        Select-Object -First 1
    if ($hit) { $NikHome = $hit.FullName }
}
if (-not $NikHome -or -not (Test-Path (Join-Path $NikHome 'bin\native-image.cmd'))) {
    Fail @'
Liberica NIK not found. Download the "full" bundle (it is the only one with a complete AWT) and
unzip it into tools\nik\:

  https://github.com/bell-sw/LibericaNIK/releases  ->  bellsoft-liberica-vm-full-openjdk25*-windows-amd64.zip

Mirror that works from CN: https://ghproxy.net/https://github.com/...
'@
}
$java = Join-Path $NikHome 'bin\java.exe'
$nativeImage = Join-Path $NikHome 'bin\native-image.cmd'
Write-Ok "NIK: $NikHome"

# ---------------------------------------------------------------------------------------------
# 3. MSVC environment (native-image needs cl.exe / link.exe / INCLUDE / LIB)
# ---------------------------------------------------------------------------------------------
$vswhere = 'C:\Program Files (x86)\Microsoft Visual Studio\Installer\vswhere.exe'
$vs = $null
if (Test-Path $vswhere) {
    $vs = & $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath 2>$null
}
if (-not $vs) {
    foreach ($p in @('C:\Program Files\Microsoft Visual Studio\2022\Community', 'C:\Program Files\Microsoft Visual Studio\2022\BuildTools')) {
        if (Test-Path (Join-Path $p 'VC\Tools\MSVC')) { $vs = $p; break }
    }
}
if (-not $vs) { Fail 'MSVC not found: install "Desktop development with C++" (VS 2022 or Build Tools).' }

$msvc = Get-ChildItem (Join-Path $vs 'VC\Tools\MSVC') -Directory | Sort-Object Name -Descending | Select-Object -First 1
$kits = 'C:\Program Files (x86)\Windows Kits\10'
$kitVer = Get-ChildItem (Join-Path $kits 'Include') -Directory | Sort-Object Name -Descending | Select-Object -First 1
if (-not $msvc -or -not $kitVer) { Fail 'MSVC toolset or Windows SDK not found.' }

$env:PATH = "$($msvc.FullName)\bin\HostX64\x64;$kits\bin\$($kitVer.Name)\x64;$env:PATH"
$env:INCLUDE = "$($msvc.FullName)\include;$kits\Include\$($kitVer.Name)\ucrt;$kits\Include\$($kitVer.Name)\um;$kits\Include\$($kitVer.Name)\shared;$kits\Include\$($kitVer.Name)\winrt"
$env:LIB = "$($msvc.FullName)\lib\x64;$kits\Lib\$($kitVer.Name)\ucrt\x64;$kits\Lib\$($kitVer.Name)\um\x64"
Write-Ok "MSVC $($msvc.Name) / SDK $($kitVer.Name)"

if (-not (Test-Path $work)) { Fail "helper sources missing at $work" }
Set-Location $work

# ---------------------------------------------------------------------------------------------
# 4. JNI metadata: every native method the JDK's AWT libs and Skiko link against
# ---------------------------------------------------------------------------------------------
Write-Step 'JNI metadata'
& $java GenJni3.java jni-jdk.json java.base java.desktop
if ($LASTEXITCODE -ne 0) { Fail 'JNI metadata for java.base/java.desktop failed' }
& $java GenJniCp.java $libs jni-app.json
if ($LASTEXITCODE -ne 0) { Fail 'JNI metadata for the app jars failed' }

# merge both arrays into one file: native-image accepts a single -H:JNIConfigurationFiles
$jdk = Get-Content jni-jdk.json -Raw
$app = Get-Content jni-app.json -Raw
$merged = '[' + $jdk.Trim().Trim('[', ']') + ',' + $app.Trim().Trim('[', ']') + ']'
[System.IO.File]::WriteAllText((Join-Path $work 'jni-merged.json'), $merged, (New-Object System.Text.UTF8Encoding $false))

# ---------------------------------------------------------------------------------------------
# 5. reachability metadata (reflection + resources) from a real run
# ---------------------------------------------------------------------------------------------
if (-not $SkipAgent) {
    Write-Step 'agent run (collect reflection / resources)'
    if (Test-Path cfg) { Remove-Item cfg -Recurse -Force }
    New-Item -ItemType Directory -Path cfg | Out-Null
    # The agent writes warnings to stderr ("unexpected JNI call ... tracing all subsequent
    # accesses"); with $ErrorActionPreference = 'Stop' PowerShell turns that into a terminating
    # NativeCommandError, so the console's own log output must not be treated as a failure.
    $prevEap = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    & $java '-Dstudio.selftest=6000' '-agentlib:native-image-agent=config-output-dir=cfg' '-cp' "$libs\*" studio.MainKt 2>&1 |
        ForEach-Object { if ("$_".Trim()) { Write-Host ("    " + $_) -ForegroundColor DarkGray } }
    $ErrorActionPreference = $prevEap
    if (-not (Test-Path (Join-Path cfg 'reachability-metadata.json'))) { Fail 'agent produced no metadata' }
    Write-Ok 'metadata collected'
}

# ---------------------------------------------------------------------------------------------
# 6. build
# ---------------------------------------------------------------------------------------------
Write-Step 'native-image'
$cp = (Get-ChildItem $libs -Filter *.jar | ForEach-Object { $_.FullName.Replace('\', '/') }) -join ';'
$argLines = @(
    '-cp', "`"$cp`"",
    '--no-fallback',
    "-J-Xmx${HeapMb}m",
    '-H:+UnlockExperimentalVMOptions',
    '-H:ConfigurationFileDirectories=cfg',
    '-H:JNIConfigurationFiles=jni-merged.json',
    # GUI subsystem: no black console window on double-click (Miuix native-image guide §6).
    '-H:NativeLinkerOption=/SUBSYSTEM:WINDOWS',
    '-H:NativeLinkerOption=/ENTRY:mainCRTStartup',
    '--enable-url-protocols=http,https',
    '--enable-native-access=ALL-UNNAMED',
    '-H:+ReportExceptionStackTraces',
    '-o', 'out/RDDetRenderStudio',
    'studio.MainKt'
)
[System.IO.File]::WriteAllText((Join-Path $work 'native.args'), ($argLines -join "`n"), (New-Object System.Text.UTF8Encoding $false))
if (-not (Test-Path out)) { New-Item -ItemType Directory -Path out | Out-Null }
& $nativeImage '@native.args'
if ($LASTEXITCODE -ne 0) { Fail 'native-image failed (needs ~5 GB free RAM; close the game first)' }

# ---------------------------------------------------------------------------------------------
# 7. install: exe + JDK native libs + <exe dir>\bin\jawt.dll (AWT looks there via java.home)
# ---------------------------------------------------------------------------------------------
Write-Step 'installing into DetRender\panel-native'
$built = Join-Path $work 'out'
if (-not (Test-Path (Join-Path $built 'RDDetRenderStudio.exe'))) { Fail 'exe not produced' }
if (Test-Path $outDir) { Remove-Item $outDir -Recurse -Force }
New-Item -ItemType Directory -Force -Path (Join-Path $outDir 'bin') | Out-Null
Copy-Item (Join-Path $built 'RDDetRenderStudio.exe') $outDir -Force
Copy-Item (Join-Path $built '*.dll') $outDir -Force
Copy-Item (Join-Path $built 'jawt.dll') (Join-Path $outDir 'bin\jawt.dll') -Force

# Verify there is no console window. If the linker options above did not take effect (some NIK
# builds reject /ENTRY:mainCRTStartup), patch the PE header so the result is GUI either way.
$installedExe = Join-Path $outDir 'RDDetRenderStudio.exe'
$subsystem = Get-PeSubsystem $installedExe
if ($subsystem -ne 2) {
    Write-Step "patching exe subsystem $subsystem -> 2 (GUI, no CMD window)"
    Set-PeSubsystemGui $installedExe | Out-Null
}
$subsystem = Get-PeSubsystem $installedExe
if ($subsystem -ne 2) { Fail "exe is still console subsystem ($subsystem)" }
Write-Ok "PE subsystem = $subsystem (GUI, no console window)"

$size = (Get-ChildItem $outDir -Recurse | Measure-Object -Property Length -Sum).Sum / 1MB
Write-Ok ("native panel ready: " + (Join-Path $outDir 'RDDetRenderStudio.exe') + (" ({0:N0} MB)" -f $size))
Write-Host ''
Write-Host 'Run it from the editor menu, or double-click the exe (no Java needed).'
