# build\pack-release.ps1 - builds the release assets that install.ps1 / install.sh download.
#
#   powershell -ExecutionPolicy Bypass -File .\build\pack-release.ps1                 # build + pack
#   powershell -ExecutionPolicy Bypass -File .\build\pack-release.ps1 -SkipBuild      # pack what is there
#   powershell -ExecutionPolicy Bypass -File .\build\pack-release.ps1 -OutDir .\release
#
# Assets
#   RDDetRender-<ver>-win64-native.zip   Windows: BepInEx + mod + ffmpeg + GraalVM native panel
#   RDDetRender-<ver>-win64-jvm.zip      Windows: same, but the jpackage panel (trimmed JRE)
#   RDDetRender-<ver>-jvm.zip            macOS/Linux: mod + plugin dll + panel-jvm (needs Java 21+)
#
# The zip is laid out for "extract into the game folder"; install.ps1 then runs wire-managed.ps1
# so that Unity actually loads the renderer assembly.

[CmdletBinding()]
param(
    [string]$Version = '1.2.0',
    [string]$GameDir,
    [string]$OutDir,
    [switch]$SkipBuild,
    [switch]$SkipWindows,
    [switch]$SkipJvm
)

. (Join-Path $PSScriptRoot 'common.ps1')

$root = Get-RepoRoot
if (-not $OutDir) { $OutDir = Join-Path $root 'release' }
New-Item -ItemType Directory -Force -Path $OutDir | Out-Null

# ---------------------------------------------------------------------------------------------
# 0. build everything that goes in
# ---------------------------------------------------------------------------------------------
if (-not $SkipBuild) {
    Write-Step 'Building the mod'
    # -CompileOnly: packaging must not need the game closed. Run build\build-bepinex.ps1 on its
    # own to refresh the install in the game folder.
    & (Join-Path $PSScriptRoot 'build-bepinex.ps1') -GameDir $GameDir -CompileOnly
    if ($LASTEXITCODE -ne 0) { Fail 'build-bepinex.ps1 failed' }
}

$out = Join-Path $root 'build\out'
$modDll      = Join-Path $out 'RDDetRender.dll'
$patcherDll  = Join-Path $out 'bepinex-patcher\RDDetRender.CecilPatcher.dll'
$pluginDll   = Join-Path $out 'bepinex-plugin\RDDetRender.dll'
$panelNative = Join-Path $root 'panel-native'
$panelJvmExe = Join-Path $root 'panel'
$panelJvmJar = Join-Path $root 'panel-jvm'

foreach ($p in @($modDll, $patcherDll, $pluginDll)) {
    if (-not (Test-Path $p)) { Fail "missing build output: $p (run build\build-bepinex.ps1)" }
}

# ---------------------------------------------------------------------------------------------
# helpers
# ---------------------------------------------------------------------------------------------
$stageRoot = Join-Path $env:TEMP ('rdpack_' + [Guid]::NewGuid().ToString('N').Substring(0, 8))
New-Item -ItemType Directory -Force -Path $stageRoot | Out-Null

function New-Stage([string]$name) {
    $dir = Join-Path $stageRoot $name
    New-Item -ItemType Directory -Force -Path $dir | Out-Null
    return $dir
}

function Copy-Tree([string]$from, [string]$to) {
    New-Item -ItemType Directory -Force -Path $to | Out-Null
    Copy-Item -Path (Join-Path $from '*') -Destination $to -Recurse -Force
}

function Write-Notes([string]$dir, [string[]]$lines) {
    [IO.File]::WriteAllLines((Join-Path $dir '安装说明.txt'), $lines, (New-Object Text.UTF8Encoding($true)))
}

function Compress-Stage([string]$dir, [string]$zipPath) {
    if (Test-Path $zipPath) { Remove-Item $zipPath -Force }
    Write-Step ('compressing ' + (Split-Path -Leaf $zipPath))
    Compress-Archive -Path (Join-Path $dir '*') -DestinationPath $zipPath -CompressionLevel Optimal -Force
    $mb = [math]::Round((Get-Item $zipPath).Length / 1MB, 1)
    Write-Ok "$zipPath  ($mb MB)"
}

