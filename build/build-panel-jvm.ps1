# build\build-panel-jvm.ps1 - builds the Compose control panel.
#
#   powershell -ExecutionPolicy Bypass -File .\build\build-panel-jvm.ps1               # jpackage app image (Windows)
#   powershell -ExecutionPolicy Bypass -File .\build\build-panel-jvm.ps1 -JarOnly      # portable jar set
#   powershell -ExecutionPolicy Bypass -File .\build\build-panel-jvm.ps1 -SkipPackage  # compile only
#
# Output
#   jpackage : <repo>\panel\RDDetRenderStudio.exe   (Windows only, bundles a trimmed JRE)
#   -JarOnly : <repo>\panel-jvm\libs\*.jar + run.sh / run.cmd
#
# The JVM jar set is what macOS and Linux use: GraalVM native images and jpackage images are
# per-OS artefacts, a jar is not. It needs a Java 21+ runtime on the machine.

[CmdletBinding()]
param(
    [string]$Gradle,
    [string]$Jpackage,
    [switch]$SkipPackage,
    [switch]$JarOnly,
    [switch]$FullRuntime
)

. (Join-Path $PSScriptRoot 'common.ps1')

$root = Get-RepoRoot
$studio = Join-Path $root 'studio'
$panel = Join-Path $root 'panel'
$panelJvm = Join-Path $root 'panel-jvm'

if (-not (Test-Path (Join-Path $studio 'build.gradle.kts'))) { Fail "studio project missing at $studio" }

# ---------------------------------------------------------------------------------------------
# 1. locate gradle
# ---------------------------------------------------------------------------------------------
if (-not $Gradle) {
    foreach ($c in @(
        (Join-Path $studio 'gradlew.bat'),
        (Join-Path $root 'tools\gradle-8.13\bin\gradle.bat'),
        (Join-Path $env:USERPROFILE '.gradle\wrapper\dists\gradle-9.1.0-bin\*\gradle-9.1.0\bin\gradle.bat'),
        'C:\Gradle\gradle\bin\gradle.bat'
    )) {
        $hit = Get-ChildItem -Path $c -ErrorAction SilentlyContinue | Select-Object -First 1
        if ($hit) { $Gradle = $hit.FullName; break }
    }
    if (-not $Gradle) {
        $cmd = Get-Command gradle.bat -ErrorAction SilentlyContinue
        if ($cmd) { $Gradle = $cmd.Source }
    }
}
if (-not $Gradle) { Fail 'Gradle not found. Pass -Gradle C:\path\to\gradle.bat (or use studio\gradlew.bat).' }
Write-Ok "gradle: $Gradle"

# ---------------------------------------------------------------------------------------------
# 2. compile + stage jars
# ---------------------------------------------------------------------------------------------
Write-Step 'gradle appLibs'
& $Gradle -p $studio --no-daemon appLibs
if ($LASTEXITCODE -ne 0) { Fail 'gradle appLibs failed' }

$libs = Join-Path $studio 'build\jpackage\libs'
$mainJar = Get-ChildItem $libs -Filter 'detrender-studio-*.jar' -ErrorAction SilentlyContinue | Select-Object -First 1
if (-not $mainJar) { Fail "main jar not found in $libs" }

if ($SkipPackage) { Write-Ok 'compiled'; exit 0 }

