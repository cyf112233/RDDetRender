# build\common.ps1 - helpers shared by every build script. Dot-source it from the repo root:
#
#   . (Join-Path $PSScriptRoot 'common.ps1')
#
# The scripts work in two layouts:
#   * a checkout of this repository anywhere on disk ("out of tree"), and
#   * the historical in-game copy at <game>\DetRender\ (flat, scripts at the root).
# RepoRoot is resolved from the location of this file, so both keep working.

$ErrorActionPreference = 'Stop'

$script:RepoRoot = $PSScriptRoot
if (-not (Test-Path (Join-Path $script:RepoRoot 'src'))) {
    $script:RepoRoot = Split-Path -Parent $script:RepoRoot
}
if (-not (Test-Path (Join-Path $script:RepoRoot 'src'))) {
    throw "common.ps1: cannot locate the repository root (looked for <root>\src)"
}

$script:ToolDir = Join-Path $script:RepoRoot 'tools'

function Write-Step($text) { Write-Host "==> $text" -ForegroundColor Cyan }
function Write-Ok($text)   { Write-Host "    $text" -ForegroundColor Green }
function Write-Warn2($text) { Write-Host "    $text" -ForegroundColor Yellow }
function Fail($text)       { Write-Host "ERROR: $text" -ForegroundColor Red; exit 1 }

function Get-RepoRoot { return $script:RepoRoot }
function Get-ToolDir { return $script:ToolDir }

