# build\pack-release.ps1 - builds the release assets that install.ps1 / install.sh download.
#
#   powershell -ExecutionPolicy Bypass -File .\build\pack-release.ps1
#   powershell -ExecutionPolicy Bypass -File .\build\pack-release.ps1 -SkipBuild
#   powershell -ExecutionPolicy Bypass -File .\build\pack-release.ps1 -WithBepInEx   # + compat asset
#
# Assets
#   RDDetRender-<ver>-win64-native.zip   standard install, GraalVM native panel (~144 MB, no JRE)
#   RDDetRender-<ver>-win64-jvm.zip      standard install, jpackage panel (111 MB, trimmed JRE)
#   RDDetRender-<ver>-jvm.zip            macOS / Linux, BepInEx mode, panel-jvm (needs Java 21+)
#   RDDetRender-<ver>-win64-bepinex.zip  optional: BepInEx mode for machines with other mods
#
# The standard packages contain no loader at all: install.ps1 runs DetRender\RDDetRender.Patcher.exe,
# which rewrites Rhythm Doctor_Data on disk (backups kept as *.detrender_orig).

[CmdletBinding()]
param(
    [string]$Version = '1.2.0',
    [string]$GameDir,
    [string]$OutDir,
    [switch]$SkipBuild,
    [switch]$SkipWindows,
    [switch]$SkipJvm,
    [switch]$WithBepInEx
)

. (Join-Path $PSScriptRoot 'common.ps1')

$root = Get-RepoRoot
if (-not $OutDir) { $OutDir = Join-Path $root 'release' }
New-Item -ItemType Directory -Force -Path $OutDir | Out-Null

$GameDir = Resolve-GameDir $GameDir
$out = Join-Path $root 'build\out'
$modDll = Join-Path $out 'RDDetRender.dll'
$patcherExe = Join-Path $out 'RDDetRender.Patcher.exe'
$cecilDll = Join-Path $out 'Mono.Cecil.dll'

# ---------------------------------------------------------------------------------------------
# 0. build
# ---------------------------------------------------------------------------------------------
if (-not $SkipBuild) {
    Write-Step 'Building the renderer and the disk patcher'
    & (Join-Path $PSScriptRoot 'build-mod.ps1') -GameDir $GameDir -CompileOnly
    if ($LASTEXITCODE -ne 0) { Fail 'build-mod.ps1 failed' }
}