# ---------------------------------------------------------------------------------------------
# 3a. portable jar set (macOS / Linux / any JVM)
# ---------------------------------------------------------------------------------------------
if ($JarOnly) {
    Write-Step 'staging the portable jar set'
    if (Test-Path $panelJvm) { Remove-Item $panelJvm -Recurse -Force }
    New-Item -ItemType Directory -Force -Path (Join-Path $panelJvm 'libs') | Out-Null
    Copy-Item (Join-Path $libs '*.jar') (Join-Path $panelJvm 'libs') -Force

    $runSh = @(
        '#!/bin/sh',
        '# RD DetRender Studio - portable launcher (macOS / Linux).',
        '# Needs Java 21+. Set JAVA_HOME, or put a runtime/ folder next to this script.',
        'set -e',
        'DIR=$(cd "$(dirname "$0")" && pwd)',
        'if [ -n "$JAVA_HOME" ] && [ -x "$JAVA_HOME/bin/java" ]; then JAVA="$JAVA_HOME/bin/java"',
        'elif [ -x "$DIR/runtime/bin/java" ]; then JAVA="$DIR/runtime/bin/java"',
        'else JAVA=$(command -v java || true); fi',
        'if [ -z "$JAVA" ]; then echo "Java 21+ is required (set JAVA_HOME or install a JDK)." >&2; exit 1; fi',
        'FLAGS=""',
        'case "$(uname -s)" in Darwin) FLAGS="-XstartOnFirstThread";; esac',
        'exec "$JAVA" $FLAGS -Xmx1536m -cp "$DIR/libs/*" studio.MainKt "$@"'
    )
    # LF only: this file is executed by /bin/sh, and a CRLF shebang fails with a cryptic error.
    [IO.File]::WriteAllText((Join-Path $panelJvm 'run.sh'), (($runSh -join "`n") + "`n"), (New-Object Text.UTF8Encoding($false)))

    $runCmd = @(
        '@echo off',
        'setlocal',
        'set DIR=%~dp0',
        'if defined JAVA_HOME goto havejava',
        'where java >nul 2>nul || (echo Java 21+ is required. & exit /b 1)',
        'set JAVA=java',
        'goto run',
        ':havejava',
        'set JAVA=%JAVA_HOME%\bin\java.exe',
        ':run',
        '"%JAVA%" -Xmx1536m -cp "%DIR%libs\*" studio.MainKt %*'
    )
    [IO.File]::WriteAllLines((Join-Path $panelJvm 'run.cmd'), [string[]]$runCmd, (New-Object Text.ASCIIEncoding))
    Write-Ok "jar panel -> $panelJvm"
    exit 0
}

# ---------------------------------------------------------------------------------------------
# 3b. jpackage app image (Windows)
# ---------------------------------------------------------------------------------------------
if (-not $Jpackage) {
    if ($env:JAVA_HOME) {
        $candidate = Join-Path $env:JAVA_HOME 'bin\jpackage.exe'
        if (Test-Path $candidate) { $Jpackage = $candidate }
    }
}
if (-not $Jpackage) {
    $cmd = Get-Command jpackage.exe -ErrorAction SilentlyContinue
    if ($cmd) { $Jpackage = $cmd.Source }
}
if (-not $Jpackage) { Fail 'jpackage.exe not found. A JDK 17+ is required (pass -Jpackage).' }
Write-Ok "jpackage: $Jpackage"

$out = Join-Path $studio 'build\jpackage\out'
if (Test-Path $out) { Remove-Item $out -Recurse -Force }
New-Item -ItemType Directory -Force -Path $out | Out-Null

$jpArgs = @(
    '--type', 'app-image',
    '--name', 'RDDetRenderStudio',
    '--dest', $out,
    '--input', $libs,
    '--main-jar', $mainJar.Name,
    '--main-class', 'studio.MainKt',
    '--app-version', '1.2.0',
    '--vendor', 'DetRender',
    '--description', 'Rhythm Doctor deterministic render console',
    '--java-options', '-Xmx1536m'
)
if (-not $FullRuntime) {
    $jpArgs += @('--add-modules', 'java.base,java.desktop,java.logging,java.net.http,java.xml,jdk.unsupported,jdk.crypto.ec')
}
Write-Step 'jpackage'
& $Jpackage @jpArgs
if ($LASTEXITCODE -ne 0) { Fail 'jpackage failed' }

$appImage = Join-Path $out 'RDDetRenderStudio'
if (-not (Test-Path (Join-Path $appImage 'RDDetRenderStudio.exe'))) { Fail "app image not found at $appImage" }

Write-Step 'installing into panel\'
if (Test-Path $panel) { Remove-Item $panel -Recurse -Force }
New-Item -ItemType Directory -Force -Path $panel | Out-Null
Copy-Item (Join-Path $appImage '*') $panel -Recurse -Force

$size = (Get-ChildItem $panel -Recurse | Measure-Object -Property Length -Sum).Sum / 1MB
Write-Ok ("panel ready: " + (Join-Path $panel 'RDDetRenderStudio.exe') + (" ({0:N0} MB)" -f $size))