# ---------------------------------------------------------------------------------------------
# Windows packages
# ---------------------------------------------------------------------------------------------
if (-not $SkipWindows) {
    $GameDir = Resolve-GameDir $GameDir
    $bep = Join-Path $GameDir 'BepInEx'
    if (-not (Test-Path (Join-Path $bep 'core\BepInEx.dll'))) { Fail "BepInEx not installed in $GameDir" }

    $ffmpeg = Join-Path $GameDir 'DetRender\tools\ffmpeg\ffmpeg.exe'
    if (-not (Test-Path $ffmpeg)) { $ffmpeg = Join-Path $root 'tools\ffmpeg\ffmpeg.exe' }
    if (-not (Test-Path $ffmpeg)) { Fail 'ffmpeg.exe not found (DetRender\tools\ffmpeg or tools\ffmpeg)' }

    foreach ($variant in @(
        @{ Name = 'win64-native'; Panel = $panelNative; Exe = 'RDDetRenderStudio.exe' },
        @{ Name = 'win64-jvm';    Panel = $panelJvmExe; Exe = 'RDDetRenderStudio.exe' }
    )) {
        if (-not (Test-Path (Join-Path $variant.Panel $variant.Exe))) {
            Write-Warn2 ("skipping " + $variant.Name + ": panel not built at " + $variant.Panel)
            continue
        }

        Write-Step ('Staging ' + $variant.Name)
        $dir = New-Stage ("RDDetRender-$Version-" + $variant.Name)

        # loader: Doorstop proxy + BepInEx core (the .xml files are IntelliSense only)
        $coreDst = Join-Path $dir 'BepInEx\core'
        New-Item -ItemType Directory -Force -Path $coreDst | Out-Null
        Get-ChildItem (Join-Path $bep 'core') -File | Where-Object { $_.Extension -ne '.xml' } |
            ForEach-Object { Copy-Item $_.FullName (Join-Path $coreDst $_.Name) -Force }
        foreach ($f in @('winhttp.dll', 'doorstop_config.ini', '.doorstop_version', 'bepinex.bat')) {
            $src = Join-Path $GameDir $f
            if (Test-Path $src) { Copy-Item $src (Join-Path $dir $f) -Force }
        }

        # mod
        $patcherDst = Join-Path $dir 'BepInEx\patchers\RDDetRender'
        New-Item -ItemType Directory -Force -Path $patcherDst | Out-Null
        Copy-Item $patcherDll $patcherDst -Force
        Copy-Item (Join-Path $out 'Mono.Cecil.dll') $patcherDst -Force
        '{ "name": "RD Det Render Cecil Patcher", "version": "' + $Version + '", "author": "DetRender", "description": "In-memory IL patcher for RD DetRender" }' |
            Set-Content -Path (Join-Path $patcherDst 'manifest.json') -Encoding ASCII

        # renderer assembly: install.ps1 copies it into Managed and wires the JSON files
        New-Item -ItemType Directory -Force -Path (Join-Path $dir 'DetRender') | Out-Null
        Copy-Item $modDll (Join-Path $dir 'DetRender\RDDetRender.dll') -Force
        New-Item -ItemType Directory -Force -Path (Join-Path $dir 'DetRender\tools\ffmpeg') | Out-Null
        Copy-Item $ffmpeg (Join-Path $dir 'DetRender\tools\ffmpeg\ffmpeg.exe') -Force

        Copy-Tree $variant.Panel (Join-Path $dir ('DetRender\' + (Split-Path -Leaf $variant.Panel)))
        Copy-Item (Join-Path $root 'install\wire-managed.ps1') (Join-Path $dir 'wire-managed.ps1') -Force

        Write-Notes $dir @(
            "RD DetRender $Version - Rhythm Doctor 关卡编辑器离线渲染 mod",
            '',
            '安装（推荐用一条命令，见 README）：',
            '  powershell -ExecutionPolicy Bypass -File .\install.ps1',
            '',
            '手动安装：把本包内容合并进游戏根目录（与 Rhythm Doctor.exe 同级），然后运行',
            '  powershell -ExecutionPolicy Bypass -File .\wire-managed.ps1 -GameDir "<游戏目录>"',
            '（这一步把 DetRender\RDDetRender.dll 复制进 Managed 并注册到两个 Unity JSON；',
            '  跳过它游戏不会加载渲染器。）',
            '',
            '使用：启动游戏 -> 关卡编辑器 -> 打开关卡 -> 左上角菜单 -> Deterministic Render',
            '输出：文档\Rhythm Doctor\DetRender\<关卡名>_<时间戳>\out.mp4（MP4 强制，无 PNG 回退）',
            '日志：<游戏目录>\DetRender\log.txt',
            '',
            '卸载：powershell -ExecutionPolicy Bypass -File .\uninstall.ps1',
            '      游戏本体文件不会被改写，不需要 Steam 校验修复。'
        )
        Copy-Item (Join-Path $root 'README.md') (Join-Path $dir 'README.md') -Force
        Compress-Stage $dir (Join-Path $OutDir ("RDDetRender-$Version-" + $variant.Name + '.zip'))
    }
}

# ---------------------------------------------------------------------------------------------
# macOS / Linux package (jars, no platform binaries)
# ---------------------------------------------------------------------------------------------
if (-not $SkipJvm) {
    if (-not (Test-Path (Join-Path $panelJvmJar 'libs'))) {
        Write-Warn2 'skipping jvm package: panel-jvm not built (run build\build-panel-jvm.ps1 -JarOnly)'
    } else {
        Write-Step 'Staging jvm package'
        $dir = New-Stage "RDDetRender-$Version-jvm"

        $patcherDst = Join-Path $dir 'BepInEx\patchers\RDDetRender'
        New-Item -ItemType Directory -Force -Path $patcherDst | Out-Null
        Copy-Item $patcherDll $patcherDst -Force
        Copy-Item (Join-Path $out 'Mono.Cecil.dll') $patcherDst -Force
        '{ "name": "RD Det Render Cecil Patcher", "version": "' + $Version + '", "author": "DetRender", "description": "In-memory IL patcher for RD Det Render" }' |
            Set-Content -Path (Join-Path $patcherDst 'manifest.json') -Encoding ASCII

        # plugin entry point: on Mono the JSON registration is unnecessary, BepInEx loads this
        $pluginDst = Join-Path $dir 'BepInEx\plugins\RDDetRender'
        New-Item -ItemType Directory -Force -Path $pluginDst | Out-Null
        Copy-Item $pluginDll (Join-Path $pluginDst 'RDDetRender.dll') -Force
        '{ "name": "RD Det Render", "version": "' + $Version + '", "author": "DetRender", "description": "Deterministic renderer (plugin entry point for Mono)" }' |
            Set-Content -Path (Join-Path $pluginDst 'manifest.json') -Encoding ASCII

        Copy-Tree $panelJvmJar (Join-Path $dir 'DetRender\panel-jvm')
        Copy-Item (Join-Path $root 'install.sh') (Join-Path $dir 'install.sh') -Force
        Copy-Item (Join-Path $root 'uninstall.sh') (Join-Path $dir 'uninstall.sh') -Force

        Write-Notes $dir @(
            "RD DetRender $Version - macOS / Linux 包（JVM 面板）",
            '',
            '前提：Rhythm Doctor（Steam）、Java 21+、ffmpeg。',
            '  macOS: brew install openjdk@21 ffmpeg',
            '  Linux: sudo apt install openjdk-21-jdk ffmpeg',
            '',
            '安装（脚本会自动装对应平台的 BepInEx 5.4.23.6）：',
            '  sh install.sh --game-dir "/path/to/Rhythm Doctor"',
            '  离线：sh install.sh --from-zip ./RDDetRender-' + $Version + '-jvm.zip --game-dir "..."',
            '',
            '启动：Linux 用 <游戏目录>/run_bepinex.sh；macOS 用',
            '      "Rhythm Doctor.app/Contents/MacOS/run_bepinex.sh"。',
            '      Steam 里把启动选项改成该脚本 + %command%。',
            '',
            '说明：native / jpackage 面板是分平台产物，所以 macOS 与 Linux 只用 JVM 面板',
            '      （DetRender/panel-jvm，由 run.sh 用系统 Java 启动）。',
            '',
            '卸载：sh uninstall.sh --game-dir "/path/to/Rhythm Doctor"'
        )
        Copy-Item (Join-Path $root 'README.md') (Join-Path $dir 'README.md') -Force
        Compress-Stage $dir (Join-Path $OutDir "RDDetRender-$Version-jvm.zip")
    }
}

if (Test-Path $stageRoot) { Remove-Item $stageRoot -Recurse -Force -ErrorAction SilentlyContinue }

Write-Host ''
Write-Host 'Release assets:' -ForegroundColor Green
Get-ChildItem $OutDir -Filter '*.zip' | Sort-Object Name |
    ForEach-Object { Write-Host ('  ' + $_.FullName + '  ' + [math]::Round($_.Length / 1MB, 1) + ' MB') }
Write-Host ''
Write-Host '  Upload these to the GitHub release; install.ps1 / install.sh fetch them by name.'