# ---------------------------------------------------------------------------------------------
# game folder
# ---------------------------------------------------------------------------------------------
function Find-SteamGameDir {
    $candidates = New-Object System.Collections.Generic.List[string]

    # Steam's own idea of where its libraries live. libraryfolders.vdf lists every drive.
    $roots = @()
    foreach ($key in @('HKCU:\Software\Valve\Steam', 'HKLM:\SOFTWARE\WOW6432Node\Valve\Steam', 'HKLM:\SOFTWARE\Valve\Steam')) {
        foreach ($name in @('SteamPath', 'InstallPath')) {
            try {
                $v = (Get-ItemProperty -Path $key -Name $name -ErrorAction Stop).$name
                if ($v) { $roots += ($v -replace '/', '\') }
            } catch { }
        }
    }
    foreach ($r in $roots) {
        $vdf = Join-Path $r 'steamapps\libraryfolders.vdf'
        if (-not (Test-Path $vdf)) { continue }
        $text = Get-Content -LiteralPath $vdf -Raw
        foreach ($m in [regex]::Matches($text, '"path"\s+"([^"]+)"')) {
            $lib = $m.Groups[1].Value -replace '\\\\', '\'
            $candidates.Add((Join-Path $lib 'steamapps\common\Rhythm Doctor'))
        }
        $candidates.Add((Join-Path $r 'steamapps\common\Rhythm Doctor'))
    }

    foreach ($drive in @('C:', 'D:', 'E:', 'F:', 'G:')) {
        $root = $drive + '\'
        # a drive letter that is not mounted throws inside Join-Path, so probe it first
        if (-not (Test-Path $root)) { continue }
        foreach ($base in @('Steam', 'SteamLibrary', 'Games\Steam', 'Program Files (x86)\Steam', 'Program Files\Steam')) {
            $candidates.Add((Join-Path $root (Join-Path $base 'steamapps\common\Rhythm Doctor')))
        }
    }

    foreach ($c in $candidates) {
        if (Test-Path (Join-Path $c 'Rhythm Doctor_Data\Managed\Assembly-CSharp.dll')) { return $c }
    }
    return $null
}

function Resolve-GameDir([string]$Explicit) {
    if ($Explicit) {
        $g = $Explicit.TrimEnd('\')
        if (-not (Test-Path (Join-Path $g 'Rhythm Doctor_Data\Managed\Assembly-CSharp.dll'))) {
            Fail "Rhythm Doctor not found at '$g' (no Rhythm Doctor_Data\Managed\Assembly-CSharp.dll)."
        }
        return $g
    }

    # in-game layout: this repo is <game>\DetRender
    $parent = Split-Path -Parent $script:RepoRoot
    if (Test-Path (Join-Path $parent 'Rhythm Doctor_Data\Managed\Assembly-CSharp.dll')) { return $parent }

    $found = Find-SteamGameDir
    if ($found) { return $found }

    Fail ("Rhythm Doctor was not found automatically. Pass -GameDir ""D:\path\to\Rhythm Doctor"" " +
          '(the folder that contains Rhythm Doctor_Data).')
}

# ---------------------------------------------------------------------------------------------
# downloads (two mirrors: api.nuget.org is unreachable from some networks in mainland China)
# ---------------------------------------------------------------------------------------------
function Save-Url([string[]]$Urls, [string]$Destination) {
    [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
    foreach ($u in $Urls) {
        try {
            Write-Host "    GET $u"
            Invoke-WebRequest -Uri $u -OutFile $Destination -UseBasicParsing -TimeoutSec 600
            if ((Get-Item $Destination).Length -gt 0) { return $true }
        } catch {
            Write-Host "    mirror failed: $($_.Exception.Message)" -ForegroundColor DarkYellow
        }
    }
    return $false
}

function Expand-Nupkg([string]$Nupkg, [string]$InnerPath, [string]$Destination) {
    $tmp = Join-Path $env:TEMP ('rdnupkg_' + [Guid]::NewGuid().ToString('N').Substring(0, 8))
    New-Item -ItemType Directory -Force -Path $tmp | Out-Null
    $zip = Join-Path $tmp 'pkg.zip'
    Copy-Item $Nupkg $zip -Force
    Expand-Archive -LiteralPath $zip -DestinationPath $tmp -Force
    $src = Join-Path $tmp $InnerPath
    if (-not (Test-Path $src)) { Remove-Item $tmp -Recurse -Force -ErrorAction SilentlyContinue; return $false }
    New-Item -ItemType Directory -Force -Path $Destination | Out-Null
    Copy-Item $src $Destination -Force
    Remove-Item $tmp -Recurse -Force -ErrorAction SilentlyContinue
    return $true
}

# ---------------------------------------------------------------------------------------------
# C# compiler (Roslyn, downloaded once into tools\roslyn)
# ---------------------------------------------------------------------------------------------
function Resolve-Csc([string]$Explicit) {
    if ($Explicit) {
        if (-not (Test-Path $Explicit)) { Fail "compiler not found: $Explicit" }
        return $Explicit
    }
    $csc = Join-Path $script:ToolDir 'roslyn\csc.exe'
    if (Test-Path $csc) { return $csc }

    Write-Step 'Downloading the C# compiler (about 21 MB, once)'
    New-Item -ItemType Directory -Force -Path $script:ToolDir | Out-Null
    $nupkg = Join-Path $script:ToolDir 'roslyn.zip'
    if (-not (Test-Path $nupkg)) {
        $urls = @(
            'https://api.nuget.org/v3-flatcontainer/microsoft.net.compilers.toolset/4.8.0/microsoft.net.compilers.toolset.4.8.0.nupkg',
            'https://nuget.azure.cn/v3-flatcontainer/microsoft.net.compilers.toolset/4.8.0/microsoft.net.compilers.toolset.4.8.0.nupkg'
        )
        if (-not (Save-Url $urls $nupkg)) {
            Fail 'Could not download the compiler. Put Microsoft.Net.Compilers.Toolset 4.8.0 as tools\roslyn.zip and run again.'
        }
    }
    Write-Step 'Unpacking the compiler'
    if (-not (Expand-Nupkg $nupkg 'tools\net472' (Join-Path $script:ToolDir 'roslyn'))) {
        Fail 'The compiler package did not contain tools\net472.'
    }
    if (-not (Test-Path $csc)) { Fail 'csc.exe is missing after unpacking.' }
    return $csc
}

# Full .NET Framework reference assemblies + the runtime that can execute RDDetRender.Patcher.exe.
function Get-NetFrameworkDir {
    $fw = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
    if (-not (Test-Path (Join-Path $fw 'mscorlib.dll'))) {
        $fw = Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319'
    }
    if (-not (Test-Path (Join-Path $fw 'mscorlib.dll'))) { Fail '.NET Framework 4.x is required to compile the mod.' }
    return $fw
}

# Compiles a response file and surfaces the compiler output.
function Invoke-Csc([string]$Csc, [string[]]$Arguments) {
    $psi = New-Object Diagnostics.ProcessStartInfo
    $psi.FileName = $Csc
    $psi.Arguments = ($Arguments -join ' ')
    $psi.CreateNoWindow = $true
    $psi.UseShellExecute = $false
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $proc = [Diagnostics.Process]::Start($psi)
    $out = $proc.StandardOutput.ReadToEnd()
    $err = $proc.StandardError.ReadToEnd()
    $proc.WaitForExit()
    if ($out.Trim()) { Write-Host $out }
    if ($proc.ExitCode -ne 0) {
        if ($err.Trim()) { Write-Host $err -ForegroundColor Red }
        Fail "csc failed (exit $($proc.ExitCode))"
    }
    if ($err.Trim()) { Write-Host $err -ForegroundColor DarkYellow }
}