foreach ($p in @($modDll, $patcherExe, $cecilDll)) {
    if (-not (Test-Path $p)) { Fail "missing build output: $p (run build\build-mod.ps1 -CompileOnly)" }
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

# The BepInEx mode is optional, so it is built lazily - but "the patcher dll exists" is not enough
# of a check: a half-finished build leaves Mono.Cecil.dll behind.
function Ensure-BepInExBuild() {
    $pat = Join-Path $out 'bepinex-patcher'
    $ok = (Test-Path (Join-Path $pat 'RDDetRender.CecilPatcher.dll')) -and
          (Test-Path (Join-Path $pat 'Mono.Cecil.dll')) -and
          (Test-Path (Join-Path $out 'bepinex-plugin\RDDetRender.dll'))
    if (-not $ok) {
        Write-Step 'Building the BepInEx mode'
        & (Join-Path $root 'optional\bepinex\build.ps1') -GameDir $GameDir -CompileOnly
        if ($LASTEXITCODE -ne 0) { Fail 'optional\bepinex\build.ps1 failed' }
    }
    return $pat
}

function Add-Renderer([string]$dir) {
    New-Item -ItemType Directory -Force -Path (Join-Path $dir 'DetRender') | Out-Null
    Copy-Item $modDll (Join-Path $dir 'DetRender\RDDetRender.dll') -Force
    Copy-Item $patcherExe (Join-Path $dir 'DetRender\RDDetRender.Patcher.exe') -Force
    Copy-Item $cecilDll (Join-Path $dir 'DetRender\Mono.Cecil.dll') -Force
}

function Add-Ffmpeg([string]$dir) {
    $ffmpeg = Join-Path $GameDir 'DetRender\tools\ffmpeg\ffmpeg.exe'
    if (-not (Test-Path $ffmpeg)) { $ffmpeg = Join-Path $root 'tools\ffmpeg\ffmpeg.exe' }
    if (-not (Test-Path $ffmpeg)) { Fail 'ffmpeg.exe not found (DetRender\tools\ffmpeg or tools\ffmpeg)' }
    New-Item -ItemType Directory -Force -Path (Join-Path $dir 'DetRender\tools\ffmpeg') | Out-Null
    Copy-Item $ffmpeg (Join-Path $dir 'DetRender\tools\ffmpeg\ffmpeg.exe') -Force
}

# ---------------------------------------------------------------------------------------------
# Windows, standard install (no loader)
# ---------------------------------------------------------------------------------------------
if (-not $SkipWindows) {
    foreach ($variant in @(
        @{ Name = 'win64-native'; Panel = (Join-Path $root 'panel-native') },
        @{ Name = 'win64-jvm';    Panel = (Join-Path $root 'panel') }
    )) {
        if (-not (Test-Path (Join-Path $variant.Panel 'RDDetRenderStudio.exe'))) {
            Write-Warn2 ('skipping ' + $variant.Name + ': panel not built at ' + $variant.Panel)
            continue
        }

        Write-Step ('Staging ' + $variant.Name)
        $dir = New-Stage "RDDetRender-$Version-$($variant.Name)"
        Add-Renderer $dir
        Add-Ffmpeg $dir
        Copy-Tree $variant.Panel (Join-Path $dir ('DetRender\' + (Split-Path -Leaf $variant.Panel)))

        Write-Notes $dir @(
            "RD DetRender $Version - Rhythm Doctor 关卡编辑器离线渲染 mod（标准安装）",
            '',
            '安装（推荐用一条命令，见 README）：',
            '  powershell -ExecutionPolicy Bypass -File .\install.ps1',
            '',
            '手动安装：把本包内容合并进游戏根目录（与 Rhythm Doctor.exe 同级），关闭游戏后运行',
            '  DetRender\RDDetRender.Patcher.exe --game "<游戏目录>"',
            '',
            '它会把 RDDetRender.dll 放进 Managed、给 Assembly-CSharp / TempoStudio.Core / DOTween',
            '打上时钟补丁，并在两个 Unity JSON 里注册入口。备份都在同级 *.detrender_orig。',
            '不需要 BepInEx，也不需要管理员权限（Steam 目录可写即可）。',
            '',
            '注意：Steam「校验文件完整性」会把这些改动还原，重跑一次补丁器即可。',
            '',
            '使用：启动游戏 -> 关卡编辑器 -> 打开关卡 -> 左上角菜单 -> Deterministic Render',
            '输出：文档\Rhythm Doctor\DetRender\<关卡名>_<时间戳>\out.mp4',
            '日志：<游戏目录>\DetRender\log.txt',
            '',
            '卸载：DetRender\RDDetRender.Patcher.exe --uninstall'
        )
        Copy-Item (Join-Path $root 'README.md') (Join-Path $dir 'README.md') -Force
        Compress-Stage $dir (Join-Path $OutDir ("RDDetRender-$Version-$($variant.Name).zip"))
    }
}

# ---------------------------------------------------------------------------------------------
# BepInEx mode (optional): Windows package for machines that already run other BepInEx mods
# ---------------------------------------------------------------------------------------------
if ($WithBepInEx -and -not $SkipWindows) {
    $bepPatcher = Ensure-BepInExBuild
    $bep = Join-Path $GameDir 'BepInEx'
    if (-not (Test-Path (Join-Path $bep 'core\BepInEx.dll'))) { Fail "BepInEx core not found in $GameDir" }
    $panel = Join-Path $root 'panel-native'
    if (-not (Test-Path (Join-Path $panel 'RDDetRenderStudio.exe'))) { Fail 'panel-native not built' }

    Write-Step 'Staging win64-bepinex'
    $dir = New-Stage "RDDetRender-$Version-win64-bepinex"

    $coreDst = Join-Path $dir 'BepInEx\core'
    New-Item -ItemType Directory -Force -Path $coreDst | Out-Null
    Get-ChildItem (Join-Path $bep 'core') -File | Where-Object { $_.Extension -ne '.xml' } |
        ForEach-Object { Copy-Item $_.FullName (Join-Path $coreDst $_.Name) -Force }
    foreach ($f in @('winhttp.dll', 'doorstop_config.ini', '.doorstop_version', 'bepinex.bat')) {
        $src = Join-Path $GameDir $f
        if (Test-Path $src) { Copy-Item $src (Join-Path $dir $f) -Force }
    }

    $patcherDst = Join-Path $dir 'BepInEx\patchers\RDDetRender'
    New-Item -ItemType Directory -Force -Path $patcherDst | Out-Null
    Copy-Item (Join-Path $bepPatcher 'RDDetRender.CecilPatcher.dll') $patcherDst -Force
    Copy-Item (Join-Path $bepPatcher 'Mono.Cecil.dll') $patcherDst -Force
    '{ "name": "RD Det Render Cecil Patcher", "version": "' + $Version + '", "author": "DetRender", "description": "In-memory IL patcher for RD Det Render" }' |
        Set-Content -Path (Join-Path $patcherDst 'manifest.json') -Encoding ASCII

    New-Item -ItemType Directory -Force -Path (Join-Path $dir 'DetRender') | Out-Null
    Copy-Item $modDll (Join-Path $dir 'DetRender\RDDetRender.dll') -Force
    Add-Ffmpeg $dir
    Copy-Tree $panel (Join-Path $dir 'DetRender\panel-native')
    Copy-Item (Join-Path $root 'install\wire-managed.ps1') (Join-Path $dir 'wire-managed.ps1') -Force

    Write-Notes $dir @(
        "RD DetRender $Version - BepInEx 兼容模式",
        '',
        '给已经装了别的 BepInEx mod（例如 RDEditorPlus）的机器用：不改写游戏程序集，',
        '补丁在 preloader 阶段只在内存里生效，Steam 校验不会破坏安装。',
        '',
        '安装：powershell -ExecutionPolicy Bypass -File .\install.ps1 -BepInEx',
        '手动：解压合并进游戏目录后运行 wire-managed.ps1（注册 Managed 程序集）。',
        '',
        '要求：BepInEx 5.4.x（本包已带 winhttp.dll / doorstop_config.ini）。'
    )
    Copy-Item (Join-Path $root 'README.md') (Join-Path $dir 'README.md') -Force
    Compress-Stage $dir (Join-Path $OutDir "RDDetRender-$Version-win64-bepinex.zip")
}

# ---------------------------------------------------------------------------------------------
# macOS / Linux (BepInEx mode, jars)
# ---------------------------------------------------------------------------------------------
if (-not $SkipJvm) {
    $panelJvmJar = Join-Path $root 'panel-jvm'
    if (-not (Test-Path (Join-Path $panelJvmJar 'libs'))) {
        Write-Warn2 'skipping jvm package: panel-jvm not built (run build\build-panel-jvm.ps1 -JarOnly)'
    } else {
        $bepPatcher = Ensure-BepInExBuild

        Write-Step 'Staging jvm package'
        $dir = New-Stage "RDDetRender-$Version-jvm"

        $patcherDst = Join-Path $dir 'BepInEx\patchers\RDDetRender'
        New-Item -ItemType Directory -Force -Path $patcherDst | Out-Null
        Copy-Item (Join-Path $bepPatcher 'RDDetRender.CecilPatcher.dll') $patcherDst -Force
        Copy-Item (Join-Path $bepPatcher 'Mono.Cecil.dll') $patcherDst -Force
        '{ "name": "RD Det Render Cecil Patcher", "version": "' + $Version + '", "author": "DetRender", "description": "In-memory IL patcher for RD Det Render" }' |
            Set-Content -Path (Join-Path $patcherDst 'manifest.json') -Encoding ASCII

        # plugin entry point: on Mono the JSON registration is unnecessary, BepInEx loads this
        $pluginDst = Join-Path $dir 'BepInEx\plugins\RDDetRender'
        New-Item -ItemType Directory -Force -Path $pluginDst | Out-Null
        Copy-Item (Join-Path $out 'bepinex-plugin\RDDetRender.dll') (Join-Path $pluginDst 'RDDetRender.dll') -Force
        '{ "name": "RD Det Render", "version": "' + $Version + '", "author": "DetRender", "description": "Deterministic renderer (plugin entry point for Mono)" }' |
            Set-Content -Path (Join-Path $pluginDst 'manifest.json') -Encoding ASCII

        Copy-Tree $panelJvmJar (Join-Path $dir 'DetRender\panel-jvm')
        Copy-Item (Join-Path $root 'install.sh') (Join-Path $dir 'install.sh') -Force
        Copy-Item (Join-Path $root 'uninstall.sh') (Join-Path $dir 'uninstall.sh') -Force

        Write-Notes $dir @(
            "RD DetRender $Version - macOS / Linux 包（JVM 面板 + BepInEx）",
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
            '',
            '说明：这里用 BepInEx 而不是磁盘补丁，因为 RDDetRender.Patcher.exe 需要 mono；',
            '      native / jpackage 面板是分平台产物，所以只用 JVM 面板（panel-jvm/run.sh）。'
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
